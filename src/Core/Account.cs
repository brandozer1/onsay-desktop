// Account.cs - who this computer is on Onsay: its Ed25519 device key, sealed for this Windows user and never sent
// anywhere, and the two ways to become a device: signing in (or up) with an email, which adds this computer's key to
// the account, or pasting an instance key made on onsay.dev. Every request to Onsay from here is signed with the key.
//
// 1. ApiUrl, DeviceName                     the API's address (ONSAY_API overrides it) and the name asked for here
// 2. SignIn(email, password)                -> null, or why not in words. Signs in, adds this computer, learns its name
//    SignUp(email, password, handle)        -> the same, making the account first
//    SuggestHandle(email)                   -> a free handle suggested from the email, or null
//    UseInstanceKey(text)                   -> null, or why not: replaces this computer's key with one made on onsay.dev
//    SignOut()                              forgets the key and who it was, so it is no device until it is added again
//    LearnIdentity()                        -> null, or why not: asks Onsay this key's name again, as it may be renamed
// 3. Status()                               { signed_in, connected, handle, device, key }, as the chat window reads it
//    Identity                               (Handle, Device) once known, else null. Changed fires when it changes
// 4. SignatureHeaders(method, path, body)   the RFC 9421 headers that sign one request (server/lib/ins.js)
//    SendSigned(method, path, body)         -> (status, JSON) of a signed request to the API
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Onsay.Desktop;

static class Account
{
    const string InstanceKeyPrefix = "onsay_instance_";   // what onsay.dev puts before an instance key's 32 bytes

    static readonly string KeyFile = Path.Combine(Settings.Folder, "keys", "device.key");
    static readonly string IdentityFile = Path.Combine(Settings.Folder, "account.json");
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    static readonly object keyLock = new();
    static byte[]? deviceSeed;
    static (string Handle, string Device)? identity;
    static bool identityRead;

    public static event Action? Changed;

    ////////// 1. ADDRESSES //////////

    // 1.
    public static string ApiUrl => (Environment.GetEnvironmentVariable("ONSAY_API") is { Length: > 0 } custom ? custom : "https://api.onsay.dev").TrimEnd('/');

