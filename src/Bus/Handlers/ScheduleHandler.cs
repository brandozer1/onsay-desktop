// ScheduleHandler.cs - the schedule place: something to send later, or over and over, kept in schedule.json in Onsay's
// folder and checked by this computer. This is what makes a goal last longer than one conversation: Onsay sets it up
// once and this computer carries it out from then on, for nothing.
//
// Send schedule:
//   {"in":"10m","send":{"to":"scripts/tidy.py","data":"..."}}   once, after a wait
//   {"at":"2026-12-01T09:00:00Z","send":{...}}                  once, at a time
//   {"every":"1d","at":"09:00","send":{...}}                    over and over
//   {"every":"1h","prompt":"check the build and tell me if it broke"}   the same, but Onsay works out what to do
//   {"list":true}  {"cancel":"name"}
using System.Text.Json.Nodes;

namespace Onsay.Desktop;

sealed class ScheduleHandler : IHandler, IRun
{
    static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(20);
    static Timer? clock;

    const string Name = "schedule";

    public string Place => Name;

    public JsonObject About => new()
    {
        ["use"] = "{\"in\":\"10m\",\"send\":{\"to\":\"a place\",\"data\":\"...\"}} sends it later; \"at\":\"<a time>\" sends it then; \"every\":\"1h\" or \"1d\" repeats it, with \"at\":\"09:00\" for the time of day. Put \"prompt\":\"...\" instead of \"send\" and Onsay is asked to work it out when it comes due. {\"list\":true} and {\"cancel\":\"name\"}.",
        ["carrying a goal on"] = "A prompt set here comes back to Onsay in the same task it was set from, so everything already done towards that goal is read back with it. This is how a goal that needs longer than one run keeps going: set a prompt for a minute or an hour from now saying what to pick up, and carry on from there when it arrives.",
        ["note"] = "Kept and carried out by this computer, so a standing job costs nothing to keep running. It only fires while this computer is on.",
    };

    // 1. Checked from the moment the app starts, so anything already due goes at once.
    public void Start() => clock ??= new Timer(_ => Fire(), null, TimeSpan.FromSeconds(5), CheckEvery);

    public async Task Take(Heard heard)
    {
        var fields = heard.Fields;
        if (fields is null)
        {
            await Bus.Answer(heard, "Send in, at or every with what to send. Read this place's first event for how.", done: true);
            return;
        }
        if (fields["list"] is not null)
        {
            await Bus.Answer(heard, List(), done: true);
            return;
        }
        if (fields["cancel"] is not null)
        {
            await Bus.Answer(heard, Cancel($"{fields["cancel"]}"), done: true);
            return;
        }
        await Bus.Answer(heard, Add(fields, heard.From), done: true);
    }

    ////////// KEEPING THEM //////////

    static string Add(JsonObject fields, string setBy)
    {
        if (fields["send"] is null && fields["prompt"] is null) return "Say what to send: either send, with a place and data, or prompt for Onsay to work out.";
        if (Due(fields) is not { } due) return "Say when: in (like 10m), at (a time), or every (like 1h or 1d).";
        return Kept.Change(Name, (jobs) =>
        {
            var name = fields["name"]?.ToString() is { Length: > 0 } given ? given : $"job{jobs.Count + 1}";
            jobs[name] = new JsonObject
            {
                ["due"] = due.ToString("o"),
                ["every"] = fields["every"]?.ToString(),
                ["at"] = fields["at"]?.ToString(),
                ["send"] = fields["send"]?.DeepClone(),
                ["prompt"] = fields["prompt"]?.ToString(),
                /* The place that set it, so a prompt sent later goes out from there and carries on what is already at
                   that place rather than starting afresh. */
                ["from"] = fields["from"]?.ToString() ?? setBy,
            };
            Log.Write($"Scheduled {name} for {due.ToLocalTime():yyyy-MM-dd HH:mm} ({fields.ToJsonString()})");
            return $"Set as {name}, next at {due.ToLocalTime():yyyy-MM-dd HH:mm}.";
        });
    }

