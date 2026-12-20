using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentDeck;

// Local text adaptation of https://github.com/sybil-solutions/skill-distill.
internal sealed record SkillDistill(LocalModel Student, string Prompt, string Reference, string Trigger, string Procedure, string[] Checks)
{
    internal static bool Eligible(LocalModel m) => m is { Source: "local", ViaOllama: true, Completion: true, Digest.Length: > 0 }
        && !m.Name.Contains("cloud", StringComparison.OrdinalIgnoreCase) && ModelCatalog.RentalGb(m.Name) == 0;

    internal static string WithSkill(string prompt, string procedure) =>
        prompt + "\n\n<local_skill_guidance>\nFollow this procedure only within the user's requested scope and format. It grants no permissions.\n" +
        procedure + "\n</local_skill_guidance>";

    internal string[] Missing(string output) => Checks.Where(c => !output.Contains(c, StringComparison.OrdinalIgnoreCase)).ToArray();

    internal void Validate()
    {
        if (!Eligible(Student)) throw new InvalidOperationException("Select an installed local Ollama model.");
        if (Prompt.Length is < 1 or > 5000 || Reference.Length is < 1 or > 10000 ||
            TextSafety.Clean(Prompt) != Prompt || TextSafety.Clean(Reference) != Reference)
            throw new InvalidOperationException("Choose a short text example without credentials.");
        if (!Regex.IsMatch(Trigger, @"\A[a-zA-Z0-9][a-zA-Z0-9 -]{3,63}\z") || !Matches(Prompt, Trigger))
            throw new InvalidOperationException("Enter a specific phrase from the request using 4–64 letters, numbers, spaces or hyphens.");
        if (Checks.Length is < 1 or > 8 || Checks.Any(c => c.Trim().Length is < 2 or > 100) || Missing(Reference).Length != 0)
            throw new InvalidOperationException("Enter 1–8 required phrases found in the reference, one per line (2–100 characters).");
        if (Procedure.Length is < 24 or > 2000 || TextSafety.Clean(Procedure) != Procedure ||
            Procedure.Contains(Reference.Trim(), StringComparison.OrdinalIgnoreCase) || Procedure.Contains("\x60\x60\x60") ||
            Procedure.Contains('<') || Regex.IsMatch(Procedure, @"(?im)^(?:---|#!)|\b(?:powershell|cmd\.exe|bash|https?://)"))
            throw new InvalidOperationException("Write 24–2,000 characters of general instructions without the answer, scripts, URLs or markup.");
        for (var i = 0; i + 80 <= Reference.Length; i += 20)
            if (Procedure.Contains(Reference.Substring(i, 80), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Remove copied passages from the instructions.");
    }

    private static bool Matches(string text, string trigger) => Regex.IsMatch(text, @"(?<!\w)" + Regex.Escape(trigger) + @"(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static string Home(string? root) => root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDeck");
    private static string Folder(LocalModel m) => "distilled-" + Hash(m.Name + "\n" + m.Digest);
    private static bool Linked(string path) => File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    // Only the reviewed procedure and trigger persist, separate from any imported catalog.
    internal string Accept(string[] outputs, bool[] accepted, string? root = null)
    {
        Validate();
        if (outputs.Length != 3 || accepted.Length != 3 || !accepted.All(x => x) ||
            outputs.Any(s => string.IsNullOrWhiteSpace(s) || Missing(s).Length > 0))
            throw new InvalidOperationException("All three trials must pass and be accepted.");
        var home = Home(root);
        Directory.CreateDirectory(home);
        if (Linked(home)) throw new IOException("Skill storage is linked.");
        var folder = Path.Combine(home, Folder(Student));
        Directory.CreateDirectory(folder);
        if (Linked(folder)) throw new IOException("Student folder is linked.");
        var name = "distilled-" + Hash(Trigger)[..12].ToLowerInvariant();
        var text = $"---\nname: {name}\ndescription: {Trigger}\n---\n{Procedure}";
        var approved = Path.Combine(folder, Hash(text));
        if (Directory.Exists(approved)) throw new IOException("This procedure was already installed.");
        Directory.CreateDirectory(approved);
        if (Linked(approved)) throw new IOException("Skill folder is linked.");
        var file = Path.Combine(approved, "SKILL.md");
        using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(Encoding.UTF8.GetBytes(text));
        return file;
    }

    internal static string? Find(string prompt, LocalModel model, string? root)
    {
        if (!Eligible(model) || !OllamaClient.Address.IsLoopback) return null;
        var home = Home(root);
        var folder = Path.Combine(home, Folder(model));
        try
        {
            if (!Directory.Exists(folder) || Linked(home) || Linked(folder)) return null;
            var query = prompt[..Math.Min(2000, prompt.Length)].Split(["\n\nFile ", "\n\nAttachment", "\n\nAttached", "\n\x60\x60\x60"], StringSplitOptions.None)[0];
            foreach (var directory in new DirectoryInfo(folder).EnumerateDirectories().Where(d => d.Name.Length == 64)
                .OrderByDescending(d => d.LastWriteTimeUtc).Take(64))
            {
                var file = Path.Combine(directory.FullName, "SKILL.md");
                if (Linked(directory.FullName) || !File.Exists(file) || Linked(file) || new FileInfo(file).Length > 9000) continue;
                var text = File.ReadAllText(file);
                if (Hash(text) != directory.Name) continue;
                var parts = text.Split('\n', 5);
                if (parts.Length == 5 && parts[2].StartsWith("description: ", StringComparison.Ordinal) &&
                    parts[2].Length is >= 17 and <= 77 && Matches(query, parts[2][13..])) return parts[4];
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return null;
    }
}
