using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>Which file to fetch. The same four facts fit a release page and a Nexus mod page.</summary>
internal sealed record AssetRequest(string Source, string Release, string Platform, string FileName, string Folder = "", string Sha256 = "")
{
    /// <summary>What is wrong with the request, or null. These values go into tool arguments and a file path, so they are checked before anything runs.</summary>
    public string? Problem()
    {
        if (!Uri.TryCreate(Source, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || url.UserInfo.Length > 0) return "source must be the http(s) address of the page that offers the file.";
        if (FileName.Trim().Length == 0) return "file_name is required (* stands for anything), so a wrong file can be told from the right one.";
        if (FileName.Trim().All(c => c is '*' or '.' or ' ')) return "file_name must name something: give at least part of the name.";
        if (new[] { Release, Platform, FileName, Folder }.Any(v => v.Length > 120 || v.Any(char.IsControl))) return "release, platform, file_name and folder must each be one short line.";
        if (FileName.IndexOfAny(['/', '\\', ':']) >= 0) return "file_name must be a name, not a path.";
        if (Folder.Length > 0 && !SafeFolder(Folder)) return "folder must be a plain folder name inside the download folder.";
        if (Sha256.Length > 0 && !Regex.IsMatch(Sha256.Trim(), "^[0-9a-fA-F]{64}$")) return "sha256 must be 64 hexadecimal characters.";
        return null;
    }

    internal static bool SafeFolder(string folder) => folder.Trim() == folder && folder.Trim('.').Length > 0 && !folder.EndsWith('.') && folder.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
        && !Regex.IsMatch(folder, @"^(CON|PRN|AUX|NUL|COM\d|LPT\d)(\.|$)", RegexOptions.IgnoreCase);

    /// <summary>Fills {release}, {platform} and {file} in a workflow's text. {file} is the part of the name without stars.</summary>
    public string Fill(string template) => Regex.Replace(template.Replace("{release}", Release).Replace("{platform}", Platform).Replace("{file}", FileName.Split('*').MaxBy(p => p.Length)), @"\s+", " ").Trim();
}

/// <summary>One step: what to do, the words that find the control, and the words that must be on the page afterwards (or before, for the first).</summary>
internal sealed record WorkflowStep(string Do, string Find = "", string Expect = "");

/// <summary>
/// A repeatable way to get a file from one site: data, not code. Site knowledge (which words to look for, in which order) lives here, in WORKFLOW.json
/// beside a skill's SKILL.md, pinned by its hash in catalog.json. The runner below knows no site. Version is the format; Id changes whenever the content does.
/// </summary>
internal sealed record AssetWorkflow(int Version, string Name, string Site, WorkflowStep[] Steps)
{
    public const int Format = 1;
    public string Id { get; init; } = "builtin";

    /// <summary>For a page nobody described yet: the file's button is on the page itself, near its version and platform.</summary>
    public static readonly AssetWorkflow Generic = new(Format, "release-page", "*", [new("open", Expect: "{release}"), new("download", "{release} {platform}")]);
    public static readonly AssetWorkflow Nexus = new(Format, "nexus-mod-file", "nexusmods.com", [new("nexus")]);

    public string? Problem() => Version != Format ? $"format {Version} is not supported (this AgentDeck reads {Format})"
        : Steps is not { Length: > 0 and <= 8 } || Steps.Any(s => s is null || s.Do is not ("open" or "click" or "download" or "nexus") || s.Find is null || s.Expect is null || s.Find.Length > 200 || s.Expect.Length > 200) ? "a step is not one this AgentDeck can run"
        : Steps[^1].Do is not ("download" or "nexus") || Steps.Count(s => s.Do is "download" or "nexus") != 1 ? "it must end with exactly one download"
        : Steps[0].Do is not ("open" or "nexus") ? "it must start by opening the page"
        : Steps.Any(s => s.Do is "click" or "download" && s.Find.Trim().Length == 0) ? "a click or download step does not say what to look for" : null;

