// Programs.cs - the programs ability: every program started on this computer, from the program that started it to the new
// one, with the exact command line it was given as the data. When one ends, an event goes back from it to the program
// that started it, with its exit code. From Windows' kernel tracing, so nothing is missed, even a program that runs for
// a moment, and it needs admin.
using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Microsoft.Diagnostics.Tracing.Session;

namespace Onsay.Abilities;

static class ProgramsAbility
{
    const int BatchSize = 20;
    const string Place = "programs";
    // Windows 8 and later let a kernel trace have a name of its own; Windows 7 has only the one, shared with anything else.
    static readonly string SessionName = Environment.OSVersion.Version >= new Version(6, 2) ? "Onsay programs ability" : KernelTraceEventParser.KernelSessionName;
    static readonly Dictionary<int, string> programPaths = new();   // process id -> its program, for the ones already ended

    static void Main()
    {
        var session = new TraceEventSession(SessionName) { StopOnDispose = true };
        session.EnableKernelProvider(KernelTraceEventParser.Keywords.Process);
        session.Source.Kernel.ProcessDCStart += Remember;
        session.Source.Kernel.ProcessStart += RecordStart;
        session.Source.Kernel.ProcessStop += RecordStop;
        new Thread(() => session.Source.Process()) { IsBackground = true }.Start();
        Introduce();
        Ability.RunUntilOnsayCloses(session.Dispose);
    }

    /* Nothing is sent here: this one only watches, so its introduction says what the log it fills looks like and where
       to go to start a program instead. Without it whatever reads the log has program paths and no idea what they mean. */
    static void Introduce()
    {
        var about = new Dictionary<string, object?>
        {
            ["send"] = "Nothing. To start a program, send the command to this computer's PowerShell place, or keep it as a route (routes).",
            ["recorded the same way"] = "Every program that starts is written down from the program that started it to the new one, like C:/Windows/explorer.exe -> C:/Windows/notepad.exe, with the exact command line it was given as the data and context.change \"started\". When it ends, one goes back the other way with context.change \"ended\" and its exit code.",
            ["what it is for"] = "Reading it tells you what the person has open, what they just opened, and how long they stayed in it, without looking at the screen.",
        };
        Ability.Introduce(Place, "Every program started and ended on this computer, with the command line it was given. It only watches: send it nothing.", about);
    }

    // The programs already running when it starts, so their children have a from.
    static void Remember(ProcessTraceData started) => PathOf(started.ProcessID, started.ImageFileName);

    static void RecordStart(ProcessTraceData started)
    {
        var programPath = PathOf(started.ProcessID, started.ImageFileName);
        var context = new Dictionary<string, object?> { ["change"] = "started", ["processId"] = started.ProcessID, ["parentProcessId"] = started.ParentID };
        Ability.Record(PathOf(started.ParentID, null), programPath, started.CommandLine, BatchSize, context);
    }

    static void RecordStop(ProcessTraceData ended)
    {
        string programPath;
        lock (programPaths)
        {
            programPath = programPaths.TryGetValue(ended.ProcessID, out var known) ? known : ended.ImageFileName;
            programPaths.Remove(ended.ProcessID);
        }
        var context = new Dictionary<string, object?> { ["change"] = "ended", ["exitCode"] = ended.ExitStatus, ["processId"] = ended.ProcessID };
        Ability.Record(programPath, PathOf(ended.ParentID, null), null, BatchSize, context);
    }

    // Its full path while it runs, kept for when it no longer does; the trace's short name, or "unknown program", if not.
    static string PathOf(int processId, string? shortName)
    {
        lock (programPaths)
        {
            if (programPaths.TryGetValue(processId, out var known)) return known;
            var programPath = Ability.ProgramPath(processId) ?? (string.IsNullOrEmpty(shortName) ? null : shortName);
            if (programPath is null) return "unknown program";
            return programPaths[processId] = programPath;
        }
    }
}
