// Logic ported from Opensky v0.9.9 (5002669de200, MIT) app/commands.js, app/shortcuts.js, app/windows-apps.js
using System.IO;
using System.Text.RegularExpressions;

namespace AgentDeck;

internal abstract record DesktopCommand;
internal sealed record PressCommand(string Keys) : DesktopCommand;
internal sealed record ScrollCommand(int Dy) : DesktopCommand;
/// <summary>Name is null for a click wherever the pointer is; Button is click, double_click or right_click.</summary>
internal sealed record ClickCommand(string? Name = null, string Button = "click") : DesktopCommand;
internal sealed record TypeCommand(string Text) : DesktopCommand;
internal sealed record ScreenshotCommand : DesktopCommand;
internal sealed record SwitchWindowCommand(string Title) : DesktopCommand;
/// <summary>A listed app or folder. Path is a fixed absolute program, or null when it is not installed. Nothing is started here.</summary>
internal sealed record OpenCommand(string Name, string? Path, string? Argument = null) : DesktopCommand;
internal sealed record WaitCommand(int Milliseconds) : DesktopCommand;
internal sealed record StopCommand : DesktopCommand;

/// <summary>A typed or spoken sentence as one local command, or null when a model is needed. English only.</summary>
internal static partial class DesktopCommands
{
    private const RegexOptions Loose = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private static readonly Dictionary<string, string> Keys = new()
    {
        ["new tab"] = "primary+t", ["open a new tab"] = "primary+t", ["open new tab"] = "primary+t", ["next tab"] = "ctrl+tab", ["previous tab"] = "ctrl+shift+tab",
        ["last tab"] = "primary+9", ["reopen closed tab"] = "primary+shift+t", ["reopen the last tab"] = "primary+shift+t", ["address bar"] = "primary+l",
        ["select the address bar"] = "primary+l", ["focus the address bar"] = "primary+l", ["find on page"] = "primary+f", ["find on this page"] = "primary+f",
        ["zoom in"] = "primary+=", ["zoom out"] = "primary+-", ["reset zoom"] = "primary+0", ["actual size"] = "primary+0", ["page down"] = "pagedown",
        ["page up"] = "pageup", ["select all"] = "primary+a", ["copy selection"] = "primary+c", ["copy the selection"] = "primary+c", ["copy selected text"] = "primary+c",
        ["bold the selection"] = "primary+b", ["bold selected text"] = "primary+b", ["italicize the selection"] = "primary+i", ["italicize selected text"] = "primary+i",
        ["underline the selection"] = "primary+u", ["underline selected text"] = "primary+u",
        // Upstream's Windows column of its navigation table.
        ["go back"] = "alt+left", ["go forward"] = "alt+right", ["switch apps"] = "alt+tab", ["scroll to the top"] = "ctrl+home", ["scroll to the bottom"] = "ctrl+end",
        ["start of line"] = "home", ["end of line"] = "end", ["select to the start of the line"] = "shift+home", ["select to the end of the line"] = "shift+end",
        ["select previous word"] = "ctrl+shift+left", ["select next word"] = "ctrl+shift+right",
    };

    private static readonly Dictionary<string, string> AliasKeys = new()
    {
        ["control"] = "ctrl", ["ctl"] = "ctrl", ["cmd"] = "primary", ["command"] = "primary", ["win"] = "meta", ["windows"] = "meta", ["super"] = "meta", ["os"] = "meta", ["gui"] = "meta",
        ["option"] = "alt", ["opt"] = "alt", ["return"] = "enter", ["cr"] = "enter", ["esc"] = "escape", ["del"] = "delete", ["bs"] = "backspace", ["spacebar"] = "space", ["space bar"] = "space",
        ["arrowup"] = "up", ["arrow_up"] = "up", ["arrow up"] = "up", ["arrowdown"] = "down", ["arrow_down"] = "down", ["arrow down"] = "down",
        ["arrowleft"] = "left", ["arrow_left"] = "left", ["arrow left"] = "left", ["arrowright"] = "right", ["arrow_right"] = "right", ["arrow right"] = "right",
        ["pgup"] = "pageup", ["page_up"] = "pageup", ["page up"] = "pageup", ["prior"] = "pageup", ["pgdn"] = "pagedown", ["page_down"] = "pagedown", ["page down"] = "pagedown", ["next"] = "pagedown",
        ["equal"] = "=", ["equals"] = "=", ["minus"] = "-", ["dash"] = "-", ["hyphen"] = "-", ["comma"] = ",", ["period"] = ".", ["dot"] = ".", ["slash"] = "/", ["forwardslash"] = "/",
        ["bracketleft"] = "[", ["leftbracket"] = "[", ["bracketright"] = "]", ["rightbracket"] = "]",
    };

