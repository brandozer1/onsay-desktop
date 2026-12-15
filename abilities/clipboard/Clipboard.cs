// Clipboard.cs - the clipboard ability: everything copied, from the program in front when it was copied to clipboard.
// Text as text, copied files as their paths, one per line, and pictures as PNG bytes, up to MaxBytes.
//
// Watching and acting are one notation: an event sent to clipboard puts its text on the clipboard, which is the same
// shape as a copy being written down, so anything copied in the log here can be sent back to put it there again. It is
// how Onsay hands something to a program it cannot type into: put it on the clipboard, then paste.
using System;
using System.Collections.Generic;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace Onsay.Abilities;

static class ClipboardAbility
{
    [DllImport("user32.dll")] static extern bool AddClipboardFormatListener(IntPtr window);

    const int BatchSize = 5;
    const int MaxBytes = 1024 * 1024;
    static readonly TimeSpan RepeatWindow = TimeSpan.FromSeconds(1);   // one copy is announced once per format it holds
    static readonly IntPtr MessageOnlyParent = new(-3);
    const int WM_CLIPBOARDUPDATE = 0x031D;

    // A window Windows tells about every copy, never shown.
    sealed class CopyListener : NativeWindow
    {
        public CopyListener() => CreateHandle(new CreateParams { Parent = MessageOnlyParent });

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == WM_CLIPBOARDUPDATE) RecordCopy();
            base.WndProc(ref message);
        }
    }

    // The clipboard belongs to this one thread, so a request to put something on it is handed to it rather than done
    // where it arrived.
    static Control? onItsThread;

    [STAThread]
    static void Main()
    {
        var listener = new CopyListener();
        AddClipboardFormatListener(listener.Handle);
        onItsThread = new Control();
        _ = onItsThread.Handle;
        Ability.OnEvent(Act);
        Introduce();
        Ability.RunUntilOnsayCloses();
        GC.KeepAlive(listener);
    }

    static void Introduce()
    {
        var about = new Dictionary<string, object?>
        {
            ["send"] = "The text to put on the clipboard, as the data.",
            ["recorded the same way"] = "Everything copied on this computer is written down here in the same shape, from the program it was copied from, so anything in the log here can be sent back to put it on the clipboard again.",
        };
        Ability.Introduce("clipboard", "The clipboard. Send it text to put there, ready to paste.", about);
    }

    static void Act(ReceivedEvent received)
    {
        if (received.Seen) return;   // something copied is not a request to copy it again
        if (!string.Equals(received.To, "clipboard", StringComparison.OrdinalIgnoreCase)) return;
        var text = received.Text;
        var answer = "done";
        try
        {
            onItsThread!.Invoke(new Action(() =>
            {
                // Noted as already seen, so Windows telling us the clipboard changed isn't written down as a copy the
                // person made.
                (lastCopied, lastCopiedAt) = (Encoding.UTF8.GetBytes(text), DateTime.UtcNow);
                if (text.Length == 0) Clipboard.Clear();
                else Clipboard.SetText(text);
            }));
        }
        catch (Exception error)
        {
            answer = $"The clipboard couldn't be set: {error.Message}";
        }
        Ability.Record("clipboard", received.From, answer, BatchSize, new Dictionary<string, object?> { ["done"] = true });
    }

    // Another program may hold the clipboard for a moment, so a copy that can't be read is let go.
    static void RecordCopy()
    {
        var (_, _, programPath) = Ability.ForegroundProgram();
        try
        {
            if (Clipboard.ContainsText()) Record(programPath, Encoding.UTF8.GetBytes(Clipboard.GetText()), "text");
            else if (Clipboard.ContainsFileDropList()) Record(programPath, Encoding.UTF8.GetBytes(string.Join("\n", Clipboard.GetFileDropList().Cast<string>())), "files");
            else if (Clipboard.GetImage() is { } picture)
            {
                using var png = new MemoryStream();
                picture.Save(png, ImageFormat.Png);
                Record(programPath, png.ToArray(), "picture");
            }
        }
        catch (ExternalException) { }
    }

    static byte[] lastCopied = Array.Empty<byte>();
    static DateTime lastCopiedAt;

    static void Record(string programPath, byte[] copied, string kind)
    {
        if (DateTime.UtcNow - lastCopiedAt < RepeatWindow && copied.SequenceEqual(lastCopied)) return;
        (lastCopied, lastCopiedAt) = (copied, DateTime.UtcNow);
        var context = new Dictionary<string, object?> { ["kind"] = kind, ["size"] = copied.Length };
        Ability.Record(programPath, "clipboard", copied.Length <= MaxBytes ? copied : null, BatchSize, context);
    }
}
