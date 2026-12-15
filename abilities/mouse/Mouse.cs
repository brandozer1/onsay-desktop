// Mouse.cs - the mouse ability: it watches the real mouse and gives Onsay a cursor of his own.
//
// Watching and acting are one notation: what the person does with the real mouse is written down exactly as Onsay would
// be sent it, an event to this same place, so any of it can be played back by sending it again.
//
// Watching. A low-level hook follows the mouse, but neither every pixel nor every wander. A gesture is kept only when it
// got somewhere: a click or the wheel followed it, it swept a long way, or the mouse settled for a moment. Then it is
// written down as a move with its ends, how long it took and how far it bowed off the straight line, or, when it
// wandered, as a path through a few of its points. Enough to roughly retrace it, never the exact pixels. Clicks, drags
// and scrolls are their own small events.
//
// Onsay's cursor. An event to the mouse place moves and clicks a cursor that is Onsay's own, drawn on the screen, never
// the person's real pointer, so they always stay in control. Its data is JSON: {"to":"400,300"} to move there,
// {"click":"left"} to click where it is, both together to move then click, {"double":"left"}, {"scroll":-3}, or
// {"down":"left"} and {"up":"left"} to drag. Clicks are sent to the window under Onsay's cursor without touching the
// real one. It answers done in the step the command started.
//
// On start it introduces itself, so the place is in the log with how to use it before it is ever used.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace Onsay.Abilities;

static class MouseAbility
{
    const string Place = "mouse";
    const int BatchSize = 10;
    const int RestMs = 150;        // a pause this long ends the moving
    const int DwellMs = 1200;      // stopped this long: where he settled is worth keeping
    const int MinPixels = 24;      // a shorter wander on its own is not worth an event
    const int LongPixels = 500;    // a sweep this far is kept as soon as it stops
    const int MaxSamples = 400;    // a long gesture stops gathering rather than growing forever
    const int DragPixels = 5;      // a press and release farther apart than this is a drag, not a click

    [STAThread]
    static void Main()
    {
        Watch.Start();
        Ability.OnEvent(Act);
        Introduce();
        Ability.RunUntilOnsayCloses(Watch.Stop);
    }

    static void Introduce()
    {
        var control = new Dictionary<string, object?>
        {
            ["screen"] = $"{SystemInformation.VirtualScreen.Width}x{SystemInformation.VirtualScreen.Height}",
            ["coordinates"] = "Pixels from the top left of the screen, as \"x,y\".",
            ["note"] = "A cursor of Onsay's own glides and clicks. The person's real mouse is never moved, and the move itself is one request, not many small ones.",
            ["send one of"] = new Dictionary<string, object?>
            {
                ["move"] = "{\"move\":{\"to\":\"x,y\"}} to glide there, or {\"to\":\"x,y\"} for short. Add \"ms\" for how long the glide takes, \"curve\":\"human\" (the default) or \"straight\", and \"bend\" in pixels to bow it more. {\"move\":{\"by\":\"dx,dy\"}} moves by an offset.",
                ["path"] = "{\"path\":[\"x,y\",\"x,y\",...]} to sweep through several points in one gesture, with \"ms\" and \"curve\".",
                ["click"] = "{\"click\":\"left\"} where it is, or with \"at\":\"x,y\" to glide there first. \"right\" and \"middle\" too, and \"double\":\"left\" for a double click. {\"to\":\"x,y\",\"click\":\"left\"} moves then clicks.",
                ["drag"] = "{\"drag\":{\"from\":\"x,y\",\"to\":\"x,y\",\"button\":\"left\"}}, with \"ms\" and \"curve\".",
                ["scroll"] = "{\"scroll\":-3} where it is, or with \"at\":\"x,y\". Negative scrolls down.",
            },
            ["recorded the same way"] = "What the person does with the real mouse is written down in these very shapes, so anything in the log here can be sent back to do it again. Only gestures that got somewhere are kept, roughly, never every pixel: a move keeps its ends, how long it took and how far it bowed.",
        };
        Ability.Introduce(Place, "Onsay's cursor: the real mouse is recorded here in the same shape Onsay is sent, so it reads and replays the same. Send it a move, a path, a click, a drag or a scroll.", control);
    }

