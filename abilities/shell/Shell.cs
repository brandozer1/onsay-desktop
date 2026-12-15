// Shell.cs - the shell ability: a PowerShell Onsay types into. Every event sent to PowerShell's own place on this computer,
// C:/Windows/System32/WindowsPowerShell/v1.0/powershell.exe, from the owner or Onsay, is run there as a command, one at
// a time and in order, and everything it prints goes back to the sender, in the step the command started, ending with
// the prompt as a terminal shows it, context.done true. A command still running after ProgressEvery sends what it has so
// far. When the shell starts, its first prompt goes to the computer itself with what this place takes beside it, so it is
// in the log as something that can be used before it ever is. The command itself is already an event on the bus, so it isn't recorded again here.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace Onsay.Abilities;

static class ShellAbility
{
    const int BatchSize = 1;
    static readonly TimeSpan ProgressEvery = TimeSpan.FromSeconds(20);
    static readonly string ShellProgram = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
    static readonly string ShellPlace = ShellProgram.Replace('\\', '/');
    static readonly string DoneMarker = $"<<onsay done {Guid.NewGuid():N}>>";   // printed after each command, then the prompt

    static readonly BlockingCollection<ReceivedEvent> commands = new();
    static readonly object printedLock = new();
    static readonly StringBuilder printed = new();
    static readonly AutoResetEvent commandDone = new(false);
    static string promptAfterCommand = "";
    static Process? shell;

    [STAThread]
    static void Main()
    {
        StartShell();
        Introduce(WaitForPrompt());
        Ability.OnEvent(received =>
        {
            if (received.Seen) return;   // what a shell printed is not a command to run
            if (string.Equals(received.To, ShellPlace, StringComparison.OrdinalIgnoreCase)) commands.Add(received);
        });
        new Thread(RunCommands) { IsBackground = true }.Start();
        Ability.RunUntilOnsayCloses(() => { try { shell?.Kill(); } catch (Exception) { } });
    }

    /* The first prompt, with what this place takes beside it, so the shell is in the log as something that can be used
       before it ever is. The prompt itself is the data, since that is what a shell answers with. */
    static void Introduce(string firstPrompt)
    {
        var about = new Dictionary<string, object?>
        {
            ["send"] = "A PowerShell command as the data, as plain text. Many lines are fine.",
            ["answers"] = $"Everything it printed, errors too, ending with the prompt as a terminal shows it, and context.done true. A command still going after {ProgressEvery.TotalSeconds:0} seconds sends what it has printed so far first.",
            ["one at a time"] = "Commands run in the order they arrive, in the one shell, so what one sets stays for the next: a folder it changed to, a variable, a module it loaded.",
            ["what it is for"] = "Anything on this computer Windows itself can do, so nothing here needs an ability of its own. Work something out once and keep it as a route (routes) rather than typing it again.",
        };
        Ability.Introduce(ShellPlace, firstPrompt, about);
    }

    static void StartShell()
    {
        shell = new Process
        {
            StartInfo = new ProcessStartInfo(ShellProgram, "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command -")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            },
            EnableRaisingEvents = true,
        };
        shell.OutputDataReceived += (_, written) => TakePrinted(written.Data);
        shell.ErrorDataReceived += (_, written) => TakePrinted(written.Data);
        shell.Exited += (_, _) => commandDone.Set();
        shell.Start();
        shell.BeginOutputReadLine();
        shell.BeginErrorReadLine();
        shell.StandardInput.WriteLine("[Console]::OutputEncoding = [Text.Encoding]::UTF8");
    }

    static void TakePrinted(string? line)
    {
        if (line is null) return;
        if (line.StartsWith(DoneMarker))
        {
            promptAfterCommand = line.Substring(DoneMarker.Length);
            commandDone.Set();
            return;
        }
        lock (printedLock) printed.Append(line).Append('\n');
    }

    static string TakeWhatWasPrinted()
    {
        lock (printedLock)
        {
            var text = printed.ToString();
            printed.Clear();
            return text;
        }
    }

    static string WaitForPrompt()
    {
        shell!.StandardInput.WriteLine($"\"{DoneMarker}$(prompt)\"");
        commandDone.WaitOne(ProgressEvery);
        return TakeWhatWasPrinted() + promptAfterCommand;
    }

    // Each command goes in as one line, so a command of many lines, or one that isn't finished, can't leave the shell
    // waiting for more. Dot sourced, so what it sets stays for the next one, and every stream is printed, errors too.
    static string AsOneLine(string command)
    {
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(command));
        return $"try {{ . ([scriptblock]::Create([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{encoded}')))) *>&1 | Out-String -Stream -Width 250 }} catch {{ $_ | Out-String -Stream -Width 250 }}; \"{DoneMarker}$(prompt)\"";
    }

    static void RunCommands()
    {
        foreach (var command in commands.GetConsumingEnumerable())
        {
            if (shell is null || shell.HasExited) StartShell();
            commandDone.Reset();
            TakeWhatWasPrinted();
            shell!.StandardInput.WriteLine(AsOneLine(command.Text));
            while (!commandDone.WaitOne(ProgressEvery))
            {
                var soFar = TakeWhatWasPrinted();
                if (soFar.Length > 0) Ability.Record(ShellPlace, command.From, soFar, BatchSize);
            }
            var ended = shell.HasExited ? "The shell ended.\n" : promptAfterCommand;
            Ability.Record(ShellPlace, command.From, TakeWhatWasPrinted() + ended, BatchSize, new Dictionary<string, object?> { ["done"] = true });
        }
    }
}
