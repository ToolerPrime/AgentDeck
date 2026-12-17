using System.Globalization;

namespace AgentDeck;

/// <summary>What this build was made from: the git commit stamped in at build time (obj/BuildStamp.g.cs, written by the StampBuildInfo target), so an installed copy can prove which pushed commit it is.</summary>
internal static class BuildInfo
{
    public static readonly string Unknown = "unknown";

    /// <summary>Full 40-character commit SHA, or "unknown" when built outside git.</summary>
    public static string Commit => BuildStamp.Commit;
    public static string ShortCommit => Commit.Length >= 7 && Commit != Unknown ? Commit[..7] : Unknown;
    /// <summary>True when the working tree had uncommitted changes at build time. False if unknown; see <see cref="DirtyKnown"/>.</summary>
    public static bool Dirty => BuildStamp.Dirty == "true";
    public static bool DirtyKnown => BuildStamp.Dirty is "true" or "false";
    /// <summary>Product version without the "+sha" suffix, e.g. "0.7.412".</summary>
    public static string Version => BuildStamp.Version;
    /// <summary>When the build ran (UTC).</summary>
    public static DateTime? BuiltAt =>
        DateTime.TryParse(BuildStamp.BuiltAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    /// <summary>"v0.7.412 · a62e2a5 (dirty) · built 2026-12-17 09:30 UTC".</summary>
    public static string Describe() =>
        $"v{Version} · {ShortCommit}{(Dirty ? " (dirty)" : "")} · built {(BuiltAt is { } at ? at.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture) : Unknown)}";
}