    static string Point(int x, int y) => $"{x},{y}";

    ////////// WATCHING THE REAL MOUSE //////////

    static class Watch
    {
        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, LowLevelProc proc, IntPtr module, uint thread);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Auto)] static extern IntPtr GetModuleHandle(string? name);
        delegate IntPtr LowLevelProc(int code, IntPtr wParam, IntPtr lParam);

        const int WhMouseLl = 14;
        const int WmMouseMove = 0x0200, WmLButtonDown = 0x0201, WmLButtonUp = 0x0202;
        const int WmRButtonDown = 0x0204, WmRButtonUp = 0x0205, WmMButtonDown = 0x0207, WmMButtonUp = 0x0208, WmMouseWheel = 0x020A;

        static LowLevelProc? proc;
        static IntPtr hook;
        static readonly List<(int X, int Y, int T)> samples = new();
        static System.Windows.Forms.Timer? restTimer;
        static System.Windows.Forms.Timer? dwellTimer;
        static (int X, int Y, int T, string Button)? pressedAt;
        static (int X, int Y, int T) lastClick;

        public static void Start()
        {
            restTimer = new System.Windows.Forms.Timer { Interval = RestMs };
            restTimer.Tick += (_, _) =>
            {
                restTimer!.Stop();
                if (Reach() >= LongPixels) Keep(whatever: false);
                else { dwellTimer!.Stop(); dwellTimer.Start(); }
            };
            dwellTimer = new System.Windows.Forms.Timer { Interval = DwellMs };
            dwellTimer.Tick += (_, _) => { dwellTimer!.Stop(); Keep(whatever: false); };
            proc = Callback;
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            hook = SetWindowsHookEx(WhMouseLl, proc, GetModuleHandle(self.MainModule?.ModuleName), 0);
        }

        public static void Stop() { if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook); }

        static IntPtr Callback(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0)
            {
                try { Handle((int)wParam, Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam)); }
                catch (Exception error) { Console.Error.WriteLine($"The mouse couldn't be read: {error.Message}"); }
            }
            return CallNextHookEx(hook, code, wParam, lParam);
        }

        static void Handle(int message, MSLLHOOKSTRUCT point)
        {
            var now = Environment.TickCount;
            switch (message)
            {
                case WmMouseMove:
                    if (samples.Count < MaxSamples) samples.Add((point.pt.x, point.pt.y, now));
                    dwellTimer?.Stop();
                    restTimer?.Stop();
                    restTimer?.Start();
                    break;
                // A button or the wheel keeps the move that led to it, however short: that is what aimed it.
                case WmLButtonDown: Keep(whatever: true); pressedAt = (point.pt.x, point.pt.y, now, "left"); break;
                case WmRButtonDown: Keep(whatever: true); pressedAt = (point.pt.x, point.pt.y, now, "right"); break;
                case WmMButtonDown: Keep(whatever: true); pressedAt = (point.pt.x, point.pt.y, now, "middle"); break;
                case WmLButtonUp: EndPress(point.pt.x, point.pt.y, now, "left"); break;
                case WmRButtonUp: EndPress(point.pt.x, point.pt.y, now, "right"); break;
                case WmMButtonUp: EndPress(point.pt.x, point.pt.y, now, "middle"); break;
                case WmMouseWheel:
                    Keep(whatever: true);
                    var by = (short)(point.mouseData >> 16) / 120;
                    Ability.Record("", Place, new Dictionary<string, object?> { ["scroll"] = by, ["at"] = Point(point.pt.x, point.pt.y) }, BatchSize);
                    break;
            }
        }

        // How far the gathered gesture reached, end to end.
        static double Reach() => samples.Count < 2 ? 0 : Distance(samples[0].X, samples[0].Y, samples[samples.Count - 1].X, samples[samples.Count - 1].Y);

        /* The gathered gesture written down the same way Onsay would be sent one, so it can be played back: a move with
           its ends, how long it took and how far it bowed off the straight line, or, when it wandered, a path through a
           few points of it. The exact pixels are never kept, only enough to roughly retrace it. Kept only when it got
           somewhere: whatever is true when a click or the wheel followed, since that is what aimed it. */
        static void Keep(bool whatever)
        {
            if (samples.Count < 2) { samples.Clear(); return; }
            var start = samples[0];
            var end = samples[samples.Count - 1];
            var reach = Reach();
            if (reach < (whatever ? 3 : MinPixels)) { samples.Clear(); return; }

            double dx = end.X - start.X, dy = end.Y - start.Y;
            double span = Math.Max(1, Math.Sqrt(dx * dx + dy * dy));
            double bow = 0;
            var turns = 0;
            for (var index = 1; index < samples.Count; index++)
            {
                if (index >= 2 && Turned(samples[index - 2], samples[index - 1], samples[index])) turns++;
                var off = ((samples[index].X - start.X) * -dy + (samples[index].Y - start.Y) * dx) / span;   // off the straight line, with its side
                if (Math.Abs(off) > Math.Abs(bow)) bow = off;
            }
            // The bend a quadratic curve needs to bow this far is twice the bow at its middle.
            var data = turns >= 2
                ? new Dictionary<string, object?> { ["path"] = SomePoints(), ["ms"] = end.T - start.T }
                : new Dictionary<string, object?>
                {
                    ["move"] = new Dictionary<string, object?>
                    {
                        ["from"] = Point(start.X, start.Y),
                        ["to"] = Point(end.X, end.Y),
                        ["ms"] = end.T - start.T,
                        ["bend"] = (int)Math.Round(2 * bow),
                    },
                };
            samples.Clear();
            Ability.Record("", Place, data, BatchSize);
        }

        // Up to six points evenly along the gesture, as "x,y", its start and end kept.
        static object[] SomePoints()
        {
            var want = Math.Min(6, samples.Count);
            var points = new object[want];
            for (var index = 0; index < want; index++)
            {
                var at = index * (samples.Count - 1) / (want - 1);
                points[index] = Point(samples[at].X, samples[at].Y);
            }
            return points;
        }

        static void EndPress(int x, int y, int now, string button)
        {
            if (pressedAt is not { } down || down.Button != button) return;
            pressedAt = null;
            samples.Clear();   // the drag's own travel is in the drag, not a move of its own
            if (Distance(down.X, down.Y, x, y) > DragPixels)
            {
                var drag = new Dictionary<string, object?>
                {
                    ["drag"] = new Dictionary<string, object?> { ["from"] = Point(down.X, down.Y), ["to"] = Point(x, y), ["button"] = button, ["ms"] = now - down.T },
                };
                Ability.Record("", Place, drag, BatchSize);
                return;
            }
            var isDouble = button == "left" && now - lastClick.T < SystemInformation.DoubleClickTime && Distance(lastClick.X, lastClick.Y, x, y) <= DragPixels;
            lastClick = (x, y, now);
            Ability.Record("", Place, new Dictionary<string, object?> { [isDouble ? "double" : "click"] = button, ["at"] = Point(x, y) }, BatchSize);
        }

        static double Distance(int ax, int ay, int bx, int by) => Math.Sqrt(Math.Pow(ax - bx, 2) + Math.Pow(ay - by, 2));

        // Whether the path bent more than about 30 degrees at the middle point.
        static bool Turned((int X, int Y, int T) a, (int X, int Y, int T) b, (int X, int Y, int T) c)
        {
            double angle1 = Math.Atan2(b.Y - a.Y, b.X - a.X);
            double angle2 = Math.Atan2(c.Y - b.Y, c.X - b.X);
            var difference = Math.Abs(angle1 - angle2);
            if (difference > Math.PI) difference = 2 * Math.PI - difference;
            return difference > Math.PI / 6;
        }

        [StructLayout(LayoutKind.Sequential)] struct POINT { public int x; public int y; }
        [StructLayout(LayoutKind.Sequential)] struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData; public uint flags; public uint time; public IntPtr dwExtraInfo; }
    }

    ////////// ONSAY'S OWN CURSOR //////////

    // One request, however rich, is carried out here: the move or path sets where the cursor is, a drag presses and
    // releases, a click or scroll acts there. The glide takes time on screen, so when a move is followed by a click, the
    // click waits that long first, landing when Onsay's cursor arrives. The app draws the gliding from the same event.
    static void Act(ReceivedEvent received)
    {
        if (!string.Equals(received.To, Place, StringComparison.OrdinalIgnoreCase)) return;
        // A record of a move or a click is the same shape as one to make, so without this it would do it again.
        if (received.Seen) return;
        try
        {
            var fields = received.Text.TrimStart().StartsWith("{") && new JavaScriptSerializer().DeserializeObject(received.Text) is Dictionary<string, object> parsed ? parsed : new Dictionary<string, object>();
            var move = Obj(fields, "move");
            var drag = Obj(fields, "drag");
            var ms = Number(fields, "ms") ?? (move is null ? null : Number(move, "ms")) ?? (drag is null ? null : Number(drag, "ms")) ?? 0;
            var glide = Math.Min(Math.Max(ms, 0), 2500);

            if (fields.TryGetValue("path", out var raw) && raw is object[] steps)
            {
                foreach (var step in steps) if (PointVal(step) is { } point) Cursor_.MoveTo(point.X, point.Y);
            }
            else if (drag is not null)
            {
                var button = Word(drag, "button") ?? "left";
                var from = PointVal(Get(drag, "from")) ?? Cursor_.Where;
                var to = PointVal(Get(drag, "to")) ?? from;
                Control.Button(from.X, from.Y, button, down: true);
                if (glide > 0) Thread.Sleep(glide);
                Cursor_.MoveTo(to.X, to.Y);
                Control.Button(to.X, to.Y, button, down: false);
            }
            else
            {
                var target = PointVal(Get(move, "to")) ?? PointVal(Get(fields, "to")) ?? PointVal(Get(fields, "at"));
                if (Offset(move) is { } by) target = (Cursor_.Where.X + by.X, Cursor_.Where.Y + by.Y);
                if (target is { } where) Cursor_.MoveTo(where.X, where.Y);
            }

            var (x, y) = Cursor_.Where;
            var acts = fields.ContainsKey("click") || fields.ContainsKey("double") || fields.ContainsKey("down") || fields.ContainsKey("up") || fields.ContainsKey("scroll");
            if (acts && glide > 0 && drag is null) Thread.Sleep(glide);   // let the cursor arrive before it clicks
            if (Word(fields, "click") is { } clickButton) Control.Click(x, y, clickButton, false);
            if (Word(fields, "double") is { } doubleButton) Control.Click(x, y, doubleButton, true);
            if (Word(fields, "down") is { } downButton) Control.Button(x, y, downButton, true);
            if (Word(fields, "up") is { } upButton) Control.Button(x, y, upButton, false);
            if (Number(fields, "scroll") is { } amount) Control.Scroll(x, y, amount);

            Ability.Record(Place, received.From, "done", BatchSize, new Dictionary<string, object?> { ["done"] = true });
        }
        catch (Exception error)
        {
            Ability.Record(Place, received.From, $"The cursor couldn't do that: {error.Message}", BatchSize, new Dictionary<string, object?> { ["done"] = true });
        }
    }

    static Dictionary<string, object>? Obj(Dictionary<string, object> fields, string key) => fields.TryGetValue(key, out var value) ? value as Dictionary<string, object> : null;

    static object? Get(Dictionary<string, object>? fields, string key) => fields is not null && fields.TryGetValue(key, out var value) ? value : null;

    // A point from a value that is "x,y".
    static (int X, int Y)? PointVal(object? value)
    {
        if (value is null) return null;
        var parts = $"{value}".Split(',');
        if (parts.Length == 2 && int.TryParse(parts[0].Trim(), out var x) && int.TryParse(parts[1].Trim(), out var y)) return (x, y);
        return null;
    }

    static (int X, int Y)? Offset(Dictionary<string, object>? move) => move is null ? null : PointVal(Get(move, "by"));

    static string? Word(Dictionary<string, object> fields, string key)
    {
        if (!fields.TryGetValue(key, out var value)) return null;
        var word = $"{value}".Trim().ToLowerInvariant();
        return word is "right" or "middle" ? word : "left";   // {"click":true} or {"click":"left"} both mean a left click
    }

    static int? Number(Dictionary<string, object> fields, string key) => fields.TryGetValue(key, out var value) && int.TryParse($"{value}", out var number) ? number : null;

    // Where Onsay's cursor is, so a click with no new point clicks where it last moved. The cursor the person sees is the
    // arrowhead drawn by the app (desktop/src/Windows/HandWindow.cs), which follows these same events; this ability only
    // works out where to send the click.
    static class Cursor_
    {
        public static (int X, int Y) Where { get; private set; } = (SystemInformation.VirtualScreen.Width / 2, SystemInformation.VirtualScreen.Height / 2);
        public static void MoveTo(int x, int y) => Where = (x, y);
    }

    // Sending clicks and scrolls to the window under Onsay's cursor, by posting messages to it, so the person's own
    // pointer never moves. Some apps (games and a few custom controls) only take a real mouse; those stay out of reach.
    static class Control
    {
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT point);
        [DllImport("user32.dll")] static extern bool ScreenToClient(IntPtr window, ref POINT point);
        [DllImport("user32.dll", CharSet = CharSet.Auto)] static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

        const int WmMouseMove = 0x0200, WmMouseWheel = 0x020A;
        const int WmLButtonDown = 0x0201, WmLButtonUp = 0x0202, WmLButtonDblClk = 0x0203;
        const int WmRButtonDown = 0x0204, WmRButtonUp = 0x0205, WmRButtonDblClk = 0x0206;
        const int WmMButtonDown = 0x0207, WmMButtonUp = 0x0208, WmMButtonDblClk = 0x0209;
        const int MkLButton = 0x0001, MkRButton = 0x0002, MkMButton = 0x0010;

        static (int Down, int Up, int Double, int Mask) Codes(string button) => button switch
        {
            "right" => (WmRButtonDown, WmRButtonUp, WmRButtonDblClk, MkRButton),
            "middle" => (WmMButtonDown, WmMButtonUp, WmMButtonDblClk, MkMButton),
            _ => (WmLButtonDown, WmLButtonUp, WmLButtonDblClk, MkLButton),
        };

        static (IntPtr Window, IntPtr LParam, int Mask) Target(int x, int y, string button)
        {
            var screenPoint = new POINT { x = x, y = y };
            var window = WindowFromPoint(screenPoint);
            var clientPoint = screenPoint;
            ScreenToClient(window, ref clientPoint);
            var lParam = (IntPtr)((clientPoint.y << 16) | (clientPoint.x & 0xFFFF));
            return (window, lParam, Codes(button).Mask);
        }

        public static void Click(int x, int y, string button, bool twice)
        {
            var (window, lParam, mask) = Target(x, y, button);
            var (down, up, dbl, _) = Codes(button);
            PostMessage(window, WmMouseMove, (IntPtr)mask, lParam);
            PostMessage(window, down, (IntPtr)mask, lParam);
            PostMessage(window, up, IntPtr.Zero, lParam);
            if (twice)
            {
                PostMessage(window, dbl, (IntPtr)mask, lParam);
                PostMessage(window, up, IntPtr.Zero, lParam);
            }
        }

        public static void Button(int x, int y, string button, bool down)
        {
            var (window, lParam, mask) = Target(x, y, button);
            var (downMessage, upMessage, _, _) = Codes(button);
            PostMessage(window, down ? downMessage : upMessage, down ? (IntPtr)mask : IntPtr.Zero, lParam);
        }

        public static void Scroll(int x, int y, int steps)
        {
            var screenPoint = new POINT { x = x, y = y };
            var window = WindowFromPoint(screenPoint);
            var lParam = (IntPtr)((y << 16) | (x & 0xFFFF));   // the wheel takes screen coordinates
            PostMessage(window, WmMouseWheel, (IntPtr)((steps * 120) << 16), lParam);
        }

        [StructLayout(LayoutKind.Sequential)] struct POINT { public int x; public int y; }
    }
}
