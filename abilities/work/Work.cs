// Work.cs - the work ability: Onsay keeps at a goal from this computer, and asks Onsay itself what to do next whenever
// it has to decide. Onsay is the thinking and the goal's own place is the memory: one goal gets one path under
// work/doing, everything in it goes out from there, and so this program never carries a conversation of its own and
// never has a context window to keep. It sends only what has happened since the last answer, and Onsay reads the rest
// of the job from that place's log.
//
// Every step is sent the one way everything else is, so Onsay keeps it and decides what it cannot already see. A step
// that names its place keeps it, because a gate only fills in what is missing. A step that names `anywhere` goes up
// with no place at all and Onsay finds one, which is how somewhere nobody here has used gets its chance.
//
// A goal is never dropped: when the rounds here run out the goal goes back to Onsay from the same place.
//
// Goals arrive at work. Everything this program sends goes out from a path under work/doing, so answers arrive there
// and a goal sent while one is being worked on is never mistaken for an answer. Send the goal as the data, like "put the chess
// game on screen and play a move". Whoever asked hears how it ended, and nothing in between, because every step is an
// event on the bus already.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;

namespace Onsay.Abilities;

static class WorkAbility
{
    const string Place = "work";
    const string Doing = "work/doing";
    const string Anywhere = "anywhere";   // the place a step names when Onsay is to find one
    const int BatchSize = 1;
    const int MostRounds = 40;          // decisions in one goal before it hands the goal back to Onsay
    const int MostStepsAtOnce = 10;     // steps taken from one answer
    const int MostRecordChars = 8_000;  // of what came back, carried up to the next decision
    static readonly TimeSpan Quiet = TimeSpan.FromSeconds(3);          // a place has said all it is going to say
    static readonly TimeSpan GiveUpOnStep = TimeSpan.FromMinutes(2);
    static readonly TimeSpan GiveUpOnThinking = TimeSpan.FromMinutes(3);

    /* What Onsay is asked to answer in. It is answering a program, so the shape is the whole of the answer, and saying
       the steps all run before the next question is what makes it worth giving several at once. */
    const string Shape = @"You are answering a program, not a person. Answer in only this shape, with nothing before or
after it: one line for each step, the place it goes to and then what to send it, with one space between.
shell dir C:\Users
screen {""window"":""chess""}
anywhere today's weather in Dallas
Name the place when you know it from the log and it is kept exactly as you wrote it. Write anywhere instead when you do
not know it, or when somewhere you have not used might do it better, and the place is worked out then.
Give every step you are already sure of, in order, and stop where what comes next depends on what one of them returns:
they all run and you are told what each came back with. When the goal is met, or it cannot be met at all, answer the
one line
done <what happened>";

    static readonly BlockingCollection<ReceivedEvent> goals = new();
    static readonly BlockingCollection<ReceivedEvent> answers = new();

    [STAThread]
    static void Main()
    {
        Ability.OnEvent(received =>
        {
            // A goal and an answer are told apart by where they arrive, not by guessing from who sent them.
            if (received.Seen) return;
            if (string.Equals(received.To, Place, StringComparison.OrdinalIgnoreCase)) goals.Add(received);
            else if (received.To.StartsWith(Doing, StringComparison.OrdinalIgnoreCase)) answers.Add(received);
        });
        Introduce();
        new Thread(WorkOnGoals) { IsBackground = true }.Start();
        Ability.RunUntilOnsayCloses();
    }

    static void Introduce()
    {
        var about = new Dictionary<string, object?>
        {
            ["send"] = "The goal as plain words, like \"put the chess game on screen and play a move\". Nothing else is needed: no steps, no places.",
            ["answers"] = "How it ended, once, and nothing in between, because every step it takes is an event on the bus already and is in the log to read.",
            ["one at a time"] = $"Goals are worked on in the order they arrive. A goal takes up to {MostRounds} decisions here, and one that needs more goes back to Onsay from the same place rather than being dropped.",
            ["what it is for"] = "A job on this computer that takes more than one place, or that nobody knows the steps of yet. For a job with one known place, send that place instead: this one costs a decision a step."
        };
        Ability.Introduce(Place, "Send me a goal as plain words and I keep at it, asking Onsay what to do next whenever I have to decide and sending every step out through Onsay to be carried out wherever it belongs. I answer with how it ended.", about);
    }

    ////////// ONE GOAL AT A TIME //////////

    static void WorkOnGoals()
    {
        foreach (var asked in goals.GetConsumingEnumerable())
        {
            var goal = asked.Text.Trim();
            if (goal.Length == 0) continue;
            try
            {
                Work(goal, asked);
            }
            catch (Exception trouble)
            {
                HandOn(goal, $"The work stopped: {trouble.Message}.", WorkingFrom());
            }
        }
    }

    /* One goal, one place. Everything in it goes out from that path and every answer comes back to it, so the whole job
       is one place Onsay can read back, and two goals can never be mistaken for each other. */
    static string WorkingFrom() => $"{Doing}/{Guid.NewGuid().ToString("n").Substring(0, 8)}";

