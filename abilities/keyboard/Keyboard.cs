// Keyboard.cs - the keyboard ability: it both watches the keyboard and lets Onsay type.
//
// Watching and typing are one notation: what the person does is written down exactly as Onsay would be sent it, so any
// of it can be played back by sending it to this place again.
//
// Watching. Every key goes through a low-level hook. Printable characters gather into a line and are recorded as one
// event to the keyboard place, its data the text itself, when the person pauses, presses Enter or Tab, uses a shortcut,
// or moves to another app, so Onsay sees words rather than one event per key. A key that isn't text (Enter, Tab, Esc,
// the arrows) or a shortcut (Ctrl+C) is its own event, {"press":"Ctrl+C"}. The app it went into is noted in context.
// What the person typed into a password or other secure field is never kept: Onsay records only that a secure field was
// typed into, never the characters. Onsay works hard never to store anything private.
//
// Typing. An event to the keyboard place is typed here: its data is the text to type, or {"press":"Ctrl+C"} for a key
// or a shortcut, or {"text":"..."} to be explicit. Onsay types it with the same input Windows gets from a real
// keyboard, and answers done in the step the command started.
//
// On start it introduces itself, so the place is in the log with how to use it before it is ever used.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Automation;
using System.Windows.Forms;

namespace Onsay.Abilities;

