namespace AgentDeck;

public partial class MainWindow
{
    /// <summary>"v0.7.0 · a62e2a5": the version plus the commit the build came from, so two installs can be told apart. A build from a dirty tree says so.</summary>
    internal static string BuildLabel => "v" + BuildInfo.Version + (BuildInfo.ShortCommit != BuildInfo.Unknown ? " · " + BuildInfo.ShortCommit + (BuildInfo.Dirty ? "+dirty" : "") : "");
}
