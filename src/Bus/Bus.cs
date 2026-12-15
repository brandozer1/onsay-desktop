// Bus.cs - this computer's bus. It is a different thing from the server's, which is a line of gates where one claims an
// event and finishes it. This one is a bus in the older sense: every route sees every event, nothing claims it, and
// nothing stops it. The program is a web API whose log is the point of it. See docs/design.md, The device bus.
//
//        Onsay sends something in  ─┐                                  ┌─→ answered, if a route answered it
//                                   ├─→ the routes, all of them, in ───┤
//   an ability writes down what it saw ─┘   turn, none of them stopping    └─→ the sender: everything not Onsay's own
//                                                                           goes up to be kept
//
// The two ends are fixed. What comes in is only what is for this computer, from its owner or from Onsay, and only while
// the person lets Onsay use it. What goes out is everything crossing that did not come from Onsay, since Onsay already
// has whatever it sent. In between is the bin of routes, which is the part meant to grow.
//
// An event written down by an ability carries seen, saying it is a record of something that happened rather than something
// to do. The shape is the same either way, on purpose, so anything in the log can be sent back to do it again; seen is
// how a route knows not to carry out what it is only being told about. Without it a keyboard would retype every key it
// watched.
//
// 1. Start()                      from now on, everything Onsay sends this computer crosses the bus
//    Watch(route)                 one more route in the bin, for anything that cares about what crosses
// 2. Saw(json)                    what an ability wrote down: onto the bus, where nothing carries it out
//    Asked(json)                  what an ability is asking of another place: onto the bus, where that place carries it out
// 3. Out(what, seen)              the one way out: across this bus, then up to Onsay. Gives back the ids Onsay gave
//    Away(json)                   the door itself, for what has already crossed, like a batch of what the abilities wrote
//    Answer(heard, data, done)    an answer from the place it was sent to, in the step it started
//    Send(to, data, ...)          an event from this computer to a place anywhere, starting its own task. seen for one
//                                 that is a record rather than something to carry out, like a place saying what it takes
using System.Text.Json.Nodes;

namespace Onsay.Desktop;

// One event as this computer sees it. From and To are whole URIs; Place is To as a path here, so laptop.brandon/memory
// is memory, and an address somewhere else is //phone.brandon/chat. Seen means it happened, rather than being asked for.
sealed record Heard(string Id, string From, string FromPlace, string To, string Place, JsonNode? Data, JsonNode? Context, bool Seen)
{
    public string Text => Data is JsonValue value && value.TryGetValue<string>(out var text) ? text : Data?.ToJsonString() ?? "";

    // Onsay saying what it is doing rather than doing it: words for the person, belonging to no place.
    public bool IsStatus => Context?["status"] is not null;

    // The data read as JSON when it is JSON, for places that take fields rather than plain text.
    public JsonObject? Fields
    {
        get
        {
            try
            {
                if (Data is JsonObject given) return given;
                return Text.TrimStart().StartsWith("{") ? JsonNode.Parse(Text) as JsonObject : null;
            }
            catch (Exception) { return null; }
        }
    }
}

static class Bus
{
    /* The bin. Every one of them sees every event, and none of them ends its trip. They put themselves here rather than
       being listed, so the bus never has to know that a chat or a cursor exists: each is a thing that cares about some
       events, the same as a place is. */
    static readonly List<Func<Heard, Task>> routes = new() { OpenGate.Hear, AbilityHost.Hear };

    // 1.
    public static void Watch(Func<Heard, Task> route) => routes.Add(route);

    ////////// 1. WHAT COMES IN //////////

    // 1.
    public static void Start() => Link.EventHeard += FromOnsay;

    // Only what is for this computer, only from its owner or Onsay itself, and only while Onsay may use it.
    static void FromOnsay(JsonObject heardEvent)
    {
        var device = Link.DeviceDomain;
        if (device is null) return;
        var from = $"{heardEvent["from"]}";
        var to = $"{heardEvent["to"]}";
        var id = heardEvent["onsay"]?["id"]?.ToString() ?? "";
        var context = heardEvent["context"]?.DeepClone();
        // Onsay saying what it is doing has no id and belongs to no place. It still crosses, because the chat is a route
        // like any other and those words are what it shows while a task runs. Nothing carries it out, so it is a record.
        var isStatus = context?["status"] is not null;
        if (!isStatus && id.Length == 0) return;
        if (to != device && !to.StartsWith(device + "/")) return;
        if (HandleOf(from) != HandleOf(device) && HandleOf(from) != "internal") return;   // internal is where Onsay's own places live
        var heard = new Heard(id, from, Here(device, from), to, Here(device, to), heardEvent["data"]?.DeepClone(), context, Seen: isStatus);
        _ = Carry(heard);
    }