    public bool Covers(string host) => Site == "*" || Regex.IsMatch(Site ?? "", @"^[a-z0-9.-]+(:\d+)?$", RegexOptions.IgnoreCase) &&
        (host.Equals(Site, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + Site, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Why a run ended. Stale means the page no longer matches the recorded steps; everything else leaves the workflow as it was.</summary>
internal enum WorkflowEnd { Done, Invalid, Stale, Blocked, Failed }
internal sealed record WorkflowResult(WorkflowEnd End, string Text, string Workflow, int Step, VerifiedDownload? File = null);

internal static class AssetWorkflows
{
    /// <summary>The workflow for a page: the skill library's own for that site unless it went stale, else Nexus's, else the general one.</summary>
    public static AssetWorkflow For(Uri source, IEnumerable<AssetWorkflow> library, IReadOnlySet<string> stale)
    {
        var host = source.IsDefaultPort ? source.Host : source.Authority;
        return library.Where(w => w.Site != "*" && w.Problem() is null && !stale.Contains(w.Id) && (w.Covers(host) || w.Covers(source.Host))).OrderByDescending(w => w.Site.Length).FirstOrDefault()
            ?? (AssetWorkflow.Nexus.Covers(source.Host) ? AssetWorkflow.Nexus : AssetWorkflow.Generic);
    }

    /// <summary>
    /// Runs the steps through the task's own tools, so every approval, read-only mode and download check applies as if the agent had called them.
    /// Page text only ever selects a control or fails a check; it cannot add a step, a permission or another address.
    /// </summary>
    public static async Task<WorkflowResult> RunAsync(AssetWorkflow workflow, AssetRequest request, Func<string, JsonObject, CancellationToken, Task<string>> call,
        Func<VerifiedDownload[]> saved, CancellationToken ct)
    {
        WorkflowResult End(WorkflowEnd end, int step, string text) => new(end, text, workflow.Name, step);
        if (request.Problem() is { } wrong) return End(WorkflowEnd.Invalid, 0, "Error: " + wrong);
        if (workflow.Problem() is { } bad) return End(WorkflowEnd.Stale, 0, $"Error: the workflow {workflow.Name} cannot run: {bad}.");
        var before = saved().Length;
        for (var i = 0; i < workflow.Steps.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var step = workflow.Steps[i];
            WorkflowResult Stale(string why) => End(WorkflowEnd.Stale, i + 1, $"Error: step {i + 1} ({step.Do}) of the workflow {workflow.Name} no longer fits this page: {why} Nothing was downloaded. Find the file yourself with browser_elements and browser_download.");
            var reply = "";
            switch (step.Do)
            {
                case "open":
                    reply = await call("browser_open", new() { ["url"] = request.Source }, ct);
                    if (Refused(reply)) return End(WorkflowEnd.Blocked, i + 1, reply);
                    if (!reply.StartsWith("Loaded", StringComparison.Ordinal)) return End(WorkflowEnd.Failed, i + 1, reply.StartsWith("Error:", StringComparison.Ordinal) ? reply : "Error: the page did not load. " + reply);
                    break;
                case "click" or "download":
                {
                    var words = request.Fill(step.Find);
                    var (control, why) = Pick(await call("browser_elements", new() { ["query"] = words, ["wait_seconds"] = 10 }, ct), request);
                    if (control is null) return Stale(why!);
                    if (step.Do == "click") { reply = await call("browser_click", new() { ["ref"] = control }, ct); if (reply.StartsWith("Error:", StringComparison.Ordinal)) return End(Refused(reply) ? WorkflowEnd.Blocked : WorkflowEnd.Failed, i + 1, reply); break; }
                    var args = new JsonObject { ["ref"] = control, ["file_name"] = request.FileName.Trim() };
                    if (request.Sha256.Length > 0) args["sha256"] = request.Sha256.Trim();
                    if (request.Folder.Length > 0) args["folder"] = request.Folder;
                    reply = await call("browser_download", args, ct);
                    break;
                }
                case "nexus":
                {
                    var args = new JsonObject { ["mod"] = request.Source, ["file_name"] = request.FileName.Trim() };
                    if (request.Release.Length > 0) args["version"] = request.Release;
                    if (request.Folder.Length > 0) args["folder"] = request.Folder;
                    reply = await call("nexus_download", args, ct);
                    break;
                }
            }
            if (step.Do is "download" or "nexus")
            {
                // The reply is words; the file is proof.
                var files = saved();
                if (files.Length <= before) return End(Refused(reply) ? WorkflowEnd.Blocked : WorkflowEnd.Failed, i + 1, reply.StartsWith("Error:", StringComparison.Ordinal) ? reply : "Error: no file was saved. " + reply);
                var file = files[^1];
                if (!MainWindow.NameFits(Path.GetFileName(file.Path), request.FileName)) return End(WorkflowEnd.Failed, i + 1, $"Error: the saved file is {Path.GetFileName(file.Path)}, not {request.FileName}.");
                if (request.Sha256.Length > 0 && !file.Sha256.Equals(request.Sha256.Trim(), StringComparison.OrdinalIgnoreCase)) return End(WorkflowEnd.Failed, i + 1, "Error: the saved file does not have the expected SHA-256.");
                return new(WorkflowEnd.Done, $"Saved and verified {Path.GetFileName(file.Path)} ({file.Bytes:N0} bytes, SHA-256 {file.Sha256}) to {Path.GetDirectoryName(file.Path)} with the workflow {workflow.Name}.", workflow.Name, i + 1, file);
            }
            if (request.Fill(step.Expect) is { Length: > 0 } expected)
            {
                var found = await call("browser_elements", new() { ["query"] = expected, ["wait_seconds"] = 10 }, ct);
                if (!MatchesAll(found) && !(await call("browser_read", new() { ["max_chars"] = 100_000 }, ct)).Contains(expected, StringComparison.OrdinalIgnoreCase)) return Stale($"\"{expected}\" is not on it.");
            }
        }
        return End(WorkflowEnd.Failed, workflow.Steps.Length, "Error: the workflow ended without a download.");
    }

    // A person, a permission or a sign-in is in the way. The workflow is fine, and trying another way would meet the same thing.
    private static bool Refused(string reply) => reply.StartsWith("Error:", StringComparison.Ordinal) && Regex.IsMatch(reply, @"\b(declined|read only|not allowed|sign(ed)?[ -]?in|log ?in|NEXUS_API_KEY|API key|Premium|rate limit)\b", RegexOptions.IgnoreCase)
        || reply.Contains("browser_ask_login", StringComparison.Ordinal) && reply.StartsWith("Loaded", StringComparison.Ordinal);

    /// <summary>Whether browser_elements itself says every word matched. It says so in the line above the records; a page title with those words does not count.</summary>
    private static bool MatchesAll(string list) => list.IndexOf("\n\n", StringComparison.Ordinal) is > 0 and var end && Regex.IsMatch(list[..end].Split('\n')[^1], @"^\d+ of \d+ controls match all of ");

    /// <summary>The one control that matches every word, from a browser_elements reply. Several or none is a reason, never a guess.</summary>
    internal static (int? Ref, string? Why) Pick(string list, AssetRequest request)
    {
        if (list.StartsWith("Error:", StringComparison.Ordinal)) return (null, list[6..].Trim());
        if (!MatchesAll(list)) return (null, "no control matches the version and platform.");
        var start = list.IndexOf("\n\n", StringComparison.Ordinal); // the records follow the page's own title and address
        var records = (start < 0 ? "" : list[start..]).Split('\n').Select(l => Regex.Match(l, @"^\[(\d+)\] (button|link|clickable|tab|menuitem) "".*$")).Where(m => m.Success)
            .Where(m => !m.Value.Contains(" (disabled)", StringComparison.Ordinal) && !m.Value.EndsWith(" (site menu)", StringComparison.Ordinal)).ToArray();
        if (records.Length > 1 && request.Fill("{file}") is { Length: > 0 } file && records.Where(m => m.Value.Contains(file, StringComparison.OrdinalIgnoreCase)).ToArray() is { Length: > 0 } named) records = named;
        if (records.Length > 1 && records.Where(m => Regex.IsMatch(m.Value, @"^\[\d+\] \w+ ""[^""]*\bdownload\b", RegexOptions.IgnoreCase)).ToArray() is { Length: 1 } one) records = one;
        return records.Length == 1 ? (int.Parse(records[0].Groups[1].Value), null)
            : records.Length == 0 ? (null, "no button or link matches the version and platform.")
            : (null, $"{records.Length} controls match and nothing tells them apart.");
    }
}
