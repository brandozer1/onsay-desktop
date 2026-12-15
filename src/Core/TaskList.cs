// TaskList.cs - the person's tasks, kept in tasks.json. A task is one goal and its conversation with Onsay, and a place
// of its own, minted under chat the first time something is said in it. There is no session kept anywhere else, here or
// on Onsay: the place IS the session, and everything about it is at that place or under it. Each prompt goes up the link
// from that place, as an event of context alone, the bus finds whatever can take it, and the answer comes back addressed
// to the same place, which is how the answer finds the task it belongs to and how Onsay reads the goal so far. A
// question for the person arrives at <task>/ask, and anything else under the task is shown as the work goes.
// Prompts sent while a task works wait their turn in its queue.
// The chat window (ChatWindow.cs) reaches the list through LocalRequests, answered in this app.
//
// 1. List()                     every task, newest first: { session, prompt, status, from, show, step?, text? },
//                               status working or done
// 2. Prompt(message)            { prompt, session, from?, show? }: a new task, or the next prompt on one, waited for
//                               until answered: ({ session, text }, null) or (null, why)
//    Show(session, isShown)     whether the person watches a task's work
// 3. Turns(session)             one task's turns, { turns: [{ prompt, text }] }
//    Live(session)              what it is doing now, { running, steps: [{ text, depth }] }
// 4. Hear(heard)                a route on this computer's bus (Bus/Bus.cs): the answer or the running commentary for
//                               a prompt waiting here, or for a task carrying itself on, or something sent to chat
//    Introduce()                the chat saying what it takes, so Onsay knows it is there before it needs it
//    Answer(session, answer)    a question answered, by the person or by its own default: it carries the task on
//    Tick()                     a question nobody answered takes the default it came with (AbilityHost's timer)
// 5. LocalRequests              the chat's requests: POST / a prompt, GET /sessions, /sessions/<id>,
//                               /sessions/<id>/live, POST /sessions/<id>/show, POST /sessions/<id>/answer
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

namespace Onsay.Desktop;

static class TaskList
{
    const int MaxTasksKept = 200;
    static readonly TimeSpan ReplyTimeout = TimeSpan.FromMinutes(10);
    /* The chat is a place like any other: this is how Onsay reaches the person. Everything between them goes through it,
       what they ask for on the way out and what Onsay shows or asks on the way in. */
    const string Place = "chat";
    // Where a question for the person arrives, under the task it is about, like chat/t4f9a2/ask.
    const string Asking = "ask";
    /* How long a question waits before its default answers it. A question nobody has touched for this long is a question
       they do not care about, and the whole point of a default is that saying nothing is an answer. Without one the
       question simply waits, which is the only thing in Onsay that waits on a person at all. */
    static readonly TimeSpan QuestionWait = TimeSpan.FromMinutes(2);
    const string NotConnected = "Onsay isn't connected right now. Check your internet, and that this computer is signed in.";

    /* A to-do's own place: short, and only this computer makes them. One place for the whole to-do and none under it
       per prompt. A to-do runs one prompt at a time (task.Turn below), so its own place already tells one answer from
       another, and a fresh place for every prompt left a place behind in Onsay's search for ever, each one looking like
       somewhere a conversation could be sent, and each one brand new so nothing Onsay knows could say what it takes.
       The one thing given up: an answer that turns up after its prompt stopped waiting, with a newer prompt already
       waiting at the place, is taken as the answer to that newer one. */
    static string NewPath() => $"{Place}/t{Guid.NewGuid().ToString("n").Substring(0, 6)}";

    sealed class OnsayTask
    {
        public string Session = "", Prompt = "";
        public string? From, Path;   // Path, this task's own place on this computer, like chat/t4f9a2
        public bool Show;
        public int Waiting;                            // prompts sent and not yet answered, the running one included
        public JsonArray Turns = new();
        public List<string> Steps = new();
        public JsonObject? Question;                   // the one showing now: { ask, options, default, asked }
        public readonly SemaphoreSlim Turn = new(1, 1); // one prompt at a time per task, the rest queued
    }

    static readonly string File_ = Path.Combine(Settings.Folder, "tasks.json");
    static readonly object listLock = new();
    static List<OnsayTask>? tasks;
    // What is waiting, by the path its prompt went out from: whatever comes back to that path is the answer to it.
    static readonly Dictionary<string, (OnsayTask Task, TaskCompletionSource<Heard> Reply)> waitingForReply = new();
    static readonly List<Heard> unmatchedEvents = new();   // a reply or status that arrived before its prompt was waiting

