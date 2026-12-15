// AdminAbilities.cs - the service's work: runs the admin abilities Onsay.exe last asked for, remembered in
// %ProgramData%\Onsay\admin-abilities.json so they keep recording with nobody signed in, and passes each line they write
// to Onsay.exe over the pipe PipeName. Lines written while no app is connected wait, up to MaxWaitingLines.
// Each message on the pipe is one line of JSON:
//   app -> service   {"apply":{"programs":[]}}                 the admin abilities to run, each with its arguments
//                    {"hand":"{...}"}                          an event for the abilities, as abilities/Ability.cs takes them
//   service -> app   {"ability":"programs","line":"{...}"}       one line an ability wrote, as it wrote it
//                    {"running":["programs"]}                  which are running, on connecting and on each change
// Any signed in person may connect, so the app runs unelevated; what it can ask for is only Onsay's own abilities.
//
// 1. Start(), Stop()
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Onsay.Hosting;

namespace Onsay.Service;

static class AdminAbilities
{
    const string PipeName = "Onsay.AdminAbilities";
    const int PipeBufferBytes = 64 * 1024;   // so a write completes without waiting for the other side to read
    const int MaxWaitingLines = 5000;
    static readonly string DataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Onsay");
    static readonly string WantedFile = Path.Combine(DataFolder, "admin-abilities.json");
    static readonly string LogFile = Path.Combine(DataFolder, "service.log");
    static readonly string AbilitiesFolder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "abilities");

    static readonly object appLock = new();
    static readonly Queue<string> waitingLines = new();
    static StreamWriter? toApp;
    static AbilityRunner? runner;

    ////////// 1. STARTING AND STOPPING //////////

    // 1.
    public static void Start()
    {
        Directory.CreateDirectory(DataFolder);
        runner = new AbilityRunner(AbilitiesFolder, RunsAs.Admin, SendAbilityLine, () => SendToApp(RunningMessage(), keepIfNoApp: false), Log,
            new Dictionary<string, string> { ["ONSAY_DATA"] = DataFolder });
        runner.Apply(LoadWanted());
        new Thread(ServeApp) { IsBackground = true, Name = "Onsay app pipe" }.Start();
        Log("Started");
    }

    // 1. Ending the abilities here rather than waiting on the job, so a stopped service holds no files.
    public static void Stop()
    {
        runner?.Apply(new());
        Log("Stopped");
    }

    ////////// WHAT IS WANTED //////////

    static Dictionary<string, List<string>> LoadWanted()
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(WantedFile)) ?? new();
        }
        catch (Exception)
        {
            return new();
        }
    }

    static void Apply(JsonObject abilities)
    {
        var wanted = abilities.ToDictionary(ability => ability.Key, ability => (ability.Value as JsonArray)?.Select(argument => $"{argument}").ToList() ?? new List<string>());
        File.WriteAllText(WantedFile, JsonSerializer.Serialize(wanted));
        runner?.Apply(wanted);
    }

    ////////// THE PIPE //////////

    // One app at a time. A new pipe waits as soon as one closes. Asynchronous, because Windows makes a write on a
    // synchronous pipe wait for the read always pending on it, which would hold every line until the app wrote.
    static void ServeApp()
    {
        while (true)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, PipeBufferBytes, PipeBufferBytes, PipeAccess());
                pipe.WaitForConnection();
                var fromApp = new StreamReader(pipe, new UTF8Encoding(false));
                lock (appLock)
                {
                    toApp = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
                    toApp.WriteLine(RunningMessage());
                    while (waitingLines.Count > 0) toApp.WriteLine(waitingLines.Dequeue());
                }
                while (fromApp.ReadLine() is { } message)
                {
                    if (JsonNode.Parse(message) is not JsonObject parsed) continue;
                    if (parsed["apply"] is JsonObject abilities) Apply(abilities);
                    if (parsed["hand"] is JsonValue line) runner?.Hand(line.ToString());
                }
            }
            catch (Exception error)
            {
                Log($"The pipe to Onsay broke: {error.Message}");
                Thread.Sleep(1000);
            }
            finally
            {
                lock (appLock) toApp = null;
            }
        }
    }

    // SYSTEM and admins in full; anyone signed in at this computer to talk to it.
    static PipeSecurity PipeAccess()
    {
        var access = new PipeSecurity();
        access.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        access.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        access.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return access;
    }

    static void SendAbilityLine(string abilityName, string line) =>
        SendToApp(new JsonObject { ["ability"] = abilityName, ["line"] = line }.ToJsonString(), keepIfNoApp: true);

    static string RunningMessage() => new JsonObject { ["running"] = new JsonArray(runner?.Running.Select(name => (JsonNode?)name).ToArray() ?? Array.Empty<JsonNode?>()) }.ToJsonString();

    static void SendToApp(string message, bool keepIfNoApp)
    {
        lock (appLock)
        {
            if (toApp is not null)
            {
                try
                {
                    toApp.WriteLine(message);
                    return;
                }
                catch (Exception)
                {
                    toApp = null;
                }
            }
            if (!keepIfNoApp) return;
            waitingLines.Enqueue(message);
            while (waitingLines.Count > MaxWaitingLines) waitingLines.Dequeue();
        }
    }

    static void Log(string text)
    {
        try
        {
            lock (LogFile) File.AppendAllText(LogFile, $"{DateTime.Now:yyyy-MM-ddTHH:mm:ss} {text}{Environment.NewLine}");
        }
        catch (Exception) { }
    }
}
