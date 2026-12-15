// Files.cs - the files ability: reading, writing and listing files on this computer, and watching folders for changes.
//
// Send to files:
//   {"read":"C:/path/to/file"}            its contents back
//   {"write":"C:/path","text":"..."}      writes it, making the folder if it isn't there
//   {"list":"C:/folder"}                  what is in that folder
//   {"watch":"C:/folder"}                 from now on, every file written, renamed or deleted in there is written down
//   {"watching":true}                     which folders are watched, and {"stop":"C:/folder"} to stop one
// A watched change is written down from the computer itself to the file, with what the file now holds, up to MaxBytes,
// which is the same thing a read answers: the log of a folder reads like the files in it. Windows says what changed but
// not which program changed it, so the change is from the computer rather than from a program.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace Onsay.Abilities;

static class FilesAbility
{
    const string Place = "files";
    const int BatchSize = 50;
    const int AnswerBatchSize = 1;
    const long MaxBytes = 1024 * 1024;
    const int MaxAnswerChars = 20_000;
    // A save is often several writes: only the last is recorded, and a file made among them is still created.
    static readonly TimeSpan Settle = TimeSpan.FromSeconds(1.5);
    static readonly string OnsayFolder = Environment.GetEnvironmentVariable("ONSAY_DATA") is { Length: > 0 } folder ? folder : "\0";
    static readonly string WatchedFile = Path.Combine(OnsayFolder, "watched-folders.txt");

    static readonly Dictionary<string, (Timer Wait, string Change)> settling = new();
    static readonly Dictionary<string, FileSystemWatcher> watchers = new(StringComparer.OrdinalIgnoreCase);

    static void Main(string[] folders)
    {
        Ability.OnEvent(Act);
        Introduce();
        foreach (var folder in folders.Concat(WatchedFolders())) Watch(folder);
        Ability.RunUntilOnsayCloses();
    }

    static void Introduce()
    {
        var about = new Dictionary<string, object?>
        {
            ["send one of"] = new Dictionary<string, object?>
            {
                ["read"] = "{\"read\":\"C:/Users/you/notes.txt\"}",
                ["write"] = "{\"write\":\"C:/Users/you/notes.txt\",\"text\":\"...\"} and the folder is made if it isn't there.",
                ["list"] = "{\"list\":\"C:/Users/you\"}",
                ["watch"] = "{\"watch\":\"C:/Users/you/Downloads\"} writes down every change in there from then on, {\"watching\":true} says which folders are watched, {\"stop\":\"C:/...\"} stops one.",
            },
            ["note"] = "Paths use forward slashes. Nothing here deletes a file.",
        };
        Ability.Introduce(Place, "Files on this computer: read one, write one, list a folder, or watch a folder for changes.", about);
    }

    ////////// READING AND WRITING //////////

    static void Act(ReceivedEvent received)
    {
        if (received.Seen) return;   // a file that changed is not a request to write it
        if (!string.Equals(received.To, Place, StringComparison.OrdinalIgnoreCase)) return;
        string answer;
        try
        {
            answer = Do(received.Text.Trim());
        }
        catch (Exception error)
        {
            answer = $"That didn't work: {error.Message}";
        }
        Ability.Record(Place, received.From,
            answer.Length > MaxAnswerChars ? answer.Substring(0, MaxAnswerChars) + "\n(cut here: there is more)" : answer,
            AnswerBatchSize, new Dictionary<string, object?> { ["done"] = true });
    }

