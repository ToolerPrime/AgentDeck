// Logic ported from Opensky v0.9.9 (5002669de200, MIT) app/workflows.js, app/workflow-learning.js
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>A window by meaning: its app and a part of its title, never a handle or a pixel.</summary>
/// <summary>Handle is set only for the person's own command, aimed at the window they were in; saved workflows never hold one.</summary>
internal sealed record WorkflowTarget(string App, string Title, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long Handle = 0);
/// <summary>Something to confirm: text in the window, a control's presence, or a file (optionally by SHA-256).</summary>
internal sealed record WorkflowCheck(string Kind, string Value, string? Sha256 = null, WorkflowTarget? Target = null);
/// <summary>Text is the control name, shortcut, app name or typed template; Into is the field a typed value goes into.</summary>
internal sealed record DesktopWorkflowStep(string Action, WorkflowTarget? Target = null, string? Text = null, string? Field = null, string? Into = null, int Dy = 0, string? State = null, WorkflowCheck? Then = null);
internal sealed record DesktopWorkflow(string Name, DesktopWorkflowStep[] Steps, WorkflowCheck? Done = null, string? ApprovedHash = null)
{
    [JsonIgnore] public string[] Fields => Steps.Select(s => s.Field).OfType<string>().Distinct().ToArray();
    [JsonIgnore] public string Hash => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Steps, Done })));
    [JsonIgnore] public bool Approved => ApprovedHash == Hash;
}
/// <summary>Completed: every step ran. Verified: the workflow's final postcondition was then seen to hold.</summary>
internal sealed record DesktopRunResult(bool Completed, bool Verified, int StepsDone, string Message);
/// <summary>A workflow text command. Run and Inputs are set only for "run workflow"; the rest are already done.</summary>
internal sealed record WorkflowReply(string Message, DesktopWorkflow? Run = null, Dictionary<string, string>? Inputs = null);
internal sealed record ToolCallRecord(string Tool, JsonObject Args, string Result);

internal static partial class DesktopWorkflows
{
    public const int MaxSteps = 8;
    private const RegexOptions Loose = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly string[] States = ["selected", "unselected", "checked", "unchecked", "expanded", "collapsed"];

    private static InvalidOperationException Refuse(string why) => new(why);
    private static string Key(string project) => "desktop-workflows:" + project;
    private static bool SecretName(string name) => Secretive().IsMatch(name.Replace('_', ' '));

    // ---- text grammar and storage ----

    private static string Request(string text) => DesktopCommands.WithoutCommandPrefix(text.Trim());
    public static bool IsWorkflow(string text) => LearningCommand(text) is not null || Reserved().IsMatch(Request(text));

    /// <summary>save / run / delete / list workflow, stored per project. Throws InvalidOperationException with what to fix.</summary>
    public static WorkflowReply Handle(DeckStore store, string project, string text, bool voice = false, bool draft = false)
    {
        if (LearningCommand(text) is not null) throw Refuse("Type workflow learning commands in the bar.");
        var raw = Request(text);
        var line = voice ? DesktopCommands.CleanTranscript(raw) : raw;
        var command = line.TrimEnd('.', '!', '?', '\u3002').TrimEnd();
        if (draft && !SaveOnly().IsMatch(line)) throw Refuse("Check the workflow name and arguments.");
        var all = store.Load(Key(project), new Dictionary<string, DesktopWorkflow>());
        if (ListCommand().IsMatch(command))
            return new(all.Count == 0 ? "No saved workflows" : string.Join(", ", all.Keys.Order(StringComparer.Ordinal)));
        var match = Command().Match(line);
        if (!match.Success && !WithWord().IsMatch(command)) match = BareCommand().Match(command);
        if (!match.Success) throw Refuse("Check the workflow name and arguments.");
        var verb = match.Groups[1].Value.ToLowerInvariant();
        if (voice && verb != "run") throw Refuse("Type changes to saved workflows in the bar.");
        var name = Regex.Replace(match.Groups[2].Value.Trim().ToLowerInvariant(), @"\s+", "-");
        if (!ShortName().IsMatch(name)) throw Refuse("Use a short workflow name with letters, numbers or hyphens.");
        string? single = match.Groups[3].Success ? match.Groups[3].Value : null, argument = match.Groups[4].Success ? match.Groups[4].Value : null;
        var exists = all.TryGetValue(name, out var saved);
        if (verb == "save")
        {
            if (exists) throw Refuse("This workflow already exists.");
            var made = Compile(name, Lines(argument));
            all[name] = made;
            store.Save(Key(project), all);
            return new("Saved " + string.Join(" · ", made.Fields.Prepend(name)));
        }
        if (!exists) throw Refuse("Workflow not found.");
        if (verb == "delete")
        {
            if (single is not null || argument is not null) throw Refuse("Specify only a workflow name.");
            all.Remove(name);
            store.Save(Key(project), all);
            return new("Deleted " + name);
        }
        var inputs = Inputs(saved!, argument, single);
        Bind(saved!, inputs);
        return new("Run " + name, saved, inputs);
    }