    ////////// 1. THE LIST //////////

    static List<OnsayTask> All()
    {
        if (tasks is not null) return tasks;
        tasks = new();
        try
        {
            foreach (var saved in JsonNode.Parse(File.ReadAllText(File_)) as JsonArray ?? new())
                tasks.Add(new OnsayTask
                {
                    Session = $"{saved?["session"]}",
                    Prompt = $"{saved?["prompt"]}",
                    From = saved?["from"]?.ToString(),
                    Path = saved?["path"]?.ToString(),
                    Show = (bool?)saved?["show"] == true,
                    Turns = saved?["turns"]?.DeepClone() as JsonArray ?? new(),
                });
        }
        catch (Exception) { }
        return tasks;
    }

    static void Save()
    {
        var kept = new JsonArray(All().Take(MaxTasksKept).Select(task => (JsonNode)new JsonObject
        {
            ["session"] = task.Session, ["prompt"] = task.Prompt, ["from"] = task.From, ["path"] = task.Path,
            ["show"] = task.Show, ["turns"] = task.Turns.DeepClone(),
        }).ToArray());
        try { File.WriteAllText(File_, kept.ToJsonString()); }
        catch (Exception) { }
    }

    // 1.
    public static JsonArray List()
    {
        lock (listLock)
            return new JsonArray(All().Select(task =>
            {
                var item = new JsonObject
                {
                    ["session"] = task.Session, ["prompt"] = task.Prompt, ["status"] = task.Waiting > 0 ? "working" : "done",
                    ["from"] = task.From, ["show"] = task.Show,
                };
                if (task.Steps.Count > 0) item["step"] = task.Steps[^1];
                if (task.Turns.LastOrDefault()?["text"] is JsonNode text) item["text"] = text.DeepClone();
                return (JsonNode)item;
            }).ToArray());
    }

    ////////// 2. A PROMPT //////////

    // 2. A follow-up of another task carries on in that task on Onsay, so Onsay reads everything before it.
    public static async Task<(JsonObject? Answer, string? Why)> Prompt(JsonObject message)
    {
        var prompt = $"{message["prompt"]}".Trim();
        var session = $"{message["session"]}";
        if (prompt.Length == 0 || session.Length == 0) return (null, "A task needs what to do.");
        AbilityHost.Resume();
        var device = Link.DeviceDomain;
        if (device is null) return (null, NotConnected);

        OnsayTask task;
        lock (listLock)
        {
            task = All().FirstOrDefault(existing => existing.Session == session) ?? new OnsayTask { Session = session, Prompt = prompt, From = message["from"]?.ToString() };
            if (!All().Contains(task))
            {
                // A to-do started from another one carries on at that one's place, so the goal so far is already there.
                task.Path = All().FirstOrDefault(earlier => earlier.Session == task.From)?.Path ?? NewPath();
                All().Insert(0, task);
            }
            if (message["show"] is JsonValue show) task.Show = (bool?)show == true;
            task.Waiting++;
        }

        await task.Turn.WaitAsync();
        try
        {
            lock (listLock) task.Steps.Clear();
            /* Context alone is a prompt: the bus finds the place that can take it, with what that place should know
               about this computer. What this computer can do is not in here on purpose: every place says what it takes
               in the log itself, under the name it is actually called by, and a second list in other words would only mislead. */
            var context = new JsonObject
            {
                ["prompt"] = prompt,
                ["windows"] = Environment.OSVersion.VersionString,
                ["localTime"] = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm zzz"),
            };
            /* Out from the to-do's own place: whatever answers answers to the place it was sent from, so nothing has
               to be matched up afterwards, and everything this to-do has asked and been told sits in the one place, in
               order, which is the goal so far as Onsay reads it. */
            if (task.Path is null or "") task.Path = NewPath();   // a to-do kept before to-dos had places of their own
            var askedFrom = task.Path;
            var reply = new TaskCompletionSource<Heard>(TaskCreationOptions.RunContinuationsAsynchronously);
            List<Heard> early;
            lock (listLock)
            {
                waitingForReply[askedFrom] = (task, reply);
                early = unmatchedEvents.Where(waiting => waiting.Place.Equals(askedFrom, StringComparison.OrdinalIgnoreCase)).ToList();
                unmatchedEvents.RemoveAll(early.Contains);
            }
            var promptEvent = new JsonObject { ["from"] = $"{device}/{askedFrom}", ["context"] = context };
            /* Out through the same one way as everything else, so what the person asks for crosses this computer's bus:
               it is a record of what they want, and the abilities hear it. */
            var sentIds = await Bus.Out(promptEvent, seen: true);
            if (sentIds?.FirstOrDefault() is null)
            {
                lock (listLock) waitingForReply.Remove(askedFrom);
                Log.Write($"A prompt couldn't be sent: {Link.LastRefusal ?? "not connected"}");
                return Finish(task, prompt, null, NotConnected);
            }
            Log.Write($"Prompt sent from {askedFrom}, waiting for the reply");
            foreach (var waiting in early) _ = Hear(waiting);

            var finished = await Task.WhenAny(reply.Task, Task.Delay(ReplyTimeout));
            lock (listLock) waitingForReply.Remove(askedFrom);
            if (finished != reply.Task)
            {
                Log.Write($"No reply to the prompt from {askedFrom} in {ReplyTimeout.TotalMinutes} minutes");
                return Finish(task, prompt, null, "Onsay took too long to answer that. Send it again to try once more.");
            }
            Log.Write($"Reply to the prompt from {askedFrom} arrived");
            return Finish(task, prompt, reply.Task.Result, null);
        }
        finally
        {
            task.Turn.Release();
        }
    }

