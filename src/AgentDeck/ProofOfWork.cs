using System.IO;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;

namespace AgentDeck;

/// <summary>What AgentDeck itself saw of a finished piece of work. SendBack: the answer owes something it did not deliver.</summary>
internal sealed record Proof(bool Checked, string Text, bool SendBack = false)
{
    [JsonIgnore] public string Label => (Checked ? "Checked: " : "Not proven: ") + Text;
}

/// <summary>Changed: the files changed this turn in a copy of the project, or null when the work was not done in one. CheckExit: the project check's exit code, null when it did not run.</summary>
internal sealed record WorkDone(TaskNeeds Needs, string Answer, WorkspaceSession? Session = null, string[]? Changed = null, int? CheckExit = null, string? Check = null);

/// <summary>Judges work from facts AgentDeck observed, never from the model's own word. First matching rule wins. Any doubt is "Not proven" or no label, never "Checked".</summary>
internal static partial class ProofOfWork
{
    // shortcut: English only, upgrade when answers in other languages need catching. Only the first line: a drafted "I sent" email is not a claim.
    [GeneratedRegex(@"^\W*(?:(?:all\s+)?done\b|i(?:['’]ve|\s+have)?\s+(?:saved|changed|sent|created|updated|added|fixed|wrote|written|downloaded)\b)", RegexOptions.IgnoreCase)]
    private static partial Regex Claim();
    [GeneratedRegex(@"^\W*(?:all\s+)?done\b", RegexOptions.IgnoreCase)]
    private static partial Regex BareDone();
    internal static bool Claims(string answer) => Claim().IsMatch(answer.Trim().Split('\n')[0]);

    private static readonly string[] Clicks = ["browser_click", "browser_type", "browser_run_js", "computer_action", "computer_workflow"];