    /// <summary>Records approval of exactly these steps. Any later change to them makes Approved false again.</summary>
    public static bool Approve(DeckStore store, string project, string name, string hash)
    {
        var all = store.Load(Key(project), new Dictionary<string, DesktopWorkflow>());
        if (!all.TryGetValue(name, out var w) || w.Hash != hash) return false;
        all[name] = w with { ApprovedHash = hash };
        store.Save(Key(project), all);
        return true;
    }

    public static DesktopWorkflow[] All(DeckStore store, string project) =>
        store.Load(Key(project), new Dictionary<string, DesktopWorkflow>()).Values.OrderBy(w => w.Name, StringComparer.Ordinal).ToArray();

    /// <summary>A workflow name as typed, in its stored form, or null when it cannot be one.</summary>
    public static string? Slug(string? name)
    {
        var slug = Regex.Replace((name ?? "").Trim().ToLowerInvariant(), @"\s+", "-");
        return ShortName().IsMatch(slug) ? slug : null;
    }

    /// <summary>The steps in plain words, for the card a person approves.</summary>
    public static string Describe(DesktopWorkflow w)
    {
        static string In(WorkflowTarget? t) => t is null ? "" : $" in {t.App}" + (t.Title.Length > 0 ? $" (window \"{t.Title}\")" : "");
        static string Expect(WorkflowCheck c) => c.Kind == "file" ? $"the file {c.Value}" + (c.Sha256 is null ? "" : " with its expected checksum")
            : (c.Kind == "text" ? $"the text \"{c.Value}\"" : $"the control \"{c.Value}\"") + In(c.Target);
        var lines = w.Steps.Select((s, i) => $"{i + 1}. " + s.Action switch
        {
            "click" => $"Click \"{s.Text}\"", "double_click" => $"Double-click \"{s.Text}\"", "right_click" => $"Right-click \"{s.Text}\"",
            "type" => $"Type {s.Text}" + (s.Into is null ? "" : $" into \"{s.Into}\""), "press" => $"Press {ToolKeys(s.Text!)}",
            "scroll" => s.Dy < 0 ? "Scroll up" : "Scroll down", "open" => $"Open {s.Text}", "wait" => "Wait a moment",
            "wait for" => $"Wait for \"{s.Text}\"", "expect" => $"Check that \"{s.Text}\" is there", _ => s.Action,
        } + In(s.Target) + (s.Then is null ? "" : $", then expect {Expect(s.Then)}")).ToList();
        lines.Add(w.Done is null ? "The result is not checked at the end." : "At the end, check for " + Expect(w.Done) + ".");
        return string.Join("\n", lines);
    }

    private static string[] Lines(string? json)
    {
        try { return JsonSerializer.Deserialize<string[]>(json ?? "") ?? throw Refuse("Check the workflow JSON."); }
        catch (JsonException) { throw Refuse("Check the workflow JSON."); }
    }

