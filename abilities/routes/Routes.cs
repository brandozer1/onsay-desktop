// Routes.cs - the routes ability: Onsay writes a small program once and it becomes a place on this computer that can be
// called for ever after. This is how Onsay stops doing the same work twice. Thinking costs money every time; a route
// runs for nothing on the person's own computer, so anything worked out once belongs here.
//
// Send to routes:
//   {"save":"name","about":"what it does","code":"...","language":"powershell"}   keeps it, and the place routes/name
//                                                                                 goes into the log so it can be used
//   {"list":true}        every route kept here, with what each one is for
//   {"show":"name"}      its code back
//   {"forget":"name"}    removes it
// Send to routes/name, with anything as the data, to run it: the data arrives on its standard input, and whatever it
// prints comes back to whoever asked, in the step the call started. Saving one is written down in the same shape as
// saving it, so the log of this place is a list of what Onsay has built itself.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace Onsay.Abilities;

static class RoutesAbility
{
    const string Place = "routes";
    const int BatchSize = 1;
    const int MaxPrintedChars = 20_000;
    static readonly TimeSpan GiveUpAfter = TimeSpan.FromMinutes(2);
    static readonly string Folder = Path.Combine(
        Environment.GetEnvironmentVariable("ONSAY_DATA") is { Length: > 0 } data ? data : Path.GetTempPath(), "routes");