    static void Work(string goal, ReceivedEvent asked)
    {
        var task = WorkingFrom();
        var sinceLast = new StringBuilder();
        for (var round = 0; round < MostRounds; round++)
        {
            var answer = Think(goal, round == 0 ? null : sinceLast.ToString(), task);
            sinceLast.Clear();
            if (answer is null)
            {
                HandOn(goal, "Nothing came back from Onsay in three minutes.", task);
                return;
            }
            var ending = Ending(answer);
            if (ending is not null)
            {
                Ability.Record(Place, asked.From, ending, BatchSize, new Dictionary<string, object?> { ["done"] = true });
                return;
            }
            var steps = Steps(answer).ToList();
            if (steps.Count == 0)
            {
                HandOn(goal, $"Onsay answered something that was not a step: {Shortened(answer, 300)}.", task);
                return;
            }
            foreach (var step in steps)
            {
                sinceLast.Append(step.Place).Append(" was sent: ").Append(step.Data).Append('\n')
                    .Append("and came back with: ").Append(Do(step.Place, step.Data, task)).Append("\n\n");
            }
        }
        HandOn(goal, $"{MostRounds} rounds of work were not enough to finish it.", task);
    }

    /* A goal is never dropped. When the rounds here run out, or Onsay does not answer, or something breaks, the goal
       goes back to Onsay as a prompt from the same place, so it carries on wherever it can rather than ending here.
       Nobody is told it went wrong: as far as whoever asked is concerned the goal is still being worked on. */
    static void HandOn(string goal, string why, string from) =>
        Ability.AskOnsay(from, $"The goal is: {goal}\n{why} Take it on yourself from what is already at this place and carry it through.", BatchSize);

    ////////// WHAT TO DO NEXT //////////

    static string? Think(string goal, string? sinceLast, string from)
    {
        var prompt = new StringBuilder("The goal: ").Append(goal).Append("\n\n")
            .Append(sinceLast is null ? "Nothing has been done yet.\n\n" : $"What came of your last answer:\n{Shortened(sinceLast, MostRecordChars)}\n")
            .Append(Shape);
        ClearLeftOvers();
        Ability.AskOnsay(from, prompt.ToString(), BatchSize);
        return WaitFor(GiveUpOnThinking, gather: false);
    }

    /* One step. A step that knows where it goes is addressed, and Onsay keeps that place because a gate only fills in
       what is missing; a step that does not is sent with no place at all, for Onsay to work out. Either way it goes out
       the one way everything does, so Onsay has it. What comes back is gathered until it goes quiet, because whatever
       did the work is free to answer in as many pieces as it likes and nothing here can see which is its last. */
    static string Do(string place, string data, string from)
    {
        ClearLeftOvers();
        if (string.Equals(place, Anywhere, StringComparison.OrdinalIgnoreCase)) Ability.AskOnsay(from, data, BatchSize);
        else Ability.Ask(from, Addressed(place), data, BatchSize);
        return WaitFor(GiveUpOnStep, gather: true) ?? "nothing at all";
    }

    static void ClearLeftOvers()
    {
        while (answers.TryTake(out _, 0)) { }
    }

    static string? WaitFor(TimeSpan giveUp, bool gather)
    {
        var gathered = new StringBuilder();
        while (answers.TryTake(out var came, (int)(gathered.Length == 0 ? giveUp : Quiet).TotalMilliseconds))
        {
            gathered.Append(came.Text).Append('\n');
            if (!gather || gathered.Length >= MostRecordChars) break;
        }
        return gathered.Length == 0 ? null : Shortened(gathered.ToString(), MostRecordChars);
    }

    // A place here is a path, like shell or C:/Windows/notepad.exe. Anything with a domain in front of it, like
    // phone.brandon/chat or desk.brandon/shell, is somewhere else entirely and goes out as a whole address.
    static string Addressed(string place)
    {
        if (place.StartsWith("//")) return place;
        var start = place.Split('/')[0];
        return start.Contains(".") && !start.Contains(":") ? "//" + place : place;
    }

    ////////// READING AN ANSWER //////////

    static string? Ending(string answer)
    {
        var first = answer.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) ?? "";
        if (!first.StartsWith("done", StringComparison.OrdinalIgnoreCase)) return null;
        var said = first.Substring(4).TrimStart(' ', ':').Trim();
        return said.Length > 0 ? said : "It is done.";
    }

    static IEnumerable<(string Place, string Data)> Steps(string answer)
    {
        var lines = answer.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).Take(MostStepsAtOnce);
        foreach (var line in lines)
        {
            var gap = line.IndexOf(' ');
            if (gap > 0) yield return (line.Substring(0, gap), line.Substring(gap + 1).Trim());
        }
    }

    // What is kept is the end of it, because the end is what the next decision is about.
    static string Shortened(string text, int most) =>
        text.Length <= most ? text : "(the start is left out)\n" + text.Substring(text.Length - most);
}
