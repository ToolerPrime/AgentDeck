using System.IO;
using System.Text.Json;

namespace AgentDeck;

// Recorded lines in a folder the person picks, outside AgentDeck. manifest.json:
// {"version":1,"locale":"en-US","cues":[{"id":"wake","path":"wake.wav","transcript":"Yeah, I'm here.","variants":[{"path":"wake2.wav","transcript":"..."}]}]}
// Nothing is bundled, and the folder is read fresh each time a line is needed.
internal static class VoicePack
{
    internal static readonly string[] Cues = ["wake", "resume", "working", "approval", "clarify", "done", "blocked", "sleep"];
    private const long MaxWav = 5 * 1024 * 1024, MaxManifest = 256 * 1024;

    /// <summary>A recorded line. Wav is null when its file is not usable, so the line is spoken in the normal voice instead.</summary>
    internal sealed record Line(string? Wav, string? Transcript);

    /// <summary>One take of a cue, or null when the pack has no such cue.</summary>
    internal static Line? Pick(string? folder, string cue, Func<int, int>? choose = null)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Cues.Contains(cue)) return null;
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            var manifest = new FileInfo(Path.Combine(root, "manifest.json"));
            if (!manifest.Exists || manifest.Length > MaxManifest) return null;
            using var json = JsonDocument.Parse(File.ReadAllText(manifest.FullName));
            if (!json.RootElement.TryGetProperty("version", out var version) || !version.TryGetInt32(out var number) || number != 1) return null;
            foreach (var entry in json.RootElement.GetProperty("cues").EnumerateArray())
            {
                if (Text(entry, "id") != cue) continue;
                var takes = new List<JsonElement> { entry };
                if (entry.TryGetProperty("variants", out var variants) && variants.ValueKind == JsonValueKind.Array) takes.AddRange(variants.EnumerateArray());
                var take = takes[(choose ?? Random.Shared.Next)(takes.Count)];
                return new Line(SafeWav(root, Text(take, "path")), Text(take, "transcript") ?? Text(entry, "transcript"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or NotSupportedException) { }
        return null;
    }

    private static string? Text(JsonElement entry, string name) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // Only a .wav of a sane size, inside the folder, reached without a link or junction that could lead out of it.
    private static string? SafeWav(string root, string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains(':') || relative.Split('/', '\\').Contains("..")) return null;
        try
        {
            var full = Path.GetFullPath(Path.Combine(root, relative));
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !full.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) return null;
            var file = new FileInfo(full);
            if (!file.Exists || file.Length > MaxWav) return null;
            for (FileSystemInfo? at = file; at is not null && at.FullName.Length > root.Length; at = at is FileInfo f ? f.Directory : ((DirectoryInfo)at).Parent)
                if (at.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
            return full;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }
}