    // What a route can be written in, and how each one is run. A new language is a line here.
    static readonly Dictionary<string, (string Extension, string Program, string Arguments)> languages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["powershell"] = (".ps1", Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"), "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{0}\""),
        ["node"] = (".js", "node.exe", "\"{0}\""),
        ["python"] = (".py", "python.exe", "\"{0}\""),
        ["cmd"] = (".cmd", Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c \"{0}\""),
    };

    [STAThread]
    static void Main()
    {
        Directory.CreateDirectory(Folder);
        Ability.OnEvent(Act);
        Introduce();
        Ability.RunUntilOnsayCloses();
    }

    ////////// WHAT IS KEPT //////////

    static string? FileFor(string name)
    {
        if (name.Length == 0 || name.Length > 60 || !name.All(letter => char.IsLetterOrDigit(letter) || letter is '-' or '_')) return null;
        // What it is for sits beside it as name.about, which is not the route itself.
        return Directory.EnumerateFiles(Folder, name + ".*")
            .FirstOrDefault(file => !file.EndsWith(".about", StringComparison.OrdinalIgnoreCase));
    }

    static string AboutFile(string name) => Path.Combine(Folder, name + ".about");

    static List<(string Name, string About)> Kept() => Directory.EnumerateFiles(Folder)
        .Where(file => !file.EndsWith(".about", StringComparison.OrdinalIgnoreCase))
        .Select(file => (Path.GetFileNameWithoutExtension(file), About(Path.GetFileNameWithoutExtension(file))))
        .OrderBy(route => route.Item1)
        .ToList();

    static string About(string name)
    {
        try { return File.ReadAllText(AboutFile(name)); } catch (Exception) { return ""; }
    }

    /* The routes place itself, then every route already kept, each as its own place, so a route Onsay wrote last week
       is in the log as something it can call before it needs it. */
    static void Introduce()
    {
        var about = new Dictionary<string, object?>
        {
            ["send one of"] = new Dictionary<string, object?>
            {
                ["save"] = "{\"save\":\"name\",\"about\":\"what it does\",\"code\":\"...\",\"language\":\"powershell\"} and it becomes the place routes/name.",
                ["list"] = "{\"list\":true}",
                ["show"] = "{\"show\":\"name\"}",
                ["forget"] = "{\"forget\":\"name\"}",
                ["run one"] = "Send to routes/name. Whatever the data is arrives on the route's standard input, and what it prints comes back.",
            },
            ["languages"] = string.Join(", ", languages.Keys),
            ["what it is for"] = "Work out something once, keep it here, and call it after that. A route runs on this computer for nothing, so building the thing that does the job beats doing the job by hand twice.",
        };
        Ability.Introduce(Place, "Programs Onsay writes and keeps on this computer, each one a place it can call. Save one, then send to routes/name to run it.", about);
        foreach (var (name, says) in Kept()) Ability.Introduce($"{Place}/{name}", says);
    }

    ////////// RUNNING AND KEEPING //////////

    static void Act(ReceivedEvent received)
    {
        if (received.Seen) return;   // what a route printed is not a request to run it again
        var place = received.To;
        try
        {
            if (string.Equals(place, Place, StringComparison.OrdinalIgnoreCase)) Answer(received, Manage(received.Text.Trim()));
            else if (place.StartsWith(Place + "/", StringComparison.OrdinalIgnoreCase)) Answer(received, Run(place.Substring(Place.Length + 1), received.Text));
        }
        catch (Exception error)
        {
            Answer(received, $"That didn't work: {error.Message}");
        }
    }

    static void Answer(ReceivedEvent received, string answer) => Ability.Record(received.To, received.From,
        answer.Length > MaxPrintedChars ? answer.Substring(0, MaxPrintedChars) + "\n(cut here: it printed more)" : answer,
        BatchSize, new Dictionary<string, object?> { ["done"] = true });

    static string Manage(string asked)
    {
        if (!asked.StartsWith("{")) return "Send {\"save\":\"name\",\"about\":\"...\",\"code\":\"...\"}, {\"list\":true}, {\"show\":\"name\"} or {\"forget\":\"name\"}.";
        var fields = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(asked) as Dictionary<string, object> ?? new Dictionary<string, object>();

        if (fields.TryGetValue("list", out _))
        {
            var kept = Kept();
            return kept.Count == 0
                ? "Nothing is kept here yet. Save one and it becomes a place."
                : string.Join("\n", kept.Select(route => $"routes/{route.Name}  {route.About}"));
        }
        if (fields.TryGetValue("show", out var showing))
        {
            var name = $"{showing}";
            if (FileFor(name) is not { } file) return $"There is no route called {name}.";
            return $"routes/{name} ({About(name)})\n\n{File.ReadAllText(file)}";
        }
        if (fields.TryGetValue("forget", out var forgetting))
        {
            var name = $"{forgetting}";
            if (FileFor(name) is not { } file) return $"There is no route called {name}.";
            File.Delete(file);
            if (File.Exists(AboutFile(name))) File.Delete(AboutFile(name));
            return $"routes/{name} is gone.";
        }
        if (!fields.TryGetValue("save", out var saving)) return "Send {\"save\":\"name\",\"about\":\"...\",\"code\":\"...\"}, {\"list\":true}, {\"show\":\"name\"} or {\"forget\":\"name\"}.";

        var saveName = $"{saving}";
        if (saveName.Length == 0 || saveName.Length > 60 || !saveName.All(letter => char.IsLetterOrDigit(letter) || letter is '-' or '_'))
            return "A route's name is letters, digits, dashes and underscores, and nothing else.";
        if (!fields.TryGetValue("code", out var code) || $"{code}".Length == 0) return "That needs the code to keep.";
        var language = fields.TryGetValue("language", out var named) ? $"{named}" : "powershell";
        if (!languages.TryGetValue(language, out var how)) return $"It can be written in {string.Join(", ", languages.Keys)}.";
        var says = fields.TryGetValue("about", out var about) ? $"{about}" : "";

        if (FileFor(saveName) is { } existing) File.Delete(existing);   // saving again replaces it
        File.WriteAllText(Path.Combine(Folder, saveName + how.Extension), $"{code}", new UTF8Encoding(false));
        File.WriteAllText(AboutFile(saveName), says, new UTF8Encoding(false));
        // The new place says what it is, so Onsay can call it later without being told again.
        Ability.Introduce($"{Place}/{saveName}", says);
        return $"Kept. Send to routes/{saveName} to run it.";
    }

    static string Run(string name, string data)
    {
        if (FileFor(name) is not { } file) return $"There is no route called {name}. Send {{\"list\":true}} to routes to see what is kept.";
        var how = languages.Values.FirstOrDefault(language => file.EndsWith(language.Extension, StringComparison.OrdinalIgnoreCase));
        if (how.Program is null) return $"routes/{name} is written in something this computer can't run.";
        var running = new Process
        {
            StartInfo = new ProcessStartInfo(how.Program, string.Format(how.Arguments, file))
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            },
        };
        var printed = new StringBuilder();
        running.OutputDataReceived += (_, line) => { if (line.Data is not null) lock (printed) printed.Append(line.Data).Append('\n'); };
        running.ErrorDataReceived += (_, line) => { if (line.Data is not null) lock (printed) printed.Append(line.Data).Append('\n'); };
        running.Start();
        running.BeginOutputReadLine();
        running.BeginErrorReadLine();
        try
        {
            running.StandardInput.Write(data);
            running.StandardInput.Close();
        }
        catch (IOException) { }   // a route that reads nothing closes its input first
        if (!running.WaitForExit((int)GiveUpAfter.TotalMilliseconds))
        {
            try { running.Kill(); } catch (Exception) { }
            lock (printed) return printed.ToString() + $"\nroutes/{name} was still going after {GiveUpAfter.TotalMinutes} minutes and was stopped.";
        }
        running.WaitForExit();   // lets the last of what it printed arrive
        lock (printed) return printed.Length == 0 ? $"routes/{name} ran and printed nothing." : printed.ToString();
    }
}