    /// <summary>Every spelling of a chord mapped to one. Empty parts stay, so "ctrl++a" is rejected rather than repaired.</summary>
    public static string NormalizeShortcut(string value) =>
        string.Join('+', Plus().Replace(Spaces().Replace(value.ToLowerInvariant(), " ").Trim(), "+").Split('+').Select(p => AliasKeys.GetValueOrDefault(p, p)));

    public static bool IsShortcut(string chord) => Chord().IsMatch(chord);

    public static string WithoutCommandPrefix(string input) => Please().Replace(CanYou().Replace(Wake().Replace(input, ""), ""), "");

    private static string WithoutPunctuation(string text) => Trailing().Replace(text, "");

    private static string Spoken(string input)
    {
        var text = Spaces().Replace(WithoutPunctuation(input.Trim().ToLowerInvariant()).Trim(), " ");
        return TrailingPlease().Replace(WithoutCommandPrefix(text), "");
    }

    /// <summary>A transcript without the full stop speech adds, keeping one that is the key of a shortcut.</summary>
    public static string CleanTranscript(string input)
    {
        var line = input.Trim();
        if (KeyPeriod().IsMatch(line) && Parse(line) is PressCommand p && p.Keys.EndsWith('.')) return line;
        var cleaned = Sentence().Replace(line, "").TrimEnd();
        return cleaned.EndsWith(" with", StringComparison.OrdinalIgnoreCase) && RunWorkflow().IsMatch(WithoutCommandPrefix(cleaned)) ? line : cleaned;
    }

    public static DesktopCommand? Parse(string input, Func<string, string?>? env = null, Func<string, bool>? exists = null)
    {
        var typed = Typed().Match(input.TrimStart());
        if (typed.Success && typed.Groups[1].Value.Trim().Length > 0) return new TypeCommand(typed.Groups[1].Value);
        if (Label().IsMatch(input.Trim())) return null; // AgentDeck has no on-screen labels
        var text = Spoken(input);
        var open = Open().Match(text);
        if (open.Success)
        {
            var name = AppName(open.Groups[1].Value);
            var kind = open.Groups[2].Value;
            if (Folders.Contains(name) ? kind != "app" : kind != "folder" && (Apps.ContainsKey(name) || Unlaunchable.Contains(name)))
                return Unlaunchable.Contains(name) ? null : Resolve(name, env, exists);
        }
        if (Shortcut(text) is { } step) return step;
        var spaced = Spaces().Replace(input.Trim(), " ");
        foreach (var candidate in new[] { input.Trim(), WithoutCommandPrefix(spaced), text })
        {
            var chord = Press().Match(candidate);
            if (!chord.Success) continue;
            // Speech often omits the plus signs: split leading modifiers only.
            var press = NormalizeShortcut(chord.Groups[1].Value);
            if (!press.Contains('+') && press.Contains(' '))
            {
                var words = press.Split(' ').ToList();
                var parts = new List<string>();
                while (parts.Count < 4 && words.Count > 1 && NormalizeShortcut(words[0]) is "primary" or "ctrl" or "alt" or "shift" or "meta")
                { parts.Add(NormalizeShortcut(words[0])); words.RemoveAt(0); }
                parts.Add(NormalizeShortcut(string.Join(' ', words)));
                press = string.Join('+', parts);
            }
            if (IsShortcut(press)) return new PressCommand(press);
        }
        if (text == "click") return new ClickCommand();
        return Extra(input, text, env, exists);
    }

    private static DesktopCommand? Shortcut(string text)
    {
        if (Keys.TryGetValue(text, out var keys)) return new PressCommand(keys);
        if (Relative().Match(text) is { Success: true } r) return new PressCommand(Keys[r.Groups[1].Value]);
        if (Tab().Match(text) is { Success: true } t) return new PressCommand("primary+" + t.Groups[1].Value);
        if (Arrow().Match(text) is { Success: true } a) return new PressCommand(a.Groups[1].Value);
        if (Scroll().Match(text) is { Success: true } s)
        {
            var amount = s.Groups[2].Value;
            var dy = amount.StartsWith("a ", StringComparison.Ordinal) ? 200 : amount is "" or "more" or "again" ? 600 : int.TryParse(amount, out var n) ? n : int.MaxValue;
            return new ScrollCommand(s.Groups[1].Value == "up" ? -dy : dy);
        }
        if (Buttons().IsMatch(text)) return new ClickCommand(null, text[0] == 'r' ? "right_click" : "double_click");
        return Screenshot().IsMatch(text) ? new ScreenshotCommand() : null;
    }