    public static DesktopWorkflow Compile(string name, string[] lines)
    {
        var steps = new List<DesktopWorkflowStep>();
        WorkflowTarget? window = null;
        WorkflowCheck? done = null;
        foreach (var line in lines)
        {
            if (line is null || line.Length > 5000) throw Refuse("Expected a local command.");
            if (TextSafety.Clean(line) != line) throw Refuse("A workflow cannot hold a password, key or token.");
            var command = line.Trim();
            if (WindowLine().Match(command) is { Success: true } w) window = new(w.Groups[1].Value.Trim(), w.Groups[2].Value.Trim());
            else if (CheckLine().Match(command) is { Success: true } c)
            {
                var check = Check(c.Groups[2].Value, c.Groups[3].Value.Trim(), window);
                if (c.Groups[1].Value.Equals("done", StringComparison.OrdinalIgnoreCase)) done = done is null ? check : throw Refuse("Expected one done line.");
                else if (steps.Count > 0 && steps[^1].Then is null) steps[^1] = steps[^1] with { Then = check };
                else throw Refuse("A then line follows the step it checks.");
            }
            else steps.Add(Step(command, window));
        }
        if (steps.Count is 0 or > MaxSteps) throw Refuse($"Expected 1–{MaxSteps} workflow steps.");
        return new(name, [.. steps], done);
    }

    private static WorkflowCheck Check(string kind, string value, WorkflowTarget? window)
    {
        kind = kind.ToLowerInvariant();
        if (value.Contains('{') || value.Contains('}')) throw Refuse("A check takes a fixed value.");
        if (kind != "file")
            return window is not null && value.Length is > 0 and <= 96 ? new(kind, value, null, window) : throw Refuse("A text or control check needs a window line and up to 96 characters.");
        var hash = HashSuffix().Match(value);
        var path = (hash.Success ? value[..hash.Index] : value).Trim();
        // Local drive paths only: a UNC path would reach the network.
        return DrivePath().IsMatch(path) ? new(kind, path, hash.Success ? hash.Groups[1].Value : null) : throw Refuse("Expected a full local file path.");
    }

    private static DesktopWorkflowStep Step(string command, WorkflowTarget? window)
    {
        if (command.Equals("wait", StringComparison.OrdinalIgnoreCase)) return new("wait");
        var into = TypeInto().Match(command);
        var target = TargetLine().Match(command);
        DesktopWorkflowStep step;
        if (into.Success) step = new("type", window, "{{" + into.Groups[1].Value + "}}", Into: into.Groups[2].Value.Trim());
        else if (target.Success) step = new(target.Groups[1].Value.ToLowerInvariant(), window, target.Groups[2].Value.Trim());
        else step = DesktopCommands.Parse(command, exists: _ => false) switch
        {
            PressCommand p when DesktopCommands.IsShortcut(p.Keys) => new("press", window, p.Keys),
            ScrollCommand s => Math.Abs((long)s.Dy) <= 3000 ? new("scroll", window, Dy: s.Dy) : throw Refuse("Invalid scroll amount"),
            ClickCommand c => new(c.Button, window),
            TypeCommand t => new("type", window, t.Text),
            ScreenshotCommand => new("copy_region", window),
            OpenCommand o => new("open", null, o.Name),
            _ => throw Refuse("Unknown workflow step."),
        };
        if (target.Success && step.Action != "click")
        {
            var word = step.Text!.Split(' ', 2)[0].ToLowerInvariant();
            if (word == "named" || States.Contains(word)) step = step with { Text = step.Text[word.Length..].Trim(), State = word == "named" ? null : word };
        }
        var named = target.Success;
        if (named && step.Text!.Length is 0 or > 96) throw Refuse("Expected a control name up to 96 characters.");
        if (step.Into is { } field && (field.Length > 96 || field.Contains('{') || SecretName(field))) throw Refuse("That field cannot be typed into by a workflow.");
        if (Field().Match(step.Text ?? "") is { Success: true } f && (named || step.Action == "type"))
        {
            if (SecretName(f.Groups[1].Value)) throw Refuse("A workflow cannot take a password, key or code.");
            return step with { Field = f.Groups[1].Value };
        }
        return step.Action == "type" || command.Contains('{') || command.Contains('}') ? throw Refuse("Use a separate input such as type {{query}}.") : step;
    }