    static (JsonObject? Answer, string? Why) Finish(OnsayTask task, string prompt, Heard? replyEvent, string? why)
    {
        lock (listLock)
        {
            task.Waiting--;
            var text = why ?? EventText(replyEvent!);
            task.Turns.Add(new JsonObject { ["prompt"] = prompt, ["text"] = text });
            Save();
            return why is null ? (new JsonObject { ["session"] = task.Session, ["text"] = text }, null) : (null, why);
        }
    }

    // The event an answer is to, from the step it is in: evt_a/evt_b answers evt_b.
    static string EventText(Heard heard) => heard.Data is JsonValue text ? $"{text}" : "(Onsay answered with something that isn't text.)";

    // 2.
    public static void Show(string session, bool isShown)
    {
        lock (listLock)
        {
            if (All().FirstOrDefault(task => task.Session == session) is not { } found) return;
            found.Show = isShown;
            Save();
        }
    }

    ////////// 3. ONE TASK //////////

    // 3.
    public static JsonObject Turns(string session)
    {
        lock (listLock) return new JsonObject { ["turns"] = All().FirstOrDefault(task => task.Session == session)?.Turns.DeepClone() ?? new JsonArray() };
    }

    // 3.
    public static JsonObject Live(string session)
    {
        lock (listLock)
        {
            var task = All().FirstOrDefault(existing => existing.Session == session);
            return new JsonObject
            {
                ["running"] = task is { Waiting: > 0 },
                ["steps"] = new JsonArray(task?.Steps.Select(step => (JsonNode)new JsonObject { ["text"] = step, ["depth"] = 0 }).ToArray() ?? Array.Empty<JsonNode>()),
                ["question"] = task?.Question?.DeepClone(),
            };
        }
    }

    ////////// 4. WHAT COMES BACK //////////

