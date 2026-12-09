namespace AgentDeck;

internal sealed record Project(string Id, string Name, string? Root, string Profile, string? Validation = null);
internal sealed record Attachment(string Name, string Path, long Bytes, int Width, int Height)
{
    public bool IsImage => Width > 0 && Height > 0;
    public string Detail => IsImage ? $"{Width} × {Height} px" : $"{Bytes:N0} bytes";
}
internal sealed record Entry(string Author, string Text, Attachment[] Attachments);
internal sealed record Settings(bool ClaudePaused = true, bool CodexPaused = false, string Mode = "Automatic balanced",
    string? LocalModel = null, bool SetupComplete = false, bool LocalPaused = false, Agent ManualAgent = Agent.Codex, bool ClaudeCreditsOff = false, string PermissionMode = "Ask", int ObjectiveConcurrency = 2, bool BrowserAccess = false, bool ClearBrowserWhenHidden = true, bool LimitHandoff = true, bool EmbeddedBrowserAccess = false);
internal sealed record LimitWindow(string Label, double? UsedPercent, DateTimeOffset? ResetsAt, string? Status = null)
{
    public static string Name(int? minutes) => minutes switch
    {
        300 => "5-hour limit",
        10080 => "Weekly limit",
        null => "Limit",
        < 1440 => $"{minutes / 60}-hour limit",
        _ => $"{minutes / 1440}-day limit",
    };

    // Unix seconds, or milliseconds when the value is too large to be seconds.
    public static DateTimeOffset FromUnix(double value) => value > 1e12
        ? DateTimeOffset.FromUnixTimeMilliseconds((long)value) : DateTimeOffset.FromUnixTimeSeconds((long)value);
}
