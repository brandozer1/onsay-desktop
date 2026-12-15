// Door.cs - the way in for programs Onsay did not start. An ability in abilities/ is a program Onsay runs and talks to
// down a pipe; a program through this door is one somebody else wrote, in any language, anywhere on the disk, started
// by anything. Both are the same thing to the bus: a route that owns a path and hears everything crossing.
//
// It is the one place events come in and go out, the way a web API has one. Nothing else on this computer ever talks to
// Onsay, so nothing else ever needs a key, an account or any knowledge of Onsay: the app holds the device key and the
// program holds nothing. A program does three things.
//
//   1. Connect to the port and send one line: {"secret":"...","take":"notes"}. It now owns laptop.<handle>/notes and
//      everything under it. Leave take out to send without owning anything.
//   2. Read lines. Everything crossing this computer arrives, one event per line, because the bus is a broadcast.
//      Carry out the ones addressed to your path without "seen"; read the rest to learn.
//   3. Write lines, in the same shape an ability writes (abilities/Ability.cs): {"from":"notes","to":"keyboard",
//      "data":"hi"} to act, with "ask":true to ask another place to do something, or context alone with no to and no
//      data to ask Onsay itself. They go up to Onsay to be kept.
//
// Where the door is, and the secret for it, are in door.json in Onsay's folder, which only this Windows user can read.
// The port is on 127.0.0.1 only: nothing off this computer can reach it, and anything on it has to read that file
// first.
//
// 1. Start()        opens the door, writes door.json, and puts itself on the bus
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Onsay.Hosting;

namespace Onsay.Desktop;

static class Door
{
    const int WantedPort = 7369;   // the one it asks for; door.json says the one it got
    static readonly List<Caller> callers = new();
    static readonly object callersLock = new();
    static string secret = "";

    // One program on the other side of the door.
    sealed class Caller
    {
        public Caller(string took, StreamWriter writing) => (Took, Writing) = (took, writing);
        public string Took { get; }
        public StreamWriter Writing { get; }
    }

    ////////// 1. OPENING IT //////////

    // 1.
    public static void Start()
    {
        TcpListener listener;
        try
        {
            listener = Listening(WantedPort);
        }
        catch (SocketException)
        {
            listener = Listening(0);   // something else has that port, so any free one will do
        }
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var random = new byte[32];
        using (var randomness = RandomNumberGenerator.Create()) randomness.GetBytes(random);
        secret = Convert.ToBase64String(random);
        try
        {
            Directory.CreateDirectory(Settings.Folder);
            File.WriteAllText(Path.Combine(Settings.Folder, "door.json"),
                new JsonObject { ["port"] = port, ["secret"] = secret }.ToJsonString(), new UTF8Encoding(false));
        }
        catch (Exception error)
        {
            Log.Write($"The door opened on {port} but where it is couldn't be written down: {error.Message}");
        }
        Bus.Watch(Hear);
        Log.Write($"The door is open on 127.0.0.1:{port}");
        new Thread(() => Accept(listener)) { IsBackground = true, Name = "Onsay door" }.Start();
    }

    static TcpListener Listening(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        return listener;
    }

    static void Accept(TcpListener listener)
    {
        while (true)
        {
            try
            {
                var caller = listener.AcceptTcpClient();
                new Thread(() => Talk(caller)) { IsBackground = true, Name = "Onsay door caller" }.Start();
            }
            catch (Exception error)
            {
                Log.Write($"The door stopped taking callers: {error.Message}");
                return;
            }
        }
    }

    ////////// WHAT CROSSES //////////

    /* A route on the bus like any other: every program through the door is handed every event, and each takes the ones
       for its own path. A write that fails means that program has gone, and the bus carries on without it. */
    static Task Hear(Heard heard)
    {
        var line = AbilityHost.AsLine(heard);
        List<Caller> hearing;
        lock (callersLock) hearing = new List<Caller>(callers);
        foreach (var caller in hearing)
        {
            try
            {
                lock (caller.Writing) caller.Writing.WriteLine(line);
            }
            catch (Exception) { Forget(caller); }
        }
        return Task.CompletedTask;
    }

    // One program, from its first line to the moment it goes away.
    static void Talk(TcpClient connection)
    {
        Caller? caller = null;
        try
        {
            using (connection)
            {
                connection.NoDelay = true;
                var stream = connection.GetStream();
                var reading = new StreamReader(stream, new UTF8Encoding(false));
                var writing = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
                if (reading.ReadLine() is not { } hello || Opened(hello) is not { } took)
                {
                    writing.WriteLine(new JsonObject { ["refused"] = "The first line is {\"secret\":\"...\",\"take\":\"a path\"}, with the secret from door.json in Onsay's folder." }.ToJsonString());
                    return;
                }
                caller = new Caller(took, writing);
                lock (callersLock) callers.Add(caller);
                Log.Write(took.Length == 0 ? "A program came through the door to send" : $"A program came through the door and took {took}");
                writing.WriteLine(new JsonObject { ["took"] = took, ["device"] = Link.DeviceDomain }.ToJsonString());
                while (reading.ReadLine() is { } line)
                {
                    if (line.Trim().Length > 0) AbilityHost.QueueEvent($"door {took}", line);
                }
            }
        }
        catch (Exception) { }
        finally
        {
            if (caller is not null) Forget(caller);
        }
    }

    // The path it took, or nothing when the secret is wrong, which is the only thing checked: being on this computer,
    // as this Windows user, is what the file's own permissions already prove.
    static string? Opened(string hello)
    {
        try
        {
            if (JsonNode.Parse(hello) is not JsonObject said) return null;
            if ($"{said["secret"]}" != secret || secret.Length == 0) return null;
            return $"{said["take"] ?? ""}".Replace('\\', '/').Trim('/');
        }
        catch (Exception) { return null; }
    }

    static void Forget(Caller caller)
    {
        lock (callersLock) callers.Remove(caller);
    }
}
