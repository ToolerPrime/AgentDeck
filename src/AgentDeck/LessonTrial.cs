using System.Collections.Concurrent;

namespace AgentDeck;

internal enum LessonVerdict { Waiting, Helped, Unproven, Hurt }

/// <summary>A lesson an agent wrote that is not in a field guide yet. File is the guide it joins if the user keeps it.</summary>
internal sealed record Lesson(string Text, string File, DateTimeOffset At, LessonVerdict Verdict = LessonVerdict.Waiting, string Note = "");

/// <summary>Runs Arena tasks with and without one lesson on the same model. The idea is from Google's Harness² paper (arXiv 2610.14224):
/// a change to an agent's instructions is judged by runs, not by the agent that wrote it. The result is advice: on a 4B model "never use JSON" won,
/// because shorter answers broke fewer plans, so no lesson joins a guide until the user keeps it.</summary>
internal static class LessonTrial
{
    public const string StoreKey = "lesson-trials";
    // Any extra line changes a small model's answers: "The company colour is green." took planning from 4 to 10 of 20 on a 4B model.
    // So the run without the lesson carries a line that teaches nothing, and only what the lesson says can make a difference.
    private static readonly string[] Fillers = ["- The company colour is green.", "- The office is closed on public holidays.", "- The meeting room is on the second floor."];
    private const string Without = "without lesson", With = "with lesson";

    // shortcut: only JSON, tool choice and planning are measured, so a lesson about anything else ends Unproven; add fixtures to measure more.
    public static async Task<(LessonVerdict Verdict, string Note)> RunAsync(string lesson, Func<string, CancellationToken, Task<string>> ask, CancellationToken ct, int trials = 2)
    {
        var prompts = new ConcurrentDictionary<string, string>();
        Exception? broken = null;
        ArenaContender Entrant(string name, Func<string, string> line) => new(name, "text-only", "local", "this PC", async (_, ws, c) =>
        {
            if (broken is not null) throw broken;
            try { return new ArenaReply(await ask("Field guide (lessons agents learned; follow them):\n" + line(prompts[ws]) + "\n\n" + prompts[ws], c)); }
            catch (Exception ex) { broken = ex; throw; }
        });
        var (plain, taught) = (Entrant(Without, task => Fillers[task.Length % Fillers.Length]), Entrant(With, _ => lesson));
        var results = new List<ArenaTrialResult>();
        foreach (var fixture in Arena.LessonFixtures.Select(f => f with { Begin = ws => { var t = f.Begin(ws); prompts[ws] = t.Prompt; return t; } }))
            foreach (var entrant in new[] { plain, taught })
            {
                results.AddRange(await Arena.RunAsync(entrant, [fixture], trials, ct));
                // Arena scores a crash as a failed answer. Here a stopped model must never count against, or for, the lesson.
                if (broken is not null) throw new InvalidOperationException("The local model stopped answering: " + broken.Message, broken);
            }
        return Judge(results, plain.Key, taught.Key);
    }

    /// <summary>Arena's own promotion rule per kind of task: a clear loss anywhere outweighs a win elsewhere.</summary>
    internal static (LessonVerdict Verdict, string Note) Judge(IReadOnlyCollection<ArenaTrialResult> results, string without, string with)
    {
        var kinds = results.Select(r => r.Capability).Distinct().ToArray();
        string Score(string kind)
        {
            int Wins(string key) => results.Count(r => r.Capability == kind && r.ContenderKey == key && r.Outcome == ArenaOutcome.Success);
            return $"{kind} {Wins(without)} to {Wins(with)} of {results.Count(r => r.Capability == kind && r.ContenderKey == with)}";
        }
        var note = "Right answers without and with it: " + string.Join(", ", kinds.Select(Score)) + ".";
        if (kinds.Any(k => Arena.Calibrate(results, k, with, without, candidateIsLive: true).Action == ArenaAction.Rollback)) return (LessonVerdict.Hurt, note);
        if (kinds.Any(k => Arena.Calibrate(results, k, with, without).Action == ArenaAction.Promote)) return (LessonVerdict.Helped, note);
        return (LessonVerdict.Unproven, note);
    }
}