    // AgentDeck's additions, tried only after everything upstream knows: stop, wait, switch window, click a named control.
    private static DesktopCommand? Extra(string input, string text, Func<string, string?>? env, Func<string, bool>? exists)
    {
        if (StopWords().IsMatch(text)) return new StopCommand();
        if (Wait().Match(text) is { Success: true } w)
            return w.Groups[1].Value is "" ? new WaitCommand(400) : int.Parse(w.Groups[1].Value) is <= 60 and var s ? new WaitCommand(s * 1000) : null;
        if (VoiceControl.Parse(input) is not null) return null; // numbered controls keep their own grammar
        var said = WithoutPunctuation(WithoutCommandPrefix(Spaces().Replace(input.Trim(), " "))).Trim();
        if (Switch().Match(said) is { Success: true } window)
        {
            var title = window.Groups["title"].Value;
            // Without the word "window", only a listed app name: "switch to dark mode" is for the model.
            var known = Apps.ContainsKey(AppName(title));
            return Single(title) && (window.Groups["window"].Success || window.Groups["before"].Success || known) ? new SwitchWindowCommand(title) : null;
        }
        if (NamedClick().Match(said) is { Success: true } click && click.Groups[1].Value is var name && Single(name) && !Vague().IsMatch(name)) return new ClickCommand(name);
        return null;
    }

    private static bool Single(string name) => name.Length is > 0 and <= 96 && !Compound().IsMatch(name);

    // ---- opening: a fixed list, fixed locations, never a shell string or a typed path. No terminals, registry editor or installers. ----
    private sealed record App(string[] Roots, string[] Files, string? Argument = null);
    private static readonly string[] Program = ["ProgramFiles", "ProgramW6432", "ProgramFiles(x86)"];
    private static readonly Dictionary<string, App> Apps = new()
    {
        ["calculator"] = new(["SystemRoot"], ["System32/calc.exe"]),
        ["notes"] = new(["SystemRoot"], ["System32/notepad.exe"]), ["notepad"] = new(["SystemRoot"], ["System32/notepad.exe"]), ["textedit"] = new(["SystemRoot"], ["System32/notepad.exe"]),
        ["files"] = new(["SystemRoot"], ["explorer.exe"]),
        ["chrome"] = new([.. Program, "LOCALAPPDATA"], ["Google/Chrome/Application/chrome.exe"]),
        ["edge"] = new(Program, ["Microsoft/Edge/Application/msedge.exe"]),
        ["word"] = new(Program, ["Microsoft Office/root/Office16/WINWORD.EXE", "Microsoft Office/Office16/WINWORD.EXE"]),
        ["excel"] = new(Program, ["Microsoft Office/root/Office16/EXCEL.EXE", "Microsoft Office/Office16/EXCEL.EXE"]),
        ["vscode"] = new([.. Program, "LOCALAPPDATA"], ["Microsoft VS Code/Code.exe", "Programs/Microsoft VS Code/Code.exe"]),
        ["whatsapp"] = new(["SystemRoot"], ["explorer.exe"], @"shell:AppsFolder\5319275A.WhatsAppDesktop_cv1g1gvanyjgm!App"),
        ["teams"] = new(["SystemRoot"], ["explorer.exe"], @"shell:AppsFolder\MSTeams_8wekyb3d8bbwe!MSTeams"),
    };
    private static readonly string[] Folders = ["desktop", "downloads", "documents", "pictures", "videos"];
    // Upstream opens these by URL scheme, which is not a fixed program.
    private static readonly string[] Unlaunchable = ["calendar", "mail", "browser", "settings", "music", "camera", "spotify", "slack"];
    private static readonly Dictionary<string, string> Aliases = new()
    {
        ["safari"] = "browser", ["web browser"] = "browser", ["default browser"] = "browser", ["google chrome"] = "chrome", ["microsoft edge"] = "edge", ["microsoft word"] = "word",
        ["microsoft excel"] = "excel", ["microsoft teams"] = "teams", ["visual studio code"] = "vscode", ["vs code"] = "vscode", ["finder"] = "files", ["file explorer"] = "files",
        ["system settings"] = "settings", ["system preferences"] = "settings", ["photo booth"] = "camera", ["apple music"] = "music",
    };

    private static string AppName(string text)
    {
        var name = Spaces().Replace(text.Trim().ToLowerInvariant(), " ");
        if (name.EndsWith(".app", StringComparison.Ordinal)) name = name[..^4];
        return Aliases.GetValueOrDefault(name, name);
    }

    /// <summary>The fixed program for a listed name, or null for any other name.</summary>
    public static OpenCommand? Resolve(string name, Func<string, string?>? env = null, Func<string, bool>? exists = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        exists ??= PlainFile;
        var folder = Folders.Contains(name);
        if ((folder ? Apps["files"] : Apps.GetValueOrDefault(name)) is not { } app) return null;
        var path = app.Roots.Select(env).Where(r => r is not null && Drive().IsMatch(r) && !r.Split('\\', '/').Contains(".."))
            .SelectMany(r => app.Files.Select(f => r!.TrimEnd('\\', '/') + "\\" + f.Replace('/', '\\'))).FirstOrDefault(exists);
        return new(name, path, folder ? KnownFolder(name) : app.Argument);
    }