    public static Task<Proof?> CheckAsync(WorkDone work, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Off the window's thread: saved files are hashed again.
        return Task.Run(() =>
        {
            try { return Check(work); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            { return new Proof(false, "AgentDeck could not check this"); }
        }, ct);
    }

    private static Proof? Check(WorkDone work)
    {
        var (needs, answer, session, changed, exit, check) = work;
        if (answer.Contains("```question", StringComparison.Ordinal) || answer.TrimEnd().EndsWith('?')) return null;
        var claims = Claims(answer);
        if (changed is not null)
        {
            if (changed.Length == 0) return claims ? new(false, "no file was saved", session is not { Unrepeatable: true }) : null;
            var files = $"{Count(changed.Length, "file")} changed";
            if (exit is null) return new(false, $"{files}, nothing tested them");
            if (exit == -1) return new(false, $"{files}, the project check ran out of time");
            if (exit != 0) return new(false, $"{files}, the project check failed", true);
            var command = check?.Replace('\\', '/') ?? "";
            var own = changed.Where(f => WorkerSandbox.IsBuildDefinition(f) || f.Contains("test", StringComparison.OrdinalIgnoreCase) || f.Contains("spec", StringComparison.OrdinalIgnoreCase)
                || command.Contains(Path.GetFileName(f), StringComparison.OrdinalIgnoreCase)).Take(3).ToArray();
            return new(true, $"{files}, project check passed" + (own.Length > 0 ? $" (the change also edits the check's own files: {string.Join(", ", own)})" : ""));
        }
        if (session is null) return null;
        var actions = session.Actions;
        var acted = actions.Any(u => u.Ok > 0);
        if (session.Declined) return new(false, "an action was refused");
        if (!session.Downloads.All(ArtifactLedger.StillValid)) return new(false, "a saved file has changed or cannot be read since it was saved");
        // An answer that owns up is not sent back: only one that claims it worked.
        if (session.DownloadMissing) return new(false, "no verified file was saved", claims);
        if (session.DocumentMissing) return new(false, "the document was not saved", claims);
        var picture = needs is { ImageGeneration: true, ExecutionRequired: true };
        if (picture && !session.ImageAttached && !(needs.VideoGeneration && session.VideoAttached)) return new(false, "no picture was attached", claims);
        // "Done" after opening or reading is all a browse or look-up task asks for. "I've sent it" claims more.
        var looked = !WorkspaceSession.ChangesState(needs) && needs is { Download: false, Connector: false, Communications: false, Document: false } && (needs.Browser || needs.Files || needs.Brain)
            && BareDone().IsMatch(answer.Trim()) && session.Ran.Any(u => u.Ok > 0 && (u.Tool == "browser_open" || DeckTools.IsReadOnly(u.Tool)));
        if (needs is { Tools: true, ExecutionRequired: true } && claims && !acted && !looked)
            return session.OwnCalls > 0 ? new(false, "it used tools of its own that AgentDeck cannot check") : new(false, "nothing was changed", true);
        // A file, document or picture AgentDeck has in hand stays proven however many clicks or misses came first, when nothing else was asked for.
        if (needs is { Terminal: false, Edits: false, Connector: false, Communications: false })
        {
            if (needs.Download && session.Downloads.Length > 0) return new(true, $"saved {Count(session.Downloads.Length, "download")}");
            if (needs.Document && session.Ran.Any(u => u.Tool == "document_create" && u.Ok > 0)) return new(true, "wrote 1 document");
            if (picture && session.ImageAttached) return new(true, "made 1 picture");
        }
        if (session.LastInputUnchanged) return new(false, "the last click or key changed nothing on screen");
        if (session.LastCommandFailed) return new(false, "the last command failed");
        if (actions.Any(u => u.Ok == 0 && u.Failed > 0)) return new(false, "an action failed");
        if (actions.Any(u => u.Ok > 0 && Clicks.Contains(u.Tool))) return new(false, "AgentDeck cannot tell what the clicks did");
        if (!acted) return null;
        return session.OwnChanged ? new(false, "it also used tools of its own that AgentDeck cannot check") : new(true, Did(session.Ran, actions));
    }

    private static string Count(int n, string one) => $"{n} {one}{(n == 1 ? "" : "s")}";

    private static string Did(ToolUse[] ran, ToolUse[] actions)
    {
        var parts = ran.Where(u => u.Tool == "browser_open").Concat(actions).Where(u => u.Ok > 0)
            .GroupBy(u => u.Tool switch
            {
                "terminal_run" => ("ran", "command"), "browser_open" => ("opened", "page"), "document_create" => ("wrote", "document"), "image_generate" => ("made", "picture"),
                "download_file" or "nexus_download" or "release_download" or "browser_download" => ("saved", "download"), _ => ("did", "action")
            }, u => u.Ok)
            .Select(g => $"{g.Key.Item1} {Count(g.Sum(), g.Key.Item2)}");
        return string.Join(", ", parts);
    }

    /// <summary>Work goes back only when every call in it is known to be a read or a file write inside the project. Anything else, refused or unknown, rules it out.</summary>
    internal static bool MaySendBackCopy(WorkspaceSession session) =>
        !session.SentBack && !session.Unrepeatable && !session.Declined && session.DesktopInputs == 0
        && session.Needs is { Connector: false, Communications: false, Desktop: false };
    internal static bool MaySendBack(WorkspaceSession session, Agent agent) =>
        agent is Agent.Codex or Agent.Claude or Agent.Ollama or Agent.Hermes or Agent.Ultron && MaySendBackCopy(session);

    /// <summary>A hash of each file, "gone" for a deleted one. Null when any cannot be read.</summary>
    internal static Dictionary<string, string>? Snapshot(string root, IEnumerable<string> files)
    {
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var file in files)
            {
                var path = Path.Combine(root, file);
                if (!File.Exists(path)) { hashes[file] = "gone"; continue; }
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                hashes[file] = Convert.ToHexString(SHA256.HashData(stream));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        return hashes;
    }

    /// <summary>The files that differ from the snapshot taken before this turn. Null when that cannot be told.</summary>
    internal static string[]? ChangedSince(Dictionary<string, string>? before, string root, string[] after) =>
        before is null || Snapshot(root, after.Union(before.Keys, StringComparer.OrdinalIgnoreCase)) is not { } now ? null
        : now.Where(f => !before.TryGetValue(f.Key, out var old) || old != f.Value).Select(f => f.Key).ToArray();
}

public partial class MainWindow
{
    private readonly Dictionary<string, Proof> runProofs = []; // by run id: what a Build run proved, until the run ends

    private TextBlock ProofLine(Proof proof) => new TextBlock { Text = proof.Label, FontSize = 12, MaxWidth = bubbleMax, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 2, 8, 0) }
        .Themed(TextBlock.ForegroundProperty, "Muted");
}