static class KeyboardAbility
{
    const string Place = "keyboard";
    const int BatchSize = 10;
    static readonly TimeSpan IdleFlush = TimeSpan.FromMilliseconds(1200);   // a pause this long ends a typed line

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    static extern IntPtr SetWindowsHookEx(int hookId, LowLevelProc proc, IntPtr module, uint threadId);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Auto)] static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll")] static extern short GetKeyState(int key);
    [DllImport("user32.dll")] static extern int ToUnicode(uint virtualKey, uint scanCode, byte[] keyState, StringBuilder buffer, int size, uint flags);
    [DllImport("user32.dll")] static extern bool GetKeyboardState(byte[] state);
    [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint mapType);
    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint count, INPUT[] inputs, int size);
    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint threadId, ref GUITHREADINFO info);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    delegate IntPtr LowLevelProc(int code, IntPtr wParam, IntPtr lParam);

    const int WhKeyboardLl = 13;
    const int WmKeyDown = 0x0100, WmSysKeyDown = 0x0104;
    const int VkShift = 0x10, VkControl = 0x11, VkMenu = 0x12, VkCapital = 0x14;
    const int GwlStyle = -16;
    const long EsPassword = 0x0020;

    static LowLevelProc? hookProc;               // kept alive so Windows keeps calling it
    static IntPtr hook;
    static readonly StringBuilder typed = new();
    static readonly object typedLock = new();
    static System.Windows.Forms.Timer? idleTimer;
    static string typedInto = "";                // the app the gathered line is going into
    static volatile bool secureFocus;            // a password or other secure field is focused, so nothing is kept
    static bool secureTypedSinceFlush;

    [STAThread]
    static void Main()
    {
        idleTimer = new System.Windows.Forms.Timer { Interval = (int)IdleFlush.TotalMilliseconds };
        idleTimer.Tick += (_, _) => { idleTimer!.Stop(); Flush(); };

        hookProc = HookCallback;
        using var self = Process.GetCurrentProcess();
        hook = SetWindowsHookEx(WhKeyboardLl, hookProc, GetModuleHandle(self.MainModule?.ModuleName), 0);

        WatchFocusForSecureFields();
        Ability.OnEvent(Type);
        Introduce();
        Ability.RunUntilOnsayCloses(() => { if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook); });
    }

    static void Introduce()
    {
        var control = new Dictionary<string, object?>
        {
            ["use"] = "Send text to this place to type it, or {\"press\":\"Enter\"} or {\"press\":\"Ctrl+C\"} for a key or a shortcut.",
            ["example"] = "hello world",
            ["recorded the same way"] = "What the person types is written down in this very shape, so anything in the log here can be sent back to type it again. A password or secure field is never kept, only that one was used.",
        };
        Ability.Introduce(Place, "The keyboard. What is typed is recorded here in the same shape it is typed by, so it reads and replays the same.", control);
    }

    ////////// WATCHING //////////

    static IntPtr HookCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && ((int)wParam == WmKeyDown || (int)wParam == WmSysKeyDown))
        {
            try { OnKeyDown((uint)Marshal.ReadInt32(lParam)); }
            catch (Exception error) { Console.Error.WriteLine($"A key couldn't be read: {error.Message}"); }
        }
        return CallNextHookEx(hook, code, wParam, lParam);
    }

    static bool Held(int key) => (GetKeyState(key) & 0x8000) != 0;

    static void OnKeyDown(uint virtualKey)
    {
        var ctrl = Held(VkControl);
        var alt = Held(VkMenu);
        var combo = (ctrl || alt) && virtualKey is not (VkControl or VkMenu or VkShift);
        var named = NameOf(virtualKey);

        // A shortcut or a non-text key ends the gathered line and is its own event.
        if (combo || named is not null)
        {
            Flush();
            if (virtualKey is VkControl or VkMenu or VkShift or VkCapital) return;
            var keys = (ctrl ? "Ctrl+" : "") + (alt ? "Alt+" : "") + (Held(VkShift) && combo ? "Shift+" : "") + (named ?? VkChar(virtualKey));
            RecordKey(keys);
            return;
        }
        if (secureFocus)
        {
            secureTypedSinceFlush = true;
            return;
        }
        var character = VkChar(virtualKey);
        if (character.Length == 0) return;
        lock (typedLock)
        {
            if (typed.Length == 0) typedInto = FrontApp();
            typed.Append(character);
        }
        idleTimer?.Stop();
        idleTimer?.Start();
    }

    // The gathered line, recorded as one typed event, then cleared. Called on the UI thread.
    static void Flush()
    {
        idleTimer?.Stop();
        string line;
        lock (typedLock)
        {
            line = typed.ToString();
            typed.Clear();
        }
        if (line.Length > 0) Ability.Record("", Place, line, BatchSize, new Dictionary<string, object?> { ["app"] = typedInto });
        if (secureTypedSinceFlush)
        {
            secureTypedSinceFlush = false;
            Ability.Record("", Place, "", BatchSize, new Dictionary<string, object?> { ["app"] = FrontApp(), ["secret"] = true });
        }
    }

    // Written down as {"press":"Ctrl+C"}, which is what Onsay would be sent to press it.
    static void RecordKey(string keys) => Ability.Record("", Place, new Dictionary<string, object?> { ["press"] = keys }, BatchSize, new Dictionary<string, object?> { ["app"] = FrontApp() });

    // The character a key makes with the shift and caps lock now, or "" when it makes none (a function or arrow key).
    static string VkChar(uint virtualKey)
    {
        var state = new byte[256];
        if (!GetKeyboardState(state)) return "";
        var buffer = new StringBuilder(8);
        var made = ToUnicode(virtualKey, MapVirtualKey(virtualKey, 0), state, buffer, buffer.Capacity, 0);
        return made > 0 ? buffer.ToString() : "";
    }

    static readonly Dictionary<uint, string> namedKeys = new()
    {
        [0x0D] = "Enter", [0x09] = "Tab", [0x1B] = "Esc", [0x08] = "Backspace", [0x2E] = "Delete",
        [0x25] = "Left", [0x26] = "Up", [0x27] = "Right", [0x28] = "Down",
        [0x24] = "Home", [0x23] = "End", [0x21] = "PageUp", [0x22] = "PageDown",
        [0x2D] = "Insert", [0x5B] = "Win", [0x5C] = "Win",
    };

    static string? NameOf(uint virtualKey)
    {
        if (namedKeys.TryGetValue(virtualKey, out var name)) return name;
        if (virtualKey is >= 0x70 and <= 0x7B) return $"F{virtualKey - 0x6F}";   // F1 to F12
        return null;
    }

    static string FrontApp()
    {
        try { return Ability.ForegroundProgram().ProgramPath; }
        catch (Exception) { return ""; }
    }

    ////////// KEEPING SECRETS OUT //////////

    delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint thread, uint time);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint processId, uint threadId, uint flags);
    static WinEventProc? focusProc;
    const uint EventObjectFocus = 0x8005;

    // On every focus change the field now focused is checked: a password box, by Windows or by the browser or app's own
    // accessibility, turns recording of its text off. Checked off the hook so a slow app never holds up typing.
    static void WatchFocusForSecureFields()
    {
        focusProc = (_, _, _, _, _, _, _) =>
        {
            Flush();
            new Thread(() => secureFocus = IsSecureFieldFocused()) { IsBackground = true }.Start();
        };
        SetWinEventHook(EventObjectFocus, EventObjectFocus, IntPtr.Zero, focusProc, 0, 0, 0);
    }

    static bool IsSecureFieldFocused()
    {
        try
        {
            if (AutomationElement.FocusedElement is { } element && element.Current.IsPassword) return true;
        }
        catch (Exception) { }
        try
        {
            var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
            GetWindowThreadProcessId(Ability.ForegroundProgram().Window, out _);
            if (GetGUIThreadInfo(0, ref info) && info.hwndFocus != IntPtr.Zero)
                return ((long)GetWindowLongPtr(info.hwndFocus, GwlStyle) & EsPassword) != 0;
        }
        catch (Exception) { }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GUITHREADINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
        public int left, top, right, bottom;
    }

    ////////// TYPING //////////

    static void Type(ReceivedEvent received)
    {
        if (!string.Equals(received.To, Place, StringComparison.OrdinalIgnoreCase)) return;
        // A record of what was typed is the same shape as something to type, so without this it would type it again.
        if (received.Seen) return;
        try
        {
            var press = AsPress(received.Text);
            if (press is not null) PressKeys(press);
            else TypeText(received.Text);
            Ability.Record(Place, received.From, "done", BatchSize, new Dictionary<string, object?> { ["done"] = true });
        }
        catch (Exception error)
        {
            Ability.Record(Place, received.From, $"The keyboard couldn't do that: {error.Message}", BatchSize, new Dictionary<string, object?> { ["done"] = true });
        }
    }

    // {"press":"Ctrl+C"} or {"text":"hi"}; plain text is the text to type.
    static string? AsPress(string data)
    {
        if (!data.TrimStart().StartsWith("{")) return null;
        if (new JavaScriptSerializer().DeserializeObject(data) is not Dictionary<string, object> fields) return null;
        if (fields.TryGetValue("press", out var press)) return $"{press}";
        return null;
    }

    static void TypeText(string data)
    {
        var text = data;
        if (data.TrimStart().StartsWith("{") && new JavaScriptSerializer().DeserializeObject(data) is Dictionary<string, object> fields && fields.TryGetValue("text", out var given)) text = $"{given}";
        foreach (var character in text) SendUnicode(character);
    }

    static readonly Dictionary<string, ushort> keyCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["enter"] = 0x0D, ["tab"] = 0x09, ["esc"] = 0x1B, ["escape"] = 0x1B, ["backspace"] = 0x08, ["delete"] = 0x2E, ["del"] = 0x2E,
        ["space"] = 0x20, ["left"] = 0x25, ["up"] = 0x26, ["right"] = 0x27, ["down"] = 0x28,
        ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pagedown"] = 0x22, ["insert"] = 0x2D,
    };

    static void PressKeys(string combo)
    {
        var parts = combo.Split('+');
        var modifiers = new List<ushort>();
        ushort? key = null;
        foreach (var raw in parts)
        {
            var part = raw.Trim();
            if (part.Equals("ctrl", StringComparison.OrdinalIgnoreCase) || part.Equals("control", StringComparison.OrdinalIgnoreCase)) modifiers.Add(VkControl);
            else if (part.Equals("alt", StringComparison.OrdinalIgnoreCase)) modifiers.Add(VkMenu);
            else if (part.Equals("shift", StringComparison.OrdinalIgnoreCase)) modifiers.Add(VkShift);
            else if (part.Equals("win", StringComparison.OrdinalIgnoreCase)) modifiers.Add(0x5B);
            else if (keyCodes.TryGetValue(part, out var named)) key = named;
            else if (part.Length == 1) key = (ushort)(VkKeyFor(part[0]));
            else if (part.Length == 2 && (part[0] is 'f' or 'F') && int.TryParse(part.Substring(1), out var fn) && fn is >= 1 and <= 12) key = (ushort)(0x6F + fn);
        }
        if (key is null) return;
        foreach (var modifier in modifiers) SendKey(modifier, false);
        SendKey(key.Value, false);
        SendKey(key.Value, true);
        for (var index = modifiers.Count - 1; index >= 0; index--) SendKey(modifiers[index], true);
    }

    // A letter or digit's virtual key is its uppercase ASCII code (A is 0x41, 5 is 0x35).
    static ushort VkKeyFor(char character) => (ushort)char.ToUpperInvariant(character);

    ////////// SENDINPUT //////////

    const uint InputKeyboard = 1;
    const uint KeyEventUnicode = 0x0004, KeyEventKeyUp = 0x0002;

    static void SendUnicode(char character)
    {
        var inputs = new[] { KeyInput(0, character, KeyEventUnicode), KeyInput(0, character, KeyEventUnicode | KeyEventKeyUp) };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    static void SendKey(ushort virtualKey, bool up)
    {
        var inputs = new[] { KeyInput(virtualKey, '\0', up ? KeyEventKeyUp : 0) };
        SendInput(1, inputs, Marshal.SizeOf<INPUT>());
    }

    static INPUT KeyInput(ushort virtualKey, char character, uint flags) => new()
    {
        type = InputKeyboard,
        u = new InputUnion { ki = new KEYBDINPUT { wVk = virtualKey, wScan = character, dwFlags = flags } },
    };

    [StructLayout(LayoutKind.Sequential)]
    struct INPUT { public uint type; public InputUnion u; }
    [StructLayout(LayoutKind.Explicit)]
    struct InputUnion { [FieldOffset(0)] public KEYBDINPUT ki; [FieldOffset(0)] public MOUSEINPUT mi; }
    [StructLayout(LayoutKind.Sequential)]
    struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }
}