    private static Dictionary<string, string> Inputs(DesktopWorkflow w, string? argument, string? single)
    {
        var fields = w.Fields;
        if (single is not null) return fields.Length == 1 ? new() { [fields[0]] = single } : throw Wrong();
        var inputs = new Dictionary<string, string>();
        if (argument is null) return inputs;
        try
        {
            using var json = JsonDocument.Parse(argument);
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw Wrong();
            foreach (var p in json.RootElement.EnumerateObject()) inputs[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : throw Wrong();
        }
        catch (JsonException) { throw Refuse("Check the workflow JSON."); }
        return inputs;
        InvalidOperationException Wrong() => Refuse(fields.Length > 0 ? "Expected inputs · " + string.Join(", ", fields) : "This workflow takes no inputs.");
    }

    /// <summary>Values can only fill their own text field; each gets the same checks as saved text.</summary>
    public static DesktopWorkflowStep[] Bind(DesktopWorkflow w, IReadOnlyDictionary<string, string>? inputs)
    {
        var fields = w.Fields;
        inputs ??= new Dictionary<string, string>();
        if (inputs.Count != fields.Length || fields.Any(f => !inputs.TryGetValue(f, out var v) || string.IsNullOrWhiteSpace(v) || v.Length > 5000))
            throw Refuse(fields.Length > 0 ? "Expected inputs · " + string.Join(", ", fields) : "This workflow takes no inputs.");
        if (inputs.Values.Any(v => TextSafety.Clean(v) != v)) throw Refuse("A workflow cannot type a password, key or token.");
        return w.Steps.Select(s =>
        {
            if (s.Field is null) return s;
            var value = inputs[s.Field];
            if (s.Action != "type" && (string.IsNullOrWhiteSpace(value) || value.Length > 96)) throw Refuse("Expected a control name up to 96 characters.");
            return s with { Text = value };
        }).ToArray();
    }

    // ---- replay ----

    private sealed record Window(long Handle, string App, string Title);
    private sealed record Control(int Number, string Type, string Name, int X, int Y, bool Password, bool Disabled);
    private sealed record Screen(Window Window, int Width, int Height, long Frame, Control[] Controls, string[] Text, bool Truncated);
    private sealed class Halt(string why) : Exception(why);

    /// <summary>
    /// Replays through the computer_ tools only, with no model. Controls are found again by name before every step, an action is
    /// sent once and never retried, and anything unexpected stops the run. open starts a listed app; without it, open steps refuse.
    /// </summary>
    public static async Task<DesktopRunResult> RunAsync(DesktopWorkflow w, IReadOnlyDictionary<string, string>? inputs, Func<string, JsonObject, CancellationToken, Task<string>> call,
        CancellationToken stop, Func<OpenCommand, CancellationToken, Task<string>>? open = null, TimeSpan? patience = null)
    {
        var done = 0;
        var sent = false;
        var total = w.Steps.Length;
        var wait = patience ?? TimeSpan.FromSeconds(4);
        try
        {
            var steps = Bind(w, inputs);
            for (var i = 0; i < steps.Length; i++)
                if (Unsupported(steps[i], open is not null) is { } why) return new(false, false, 0, $"Step {i + 1}: {why}");
            foreach (var step in steps)
            {
                stop.ThrowIfCancellationRequested();
                sent = false;
                await Run(step);
                if (step.Then is { } then && !await Holds(then)) throw new Halt($"the expected {then.Kind} did not appear.");
                done++;
            }
            stop.ThrowIfCancellationRequested();
            if (w.Done is not { } check) return new(true, false, done, "Completed. This workflow has no done line, so the result was not verified.");
            return await Holds(check) ? new(true, true, done, "Completed and verified.") : new(true, false, done, $"Completed, but the expected {check.Kind} was not found.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return new(done == total, false, done, "Stopped."); }
        catch (Halt h) { return Stopped(h.Message); }
        catch (InvalidOperationException ex) { return Stopped(ex.Message); }
        catch (Exception ex) { return Stopped($"a tool failed ({ex.GetType().Name})."); } // the tools are outside our control

        DesktopRunResult Stopped(string why) => new(done == total, false, done,
            TextSafety.Clean($"Stopped at step {Math.Min(done + 1, total)}: {why}" + (sent ? " That step may have had an effect; it was not retried." : "")));

        async Task<string> Call(string tool, JsonObject args)
        {
            var result = await call(tool, args, stop);
            return result.StartsWith("Error", StringComparison.Ordinal) ? throw Refused(result) : result;
        }

        // A refusal means nothing was sent, so it does not carry the "may have had an effect" warning.
        Halt Refused(string result) { sent = false; return new(result); }

        async Task<Screen> Read(WorkflowTarget target)
        {
            Window[] matches;
            try
            {
                using var json = JsonDocument.Parse(await Call("computer_windows", []));
                matches = json.RootElement.EnumerateArray().Select(e => new Window(e.GetProperty("handle").GetInt64(), e.Str("app") ?? "", e.Str("title") ?? ""))
                    .Where(x => target.Handle != 0 ? x.Handle == target.Handle : x.App.Equals(target.App, StringComparison.OrdinalIgnoreCase) && x.Title.Contains(target.Title, StringComparison.OrdinalIgnoreCase)).ToArray();
            }
            catch (JsonException) { throw new Halt("the window list was refused."); }
            if (matches.Length != 1) throw new Halt($"drift: expected one {target.App} window titled \"{target.Title}\", found {matches.Length}.");
            var lines = (await Call("computer_elements", new() { ["window"] = matches[0].Handle })).Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
            var head = Header().Match(lines[0]);
            if (!head.Success) throw new Halt("the control list was refused.");
            var text = Array.IndexOf(lines, "Visible text:");
            var listed = text < 0 ? lines : lines[..text];
            var controls = listed.Select(l => Listed().Match(l)).Where(m => m.Success).Select(m => new Control(int.Parse(m.Groups[1].Value), m.Groups[2].Value, m.Groups[3].Value,
                int.Parse(m.Groups[4].Value), int.Parse(m.Groups[5].Value), m.Groups[6].Success, m.Groups[7].Success)).ToArray();
            return new(matches[0], int.Parse(head.Groups[1].Value), int.Parse(head.Groups[2].Value), long.Parse(head.Groups[3].Value), controls,
                text < 0 ? [] : lines[(text + 1)..], listed.Contains("… more not listed"));
        }

        Control One(Screen screen, string name, bool enabled)
        {
            var found = screen.Controls.Where(c => Named(c, name) && !(enabled && c.Disabled)).ToArray();
            if (screen.Truncated) throw new Halt($"drift: the window lists too many controls to be sure \"{name}\" is the only one.");
            return found.Length == 1 ? found[0] : throw new Halt($"drift: expected one {(enabled ? "enabled " : "")}control named \"{name}\", found {found.Length}.");
        }

        async Task<bool> Poll(Func<Task<bool>> met)
        {
            var until = DateTime.UtcNow + wait;
            while (true)
            {
                if (await met()) return true;
                if (DateTime.UtcNow >= until) return false;
                await Task.Delay(150, stop);
            }
        }

        Task<bool> Holds(WorkflowCheck check) => Poll(async () =>
        {
            if (check.Kind == "file") return FileHolds(check);
            try
            {
                var screen = await Read(check.Target!);
                return check.Kind == "control" ? screen.Controls.Any(c => Named(c, check.Value))
                    : screen.Controls.Select(c => c.Name).Concat(screen.Text).Append(screen.Window.Title).Any(t => t.Contains(check.Value, StringComparison.OrdinalIgnoreCase));
            }
            catch (Halt) { return false; } // reading only: the window may still be on its way
        });

        async Task Act(JsonObject args)
        {
            var action = (string)args["action"]!;
            stop.ThrowIfCancellationRequested();
            sent = true;
            var result = await Call("computer_action", args);
            if (!result.StartsWith("Done", StringComparison.Ordinal)) throw Refused(result);
        }

        async Task Run(DesktopWorkflowStep step)
        {
            if (step.Action == "wait") { await Task.Delay(400, stop); return; }
            if (step.Action == "open")
            {
                if (DesktopCommands.Resolve(step.Text!) is not { Path: not null } app) throw new Halt($"{step.Text} is not installed in a standard location.");
                sent = true;
                var opened = await open!(app, stop);
                if (!opened.StartsWith("Done", StringComparison.Ordinal)) throw Refused(opened);
                return;
            }
            if (step.Action == "wait for")
            {
                if (!await Poll(async () => (await Read(step.Target!)).Controls.Count(c => Named(c, step.Text!)) == 1)) throw new Halt($"drift: \"{step.Text}\" did not appear.");
                return;
            }
            var screen = await Read(step.Target!);
            switch (step.Action)
            {
                case "expect": One(screen, step.Text!, false); return;
                case "click" or "double_click" or "right_click":
                {
                    var c = One(screen, step.Text!, true);
                    // Only a plain click can name its control; the others use where that control is right now.
                    var args = new JsonObject { ["action"] = step.Action, ["frame"] = screen.Frame };
                    if (step.Action == "click") args["element"] = c.Number; else { args["x"] = c.X; args["y"] = c.Y; }
                    await Act(args);
                    return;
                }
                case "type" when step.Into is not null:
                {
                    var c = One(screen, step.Into, true);
                    if (c.Password) throw new Halt("that is a password field.");
                    await Act(new() { ["action"] = "set_value", ["element"] = c.Number, ["frame"] = screen.Frame, ["text"] = step.Text });
                    return;
                }
                case "type" or "press":
                    await Act(new() { ["action"] = "focus", ["window"] = screen.Window.Handle });
                    // Naming the window makes the executor send nothing unless it is in front.
                    var keys = step.Action == "type" ? new JsonObject { ["action"] = "type", ["text"] = step.Text } : new() { ["action"] = "key", ["keys"] = ToolKeys(step.Text!) };
                    keys["window"] = screen.Window.Handle;
                    await Act(keys);
                    return;
                case "scroll":
                    var clicks = Math.Sign(step.Dy) * Math.Max(1, Math.Abs(step.Dy) / 200);
                    await Act(new() { ["action"] = "scroll", ["frame"] = screen.Frame, ["x"] = screen.Width / 2, ["y"] = screen.Height / 2, ["clicks"] = clicks });
                    return;
            }
        }
    }

    private static bool Named(Control c, string name) => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || (c.Name + " " + c.Type).Equals(name, StringComparison.OrdinalIgnoreCase);
    private static string ToolKeys(string chord) => chord.Replace("primary", "ctrl");

    private static string? Unsupported(DesktopWorkflowStep s, bool canOpen) =>
        s.State is not null ? "AgentDeck's control list does not report whether a control is " + s.State + "."
        : s.Action == "copy_region" ? "workflows do not take screenshots."
        : s.Action is "click" or "double_click" or "right_click" && s.Text is null ? "name the control to click."
        : s.Action == "press" && Punctuation().IsMatch(s.Text!) ? $"AgentDeck cannot press {s.Text}."
        : s.Action == "open" && !canOpen ? "opening apps is not available here."
        : s.Action is not ("wait" or "open") && s.Target is null ? "add a window line naming the app and title."
        : null;

    private static bool FileHolds(WorkflowCheck check)
    {
        try
        {
            if (!File.Exists(check.Value)) return false;
            if (check.Sha256 is null) return true;
            using var file = File.OpenRead(check.Value);
            return Convert.ToHexString(SHA256.HashData(file)).Equals(check.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // ---- learning ----

    private const int Remembered = 64;
    private static readonly ConditionalWeakTable<WorkspaceSession, List<ToolCallRecord>> Calls = [];

    /// <summary>Keeps a session's successful computer_ calls for save_last: in memory only, bounded, never the typed text or a window's visible text.</summary>
    public static void Record(WorkspaceSession session, string tool, JsonObject args, string result)
    {
        if (tool is not ("computer_windows" or "computer_elements" or "computer_action") || tool == "computer_action" && !result.StartsWith("Done", StringComparison.Ordinal)) return;
        var kept = args.DeepClone().AsObject();
        if (kept.ContainsKey("text")) kept["text"] = "";
        var text = result.IndexOf("Visible text:", StringComparison.Ordinal);
        var list = Calls.GetOrCreateValue(session);
        // One past the limit marks the record incomplete.
        lock (list) if (list.Count <= Remembered) list.Add(new(tool, kept, tool == "computer_action" ? "Done" : text < 0 || tool == "computer_windows" ? result : result[..text]));
    }

    public static (string[]? Lines, string? Why) Learn(WorkspaceSession session)
    {
        if (!Calls.TryGetValue(session, out var list)) return (null, "This task has not used the desktop yet.");
        lock (list) return list.Count > Remembered ? (null, "This task did too much to turn into one workflow.") : Learn(list);
    }

    public static (string Action, string? Name)? LearningCommand(string text)
    {
        var line = Request(text);
        if (!Learning().IsMatch(line)) return null;
        if (CancelLearning().IsMatch(line)) return ("cancel", null);
        if (ReviewLearning().IsMatch(line)) return ("review", null);
        var name = Regex.Replace(Learn().Match(line).Groups[1].Value.ToLowerInvariant(), " +", "-");
        return name.Length is 0 or > 48 ? ("invalid", null) : ("learn", name);
    }

    // A fixed vocabulary: even one key can be part of a private value, so typed text is never rebuilt from keys.
    private static readonly string[] Phrases = ["find on page", "new tab", "next tab", "previous tab", "last tab", "address bar", "go back", "go forward", "zoom in", "zoom out", "reset zoom",
        "page up", "page down", "select all", "scroll to the top", "scroll to the bottom", "press tab", "press shift+tab", "press enter", "press escape", "press up", "press down", "press left", "press right"];

    /// <summary>
    /// Proposes workflow lines from a finished run of successful computer_ calls: controls by name and type, typed text as {{text}} fields.
    /// Any step that cannot be repeated by meaning rejects the whole lesson, since dropping one could change what the next one does.
    /// </summary>
    public static (string[]? Lines, string? Why) Learn(IEnumerable<ToolCallRecord> calls)
    {
        var windows = new Dictionary<long, WorkflowTarget>();
        var lines = new List<string>();
        Match[] listed = [];
        WorkflowTarget? current = null, written = null;
        int steps = 0, fields = 0;
        foreach (var (tool, args, result) in calls)
        {
            if (result.StartsWith("Error", StringComparison.Ordinal)) return (null, "A call failed.");
            try
            {
                if (tool == "computer_windows")
                {
                    using var json = JsonDocument.Parse(result);
                    foreach (var e in json.RootElement.EnumerateArray())
                        windows[e.GetProperty("handle").GetInt64()] = new(e.Str("app") ?? "", TitlePart(e.Str("title") ?? ""));
                }
                else if (tool == "computer_elements")
                {
                    current = windows.GetValueOrDefault(DesktopControl.Whole(args, "window") ?? 0);
                    listed = result.Split('\n').TakeWhile(l => l.TrimEnd('\r') != "Visible text:").Select(l => Listed().Match(l.TrimEnd('\r'))).Where(m => m.Success).ToArray();
                }
                else if (tool == "computer_action")
                {
                    if (!result.StartsWith("Done", StringComparison.Ordinal)) return (null, "An action did not succeed.");
                    var action = (string?)args["action"];
                    if (action == "focus") { current = windows.GetValueOrDefault(DesktopControl.Whole(args, "window") ?? 0); listed = []; continue; }
                    string? line = null;
                    if (action is "click" or "set_value")
                    {
                        if (DesktopControl.Whole(args, "element") is not { } number) return (null, "A step used only x,y, so it cannot be found again by meaning.");
                        var m = listed.FirstOrDefault(x => int.Parse(x.Groups[1].Value) == number);
                        var name = m?.Groups[3].Value;
                        if (m is null || string.IsNullOrWhiteSpace(name) || m.Groups[6].Success || name.Contains('{') || name.Contains('}') || TextSafety.Clean(name) != name
                            || listed.Count(x => x.Groups[2].Value == m.Groups[2].Value && x.Groups[3].Value == name) != 1)
                            return (null, "A step's control has no unique, safe name.");
                        var control = name + " " + m.Groups[2].Value;
                        line = action == "click" ? "click " + control : $"type {Next()} into {control}";
                    }
                    else if (action == "type") line = "type " + Next();
                    else if (action == "key")
                    {
                        var chord = DesktopCommands.NormalizeShortcut((string?)args["keys"] ?? "");
                        line = Phrases.FirstOrDefault(p => DesktopCommands.Parse(p) is PressCommand k && (k.Keys == chord || ToolKeys(k.Keys) == chord));
                    }
                    if (line is null) return (null, "A step used only x,y or a key that is not a known shortcut.");
                    if (current is null || current.App.Contains('|')) return (null, "A step's window is unknown.");
                    if (current != written) { written = current; lines.Add($"window {current.App} | {current.Title}"); }
                    lines.Add(line);
                    steps++;
                }
                else if (tool != "computer_screenshot") return (null, "The run used something a workflow cannot repeat.");
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentNullException or FormatException) { return (null, "A call could not be read."); }
        }
        if (steps is 0 or > MaxSteps) return (null, $"A workflow has 1–{MaxSteps} steps.");
        try { Compile("lesson", [.. lines]); }
        catch (InvalidOperationException ex) { return (null, ex.Message); }
        return ([.. lines], null);

        string Next() => "{{text" + (++fields == 1 ? "" : fields.ToString()) + "}}";
    }

    /// <summary>The save command to show for editing; nothing is stored until the person submits it.</summary>
    public static string Draft(string name, string[] lines) => $"save workflow {name} {JsonSerializer.Serialize(lines, Readable)}";
    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // "notes.txt - Notepad" is found again by "Notepad": document names change and can be private.
    private static string TitlePart(string title) => title.Split(" - ")[^1].Trim();

    [GeneratedRegex(@"^(?:(?:save|delete|run)\s+workflow|list\s+workflows)\b", Loose)] private static partial Regex Reserved();
    [GeneratedRegex(@"^save\s+workflow\s+", Loose)] private static partial Regex SaveOnly();
    [GeneratedRegex(@"^list\s+workflows(?:,?\s+please)?\z", Loose)] private static partial Regex ListCommand();
    [GeneratedRegex(@"^(save|delete|run)\s+workflow\s+([a-z][a-z0-9 -]*?)(?: (?:with (.+)|([\[{].*)))?\z", Loose)] private static partial Regex Command();
    [GeneratedRegex(@"^(run|delete)\s+workflow\s+([a-z][a-z0-9 -]*)\z", Loose)] private static partial Regex BareCommand();
    [GeneratedRegex(@"\swith(?:\s|\z)", Loose)] private static partial Regex WithWord();
    [GeneratedRegex(@"^[a-z][a-z0-9-]{0,47}\z")] private static partial Regex ShortName();
    [GeneratedRegex(@"^window ([^|]+?)(?:\s*\|\s*(.*))?\z", Loose)] private static partial Regex WindowLine();
    [GeneratedRegex(@"^(then|done) (text|control|file) (.+)\z", Loose)] private static partial Regex CheckLine();
    [GeneratedRegex(@" sha256 ([0-9a-f]{64})\z", Loose)] private static partial Regex HashSuffix();
    [GeneratedRegex(@"^[a-z]:\\", Loose)] private static partial Regex DrivePath();
    [GeneratedRegex(@"^(click|wait for|expect) (.+)\z", Loose)] private static partial Regex TargetLine();
    [GeneratedRegex(@"^type \{\{([a-z][a-z0-9_]{0,31})\}\} into (.+)\z", Loose)] private static partial Regex TypeInto();
    [GeneratedRegex(@"^\{\{([a-z][a-z0-9_]{0,31})\}\}\z", Loose)] private static partial Regex Field();
    [GeneratedRegex(@"passw|passcode|passphrase|\bpin\b|secret|token|api ?key|\botp\b|one.?time|\bcvv\b|\bcvc\b|\bssn\b|card ?number|verification code", Loose)] private static partial Regex Secretive();
    [GeneratedRegex(@"[,./=[\]-]\z")] private static partial Regex Punctuation();
    [GeneratedRegex(@"^Window screenshot (\d+)x(\d+) .*\(frame (\d+)\)")] private static partial Regex Header();
    [GeneratedRegex(@"^\[(\d+)\] (\S+) ""(.*)"" at \((-?\d+), (-?\d+)\)( \[password field\])?( \[disabled\])?\z")] private static partial Regex Listed();
    [GeneratedRegex(@"^(learn|review|cancel)\s+workflows?\b", Loose)] private static partial Regex Learning();
    [GeneratedRegex(@"^cancel\s+workflow\z", Loose)] private static partial Regex CancelLearning();
    [GeneratedRegex(@"^review\s+workflow\z", Loose)] private static partial Regex ReviewLearning();
    [GeneratedRegex(@"^learn\s+workflow\s+([a-z][a-z0-9 -]*)\z", Loose)] private static partial Regex Learn();
}
