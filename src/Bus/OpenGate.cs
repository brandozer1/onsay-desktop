// OpenGate.cs - the one gate that is meant to grow, the way the server's output gate decides what to do by looking at
// where an event is going (server/gates/send/v1/send.js). It holds a list of handlers, each owning a place on this
// computer. An event for one of those places is that handler's; anything else carries on to the abilities.
//
// Adding what Onsay can do here is adding a handler to the list, not editing any path. A handler can be a place that
// keeps something (memory) or does something when a time comes (schedule), or anything else later: one file in
// Bus/Handlers/ and one line below. Anything that reads this computer is an ability instead (desktop/abilities/).
//
// 1. Hear(heard)   -> the handler that owns the place deals with it, if one does and it is something to do rather than
//                     something that happened. Never ends the event's trip: every other route still sees it
using System.Text.Json.Nodes;

namespace Onsay.Desktop;

// A place on this computer that Onsay can use, held in the app rather than by an ability program.
interface IHandler
{
    // The place, as a path here, and everything under it.
    string Place { get; }

    // What it says about itself, sent on connecting so Onsay knows how to use it before it ever does.
    JsonObject About { get; }

    Task Take(Heard heard);
}

static class OpenGate
{
    // Everything this gate can do. One line each.
    static readonly IHandler[] handlers = { new MemoryHandler(), new ScheduleHandler() };

    // 1. An event nothing here owns is simply not ours, and says nothing, the way a web API says nothing about a request
    //    for a route it does not have.
    public static async Task Hear(Heard heard)
    {
        if (heard.Seen) return;   // a record of something that happened, not something to carry out
        if (Owner(heard.Place) is { } handler) await handler.Take(heard);
    }

    // The place itself, or anything under it.
    static IHandler? Owner(string place) => handlers.FirstOrDefault(handler =>
        place == handler.Place || place.StartsWith(handler.Place + "/", StringComparison.OrdinalIgnoreCase));

    static string? introducedAs;

    /* Each of these places says what it takes, so Onsay has a way to use it in the log before it is first used, the same
       as the abilities do (desktop/abilities/). Once per name: the first time this computer connects, and again if it is
       renamed, but not on every reconnect, since by then the places are already in the log. again says it anyway, which
       is what this computer does now and then and when the person asks (Abilities/AbilityHost.cs).
       It goes from the place to this computer, which is the one direction that works: Onsay counts what a place says
       toward the place that said it. A record of what it takes, not something to carry out, so it crosses the bus as
       one and the abilities hear it too. */
    public static void Introduce(bool again = false)
    {
        var device = Link.DeviceDomain;
        if (device is null || (device == introducedAs && !again)) return;
        introducedAs = device;
        foreach (var handler in handlers) _ = Bus.Send("", handler.About, from: handler.Place, context: new JsonObject { ["intro"] = true }, seen: true);
    }

    // Started with the app, for the handlers that do something on their own, like a schedule coming due.
    public static void Start()
    {
        foreach (var handler in handlers) (handler as IRun)?.Start();
    }
}

// A handler that also runs on its own, not only when an event arrives.
interface IRun
{
    void Start();
}
