// AbilityHost.cs - runs the abilities, always, and sends what they record up the link. An ability is its own program in the
// abilities folder beside Onsay.exe, abilities\<name>\<name>.exe (desktop/abilities/), holding its own means of recording a
// program's inputs and outputs; the keyboard and mouse are among them. They are built into Onsay, not turned on and off,
// and the person's only choice is whether Onsay may use this computer at all (Bus/Bus.cs).
// Abilities that need the person's desktop run here (AbilityRunner.cs); abilities that need admin
// run in Onsay's service (desktop/service/), which passes on what they write over the pipe AdminAbilitiesPipe.
// An ability writes one event per line, from and to as paths on this computer it picks itself:
//   {"from":"C:/Windows/notepad.exe","to":"clipboard","data":"hi","context":{...},"onsay":{"sentAt":"..."},"batchSize":5}
// and this computer's domain is put in front of both: laptop.brandon/C:/Windows/notepad.exe -> laptop.brandon/clipboard.
// Events wait until as many are queued as the lowest batchSize among them, then all are sent, and at least every
// SendEvery so a quiet ability's still go. batchSize is never sent: the server takes events however they come.
// Events reach the abilities through this computer's bus (Bus/Bus.cs), which decides what is for whom; the abilities gate
// hands each one to every running ability, with the step its answers go in, and the ability holding that place takes it
// (abilities/Ability.cs).
//
// 1. Installed()           every ability in the abilities folder (InstalledAbility in AbilityRunner.cs)
// 2. Apply(settings)       runs every ability, here or in the service. settings is kept for the allowed places and so a
//                          restart (Stop, or signing in) can run them again
//    IsRunning(name)       whether that ability is running right now, here or in the service
//    IsServiceConnected    whether Onsay's service is there to run the abilities that need admin
//    Stop(), Resume()      Stop, from the stop key, hands nothing more on and restarts the abilities, ending whatever they
//                          were doing, until Resume, when the person sends Onsay something again. IsStopped while it holds
//    Hand(line)            gives one event to every running ability, here and in the service (the bus's abilities gate)
//    IntroduceEverything() every place on this computer says what it takes again: the gate's places, the chat, and
//                          every ability that has introduced itself since it started. Said on its own every
//                          IntroduceEvery, so Onsay knows what is here even if it lost the log, and from the
//                          settings page when the person asks
// 3. Changed               fires, on any thread, when an ability starts or stops, or anything is written down or sent
//    Written()             the last MaxWrittenShown events this computer wrote down, oldest first, each one waiting,
//                          sent, not taken or not signed in (Windows/SettingsWindow.cs shows them)
//    WaitingCount          how many are queued to go up. LastSentAt, when a send was last taken
//    SendNow()             sends what is queued without waiting for a batch to fill
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;
using Onsay.Hosting;

namespace Onsay.Desktop;

// Where one written event got to: waiting to go up, taken by Onsay, refused, or written before anyone signed in.
enum WrittenState { Waiting, Sent, NotTaken, NotSignedIn }

// One event an ability wrote down, as the settings page shows it: short, already text, and never the whole of a picture.
sealed class WrittenEvent
{
    public WrittenEvent(string abilityName, string from, string to, string data) => (AbilityName, From, To, Data) = (abilityName, from, to, data);
    public string AbilityName { get; }
    public string From { get; }
    public string To { get; }
    public string Data { get; }
    public DateTime WrittenAt { get; } = DateTime.Now;
    public WrittenState State { get; set; } = WrittenState.Waiting;
}