    static string Do(string asked)
    {
        if (!asked.StartsWith("{")) return "Send {\"read\":\"C:/path\"}, {\"write\":\"C:/path\",\"text\":\"...\"}, {\"list\":\"C:/folder\"} or {\"watch\":\"C:/folder\"}.";
        var fields = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(asked) as Dictionary<string, object> ?? new Dictionary<string, object>();

        if (fields.TryGetValue("read", out var reading))
        {
            var path = $"{reading}";
            if (!File.Exists(path)) return $"There is no file at {path}.";
            if (new FileInfo(path).Length > MaxBytes) return $"{path} is {new FileInfo(path).Length} bytes, too big to read whole.";
            var bytes = ReadShared(path);
            if (bytes is null) return $"{path} is open in something else and couldn't be read.";
            try { return new UTF8Encoding(false, true).GetString(bytes); }
            catch (DecoderFallbackException) { return $"{path} is {bytes.Length} bytes that aren't text."; }
        }
        if (fields.TryGetValue("write", out var writing))
        {
            var path = $"{writing}";
            var text = fields.TryGetValue("text", out var given) ? $"{given}" : "";
            var folder = Path.GetDirectoryName(path);
            if (folder is { Length: > 0 }) Directory.CreateDirectory(folder);
            File.WriteAllText(path, text, new UTF8Encoding(false));
            return $"Written: {path}, {text.Length} characters.";
        }
        if (fields.TryGetValue("list", out var listing))
        {
            var folder = $"{listing}";
            if (!Directory.Exists(folder)) return $"There is no folder at {folder}.";
            var lines = Directory.EnumerateDirectories(folder).Select(found => $"{found.Replace('\\', '/')}/")
                .Concat(Directory.EnumerateFiles(folder).Select(found => $"{found.Replace('\\', '/')}  {new FileInfo(found).Length} bytes"))
                .ToList();
            return lines.Count == 0 ? $"{folder} is empty." : string.Join("\n", lines);
        }
        if (fields.TryGetValue("watch", out var watching))
        {
            var folder = $"{watching}";
            if (!Directory.Exists(folder)) return $"There is no folder at {folder}.";
            if (!Watch(folder)) return $"{folder} is already watched.";
            Remember();
            return $"Watching {folder}. Every change in there is written down from now on.";
        }
        if (fields.ContainsKey("watching"))
        {
            lock (watchers) return watchers.Count == 0 ? "No folders are watched." : string.Join("\n", watchers.Keys);
        }
        if (fields.TryGetValue("stop", out var stopping))
        {
            var folder = $"{stopping}";
            lock (watchers)
            {
                if (!watchers.TryGetValue(folder, out var watcher)) return $"{folder} wasn't watched.";
                watcher.Dispose();
                watchers.Remove(folder);
            }
            Remember();
            return $"Stopped watching {folder}.";
        }
        return "Send {\"read\":\"C:/path\"}, {\"write\":\"C:/path\",\"text\":\"...\"}, {\"list\":\"C:/folder\"} or {\"watch\":\"C:/folder\"}.";
    }

    ////////// WATCHING FOLDERS //////////

    // The folders it was watching before, so a restart carries on watching them.
    static IEnumerable<string> WatchedFolders()
    {
        try { return File.ReadAllLines(WatchedFile).Where(line => line.Length > 0); }
        catch (Exception) { return Array.Empty<string>(); }
    }

    static void Remember()
    {
        try
        {
            lock (watchers) File.WriteAllLines(WatchedFile, watchers.Keys.ToArray());
        }
        catch (Exception) { }
    }

    static bool Watch(string folder)
    {
        if (!Directory.Exists(folder)) return false;
        lock (watchers)
        {
            if (watchers.ContainsKey(folder)) return false;
            var watcher = new FileSystemWatcher(folder)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            watcher.Created += (_, change) => Notice(change.FullPath, "created", null);
            watcher.Changed += (_, change) => Notice(change.FullPath, "changed", null);
            watcher.Deleted += (_, change) => Notice(change.FullPath, "deleted", null);
            watcher.Renamed += (_, change) => Notice(change.FullPath, "renamed", change.OldFullPath);
            watcher.EnableRaisingEvents = true;
            watchers[folder] = watcher;
            return true;
        }
    }

    static bool IsIgnored(string path)
    {
        var name = Path.GetFileName(path);
        return path.StartsWith(OnsayFolder, StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("~$") || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
    }

    static void Notice(string path, string change, string? oldPath)
    {
        if (IsIgnored(path) || Directory.Exists(path)) return;
        lock (settling)
        {
            if (settling.TryGetValue(path, out var waiting))
            {
                waiting.Wait.Dispose();
                if (waiting.Change == "created" && change == "changed") change = "created";
            }
            settling[path] = (new Timer(_ => RecordChange(path, change, oldPath), null, Settle, Timeout.InfiniteTimeSpan), change);
        }
    }

    static void RecordChange(string path, string change, string? oldPath)
    {
        lock (settling) settling.Remove(path);
        var context = new Dictionary<string, object?> { ["change"] = change };
        if (oldPath is not null) context["oldPath"] = oldPath.Replace('\\', '/');
        byte[]? contents = null;
        if (change != "deleted" && File.Exists(path))
        {
            var size = new FileInfo(path).Length;
            context["size"] = size;
            if (size <= MaxBytes) contents = ReadShared(path);
        }
        Ability.Record("", path, contents, BatchSize, context);
    }

    // Read alongside whatever program has it open. A file locked for writing is recorded without its contents.
    static byte[]? ReadShared(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[file.Length];
            for (int read = 0; read < bytes.Length;)
            {
                var chunk = file.Read(bytes, read, bytes.Length - read);
                if (chunk == 0) break;
                read += chunk;
            }
            return bytes;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