    // 1. Lower case letters, digits, _ and -, at most 30, as a device name must be: DESKTOP-7Q is desktop-7q.
    public static string DeviceName
    {
        get
        {
            var name = new string(Environment.MachineName.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '_').ToArray()).Trim('_', '-');
            if (name.Length == 0 || !char.IsLetterOrDigit(name[0])) name = $"computer{name}";
            return name.Length > 30 ? name.Substring(0, 30).TrimEnd('_', '-') : name;
        }
    }

    ////////// 2. BECOMING A DEVICE //////////

    // 2.
    public static Task<string?> SignIn(string email, string password) =>
        WithToken("/auth/login", new JsonObject { ["email"] = email.Trim(), ["password"] = password });

    // 2.
    public static Task<string?> SignUp(string email, string password, string handle) =>
        WithToken("/auth/signup", new JsonObject { ["email"] = email.Trim(), ["password"] = password, ["handle"] = handle.Trim().ToLowerInvariant() });

    // 2.
    public static async Task<string?> SuggestHandle(string email)
    {
        try
        {
            var (status, answer) = await Send(HttpMethod.Get, $"/auth/handle?email={Uri.EscapeDataString(email.Trim())}", null, null);
            return status == 200 ? answer?["handle"]?.ToString() : null;
        }
        catch (Exception) { return null; }
    }

    /* The token is only used here, to add this computer, and then forgotten: from then on the key alone speaks for it. A
       name already taken by another of their devices gets a number, desktop2. */
    static async Task<string?> WithToken(string path, JsonObject form)
    {
        try
        {
            var (status, signedIn) = await Send(HttpMethod.Post, path, form, null);
            if (status is < 200 or >= 300) return ErrorText(signedIn, "That didn't work. Try again in a moment.");
            var token = $"{signedIn?["token"]}";
            var publicKey = PublicKeyText();
            for (int attempt = 1; attempt <= 20; attempt++)
            {
                var name = attempt == 1 ? DeviceName : $"{DeviceName.Substring(0, Math.Min(DeviceName.Length, 28))}{attempt}";
                var (addStatus, added) = await Send(HttpMethod.Post, "/devices", new JsonObject { ["name"] = name, ["key"] = publicKey }, token);
                var addError = $"{added?["error"]}";
                if (addStatus == 201 || addError.Contains("key already belongs")) break;
                if (addStatus != 409) return ErrorText(added, "This computer couldn't be added to your account.");
            }
            return await LearnIdentity();
        }
        catch (Exception) { return "Onsay couldn't be reached. Check your connection and try again."; }
    }

    // 2. The key's 32 bytes become this computer's seed, sealed like one made here.
    public static async Task<string?> UseInstanceKey(string text)
    {
        var trimmed = text.Trim();
        if (!trimmed.StartsWith(InstanceKeyPrefix)) return $"An instance key starts with {InstanceKeyPrefix}. Copy it again from onsay.dev.";
        byte[] seed;
        try { seed = FromBase64Url(trimmed.Substring(InstanceKeyPrefix.Length)); }
        catch (FormatException) { seed = Array.Empty<byte>(); }
        if (seed.Length != 32) return "That instance key isn't complete. Copy it again from onsay.dev.";
        var previousSeed = Seed();
        SaveSeed(seed);
        var problem = await LearnIdentity();
        if (problem is not null) SaveSeed(previousSeed);
        return problem;
    }

    // 2. Asks Onsay who the key belongs to, signed with it.
    public static async Task<string?> LearnIdentity()
    {
        try
        {
            var (status, answer) = await SendSigned(HttpMethod.Get, "/devices/me", null);
            if (status == 401) return "Onsay doesn't know this key. Add this computer again, or make a new instance key on onsay.dev.";
            if (status != 200) return ErrorText(answer, "Onsay couldn't say who this computer is. Try again in a moment.");
            SetIdentity(($"{answer?["device"]?["handle"]}", $"{answer?["device"]?["name"]}"));
            return null;
        }
        catch (Exception) { return "Onsay couldn't be reached. Check your connection and try again."; }
    }

    // 2.
    public static void SignOut()
    {
        try { File.Delete(KeyFile); } catch (Exception) { }
        lock (keyLock) deviceSeed = null;
        SetIdentity(null);
    }

    ////////// 3. STATUS //////////

    // 3.
    public static JsonObject Status()
    {
        var known = Identity;
        return new JsonObject
        {
            ["signed_in"] = known is not null,
            ["connected"] = known is not null && Link.Connected,
            ["handle"] = known?.Handle,
            ["device"] = known?.Device,
            ["key"] = PublicKeyText(),
        };
    }

    // 3.
    public static (string Handle, string Device)? Identity
    {
        get
        {
            if (identityRead) return identity;
            identityRead = true;
            try
            {
                var saved = JsonNode.Parse(File.ReadAllText(IdentityFile));
                if (saved?["handle"] is not null && saved["device"] is not null) identity = ($"{saved["handle"]}", $"{saved["device"]}");
            }
            catch (Exception) { }
            return identity;
        }
    }

    static void SetIdentity((string Handle, string Device)? next)
    {
        if (identityRead && identity == next) return;
        identity = next;
        identityRead = true;
        try
        {
            if (next is { } known) File.WriteAllText(IdentityFile, new JsonObject { ["handle"] = known.Handle, ["device"] = known.Device }.ToJsonString());
            else File.Delete(IdentityFile);
        }
        catch (Exception) { }
        Changed?.Invoke();
    }

    ////////// 4. SIGNED REQUESTS //////////

    // 4.
    public static Dictionary<string, string> SignatureHeaders(string method, string path, byte[] body)
    {
        using var sha = SHA256.Create();
        var contentDigest = $"sha-256=:{Convert.ToBase64String(sha.ComputeHash(body))}:";
        var nonce = Guid.NewGuid().ToString("N");
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signatureParams = $"(\"@method\" \"@request-target\" \"content-digest\");created={created};keyid=\"{PublicKeyText()}\";nonce=\"{nonce}\"";
        var signatureBase = $"\"@method\": {method}\n\"@request-target\": {path}\n\"content-digest\": {contentDigest}\n\"@signature-params\": {signatureParams}";
        var signature = Convert.ToBase64String(Ed25519.Sign(Seed(), Encoding.UTF8.GetBytes(signatureBase)));
        return new Dictionary<string, string>
        {
            ["Content-Digest"] = contentDigest,
            ["Signature-Input"] = $"sig={signatureParams}",
            ["Signature"] = $"sig=:{signature}:",
        };
    }

    // 4.
    public static Task<(int Status, JsonNode? Answer)> SendSigned(HttpMethod method, string path, JsonNode? body) =>
        Send(method, path, body, null, signed: true);

    static async Task<(int Status, JsonNode? Answer)> Send(HttpMethod method, string path, JsonNode? body, string? token, bool signed = false)
    {
        var bodyBytes = body is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(body.ToJsonString());
        using var request = new HttpRequestMessage(method, ApiUrl + path);
        if (body is not null) request.Content = new ByteArrayContent(bodyBytes) { Headers = { { "Content-Type", "application/json" } } };
        if (token is not null) request.Headers.Authorization = new("Bearer", token);
        if (signed)
            foreach (var header in SignatureHeaders(method.Method, path, bodyBytes)) request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        using var response = await Http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        JsonNode? answer = null;
        try { answer = text.Length > 0 ? JsonNode.Parse(text) : null; } catch (Exception) { }
        return ((int)response.StatusCode, answer);
    }

    static string ErrorText(JsonNode? answer, string fallback) => answer?["error"]?.ToString() is { Length: > 0 } said ? said : fallback;

    ////////// THE KEY //////////

    // Sealed for this Windows user (DPAPI) in keys\device.key, made the first time it is needed.
    static byte[] Seed()
    {
        lock (keyLock)
        {
            if (deviceSeed is not null) return deviceSeed;
            try { return deviceSeed = ProtectedData.Unprotect(File.ReadAllBytes(KeyFile), null, DataProtectionScope.CurrentUser); }
            catch (Exception)
            {
                var made = new byte[32];
                using (var random = RandomNumberGenerator.Create()) random.GetBytes(made);
                SaveSeed(made);
                return made;
            }
        }
    }

    static void SaveSeed(byte[] seed)
    {
        lock (keyLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(KeyFile)!);
            File.WriteAllBytes(KeyFile, ProtectedData.Protect(seed, null, DataProtectionScope.CurrentUser));
            deviceSeed = seed;
        }
    }

    // The public half as Onsay writes keys.
    static string PublicKeyText() => $"ed25519:{Convert.ToBase64String(Ed25519.Key(Seed()))}";

    static byte[] FromBase64Url(string text)
    {
        var base64 = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '='));
    }
}
