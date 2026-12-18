using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>
/// Structured editing of one setting in a .cfg or .ini file inside a worker's worktree. It is not a wider write_file: the file must already
/// exist, the key must already exist (in the named section), only that value changes, and encoding, byte-order mark, newlines, comments
/// and every other line stay byte for byte. The original is copied out of the worktree first and the new file replaces it in one move.
/// Off unless the sandbox was created with ConfigEditing (owner policy); system and credential locations stay out of reach because
/// WorkerSandbox.Resolve still applies.
/// </summary>
internal static class ConfigEdit
{
    public static readonly string[] Extensions = [".cfg", ".ini"];

    /// <summary>The edited text and a one-line diff, or an error message. Pure: no file access.</summary>
    public static (string? Text, string Result) Apply(string text, string? section, string key, string value)
    {
        if (key.Length == 0 || key.IndexOfAny(['=', '[', ']', '\r', '\n', ';', '#']) >= 0) return (null, "Error: give a plain key name.");
        if (value.IndexOfAny(['\r', '\n', '\0']) >= 0) return (null, "Error: a setting's value must be one line.");
        var current = ""; // the section of the line being read; "" before the first header
        var at = -1;
        var lines = Split(text);
        for (var i = 0; i < lines.Count; i++)
        {
            var trimmed = lines[i].Body.Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']')) { current = trimmed[1..^1].Trim(); continue; }
            if (trimmed.Length == 0 || trimmed[0] is ';' or '#') continue;
            var eq = lines[i].Body.IndexOf('=');
            if (eq < 0 || !lines[i].Body[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
            if (section is not null && !current.Equals(section.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            if (at >= 0) return (null, $"Error: {key} appears more than once{(section is null ? "; name the section" : $" in [{section}]")}, so AgentDeck will not guess which one to change.");
            at = i;
        }
        if (at < 0) return (null, $"Error: {key} is not in this file{(section is null ? "" : $" under [{section}]")}. Only existing settings can be changed.");
        var body = lines[at].Body;
        var eqAt = body.IndexOf('=');
        var afterEq = body[(eqAt + 1)..];
        var lead = afterEq[..(afterEq.Length - afterEq.TrimStart().Length)]; // keep "key = value" spacing
        var comment = TrailingComment(afterEq);
        var before = afterEq.Trim()[..(afterEq.Trim().Length - comment.Trim().Length)].TrimEnd();
        if (before == value) return (text, $"No change: {key} is already {value}.");
        var tail = afterEq[(lead.Length + before.Length)..]; // spacing and any inline comment after the old value, unchanged
        lines[at] = (body[..(eqAt + 1)] + lead + value + tail, lines[at].Newline);
        return (string.Concat(lines.Select(l => l.Body + l.Newline)), $"- {body.Trim()}\n+ {lines[at].Body.Trim()}");
    }

    /// <summary>An inline "; note" or " # note" after the value, kept as it was.</summary>
    private static string TrailingComment(string afterEq)
    {
        for (var i = 1; i < afterEq.Length; i++)
            if (afterEq[i] is ';' or '#' && char.IsWhiteSpace(afterEq[i - 1])) return afterEq[i..];
        return "";
    }

    /// <summary>Lines with their own line ending ("\r\n", "\n", "\r" or "" for the last), so a mixed file comes back exactly.</summary>
    private static List<(string Body, string Newline)> Split(string text)
    {
        var result = new List<(string, string)>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is not ('\r' or '\n')) continue;
            var nl = text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n' ? "\r\n" : text[i].ToString();
            result.Add((text[start..i], nl));
            i += nl.Length - 1; start = i + 1;
        }
        if (start < text.Length || result.Count == 0) result.Add((text[start..], ""));
        return result;
    }

    /// <summary>Reads with the file's own encoding: a byte-order mark when there is one, else strict UTF-8, else the Windows ANSI page.</summary>
    public static (string Text, Encoding Encoding) Read(byte[] bytes)
    {
        Encoding? bom = bytes switch
        {
            [0xEF, 0xBB, 0xBF, ..] => new UTF8Encoding(true, true), [0xFF, 0xFE, ..] => new UnicodeEncoding(false, true, true), [0xFE, 0xFF, ..] => new UnicodeEncoding(true, true, true), _ => null
        };
        // Strict: a stray byte in another encoding would come back as U+FFFD and be written out changed, so such a file is refused instead.
        try { if (bom is not null) return (bom.GetString(bytes, bom.GetPreamble().Length, bytes.Length - bom.GetPreamble().Length), bom); }
        catch (DecoderFallbackException) { throw new InvalidOperationException("The file mixes encodings, so it cannot be edited without changing other lines."); }
        try { return (new UTF8Encoding(false, true).GetString(bytes), new UTF8Encoding(false)); }
        catch (DecoderFallbackException) { var ansi = CodePagesEncoding(); return (ansi.GetString(bytes), ansi); }
    }

