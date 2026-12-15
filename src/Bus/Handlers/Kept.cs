// Kept.cs - what a handler keeps between runs: one named JSON file in Onsay's folder, read and written under one lock
// so two things happening at once can't lose each other's work. Every handler that remembers anything uses this rather
// than its own file handling.
//
// 1. Read(name)           -> what is in it, or empty when there is nothing or it is unreadable
// 2. Change(name, change) -> reads it, lets change() work on it, writes it back, and gives back whatever change()
//                            returned. The lock is held across all of it
using System.IO;
using System.Text.Json.Nodes;

namespace Onsay.Desktop;

static class Kept
{
    static readonly object writeLock = new();

    static string FileFor(string name) => Path.Combine(Settings.Folder, $"{name}.json");

    // 1. A file that isn't there, or is half written, reads as empty: it is never worth crashing over.
    public static JsonObject Read(string name)
    {
        lock (writeLock) return ReadNow(name);
    }

    static JsonObject ReadNow(string name)
    {
        try
        {
            return JsonNode.Parse(File.ReadAllText(FileFor(name))) as JsonObject ?? new JsonObject();
        }
        catch (Exception) { return new JsonObject(); }
    }

    // 2.
    public static T Change<T>(string name, Func<JsonObject, T> change)
    {
        lock (writeLock)
        {
            var kept = ReadNow(name);
            var answer = change(kept);
            Directory.CreateDirectory(Settings.Folder);
            File.WriteAllText(FileFor(name), kept.ToJsonString());
            return answer;
        }
    }
}