    private static string KnownFolder(string name) => name == "downloads"
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
        : Environment.GetFolderPath(name switch
        {
            "desktop" => Environment.SpecialFolder.DesktopDirectory, "documents" => Environment.SpecialFolder.MyDocuments,
            "pictures" => Environment.SpecialFolder.MyPictures, _ => Environment.SpecialFolder.MyVideos,
        });

    // Do not follow an install directory or executable redirected elsewhere.
    private static bool PlainFile(string file)
    {
        try
        {
            if (!File.Exists(file)) return false;
            for (FileSystemInfo? at = new FileInfo(file); at is not null; at = at is FileInfo f ? f.Directory : ((DirectoryInfo)at).Parent)
                if (at.LinkTarget is not null) return false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
    [GeneratedRegex(@"\s*\+\s*")] private static partial Regex Plus();
    [GeneratedRegex(@"^(?:(?:primary|ctrl|alt|shift|meta)\s*\+\s*){0,4}(?:[a-z0-9,./=[\]-]|space|enter|tab|escape|backspace|delete|home|end|left|right|up|down|pageup|pagedown)\z", Loose)] private static partial Regex Chord();
    [GeneratedRegex(@"^(?:hey,?\s+)?open\s*sky,?\s+", Loose)] private static partial Regex Wake();
    [GeneratedRegex(@"^(?:please,?\s+)?(?:can|could)\s+you\s+", Loose)] private static partial Regex CanYou();
    [GeneratedRegex(@"^please,?\s+", Loose)] private static partial Regex Please();
    [GeneratedRegex(@",? please\z")] private static partial Regex TrailingPlease();
    [GeneratedRegex(@"[\u3002.!\uFF01?\uFF1F\u061F\u06D4\u0964\u1362]+\z")] private static partial Regex Trailing();
    [GeneratedRegex(@"[.!?\u3002]+\z")] private static partial Regex Sentence();
    [GeneratedRegex(@"[+\s]\.\z")] private static partial Regex KeyPeriod();
    [GeneratedRegex(@"^run\s+workflow\s+", Loose)] private static partial Regex RunWorkflow();
    [GeneratedRegex(@"^type ([\s\S]+)\z", Loose)] private static partial Regex Typed();
    [GeneratedRegex(@"^label ([\s\S]+)\z", Loose)] private static partial Regex Label();
    [GeneratedRegex(@"^open (?:up )?(?:(?:my|the) )?([a-z ]+?)(?: (app|folder))?\z")] private static partial Regex Open();
    [GeneratedRegex(@"^press ([\s\S]+)\z", Loose)] private static partial Regex Press();
    [GeneratedRegex(@"^(?:go|switch) to (?:the )?((?:next|previous|last) tab)\z")] private static partial Regex Relative();
    [GeneratedRegex(@"^(?:go to |switch to )?tab ([1-9])\z")] private static partial Regex Tab();
    [GeneratedRegex(@"^press (?:the )?(left|right|up|down) arrow(?: key)?\z")] private static partial Regex Arrow();
    [GeneratedRegex(@"^scroll (up|down)(?: (a (?:little(?: bit)?|bit)(?: more)?|more|again|[0-9]+))?\z")] private static partial Regex Scroll();
    [GeneratedRegex(@"^(?:right|double)[ -]click\z")] private static partial Regex Buttons();
    [GeneratedRegex(@"^(?:take a |copy a )?screenshot\z")] private static partial Regex Screenshot();
    [GeneratedRegex(@"^(?:stop(?: listening| that)?|cancel(?: that)?)\z")] private static partial Regex StopWords();
    [GeneratedRegex(@"^wait(?: (?:for )?([0-9]{1,3}) ?(?:seconds?|secs?|s))?\z")] private static partial Regex Wait();
    [GeneratedRegex(@"^(?:(?:switch to|focus|bring up) (?<before>window )?|switch window to (?<before>))(?:the )?(?<title>.+?)(?<window> window)?\z", Loose)] private static partial Regex Switch();
    [GeneratedRegex(@"^click (?:on )?(?:the )?(.+)\z", Loose)] private static partial Regex NamedClick();
    [GeneratedRegex(@"^(?:it|that|this|here|there|them|something|anything)\b|^[0-9#]|#|\{|\}", Loose)] private static partial Regex Vague();
    [GeneratedRegex(@"\b(?:and|then)\b|[,;\n]", Loose)] private static partial Regex Compound();
    [GeneratedRegex(@"^[a-z]:[\\/]", Loose)] private static partial Regex Drive();
}
