// Log.cs - one line per thing worth knowing later, in onsay.log in Onsay's folder: connecting, every event heard and
// sent, prompts and their replies, and anything that went wrong. Safe from any thread. Past 5 MB it starts over, the
// last one kept as onsay.old.log.
using System.IO;

namespace Onsay.Desktop;

static class Log
{
    const long MaxBytes = 5 * 1024 * 1024;
    static readonly string File_ = Path.Combine(Settings.Folder, "onsay.log");
    static readonly string OldFile = Path.Combine(Settings.Folder, "onsay.old.log");
    static readonly object writeLock = new();

    public static void Write(string line)
    {
        lock (writeLock)
        {
            try
            {
                if (File.Exists(File_) && new FileInfo(File_).Length > MaxBytes)
                {
                    File.Delete(OldFile);
                    File.Move(File_, OldFile);
                }
                File.AppendAllText(File_, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {line}\n");
            }
            catch (Exception) { }
        }
    }
}
