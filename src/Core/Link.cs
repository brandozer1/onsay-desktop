// Link.cs - this computer's one connection to Onsay: the WebSocket at /v1/events/socket (server/routes/events.js), signed
// with the device key when it opens. Events go up it and come down it. It stays open while this computer is a device,
// and reconnects by itself, waiting longer after each failure.
//
// 1. Start(), Stop()          keeps the connection open from now on, or closes it and stops trying
//    Connected                whether it is open right now. ConnectionChanged fires when that changes
// 2. Send(eventsJson)         -> one event or a list of them, as JSON: the ids Onsay gave them, or null when not
//                                connected or refused. Answers come back in the order messages were sent, so each
//                                send gets its own
//    LastRefusal              why Onsay refused the last send, or null when the last send was taken
//    DeviceDomain             this computer's domain, like laptop.brandon, once known
// 3. EventHeard               fires with each event Onsay pushes down, on a background thread
using System.Text.Json.Nodes;

namespace Onsay.Desktop;

static class Link
{
    const string SocketPath = "/v1/events/socket";
    static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);

    static readonly object sendLock = new();
    static readonly Queue<TaskCompletionSource<JsonArray?>> waitingForAnswers = new();
    static WebSocketClient? socket;
    static CancellationTokenSource? running;
    static bool connected;

    public static event Action? ConnectionChanged;
    public static event Action<JsonObject>? EventHeard;

    ////////// 1. STAYING CONNECTED //////////

    // 1.
    public static void Start()
    {
        if (running is not null) return;
        running = new CancellationTokenSource();
        var stopToken = running.Token;
        Account.Changed += Reconnect;
        Task.Run(() => KeepConnected(stopToken));
    }

    // 1.
    public static void Stop()
    {
        Account.Changed -= Reconnect;
        running?.Cancel();
        running = null;
        socket?.Dispose();
    }

    // 1.
    public static bool Connected => connected;

    // Signing in, out or with another key drops the connection, so the next one opens as whoever this computer is now.
    static void Reconnect() => socket?.Dispose();

    static async Task KeepConnected(CancellationToken stopToken)
    {
        var retryDelay = TimeSpan.FromSeconds(1);
        while (!stopToken.IsCancellationRequested)
        {
            if (Account.Identity is null)
            {
                await Delay(TimeSpan.FromSeconds(2), stopToken);
                continue;
            }
            // Asked each time, so a device renamed on onsay.dev connects under its new name.
            if (await Account.LearnIdentity() is { } identityProblem) Log.Write($"Couldn't ask Onsay this computer's name: {identityProblem}");
            var client = new WebSocketClient();
            var openedAt = DateTime.Now;
            try
            {
                var socketUrl = new Uri(Account.ApiUrl.Replace("https://", "wss://").Replace("http://", "ws://") + SocketPath);
                Log.Write($"Connecting to {socketUrl} as {Account.Identity?.Device}");
                await client.ConnectAsync(socketUrl, Account.SignatureHeaders("GET", SocketPath, Array.Empty<byte>()));
                socket = client;
                openedAt = DateTime.Now;
                SetConnected(true);
                Log.Write("Connected");
                retryDelay = TimeSpan.FromSeconds(1);
                await ReadUntilClosed(client);
                Log.Write($"The connection closed after {(int)(DateTime.Now - openedAt).TotalSeconds} seconds");
            }
            catch (WebSocketRefused refused) when (refused.Status == 401)
            {
                // Onsay no longer knows this key, so the device was removed: back to signing in.
                Log.Write($"Onsay refused the connection, 401: {refused.Message}. Signing out");
                Account.SignOut();
            }
            catch (WebSocketRefused refused) { Log.Write($"Onsay refused the connection, {refused.Status}: {refused.Message}"); }
            catch (Exception error) { Log.Write($"The connection failed after {(int)(DateTime.Now - openedAt).TotalSeconds} seconds: {error.GetType().Name}: {error.Message}"); }
            finally
            {
                client.Dispose();
                socket = null;
                SetConnected(false);
                FailWaitingAnswers();
            }
            if (!stopToken.IsCancellationRequested) Log.Write($"Trying again in {retryDelay.TotalSeconds} seconds");
            await Delay(retryDelay, stopToken);
            retryDelay = TimeSpan.FromTicks(Math.Min(retryDelay.Ticks * 2, MaxRetryDelay.Ticks));
        }
    }

    static async Task ReadUntilClosed(WebSocketClient client)
    {
        while (await client.ReceiveTextAsync() is { } text)
        {
            if (JsonNode.Parse(text) is not JsonObject message) continue;
            if (message["event"] is JsonObject heardEvent)
            {
                var kind = (bool?)heardEvent["context"]?["status"] == true ? "status" : $"{heardEvent["onsay"]?["id"]}";
                Log.Write($"Heard {kind} {heardEvent["from"]} -> {heardEvent["to"]}: {Shorten(heardEvent["data"]?.ToJsonString())}");
                try { EventHeard?.Invoke(heardEvent); }
                catch (Exception error) { Log.Write($"An event couldn't be handled: {error.Message}"); }
                continue;
            }
            TaskCompletionSource<JsonArray?>? waiting;
            lock (sendLock) waiting = waitingForAnswers.Count > 0 ? waitingForAnswers.Dequeue() : null;
            LastRefusal = message["error"]?.ToString();
            if (LastRefusal is not null) Log.Write($"Onsay refused an event: {LastRefusal}");
            waiting?.TrySetResult(message["sent"] as JsonArray);
        }
    }

    static string Shorten(string? text) => text is null ? "" : text.Length > 200 ? text.Substring(0, 200) + "..." : text;

    static void SetConnected(bool isConnected)
    {
        if (connected == isConnected) return;
        connected = isConnected;
        ConnectionChanged?.Invoke();
    }

    static void FailWaitingAnswers()
    {
        lock (sendLock)
            while (waitingForAnswers.Count > 0) waitingForAnswers.Dequeue().TrySetResult(null);
    }

    static async Task Delay(TimeSpan delay, CancellationToken stopToken)
    {
        try { await Task.Delay(delay, stopToken); }
        catch (OperationCanceledException) { }
    }

    ////////// 2. SENDING //////////

    // 2. The wait is queued before the message goes, under one lock, so answers pair with sends in order.
    public static async Task<JsonArray?> Send(string eventsJson)
    {
        var client = socket;
        if (client is null || !connected)
        {
            Log.Write($"Couldn't send, not connected: {Shorten(eventsJson)}");
            return null;
        }
        var answer = new TaskCompletionSource<JsonArray?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task sending;
        lock (sendLock)
        {
            waitingForAnswers.Enqueue(answer);
            sending = client.SendTextAsync(eventsJson);
        }
        try { await sending; }
        catch (Exception error)
        {
            Log.Write($"A send failed, so the connection is closing: {error.Message}");
            client.Dispose();
            return null;
        }
        var sentIds = await answer.Task;
        Log.Write(sentIds is null ? $"A send wasn't taken: {Shorten(eventsJson)}" : $"Sent {sentIds.ToJsonString()}: {Shorten(eventsJson)}");
        return sentIds;
    }

    // 2.
    public static string? LastRefusal { get; private set; }

    // 2.
    public static string? DeviceDomain => Account.Identity?.Device;
}

