// Screen.cs - the screen ability: what is on this computer's screen, and putting a window on it. Onsay cannot act on
// anything it cannot see, so this is how it looks.
//
// Watching and acting are one notation, like the mouse. What comes to the front is written down from the program to
// screen with its window title, which is exactly what is sent to put a window on the screen again.
//
// Reading. An event to screen with nothing in it reads the window in front: every piece of text in it, each with where
// it is as "x,y", the middle of it, so the point can go straight to the mouse. {"window":"chess"} brings the first
// window whose title or program matches to the front and reads that instead, and {"windows":true} lists what is open.
// Pieces are read through Windows' own accessibility, the same way a screen reader reads, so it is the text itself and
// not a picture of it. Nothing is read unless it is asked for: the screen holds everything the person is doing.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Automation;
using System.Windows.Forms;

namespace Onsay.Abilities;

static class ScreenAbility
{
    const string Place = "screen";
    const int BatchSize = 20;
    const int MaxPieces = 400;         // a big window stops being read rather than filling the log
    const int MaxDepth = 16;
    const int MaxTextChars = 200;      // one piece's words, cut
    const int MaxAnswerChars = 20_000;

    delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint thread, uint time);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventProc proc, uint processId, uint threadId, uint flags);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc enumerate, IntPtr extra);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr window, StringBuilder title, int maxCount);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] static extern void SwitchToThisWindow(IntPtr window, bool altTab);
    delegate bool EnumWindowsProc(IntPtr window, IntPtr extra);

    const uint EventSystemForeground = 0x0003;
    const uint EventObjectNameChange = 0x800C;
    const uint WinEventOutOfContext = 0x0000;
    const int ObjectIdWindow = 0;
    const int ShowRestore = 9;

    [STAThread]
    static void Main()
    {
        WinEventProc onForeground = (_, _, _, _, _, _, _) => RecordFrontWindow();
        WinEventProc onTitleChange = (_, _, window, objectId, _, _, _) =>
        {
            if (objectId == ObjectIdWindow && window == Ability.ForegroundProgram().Window) RecordFrontWindow();
        };
        SetWinEventHook(EventSystemForeground, EventSystemForeground, IntPtr.Zero, onForeground, 0, 0, WinEventOutOfContext);
        SetWinEventHook(EventObjectNameChange, EventObjectNameChange, IntPtr.Zero, onTitleChange, 0, 0, WinEventOutOfContext);
        Ability.OnEvent(Act);
        Introduce();
        RecordFrontWindow();
        Ability.RunUntilOnsayCloses();
        GC.KeepAlive(onForeground);
        GC.KeepAlive(onTitleChange);
    }

    static void Introduce()
    {
        var about = new Dictionary<string, object?>
        {
            ["screen"] = $"{SystemInformation.VirtualScreen.Width}x{SystemInformation.VirtualScreen.Height}",
            ["coordinates"] = "Each piece comes with the middle of it as \"x,y\", pixels from the top left, which is what the mouse place takes.",
            ["send one of"] = new Dictionary<string, object?>
            {
                ["read the front window"] = "Nothing at all, or {}. It answers with every piece of text in the window in front and where each one is.",
                ["read another window"] = "{\"window\":\"part of its title or its program\"} brings that window to the front and reads it.",
                ["list the windows"] = "{\"windows\":true} answers with every open window's title and program.",
            },
            ["recorded the same way"] = "Each time another window comes to the front it is written down from the program to screen with its title, which is the same shape as asking for that window, so anything in the log here can be sent back to show it again.",
        };
        Ability.Introduce(Place, "What is on the screen. Ask it with nothing to read the window in front, and it answers with the text on it and where each piece is.", about);
    }

    ////////// WATCHING WHAT IS IN FRONT //////////

    static string? lastRecorded;

    static void RecordFrontWindow()
    {
        var (_, title, programPath) = Ability.ForegroundProgram();
        var seen = $"{programPath}|{title}";
        if (title.Length == 0 || seen == lastRecorded) return;
        lastRecorded = seen;
        Ability.Record(programPath, Place, title, BatchSize);
    }

    ////////// READING IT //////////

    static void Act(ReceivedEvent received)
    {
        if (received.Seen) return;   // a window coming to the front is not a request to show one
        if (!string.Equals(received.To, Place, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            Answer(received, Read(received.Text));
        }
        catch (Exception error)
        {
            Answer(received, $"The screen couldn't be read: {error.Message}");
        }
    }

    static void Answer(ReceivedEvent received, string answer) => Ability.Record(Place, received.From,
        answer.Length > MaxAnswerChars ? answer.Substring(0, MaxAnswerChars) + "\n(cut here: the window holds more)" : answer,
        BatchSize, new Dictionary<string, object?> { ["done"] = true });

    // What was asked: a window to find, or nothing for whatever is in front.
    static string Read(string asked)
    {
        var text = asked.Trim();
        var wanted = "";
        if (text.StartsWith("{"))
        {
            var fields = new JavaScriptSerializer().DeserializeObject(text) as Dictionary<string, object> ?? new Dictionary<string, object>();
            if (fields.ContainsKey("windows")) return OpenWindows();
            wanted = fields.TryGetValue("window", out var named) ? $"{named}" : "";
        }
        else wanted = text;

        var window = Ability.ForegroundProgram().Window;
        if (wanted.Length > 0)
        {
            if (Find(wanted) is not { } found) return $"No open window matches {wanted}. Ask with {{\"windows\":true}} to see what is open.";
            if (IsIconic(found)) ShowWindow(found, ShowRestore);
            SetForegroundWindow(found);
            SwitchToThisWindow(found, true);   // Windows refuses the plain way to a program that isn't in front itself
            System.Threading.Thread.Sleep(400);
            window = found;
        }
        return Pieces(window);
    }

    static string OpenWindows()
    {
        var lines = new StringBuilder();
        var front = Ability.ForegroundProgram().Window;
        foreach (var (window, title, programPath) in AllWindows())
        {
            lines.Append(window == front ? "in front: " : "          ").Append(title).Append("  (").Append(programPath).Append(")\n");
        }
        return lines.Length == 0 ? "No windows are open." : lines.ToString();
    }

    static IntPtr? Find(string wanted)
    {
        foreach (var (window, title, programPath) in AllWindows())
        {
            if (title.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0
                || programPath.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0) return window;
        }
        return null;
    }

    static List<(IntPtr Window, string Title, string ProgramPath)> AllWindows()
    {
        var found = new List<(IntPtr, string, string)>();
        EnumWindows((window, _) =>
        {
            if (!IsWindowVisible(window)) return true;
            var title = new StringBuilder(512);
            GetWindowText(window, title, title.Capacity);
            if (title.Length == 0) return true;
            GetWindowThreadProcessId(window, out var processId);
            found.Add((window, title.ToString(), (Ability.ProgramPath((int)processId) ?? "unknown program").Replace('\\', '/')));
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /* The window's pieces, read through Windows' accessibility. Everything is asked for in one go and kept, rather than
       reached for piece by piece across to the other program, which is the difference between reading a window in a
       moment and taking half a minute over it. Only what is really on the screen is kept, with the middle of it. */
    static string Pieces(IntPtr window)
    {
        if (window == IntPtr.Zero) return "No window is in front.";
        var request = new CacheRequest { AutomationElementMode = AutomationElementMode.None, TreeFilter = Automation.ControlViewCondition };
        request.TreeScope = TreeScope.Element | TreeScope.Descendants;
        request.Add(AutomationElement.NameProperty);
        request.Add(AutomationElement.ControlTypeProperty);
        request.Add(AutomationElement.BoundingRectangleProperty);
        request.Add(AutomationElement.IsOffscreenProperty);
        request.Add(ValuePattern.ValueProperty);

        var lines = new StringBuilder();
        var pieces = 0;
        using (request.Activate())
        {
            var root = AutomationElement.FromHandle(window);
            if (root is null) return "That window cannot be read.";
            Walk(root, 0, lines, ref pieces);
        }
        if (pieces >= MaxPieces) lines.Append("(cut here: the window holds more pieces)\n");
        return lines.Length == 0 ? "That window shows nothing that can be read." : lines.ToString();
    }

    static void Walk(AutomationElement element, int depth, StringBuilder lines, ref int pieces)
    {
        if (pieces >= MaxPieces || depth > MaxDepth) return;
        var rectangle = element.Cached.BoundingRectangle;
        var isOnScreen = !element.Cached.IsOffscreen && rectangle.Width > 0 && rectangle.Height > 0;
        var kind = element.Cached.ControlType.ProgrammaticName.Replace("ControlType.", "").ToLowerInvariant();
        var words = Words(element);
        if (isOnScreen && (words.Length > 0 || kind is "button" or "edit" or "checkbox" or "radiobutton" or "combobox"))
        {
            pieces++;
            lines.Append(new string(' ', Math.Min(depth, 8) * 2))
                .Append(kind)
                .Append(words.Length > 0 ? $" \"{words}\"" : "")
                .Append($"  {(int)(rectangle.Left + rectangle.Width / 2)},{(int)(rectangle.Top + rectangle.Height / 2)}\n");
        }
        foreach (AutomationElement child in element.CachedChildren) Walk(child, depth + 1, lines, ref pieces);
    }

    // Its name, and what is typed in it when that is something else.
    static string Words(AutomationElement element)
    {
        var name = element.Cached.Name ?? "";
        var typed = "";
        try { typed = element.GetCachedPropertyValue(ValuePattern.ValueProperty, true) as string ?? ""; }
        catch (Exception) { }
        var words = typed.Length > 0 && typed != name ? (name.Length > 0 ? $"{name}: {typed}" : typed) : name;
        words = words.Replace("\r", " ").Replace("\n", " ").Trim();
        return words.Length > MaxTextChars ? words.Substring(0, MaxTextChars) + "..." : words;
    }
}