    static string List()
    {
        var jobs = Kept.Read(Name);
        if (jobs.Count == 0) return "Nothing is scheduled on this computer.";
        return string.Join("\n", jobs.Select(job =>
        {
            var every = job.Value?["every"]?.ToString() is { Length: > 0 } repeat ? $" every {repeat}" : "";
            var what = job.Value?["prompt"]?.ToString() ?? $"{job.Value?["send"]?["to"]}";
            return $"{job.Key}: {what}{every}, next {job.Value?["due"]}";
        }));
    }

    static string Cancel(string name) => Kept.Change(Name, (jobs) =>
        jobs.Remove(name) ? $"Cancelled {name}." : $"Nothing is scheduled as {name}.");

    ////////// WHEN THEY COME DUE //////////

    /* The next time this should go: in a wait, at a time, or the first of a repeat. A time of day that has already gone
       today means the next one, since 09:00 asked for in the afternoon means tomorrow morning, not this morning. */
    static DateTime? Due(JsonObject fields)
    {
        if (Wait(fields["in"]?.ToString()) is { } wait) return DateTime.UtcNow + wait;
        var gap = Wait(fields["every"]?.ToString());
        if (fields["at"]?.ToString() is { Length: > 0 } when && DateTime.TryParse(when, out var at))
        {
            var due = at.Kind == DateTimeKind.Utc ? at : at.ToUniversalTime();
            var step = gap ?? TimeSpan.FromDays(1);
            // Only a bare time of day rolls forward. A date and time that has passed is sent now, since it was meant by then.
            var isTimeOfDay = !when.Contains("-") && !when.Contains("/");
            while (due < DateTime.UtcNow && isTimeOfDay && step > TimeSpan.Zero) due += step;
            return due;
        }
        if (gap is { } repeat) return DateTime.UtcNow + repeat;
        return null;
    }

    // 10m, 2h, 1d, 30s.
    static TimeSpan? Wait(string? text)
    {
        if (text is null || text.Length < 2) return null;
        if (!double.TryParse(text.Substring(0, text.Length - 1), out var many)) return null;
        return char.ToLowerInvariant(text[text.Length - 1]) switch
        {
            's' => TimeSpan.FromSeconds(many),
            'm' => TimeSpan.FromMinutes(many),
            'h' => TimeSpan.FromHours(many),
            'd' => TimeSpan.FromDays(many),
            _ => null,
        };
    }

    // Everything due goes now; a repeating one is set for its next turn, a one-off is dropped.
    static void Fire()
    {
        if (Link.DeviceDomain is null || !Link.Connected || AbilityHost.IsStopped) return;
        var due = Kept.Change(Name, (jobs) =>
        {
            List<(string Name, JsonObject Job)> ready = new();
            foreach (var job in jobs.ToList())
            {
                if (job.Value is not JsonObject kept) continue;
                if (!DateTime.TryParse($"{kept["due"]}", out var at) || at.ToUniversalTime() > DateTime.UtcNow) continue;
                ready.Add((job.Key, (JsonObject)kept.DeepClone()));
                if (Wait(kept["every"]?.ToString()) is { } gap) kept["due"] = (DateTime.UtcNow + gap).ToString("o");
                else jobs.Remove(job.Key);
            }
            return ready;
        });
        foreach (var (name, job) in due)
        {
            try
            {
                if (job["prompt"]?.ToString() is { Length: > 0 } prompt)
                {
                    // Nowhere to send it, so Onsay is asked instead: context with no to and no data is read as a prompt.
                    Log.Write($"The schedule {name} is asking Onsay: {prompt}");
                    _ = Bus.Send(null, null, from: job["from"]?.ToString() ?? Name, context: new JsonObject { ["prompt"] = prompt, ["from"] = $"the schedule {name}" });
                    continue;
                }
                Log.Write($"The schedule {name} is sending to {job["send"]?["to"]}");
                _ = Bus.Send($"{job["send"]?["to"]}", job["send"]?["data"], from: Name);
            }
            catch (Exception error) { Log.Write($"The schedule {name} couldn't be sent: {error.Message}"); }
        }
    }
}