    /* 4. A route like any other: it takes the events that answer a prompt of this list's and leaves everything else
          alone, whichever place they come from. The running commentary becomes a step shown under the task; the one
          event that answers the prompt is the answer. */
    public static Task Hear(Heard heard)
    {
        if (heard.Seen || !heard.Place.StartsWith(Place + "/", StringComparison.OrdinalIgnoreCase))
        {
            // Anything on the bus wanting the person, at the chat itself: Onsay's own places, an ability, a program through the door.
            if (!heard.Seen && heard.Place.Equals(Place, StringComparison.OrdinalIgnoreCase)) return Asked(heard);
            return Task.CompletedTask;
        }
        // A question for the person comes to the to-do it is about rather than to the chat, so it lands on the right one.
        if (heard.Place.EndsWith("/" + Asking, StringComparison.OrdinalIgnoreCase)) return Asked(heard);
        var isStatus = heard.IsStatus;
        lock (listLock)
        {
            if (!waitingForReply.TryGetValue(heard.Place, out var waiting))
            {
                /* Nothing here is waiting at that path. That is what a goal carrying itself on looks like: something on
                   this computer asked Onsay from somewhere under a to-do's own place, and this is the answer. It belongs
                   on that to-do, so the person watching sees the goal move rather than nothing at all. */
                var carriedOn = All().FirstOrDefault(each => each.Path is { Length: > 0 } open && heard.Place.StartsWith(open, StringComparison.OrdinalIgnoreCase));
                if (carriedOn is not null)
                {
                    if (isStatus) carriedOn.Steps.Add(EventText(heard));
                    else
                    {
                        carriedOn.Turns.Add(new JsonObject { ["prompt"] = "", ["text"] = EventText(heard) });
                        Save();
                    }
                    Log.Write($"A to-do carried on by itself at {carriedOn.Path}");
                    return Task.CompletedTask;
                }
                Log.Write($"Heard something at {heard.Place}, which nothing here is waiting for yet; kept in case it is about to be");
                unmatchedEvents.Add(heard);
                if (unmatchedEvents.Count > 50) unmatchedEvents.RemoveAt(0);
                return Task.CompletedTask;
            }
            if (isStatus) waiting.Task.Steps.Add(EventText(heard));
            else waiting.Reply.TrySetResult(heard);
        }
        return Task.CompletedTask;
    }

    /* 4. Something wants the person: {"ask":"...","options":[...],"default":"..."} puts a question on the task, and
          anything else is shown as a line from Onsay. Either way it is answered at once, before the person has done
          anything, because nothing is allowed to sit waiting on a human: whoever asked carries on with what it can do
          without the answer, and the answer arrives later as a prompt that takes the task up again. */
    static async Task Asked(Heard heard)
    {
        var fields = heard.Fields;
        var asking = fields?["ask"]?.ToString();
        var text = asking ?? fields?["say"]?.ToString() ?? heard.Text;
        if (text.Trim().Length == 0)
        {
            await Bus.Answer(heard, "That had nothing in it to show them. Send the words to say, or {\"ask\":\"a question\",\"default\":\"what to do if they say nothing\"}.", done: true);
            return;
        }
        var task = TaskFor(heard, text);
        if (asking is null)
        {
            lock (listLock)
            {
                task.Turns.Add(new JsonObject { ["prompt"] = "", ["text"] = text });
                Save();
            }
            await Bus.Answer(heard, "Shown to them.", done: true);
            return;
        }
        var fallback = fields?["default"]?.ToString();
        lock (listLock)
        {
            task.Question = new JsonObject
            {
                ["ask"] = text,
                ["options"] = (fields?["options"] as JsonArray)?.DeepClone(),
                ["default"] = fallback,
                ["asked"] = DateTimeOffset.Now.ToString("o"),
            };
            task.Steps.Add($"Asking them: {text}");
            Save();
        }
        await Bus.Answer(heard, fallback is null
            ? "Asked. Nothing is waiting on it: their answer comes back as a prompt in this task whenever they get to it. Carry on with everything that does not need it."
            : $"Asked, and if they say nothing within {QuestionWait.TotalMinutes} minutes the answer is {fallback}. Either way it comes back as a prompt in this task. Carry on with everything that does not need it.",
            done: true);
    }

    // The task an event belongs to, or a new row when it belongs to none, so something Onsay says out of the blue, like
    // a standing job finishing, is still somewhere the person can see it.
    static OnsayTask TaskFor(Heard heard, string text)
    {
        lock (listLock)
        {
            if (All().FirstOrDefault(each => each.Path is { Length: > 0 } open && heard.Place.StartsWith(open, StringComparison.OrdinalIgnoreCase)) is { } known) return known;
            var made = new OnsayTask { Session = heard.FromPlace, Prompt = text, Path = NewPath() };
            All().Insert(0, made);
            Save();
            return made;
        }
    }