    /* 2. What an ability wrote down, in the shape Onsay writes an event, put onto the same bus so every other route sees
          it. The sender keeps it as well (AbilityHost), which is the end of the trip for anything not Onsay's own. */
    public static void Saw(JsonObject written) => Cross(written, seen: true);

    // 2. One ability asking another place to do something, which is how abilities use each other.
    public static void Asked(JsonObject written) => Cross(written, seen: false);

    static void Cross(JsonObject written, bool seen)
    {
        var device = Link.DeviceDomain;
        if (device is null) return;
        var from = $"{written["from"]}";
        var to = $"{written["to"]}";
        if (to.Length == 0) return;   // nothing to address it to here, so nothing here can be its route
        var heard = new Heard("", from, Here(device, from), to, Here(device, to), written["data"]?.DeepClone(), written["context"]?.DeepClone(), seen);
        _ = Carry(heard);
    }

    // Every route in turn. One that throws is written down and the trip carries on: a route is not allowed to stop the
    // others seeing an event, and it is never allowed to stop it being kept.
    static async Task Carry(Heard heard)
    {
        if (!heard.Seen && Refused(heard) is { } why)
        {
            await Answer(heard, why, done: true);
            return;
        }
        foreach (var route in routes)
        {
            try
            {
                await route(heard);
            }
            catch (Exception error)
            {
                Log.Write($"A route failed on {heard.Place} ({heard.Id}): {error.Message}");
            }
        }
    }

    // Taking the computer back, or the stop key, stops everything rather than each thing. Part of the way in, not a route.
    static string? Refused(Heard heard)
    {
        if (Settings.Load().MayUse == false) return "This computer isn't letting Onsay use it. Turn it back on in Onsay's settings on that computer.";
        if (AbilityHost.IsStopped) return "The person stopped Onsay on this computer. It will act again once they send it something.";
        return null;
    }

    ////////// 3. WHAT GOES OUT //////////

    // 3.
    public static Task Answer(Heard heard, object? data, bool done, string? refused = null)
    {
        var context = new JsonObject { ["done"] = done };
        if (refused is not null) context["refused"] = true;
        var answer = new JsonObject
        {
            ["from"] = heard.To,
            ["to"] = heard.From,
            ["data"] = data is JsonNode node ? node : data?.ToString(),
            ["context"] = context,
        };
        // What a place answered is a record of what it did, so it crosses as one and every ability hears it.
        return Out(answer, seen: true);
    }

    /* 3. Used by what runs on its own, like a schedule coming due. to and from are paths here, or //an.address
          somewhere else, and nothing is this computer itself. No to at all, which is null, with context, is a prompt
          for Onsay to work out. Whatever answers answers to the from, so a caller that needs to know which of its
          calls was answered sends each from a path of its own. */
    public static Task Send(string? to, JsonNode? data, string? from = null, JsonObject? context = null, bool seen = false)
    {
        var device = Link.DeviceDomain;
        if (device is null) return Task.CompletedTask;
        var sending = new JsonObject { ["from"] = There(device, from ?? "") };
        // Only what there is: an event carrying nothing, going nowhere named, with context, is how a prompt is asked for,
        // and sending an empty data or to alongside it would make it something else.
        if (data is not null) sending["data"] = data.DeepClone();
        if (to is not null) sending["to"] = There(device, to);
        if (context is not null) sending["context"] = context;
        /* Across this bus as well as up to Onsay. Onsay never sends an event back to the computer that sent it, so
           without this a thing addressed to a place right here would go up, be kept, and never arrive. */
        return Out(sending, seen);
    }

    /* 3. Everything this computer sends goes through here: across the bus first, so a place or an ability right here sees
          it and anything addressed here arrives, then up to Onsay, which keeps it. Gives back the ids Onsay gave, which
          is how whoever sent it knows what to wait for. */
    public static Task<JsonArray?> Out(JsonObject what, bool seen)
    {
        Cross(what, seen);
        return Away(what.ToJsonString());
    }

    /* 3. The door itself, and the only line in the program that hands anything to the link. A batch of what the abilities
          wrote leaves this way too: each of those already crossed the bus as it was written down, so it is on its way
          out rather than starting a trip. */
    public static Task<JsonArray?> Away(string json) => Link.Send(json);

    ////////// PIECES //////////

    // laptop.brandon/C:/x is C:/x here, and an address elsewhere is //phone.brandon/chat.
    static string Here(string device, string uri)
    {
        if (uri == device) return "";
        return uri.StartsWith(device + "/") ? uri.Substring(device.Length + 1) : "//" + uri;
    }

    // The other way round: memory is laptop.brandon/memory, nothing is the computer itself, //x is x.
    static string There(string device, string path) =>
        path.StartsWith("//") ? path.Substring(2) : path.Length == 0 ? device : $"{device}/{path}";

    static string HandleOf(string uri)
    {
        var domain = uri.Split('/')[0];
        return domain.Substring(domain.LastIndexOf('.') + 1);
    }
}