static class AbilityHost
{
    const int MaxQueuedEvents = 5000;              // past this the oldest are dropped, so days offline don't fill memory
    const int MaxEventsPerSend = 1000;             // the server's limit
    const int MaxCharsPerSend = 4 * 1024 * 1024;   // under the socket's 5 MB message limit
    const int DefaultBatchSize = 100;              // for a line that doesn't give one
    const int MaxWrittenShown = 300;               // how far back the settings page can look
    const int MaxWrittenDataChars = 200;           // and how much of one event's data it shows
    internal static readonly TimeSpan SendEvery = TimeSpan.FromSeconds(5);   // and the settings page says so
    internal static readonly TimeSpan IntroduceEvery = TimeSpan.FromHours(12); // how often every place says what it takes again
    static readonly TimeSpan ServiceRetryDelay = TimeSpan.FromSeconds(5);
    const string AdminAbilitiesPipe = "Onsay.AdminAbilities";   // desktop/service/AdminAbilities.cs
    static readonly string AbilitiesFolder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "abilities");

    static AbilityRunner? personAbilities;
    static Settings? settings;
    static bool isStopped;
    static readonly object serviceLock = new();
    static BlockingCollection<string>? toService;      // lines waiting for the pipe's own writer thread
    static Dictionary<string, List<string>> adminAbilitiesWanted = new();
    static List<string> adminAbilitiesRunning = new();
    // Each event as JSON, ready to send, and the short copy of it the settings page shows, so the page can say what
    // became of that very event.
    static readonly Queue<(string Json, WrittenEvent Shown)> queuedEvents = new();
    static readonly Queue<WrittenEvent> writtenEvents = new();
    static readonly object queueLock = new();
    static int sendAtCount = int.MaxValue;               // the lowest batchSize among the queued events
    static DispatcherTimer? sendTimer;
    // The latest introduction each place has written, as the line its ability wrote, so it can be said again without
    // the ability being restarted and interrupted. An ability writing a new one replaces what is kept here.
    static readonly Dictionary<string, (string Ability, string Line)> introductions = new();
    static DateTime lastIntroducedAt = DateTime.Now;

    ////////// 1. WHAT IS INSTALLED //////////

    // 1.
    public static List<InstalledAbility> Installed() => InstalledAbility.All(AbilitiesFolder);

    ////////// 2. RUNNING THEM //////////

    // 2.
    public static void Apply(Settings chosen)
    {
        settings = chosen;
        // The abilities are about to start, and each says what it takes as it does, so the next one is due in full time.
        lastIntroducedAt = DateTime.Now;
        var installed = Installed();
        // Every ability here is on, always: they are what this computer can do, built in. Stop() passes nothing to pause them.
        Dictionary<string, List<string>> Wanted(RunsAs runsAs) => isStopped ? new() : installed
            .Where(ability => ability.RunsAs == runsAs)
            .ToDictionary(ability => ability.Name, _ => new List<string>());
        personAbilities ??= new AbilityRunner(AbilitiesFolder, RunsAs.Person, QueueEvent, () => Changed?.Invoke(), Log.Write, new Dictionary<string, string> { ["ONSAY_DATA"] = Settings.Folder });
        personAbilities.Apply(Wanted(RunsAs.Person));
        lock (serviceLock) adminAbilitiesWanted = Wanted(RunsAs.Admin);
        TellServiceWhatIsWanted();
        if (sendTimer is not null) return;
        Bus.Start();              // from here on every event Onsay sends this computer runs through the gates
        OpenGate.Start();         // and the places that act on their own, like a schedule, start watching the clock
        Door.Start();             // and programs nobody here started can take a path of their own (Door.cs)
        // Connected, the gate's places say what they take, so they are in the log before anything needs them.
        Link.ConnectionChanged += () => { if (Link.Connected) { OpenGate.Introduce(); TaskList.Introduce(); } };
        // Signing in or renaming this computer restarts the abilities, so each introduces itself to the log under the name
        // it now has, before it is used, and the gate's own places say what they take too. Reconnecting with the same
        // name doesn't: the places are already in the log.
        Account.Changed += () => Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (settings is null) return;
            Apply(settings);
            OpenGate.Introduce();
            TaskList.Introduce();
        });
        new Thread(KeepServiceConnected) { IsBackground = true, Name = "Onsay service pipe" }.Start();
        sendTimer = new DispatcherTimer { Interval = SendEvery };
        sendTimer.Tick += async (_, _) =>
        {
            TaskList.Tick();   // a question nobody answered takes its default, so nothing waits on a person
            if (Link.Connected && DateTime.Now - lastIntroducedAt > IntroduceEvery) IntroduceEverything();
            await SendQueued();
        };
        sendTimer.Start();
    }

    /* 2. Every place here says what it takes again. Onsay keeps what it is told, so this is not needed for Onsay to
          work: it is what makes this computer sure of it, after a wiped log, a new search or weeks of being told
          nothing. The abilities are not restarted to do it, because that would end whatever they were in the middle
          of, so what each one said last is said again as it was. */
    public static void IntroduceEverything()
    {
        lastIntroducedAt = DateTime.Now;
        OpenGate.Introduce(again: true);
        TaskList.Introduce();
        List<(string Ability, string Line)> saying;
        lock (queueLock) saying = introductions.Values.ToList();
        foreach (var (ability, line) in saying) QueueEvent(ability, line);
        Log.Write($"Said what this computer can do again: {saying.Count} places from the abilities, and the ones held here.");
    }

    // 2.
    public static bool IsRunning(string name)
    {
        if (personAbilities?.IsRunning(name) == true) return true;
        lock (serviceLock) return adminAbilitiesRunning.Contains(name);
    }

    // 2.
    public static bool IsServiceConnected
    {
        get { lock (serviceLock) return toService is not null; }
    }

    // 2. Pausing stops every ability, so whatever they were doing ends, and hands nothing on until Resume.
    public static void Stop()
    {
        isStopped = true;
        Log.Write("Stopped: abilities paused and nothing handed on until the next prompt");
        if (settings is not null) Apply(settings);
    }

    // 2.
    public static bool IsStopped => isStopped;

    // 2. Starts the abilities again.
    public static void Resume()
    {
        if (!isStopped) return;
        isStopped = false;
        if (settings is not null) Apply(settings);
    }

    ////////// THE SERVICE //////////

    // Each message is one line of JSON, as desktop/service/AdminAbilities.cs describes. A write waits until the service
    // reads it, and the service writes first when the pipe opens, so lines go out from the pipe's own writer thread while
    // this one reads: a write never holds up reading, a lock, or the link handing events on. Asynchronous, because
    // Windows makes a write on a synchronous pipe wait for the read pending on it.
    static void KeepServiceConnected()
    {
        while (true)
        {
            var lines = new BlockingCollection<string>();
            try
            {
                using var pipe = new NamedPipeClientStream(".", AdminAbilitiesPipe, PipeDirection.InOut, PipeOptions.Asynchronous);
                pipe.Connect((int)ServiceRetryDelay.TotalMilliseconds);
                var fromService = new StreamReader(pipe, new UTF8Encoding(false));
                var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
                new Thread(() => WriteToService(lines, writer)) { IsBackground = true, Name = "Onsay service pipe writer" }.Start();
                lock (serviceLock) toService = lines;
                TellServiceWhatIsWanted();
                Changed?.Invoke();
                while (fromService.ReadLine() is { } message) HandleServiceMessage(message);
            }
            catch (Exception) { }
            lines.CompleteAdding();
            lock (serviceLock)
            {
                if (toService is null) continue;
                toService = null;
                adminAbilitiesRunning = new();
            }
            Changed?.Invoke();
            Thread.Sleep(ServiceRetryDelay);
        }
    }

    static void WriteToService(BlockingCollection<string> lines, StreamWriter writer)
    {
        try
        {
            foreach (var line in lines.GetConsumingEnumerable()) writer.WriteLine(line);
        }
        catch (Exception) { }
    }

    static void SendToService(JsonObject message)
    {
        lock (serviceLock)
        {
            try { toService?.Add(message.ToJsonString()); }
            catch (InvalidOperationException) { }
        }
    }

    static void TellServiceWhatIsWanted()
    {
        var abilities = new JsonObject();
        lock (serviceLock)
            foreach (var wanted in adminAbilitiesWanted) abilities[wanted.Key] = new JsonArray(wanted.Value.Select(argument => (JsonNode?)argument).ToArray());
        SendToService(new JsonObject { ["apply"] = abilities });
    }

    static void HandleServiceMessage(string message)
    {
        if (JsonNode.Parse(message) is not JsonObject parsed) return;
        if (parsed["ability"] is JsonValue abilityName && parsed["line"] is JsonValue line)
        {
            QueueEvent(abilityName.ToString(), line.ToString());
            return;
        }
        if (parsed["running"] is not JsonArray running) return;
        lock (serviceLock) adminAbilitiesRunning = running.Select(name => $"{name}").ToList();
        Changed?.Invoke();
    }

    ////////// HANDING EVENTS TO ABILITIES //////////

    /* 2. A route on the bus (Bus/Bus.cs): every running ability is handed every event crossing this computer, and each
          takes the ones for its own places. seen marks one that is a record of something that happened rather than
          something to do, so an ability knows not to carry out what it is only being told about. Handing everything to
          everything is the point: it is how one ability learns from what another saw. */
    public static Task Hear(Heard heard)
    {
        var written = AsLine(heard);
        personAbilities?.Hand(written);
        SendToService(new JsonObject { ["hand"] = written });
        return Task.CompletedTask;
    }

    // One event as anything outside the app reads it, whether it came up a pipe or through the door (Door.cs).
    internal static string AsLine(Heard heard)
    {
        var line = new JsonObject
        {
            ["id"] = heard.Id,
            ["from"] = heard.FromPlace,
            ["to"] = heard.Place,
            ["data"] = heard.Data?.DeepClone(),
        };
        if (heard.Seen) line["seen"] = true;
        return line.ToJsonString();
    }


    ////////// 3. SENDING WHAT THEY RECORD //////////

    // 3.
    public static event Action? Changed;

    // 3.
    public static List<WrittenEvent> Written()
    {
        lock (queueLock) return writtenEvents.ToList();
    }

    // 3.
    public static int WaitingCount
    {
        get { lock (queueLock) return queuedEvents.Count; }
    }

    // 3.
    public static DateTime? LastSentAt { get; private set; }

    // 3.
    public static Task SendNow() => SendQueued();

    // One event's data as a line of text: how big it is when it is a picture, cut short when it is long.
    static string DataAsText(JsonNode? data)
    {
        if (data is null) return "";
        if (data is JsonObject { Count: 1 } encoded && encoded["base64"] is JsonValue base64) return $"{base64.ToString().Length * 3 / 4} bytes";
        var text = (data is JsonValue value && value.TryGetValue<string>(out var words) ? words : data.ToJsonString()).Replace('\r', ' ').Replace('\n', ' ');
        return text.Length > MaxWrittenDataChars ? text.Substring(0, MaxWrittenDataChars) + "..." : text;
    }

    // A line that isn't an event is written down once per ability rather than sent.
    static readonly HashSet<string> abilitiesWarnedAbout = new();

    internal static void QueueEvent(string abilityName, string line)
    {
        JsonObject recorded;
        try
        {
            recorded = JsonNode.Parse(line) as JsonObject ?? throw new FormatException();
        }
        catch (Exception)
        {
            lock (abilitiesWarnedAbout) if (abilitiesWarnedAbout.Add(abilityName)) Log.Write($"The {abilityName} ability wrote something that isn't an event: {line}");
            return;
        }
        /* Kept for the settings page before anything else, so an event written with nobody signed in is still shown
           there rather than disappearing: that page is how the person tells whether any of this is reaching Onsay. */
        var shown = new WrittenEvent(abilityName, $"{recorded["from"]}", recorded.ContainsKey("to") ? $"{recorded["to"]}" : "Onsay", DataAsText(recorded["data"]));
        lock (queueLock)
        {
            writtenEvents.Enqueue(shown);
            while (writtenEvents.Count > MaxWrittenShown) writtenEvents.Dequeue();
        }
        var device = Link.DeviceDomain;
        if (device is null)
        {
            shown.State = WrittenState.NotSignedIn;   // no domain to send from, so there is nothing to queue
            Changed?.Invoke();
            return;
        }
        var sending = new JsonObject { ["from"] = OnThisDevice(device, $"{recorded["from"]}") };
        /* Context alone, with no to and no data at all, is a prompt: the ability is asking Onsay itself rather than
           asking a place, and Onsay's own bus decides where it goes. Anything else is addressed here and kept as it is. */
        if (recorded.ContainsKey("to"))
        {
            sending["to"] = OnThisDevice(device, $"{recorded["to"]}");
            sending["data"] = recorded["data"]?.DeepClone();
        }
        if (recorded["context"] is JsonNode context) sending["context"] = context.DeepClone();
        sending["onsay"] = new JsonObject { ["sentAt"] = recorded["onsay"]?["sentAt"]?.DeepClone() ?? DateTime.UtcNow.ToString("o") };
        /* An introduction is a place saying what it takes, and this computer says them all again now and then, so it is
           kept exactly as the ability wrote it, with the time taken off: saying it again is that same event, sent now. */
        if (recorded["context"]?["intro"] is JsonValue saying && saying.TryGetValue<bool>(out var introducing) && introducing)
        {
            var kept = recorded.DeepClone().AsObject();
            kept.Remove("onsay");
            lock (queueLock) introductions[$"{recorded["from"]}"] = (abilityName, kept.ToJsonString());
        }
        var batchSize = recorded["batchSize"] is JsonValue given && given.TryGetValue<int>(out var size) ? size : DefaultBatchSize;
        /* Onto the bus first, so every other ability and place sees it, then queued to go up to Onsay. An ability saying what
           it saw is a record; an ability asking another place to do something is not, and only the second is carried out. */
        if (recorded["ask"] is JsonValue asking && asking.TryGetValue<bool>(out var isAsking) && isAsking) Bus.Asked(sending);
        else Bus.Saw(sending);
        bool isBatchFull;
        lock (queueLock)
        {
            queuedEvents.Enqueue((sending.ToJsonString(), shown));
            while (queuedEvents.Count > MaxQueuedEvents) queuedEvents.Dequeue();
            sendAtCount = Math.Min(sendAtCount, Math.Min(batchSize, MaxEventsPerSend));
            isBatchFull = queuedEvents.Count >= sendAtCount;
        }
        Changed?.Invoke();
        if (isBatchFull) Application.Current?.Dispatcher.BeginInvoke(async () => await SendQueued());
    }

    // A Windows path as a URI path: C:\Users\me is laptop.brandon/C:/Users/me, and no path is the device itself.
    // //phone.brandon/chat is that address, elsewhere.
    static string OnThisDevice(string device, string path)
    {
        if (path.StartsWith("//")) return path.Substring(2);
        var uriPath = path.Replace('\\', '/').Trim('/');
        return uriPath.Length == 0 ? device : $"{device}/{uriPath}";
    }

    // One send at a time, up to the server's limits. A send the server refuses is dropped; Link writes down why.
    static async Task SendQueued()
    {
        if (!Link.Connected) return;
        var batch = new StringBuilder("[");
        var count = 0;
        var sending = new List<WrittenEvent>();
        lock (queueLock)
        {
            while (queuedEvents.Count > 0 && count < MaxEventsPerSend && (count == 0 || batch.Length + queuedEvents.Peek().Json.Length < MaxCharsPerSend))
            {
                if (count > 0) batch.Append(',');
                var queued = queuedEvents.Dequeue();
                batch.Append(queued.Json);
                sending.Add(queued.Shown);
                count++;
            }
            if (queuedEvents.Count == 0) sendAtCount = int.MaxValue;
        }
        if (count == 0) return;
        var sentIds = await Bus.Away(batch.Append(']').ToString());
        if (sentIds is not null) LastSentAt = DateTime.Now;
        foreach (var shown in sending) shown.State = sentIds is null ? WrittenState.NotTaken : WrittenState.Sent;
        Changed?.Invoke();
    }
}