    /* 4. A question answered, by the person or by the default it came with. It carries the task on as a prompt, saying
          both what was asked and what came back, because what Onsay asked went to this place rather than into the
          conversation it reads, so the answer on its own would mean nothing to it. */
    public static async Task<(JsonObject? Answer, string? Why)> Answer(string session, string answer)
    {
        string asked, fallback;
        lock (listLock)
        {
            if (All().FirstOrDefault(task => task.Session == session) is not { Question: { } question } task) return (null, "Nothing is being asked there.");
            asked = $"{question["ask"]}";
            fallback = $"{question["default"]}";
            task.Question = null;
            Save();
        }
        var said = answer.Trim().Length > 0
            ? $"You asked: \"{asked}\". They answered: \"{answer.Trim()}\"."
            : $"You asked: \"{asked}\". They said nothing, so the answer is the default you gave, \"{fallback}\". Carry on with that.";
        return await Prompt(new JsonObject { ["prompt"] = said, ["session"] = session });
    }

    // 4. On AbilityHost's timer. A question with a default that nobody has touched answers itself, so a person who does
    //    not want to do anything never has to.
    public static void Tick()
    {
        List<(string Session, string Answer)> answering = new();
        lock (listLock)
        {
            if (tasks is null) return;
            foreach (var task in tasks)
            {
                if (task.Question?["default"]?.ToString() is not { Length: > 0 } fallback) continue;
                if (!DateTimeOffset.TryParse($"{task.Question["asked"]}", out var asked)) continue;
                if (DateTimeOffset.Now - asked < QuestionWait) continue;
                answering.Add((task.Session, fallback));
            }
        }
        foreach (var (session, fallback) in answering)
        {
            Log.Write($"Nobody answered the question on {session}, so its default stands: {fallback}");
            _ = Answer(session, "");
        }
    }

    /* 4. What the chat takes, sent once this computer is known, so Onsay can show the person something or ask them
          something without being told the place exists. A record, not something to carry out. */
    public static void Introduce()
    {
        var about = new JsonObject
        {
            ["send one of"] = new JsonObject
            {
                ["say something"] = "The words themselves, or {\"say\":\"...\"}, and they appear on the task they are in.",
                ["ask something"] = "{\"ask\":\"a question\",\"options\":[\"one\",\"two\"],\"default\":\"one\"}. options is what they can pick with one click, default is what the answer becomes if they say nothing.",
            },
            ["never waits"] = "Asking answers at once, before the person has done anything. Their answer comes back later as a prompt in the same task, so carry on with everything that does not need it rather than stopping.",
            ["ask almost never"] = $"A question costs them their attention, which is dearer than Onsay's own time. Only ask for something only they can know or decide. Always give a default, and make it the safe and cheap one, because after {QuestionWait.TotalMinutes} minutes the default is the answer.",
            ["recorded the same way"] = "What the person types is written down from here as a prompt, so this one place is everything between Onsay and them, both ways.",
            ["a to-do is a place"] = $"Every to-do is a place of its own under here, like {Place}/t4f9a2, and that place is the whole session: there is no session id anywhere else. The answer to what a to-do asked goes to that place, a question for the person goes to {Place}/t4f9a2/{Asking}, and anything else sent under it is shown to them as the work goes. Everything the to-do has asked and been told is at that place, in order, which is the goal so far.",
        };
        _ = Bus.Send("", about, from: Place, context: new JsonObject { ["intro"] = true }, seen: true);
    }

    ////////// 5. THE CHAT'S REQUESTS //////////

    // 5. Each answered as JSON, the way a small web server would, with nothing listening.
    public sealed class LocalRequests : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync();
            var given = body.Length > 0 ? JsonNode.Parse(body) : null;
            var pathParts = request.RequestUri!.AbsolutePath.Trim('/').Split('/');
            var isGet = request.Method == HttpMethod.Get;
            JsonNode? answer = null;
            string? why = null;
            if (!isGet && pathParts is [""]) (answer, why) = await Prompt(given as JsonObject ?? new());
            else if (isGet && pathParts is ["sessions"]) answer = List();
            else if (isGet && pathParts is ["sessions", var session]) answer = Turns(session);
            else if (isGet && pathParts is ["sessions", var liveSession, "live"]) answer = Live(liveSession);
            else if (pathParts is ["sessions", var shownSession, "show"]) Show(shownSession, (bool?)given?["show"] == true);
            else if (!isGet && pathParts is ["sessions", var askedSession, "answer"]) (answer, why) = await Answer(askedSession, $"{given?["answer"]}");
            else why = "Nothing is there";
            var status = why is null ? HttpStatusCode.OK : HttpStatusCode.InternalServerError;
            var json = why is null ? (answer ?? new JsonObject()).ToJsonString() : new JsonObject { ["error"] = why }.ToJsonString();
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
