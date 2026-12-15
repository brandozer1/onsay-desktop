// Ability.cs - what every ability shares. An ability is its own small program that Onsay for Windows runs (src/Abilities/AbilityHost.cs),
// holding its own means of recording what goes in and out of a program, and often of acting on it too. It
// writes one event per line to its output, and Onsay sends them on:
//   {"from":"C:/Windows/notepad.exe","to":"clipboard","data":"hi","context":{...},"onsay":{"sentAt":"..."},"batchSize":5}
// from and to are paths on this computer, whatever the ability picks: Onsay puts this computer's domain in front of them.
// An empty path is the computer itself, and one starting with // is a whole address somewhere else, like
// //phone.brandon/chat. context is for Onsay, never handed on as data: what changed, done. batchSize is how many events
// may wait before Onsay sends them all: 0 or 1 sends at once. It stays on this computer.
// Onsay writes to an ability's input every event that crosses this computer's bus, one per line, whoever it came from:
//   {"id":"...","from":"//phone.brandon/chat","to":"C:/Windows/System32/cmd.exe","data":"dir"}
// with from and to the same way. An answer is written back to the from it came from, which is how whoever asked knows
// which of its asks was answered. "seen":true marks one that is a record of
// something that happened rather than something to do: act only on the ones without it, and read the rest to learn.
// An ability takes the ones to its own places and says nothing about the others. Each ability links this file into its own .csproj.
//
// 1. Record(from, to, data, batchSize, context)         writes down one event: something that happened. data is text,
//                                                       bytes or null; context a few fields. Answering something means
//                                                       writing it with to set to that event's From
//    Ask(from, to, data, batchSize, context)            the same, but asking that place to do something rather than
//                                                       saying it happened. This is how one ability uses another: write
//                                                       what that place takes, in the shape its own records are in
//    Introduce(place, says, about)                      the place saying in its own words what to send it, so Onsay
//                                                       can find it before it is ever used. It comes FROM the place,
//                                                       because Onsay files what a place says under whoever said it
//    AskOnsay(from, prompt, batchSize, context)         asks Onsay itself, which is Onsay used as the thinking rather
//                                                       than as a place: an event of context alone, with no to and no
//                                                       data. The answer comes back as an event to from, so an ability
//                                                       can do a job that needs judgment without a model of its own
//    OnEvent(handle)                   calls handle with each event Onsay hands the ability, one at a time, in order
// 2. ForegroundProgram()               the window in front: its handle, title and the full path of its program
//    ProgramPath(processId)            the full path of a running program, or null when Windows won't say
// 3. RunUntilOnsayCloses(onClose)      keeps Windows' messages to the ability flowing until Onsay closes its input, then
//                                      calls onClose, for anything the ability must end itself, and exits
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace Onsay.Abilities;

sealed class ReceivedEvent
{
    public ReceivedEvent(string id, string from, string to, byte[]? data, bool seen) =>
        (Id, From, To, Data, Seen) = (id, from, to, data, seen);
    public string Id { get; }
    public string From { get; }   // a path on this computer, or //address when it came from somewhere else
    public string To { get; }
    public byte[]? Data { get; }
    public string Text => Data is null ? "" : Encoding.UTF8.GetString(Data);

    /* Whether this is something that happened rather than something to do. An ability writes down what it sees in the very
       shape it would be sent to do it again, which is what makes the record worth anything, and that leaves the two
       looking identical. So the telling apart is here and not in the data: Seen is what happened, and only an event that
       is not Seen is a thing to carry out. An ability watches the rest go past, which is how abilities learn from each other. */
    public bool Seen { get; }
}

