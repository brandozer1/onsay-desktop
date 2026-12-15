// MemoryHandler.cs - the memory place: what Onsay should remember about this computer and the person who uses it, kept
// in memory.json in Onsay's folder. It stays on this computer and costs nothing to keep, so it does not follow them to
// another machine and cannot be read while this one is off. The event log on the server is still the record that goes
// everywhere.
//
// Send it {"remember":"...","as":"name"}, {"recall":"name"} or {"recall":"*"} for all of it, or {"forget":"name"}.
using System.Text.Json.Nodes;

namespace Onsay.Desktop;

sealed class MemoryHandler : IHandler
{
    const int MaxNotes = 500;

    const string Name = "memory";

    public string Place => Name;

    public JsonObject About => new()
    {
        ["use"] = "{\"remember\":\"what to keep\",\"as\":\"a name\"} to keep something, {\"recall\":\"a name\"} to read it back, {\"recall\":\"*\"} for everything kept, {\"forget\":\"a name\"} to drop one.",
        ["note"] = "Kept on this computer only, so it is free and private to it. It is not on the person's other devices.",
    };

    public async Task Take(Heard heard)
    {
        var fields = heard.Fields;
        if (fields is null)
        {
            // Plain text with no fields is something to keep.
            await Bus.Answer(heard, Remember(heard.Text, null), done: true);
            return;
        }
        if (fields["remember"] is not null)
        {
            await Bus.Answer(heard, Remember($"{fields["remember"]}", fields["as"]?.ToString()), done: true);
            return;
        }
        if (fields["recall"] is not null)
        {
            await Bus.Answer(heard, Recall($"{fields["recall"]}"), done: true);
            return;
        }
        if (fields["forget"] is not null)
        {
            await Bus.Answer(heard, Forget($"{fields["forget"]}"), done: true);
            return;
        }
        await Bus.Answer(heard, "Send remember, recall or forget. Read this place's first event for how.", done: true);
    }

    ////////// KEEPING IT //////////

    static string Remember(string text, string? name) => text.Trim().Length == 0
        ? "There was nothing to remember."
        : Kept.Change(Name, (notes) =>
        {
            var key = name is { Length: > 0 } given ? given : $"note{notes.Count + 1}";
            notes[key] = new JsonObject { ["text"] = text, ["at"] = DateTime.UtcNow.ToString("o") };
            while (notes.Count > MaxNotes) notes.Remove(notes.First().Key);
            return $"Remembered as {key}.";
        });

    static string Recall(string name)
    {
        var notes = Kept.Read(Name);
        if (name is "*" or "" or "all")
        {
            if (notes.Count == 0) return "Nothing is remembered about this computer yet.";
            return string.Join("\n", notes.Select(note => $"{note.Key}: {note.Value?["text"]}"));
        }
        return notes[name]?["text"]?.ToString() ?? $"Nothing is remembered as {name}.";
    }

    static string Forget(string name) => Kept.Change(Name, (notes) =>
        notes.Remove(name) ? $"Forgot {name}." : $"Nothing was remembered as {name}.");
}
