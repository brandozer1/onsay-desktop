// Settings.cs - what he remembers between runs, in desktop.json in his folder, and starting with Windows.
//
// 1. Settings.Load()     reads the file, or the defaults when there is none
// 2. settings.Save()     writes it back
// 3. Startup.IsOn        whether he starts with Windows
// 4. Startup.Set(on)     the per user Run key, so no installer and no admin rights
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace Onsay.Desktop;

sealed class Settings
{
    ////////// FIELDS //////////

    // Where he sits: Along is 0 to 1 along the taskbar, 1 the tray end. MonitorX/Y is a point on his monitor, null primary.
    public double Along { get; set; } = 1;
    public int? MonitorX { get; set; }
    public int? MonitorY { get; set; }
    // Dropped somewhere off the taskbar, he stays there: the top left of his window, in real pixels. Null is on the bar.
    public int? FreeX { get; set; }
    public int? FreeY { get; set; }

    // Use desktop as the list's prompt bar has it: whether a new to-do starts with its work shown (Core/TaskList.cs).
    public bool ShowWork { get; set; }
    // Whether setting him up, the window the first open shows (SetupWindow.cs), was finished or skipped. Null until then.
    public bool? SetUp { get; set; }
    // How he looks, picked in that window or Settings, Look. Null is the brand's own look.
    public Onsay.Character.OnsayView.Appearance? Look { get; set; }
    // Whether a message's steps stay open under it once it is answered, rather than folded under one line.
    public bool? ShowSteps { get; set; }
    // Where the chat sits: null beside him, moving with him, or docked along the Left, Right or Bottom of his screen,
    // keeping that strip so windows make room (ChatWindow.Sit). DockSize is the docked chat's width, or height at the
    // bottom, in DIPs, null for the usual. Regular puts it in its own normal window instead.
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public Edge? Docked { get; set; }
    public double? DockSize { get; set; }
    public bool Regular { get; set; }
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }

    // Whether Onsay may use this computer at all. Signing in is the yes; this is how it is taken back. All of it or
    // none of it, never place by place: a question on this screen would stop the person using this computer from their
    // phone, which is the point of it (Bus/Bus.cs).
    public bool MayUse { get; set; } = true;

    // His folder, %AppData%\Onsay. A test sets ONSAY_DATA to a folder of its own before he starts, so it never touches the
    // person's.
    public static readonly string Folder = Environment.GetEnvironmentVariable("ONSAY_DATA") is { Length: > 0 } test
        ? test
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Onsay");
    static readonly string File_ = Path.Combine(Folder, "desktop.json");

    ////////// FUNCTIONS //////////

    // 1.
    public static Settings Load()
    {
        try
        {
            return JsonSerializer.Deserialize<Settings>(File.ReadAllText(File_)) ?? new();
        }
        catch
        {
            return new();
        }
    }

    // 2. Forgetting where he sat is not worth crashing over.
    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var options = new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
            File.WriteAllText(File_, JsonSerializer.Serialize(this, options));
        }
        catch { }
    }
}

static class Startup
{
    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "Onsay";

    // 3.
    public static bool IsOn
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(Key);
            return k?.GetValue(Name) is string;
        }
    }

    // 4.
    public static void Set(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(Key);
        if (on) k.SetValue(Name, $"\"{Compat.ProcessPath}\"");
        else k.DeleteValue(Name, false);
    }
}