static class Ability
{
    static readonly StreamWriter output = new(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
    static readonly UTF8Encoding strictUtf8 = new(false, true);

    ////////// 1. RECORDING //////////

    // 1. From any thread.
    public static void Record(string from, string to, object? data, int batchSize, IDictionary<string, object?>? context = null) =>
        Write(from, to, data, batchSize, context, asking: false);

    // 1. From any thread.
    public static void Ask(string from, string to, object? data, int batchSize, IDictionary<string, object?>? context = null) =>
        Write(from, to, data, batchSize, context, asking: true);

    /* 1. Context alone, with no to and no data, is how anything asks Onsay itself rather than asking a place. Onsay
          reads the prompt, works, and sends what it comes back with to from, so the ability gets its answer as an
          ordinary event at the place it asked from, so asking from a path of its own is what tells one ask from another. */
    public static void AskOnsay(string from, string prompt, int batchSize, IDictionary<string, object?>? context = null)
    {
        var asking = new Dictionary<string, object?>(context ?? new Dictionary<string, object?>()) { ["prompt"] = prompt };
        Write(from, to: null, data: null, batchSize, asking, asking: false);
    }

    /* 1. An introduction goes from the place to this computer, which is the one direction that works: Onsay counts
          what a place says toward the place that said it. Sent on its own rather than waiting for a batch, since there
          is one of these per place and it is what lets the place be found at all. */
    public static void Introduce(string place, object? says, IDictionary<string, object?>? about = null)
    {
        var context = new Dictionary<string, object?>(about ?? new Dictionary<string, object?>()) { ["intro"] = true };
        Write(place, to: "", data: says, batchSize: 1, context, asking: false);
    }

    static void Write(string from, string? to, object? data, int batchSize, IDictionary<string, object?>? context, bool asking)
    {
        var onsay = new Dictionary<string, object?> { ["sentAt"] = DateTime.UtcNow.ToString("o") };
        var line = new StringBuilder("{\"from\":").Append(JsonValue(from));
        // Left out altogether, not written as nothing: leaving them out is what makes it a prompt to Onsay.
        if (to is not null) line.Append(",\"to\":").Append(JsonValue(to)).Append(",\"data\":").Append(JsonValue(data));
        if (context is not null) line.Append(",\"context\":").Append(JsonValue(context));
        line.Append(",\"onsay\":").Append(JsonValue(onsay))
            .Append(",\"batchSize\":").Append(JsonValue(batchSize));
        if (asking) line.Append(",\"ask\":true");
        line.Append('}');
        lock (output) output.WriteLine(line.ToString());
    }

    // Bytes are text when they are UTF-8, else { "base64": ... }, which Onsay keeps exactly.
    static string JsonValue(object? value)
    {
        switch (value)
        {
            case null: return "null";
            case bool flag: return flag ? "true" : "false";
            case int or long or double: return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!;
            case byte[] bytes:
                try { return JsonValue(strictUtf8.GetString(bytes)); }
                catch (DecoderFallbackException) { return "{\"base64\":" + JsonValue(Convert.ToBase64String(bytes)) + "}"; }
            case IDictionary<string, object?> fields:
                var json = new StringBuilder("{");
                foreach (var field in fields)
                {
                    if (json.Length > 1) json.Append(',');
                    json.Append(JsonValue(field.Key)).Append(':').Append(JsonValue(field.Value));
                }
                return json.Append('}').ToString();
            // Before the list below, and it has to stay there: a string is a list of characters as far as C# is
            // concerned, so putting lists first turns every word in every event into ["l","i","k","e"," ","t","h","i","s"].
            case string words:
                return Quoted(words);
            case System.Collections.IEnumerable items:
                var array = new StringBuilder("[");
                foreach (var item in items)
                {
                    if (array.Length > 1) array.Append(',');
                    array.Append(JsonValue(item));
                }
                return array.Append(']').ToString();
        }
        return Quoted(value.ToString()!);
    }

    static string Quoted(string value)
    {
        var text = new StringBuilder("\"");
        foreach (var character in value)
        {
            if (character == '"') text.Append("\\\"");
            else if (character == '\\') text.Append("\\\\");
            else if (character < ' ') text.Append("\\u").Append(((int)character).ToString("x4"));
            else text.Append(character);
        }
        return text.Append('"').ToString();
    }

    static Action<ReceivedEvent>? eventHandler;

    // 1.
    public static void OnEvent(Action<ReceivedEvent> handle) => eventHandler = handle;

    static ReceivedEvent? ParseReceived(string line)
    {
        try
        {
            if (new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(line) is not Dictionary<string, object> fields) return null;
            var data = fields.TryGetValue("data", out var given) ? given switch
            {
                string text => Encoding.UTF8.GetBytes(text),
                Dictionary<string, object> encoded when encoded.TryGetValue("base64", out var base64) => Convert.FromBase64String($"{base64}"),
                null => null,
                _ => Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(given)),
            } : null;
            var seen = fields.TryGetValue("seen", out var happened) && happened is true;
            return new ReceivedEvent($"{fields["id"]}", $"{fields["from"]}", $"{fields["to"]}", data, seen);
        }
        catch (Exception)
        {
            return null;
        }
    }

    ////////// 2. THE WINDOW IN FRONT //////////

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr window, StringBuilder title, int maxCount);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder path, ref int size);

    const uint ProcessQueryLimitedInformation = 0x1000;   // enough to read a program's path, even an elevated one's

    // 2. The program's path is "unknown program" when Windows won't say, like for a system process.
    public static (IntPtr Window, string Title, string ProgramPath) ForegroundProgram()
    {
        var window = GetForegroundWindow();
        var title = new StringBuilder(512);
        GetWindowText(window, title, title.Capacity);
        GetWindowThreadProcessId(window, out var processId);
        return (window, title.ToString(), ProgramPath((int)processId) ?? "unknown program");
    }

    // 2.
    public static string? ProgramPath(int processId)
    {
        var process = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
        if (process == IntPtr.Zero) return null;
        var path = new StringBuilder(1024);
        var size = path.Capacity;
        var programPath = QueryFullProcessImageName(process, 0, path, ref size) ? path.ToString() : null;
        CloseHandle(process);
        return programPath;
    }

    ////////// 3. RUNNING //////////

    // 3. Its input closing means Onsay has ended or turned the ability off. An ability that takes no events still reads them,
    //    so Onsay never waits on it.
    public static void RunUntilOnsayCloses(Action? onClose = null)
    {
        new Thread(() =>
        {
            var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            while (input.ReadLine() is { } line)
            {
                if (eventHandler is null || ParseReceived(line) is not { } received) continue;
                try { eventHandler(received); }
                catch (Exception error) { Console.Error.WriteLine($"An event couldn't be handled: {error.Message}"); }
            }
            onClose?.Invoke();
            Environment.Exit(0);
        }) { IsBackground = true }.Start();
        Application.Run();
    }
}
