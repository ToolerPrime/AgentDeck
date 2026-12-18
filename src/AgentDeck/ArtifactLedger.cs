using System.IO;
using System.Security.Cryptography;

namespace AgentDeck;

/// <summary>The receipt for one saved file, the same for browser downloads, download_file, Nexus and a paired PC's download.</summary>
internal sealed record VerifiedDownload(string Path, long Bytes, string Sha256, string? ContentType, double Seconds)
{
    public const string TransportOnly = "transport-only";
    /// <summary>Where the bytes came from, without the query (a signed link carries its key there).</summary>
    public string Source { get; init; } = "";
    /// <summary>The download request this file belongs to; a retry of the same request keeps it.</summary>
    public string Operation { get; init; } = "";
    /// <summary>The paired PC that holds the file, or null for this PC. Path is then a path on that PC.</summary>
    public string? Device { get; init; }
    /// <summary>"transport-only": the SHA-256 was computed as the bytes arrived, which shows they arrived whole, not that they are the
    /// file asked for. "matched expected ...": compared with a checksum, length or exact name given before the download.</summary>
    public string Identity { get; init; } = TransportOnly;

    public string Describe() => Device is not null
        ? $"Verified on device {Device}, not transferred: {Path} ({NativeTools.Size(Bytes)}) is on that PC, not this one. SHA-256 {Sha256[..Math.Min(16, Sha256.Length)]}…"
        : $"Saved {System.IO.Path.GetFileName(Path)} ({NativeTools.Size(Bytes)}) to {System.IO.Path.GetDirectoryName(Path)}. " +
          $"Checked: the transfer completed, the content is a real file and not a web page. SHA-256 {Sha256[..Math.Min(16, Sha256.Length)]}… Took {Seconds:0.0}s. " +
          (Identity == TransportOnly ? "Identity: transfer check only; no published checksum or size was compared." : $"Identity: {Identity}.");
}

/// <summary>One file a task must end up with. Name may use *; Sha256 and Bytes, when known, come from the source's own listing.
/// A file on a paired PC counts only when AnyDevice is set (the task was to download on that PC).</summary>
internal sealed record ArtifactExpectation(string? Name = null, string? Sha256 = null, long? Bytes = null, bool AnyDevice = false)
{
    public bool Matches(VerifiedDownload file) => (AnyDevice || file.Device is null) && MainWindow.NameFits(System.IO.Path.GetFileName(file.Path), Name)
        && (string.IsNullOrWhiteSpace(Sha256) || Sha256.Trim().Equals(file.Sha256, StringComparison.OrdinalIgnoreCase)) && (Bytes is null || Bytes == file.Bytes);

    public override string ToString() => (Name ?? "a file") + (Sha256 is { Length: > 0 } ? " with SHA-256 " + Sha256.Trim().ToLowerInvariant() : "") + (Bytes is { } b ? $" of {b:N0} bytes" : "");
}

/// <summary>One download request as the agent made it: what it clicked or opened, on which page, into which folder, for which file.</summary>
internal sealed record DownloadRequest(string What, string Page, string Folder, string? Name, string? Sha256)
{
    /// <summary>A later call is the same request again when it acts on the same thing on the same page and asks for nothing that contradicts
    /// this one. A checksum or name it adds tightens the request; a different one makes it another request.</summary>
    public bool SameAs(DownloadRequest later) => What == later.What && Page == later.Page && string.Equals(Folder, later.Folder, StringComparison.OrdinalIgnoreCase)
        && Agrees(Name, later.Name) && Agrees(Sha256, later.Sha256);

    public DownloadRequest Tighten(DownloadRequest later) => this with { Name = Blank(Name) ? later.Name : Name, Sha256 = Blank(Sha256) ? later.Sha256 : Sha256 };

    private static bool Blank(string? s) => string.IsNullOrWhiteSpace(s);
    private static bool Agrees(string? a, string? b) => Blank(a) || Blank(b) || a!.Trim().Equals(b!.Trim(), StringComparison.OrdinalIgnoreCase);
}

internal static class ArtifactLedger
{
    /// <summary>The address without its query or fragment: a signed link's key stays out of receipts and logs.</summary>
    public static string Source(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.GetLeftPart(UriPartial.Path) : "";

    /// <summary>Which earlier request a file that just started belongs to (oldest first), or -1 when it is the current request's, or -2 for
    /// none. An earlier request it fits goes first: its click came first, so a file both could claim is most likely its late file.</summary>
    public static int Owner(string file, DownloadRequest? current, IReadOnlyList<DownloadRequest> earlier)
    {
        for (var i = 0; i < earlier.Count; i++) if (MainWindow.NameFits(file, earlier[i].Name)) return i;
        return current is not null && MainWindow.NameFits(file, current.Name) ? -1 : -2;
    }

    /// <summary>The expected items that have no receipt of their own. Each receipt counts for one item only, so two required files are not
    /// met by one, and a pattern that fits both items is matched where it leaves the most items met.</summary>
    public static ArtifactExpectation[] Unmet(IReadOnlyList<ArtifactExpectation> expected, IReadOnlyList<VerifiedDownload> receipts)
    {
        var owner = new int[receipts.Count];
        Array.Fill(owner, -1);
        bool Assign(int item, bool[] seen)
        {
            for (var r = 0; r < receipts.Count; r++)
                if (!seen[r] && expected[item].Matches(receipts[r]))
                {
                    seen[r] = true;
                    if (owner[r] < 0 || Assign(owner[r], seen)) { owner[r] = item; return true; }
                }
            return false;
        }
        return expected.Where((_, item) => !Assign(item, new bool[receipts.Count])).ToArray();
    }

    /// <summary>The file is still on this PC as its receipt says: there, the same length, the same SHA-256. A file on a paired PC cannot be
    /// checked from here and is kept as that PC's receipt. Hashes the whole file.</summary>
    public static bool StillValid(VerifiedDownload file)
    {
        if (file.Device is not null) return true;
        try
        {
            var info = new FileInfo(file.Path);
            if (!info.Exists || info.Length != file.Bytes) return false;
            using var stream = info.OpenRead();
            return Convert.ToHexString(SHA256.HashData(stream)).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>A name in the target folder that only this operation writes to, with the real extension kept (the browser's file checks
    /// go by it). The file becomes visible under its real name only once checked, through <see cref="Promote"/>.</summary>
    public static string Staging(string folder, string name, string operation) =>
        System.IO.Path.Combine(folder, $"{System.IO.Path.GetFileNameWithoutExtension(name)}.agentdeck-{operation[..Math.Min(12, operation.Length)]}{System.IO.Path.GetExtension(name)}");

    /// <summary>Moves a checked file to its name in the folder, or "name (2)" and on when that is taken. The move fails rather than replace
    /// a file, so one the person or another download saved under that name meanwhile is never overwritten.</summary>
    public static string Promote(string staged, string folder, string name)
    {
        var stem = System.IO.Path.GetFileNameWithoutExtension(name);
        var extension = System.IO.Path.GetExtension(name);
        for (var i = 1; i < 10_000; i++)
        {
            var path = System.IO.Path.Combine(folder, i == 1 ? name : $"{stem} ({i}){extension}");
            if (File.Exists(path) || Directory.Exists(path)) continue;
            try { File.Move(staged, path, overwrite: false); return path; }
            catch (IOException) when (File.Exists(path) || Directory.Exists(path)) { } // taken between the look and the move
        }
        throw new IOException("No free file name is left for " + name + ".");
    }
}