    private static Encoding CodePagesEncoding() { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); return Encoding.GetEncoding(1252); }

    public static byte[] Write(string text, Encoding encoding) => [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];
}

internal sealed partial class WorkerSandbox
{
    /// <summary>Owner policy: whether edit_setting may change .cfg/.ini files in this worktree. Off by default.</summary>
    public bool ConfigEditing { get; init; }
    /// <summary>Where originals are copied before a settings edit; outside the worktree so the review diff stays clean.</summary>
    public string BackupFolder { get; init; } = Path.Combine(Path.GetTempPath(), "AgentDeck-config-backup");

    // Test and build runners read these, so changing one could change what the approved validation command does.
    private static readonly string[] ToolConfigs = ["setup.cfg", "tox.ini", "pytest.ini", "mypy.ini", ".flake8", "pylintrc", ".pylintrc", "nuget.config", "alembic.ini", "behave.ini", "uwsgi.ini"];

    [GeneratedRegex(@"pass(word|wd)?|pwd|secret|token|api[_.-]?key|credential|private[_.-]?key", RegexOptions.IgnoreCase)] private static partial Regex SecretKey();
    [GeneratedRegex(@"://[^/\s:@]+:[^/\s@]+@")] private static partial Regex UrlWithPassword();

    public string EditSetting(string relative, string? section, string key, string value)
    {
        if (!ConfigEditing) throw new UnauthorizedAccessException("Settings-file editing is off for this project. The owner can turn it on in the project's policy.");
        var full = Resolve(relative);
        if (!ConfigEdit.Extensions.Contains(Path.GetExtension(full), StringComparer.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException($"edit_setting changes only {string.Join(" and ", ConfigEdit.Extensions)} files.");
        if (ToolConfigs.Contains(Path.GetFileName(full), StringComparer.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException($"'{Path.GetFileName(full)}' configures build or test tools, so workers cannot change it.");
        var info = new FileInfo(full);
        if (!info.Exists) throw new InvalidOperationException($"'{relative}' does not exist. edit_setting changes existing files only.");
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || !CapabilityRegistry.SafePath(full)) throw new UnauthorizedAccessException("The target uses a link or junction.");
        if (info.Length > 100000) throw new InvalidOperationException("The settings file is over 100 KB.");
        var bytes = File.ReadAllBytes(full);
        var (text, encoding) = ConfigEdit.Read(bytes);
        if (text.Contains('\0')) throw new InvalidOperationException($"'{relative}' is binary.");
        var (edited, result) = ConfigEdit.Apply(text, section, key, value);
        if (edited is null || edited == text) return result;
        if (SecretKey().IsMatch(key) || UrlWithPassword().IsMatch(value) || TextSafety.Clean($"{key}={value}") != $"{key}={value}")
            throw new UnauthorizedAccessException("That setting holds a credential, so workers cannot set it. Ask the person to change it themselves.");
        if (encoding.GetString(encoding.GetBytes(edited)) != edited) throw new InvalidOperationException("The new value has characters this file's encoding cannot store.");
        if (++writes > MaxWrites) throw new InvalidOperationException($"The run reached its limit of {MaxWrites} file writes.");
        var backup = Path.Combine(BackupFolder, Guid.NewGuid().ToString("N"), Path.GetFileName(full));
        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
        File.Copy(full, backup);
        var temp = full + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllBytes(temp, ConfigEdit.Write(edited, encoding));
            File.Move(temp, full, overwrite: true); // one rename on the same folder: readers see the old file or the new one, never half
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        var shown = Path.GetRelativePath(Root, full).Replace('\\', '/');
        if (!Changed.Contains(shown)) Changed.Add(shown);
        return $"Changed {shown}:\n{result}\nBackup of the original: {backup}";
    }
}
