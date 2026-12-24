using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Media.Imaging;

namespace AgentDeck;

// The browser_ tools of a task in the person's own browser, for the engines that cannot attach to it themselves. Same names and arguments as in
// AgentDeck's tab, so a small model learns nothing new; what they reach is OwnBrowserClient.
public partial class MainWindow
{
    /// <summary>Test seam: what the connection starts instead of the real browser server.</summary>
    internal static Func<ProviderProcess>? TestBrowserServer;

    private async Task<string> OwnBrowserToolAsync(string name, JsonObject args, WorkspaceSession session, CancellationToken ct)
    {
        if (!settings.BrowserAccess || settings.GoingDark) return "Error: access to the person's own browser is off. They can turn it on in Settings, Computer and browser.";
        if (session.IsReadOnly?.Invoke() == true) return $"Error: this agent is read only, so it cannot use the person's {BrowserTool.Own.Name}. Tell the user what you would do instead.";
        if (session.OwnBrowserLink is not { } link)
        {
            session.OwnBrowserLink = link = new OwnBrowserClient(BrowserTool.Own, TestBrowserServer);
            session.Ended += link.Dispose;
            session.Stop.Register(link.Dispose);
        }
        var approved = link.Address; // the page on the card; a click or typing fails if the tab is on another site by then
        if (!await OwnBrowserApproval(session, name, args, link, ct)) return "Error: the user declined. Do not retry the same action.";
        string Arg(string key) => args[key]?.ToString() ?? throw new InvalidOperationException($"{key} is required.");
        AgentActivity.Report(ActivityKind.Browser, name);
        switch (name)
        {
            case "browser_open":
                var opened = await link.OpenAsync(BrowserAddress(Arg("url").Trim()), ct);
                return opened.StartsWith("Error:", StringComparison.Ordinal) ? opened : opened + await OwnSignInHint(link, ct);
            case "browser_read":
                var text = await link.ReadAsync(RefArg(args["from"]) ?? 0, Math.Clamp(RefArg(args["max_chars"]) ?? 12_000, 1, 100_000), ct);
                return text.StartsWith("Error:", StringComparison.Ordinal) ? text : await JevScreenAsync(name, text, ct) + await OwnSignInHint(link, ct);
            case "browser_elements": return await link.ElementsAsync(args["query"]?.ToString(), RefArg(args["from"]) ?? 0, Math.Clamp(RefArg(args["wait_seconds"]) ?? 3, 0, 30), ct)
                + (string.IsNullOrWhiteSpace(args["find"]?.ToString()) ? "" : "\n(find works only in AgentDeck's own Browser tab, so the picture was not looked at.)");
            case "browser_click": return await link.ClickAsync(RefArg(args["ref"]), args["text"]?.ToString(), approved, ct);
            case "browser_type": return await link.TypeAsync(RefArg(args["ref"]), args["field"]?.ToString(), Arg("text"), args["submit"]?.ToString() == "true", approved, ct);
            case "browser_screenshot":
                var (image, error) = await link.ScreenshotAsync(ct);
                if (image is null) return error;
                var folder = Path.Combine(data, "browser-shots"); Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".png");
                using (var source = new MemoryStream(image))
                using (var file = File.Create(path))
                {
                    var png = new PngBitmapEncoder(); // every reader of these files expects a PNG
                    png.Frames.Add(BitmapFrame.Create(source, BitmapCreateOptions.None, BitmapCacheOption.OnLoad));
                    png.Save(file);
                }
                session.CapturedImage = path;
                AddCapturedImage(path, session, "Browser screenshot");
                return JsonSerializer.Serialize(new { path });
            default: return $"Error: {name} works only in AgentDeck's own browser.";
        }
    }

    /// <summary>The gate Claude's and Codex's own-browser calls use, with the page and the control added so the card shows where the action lands.</summary>
    private Task<bool> OwnBrowserApproval(WorkspaceSession session, string name, JsonObject args, OwnBrowserClient link, CancellationToken ct) =>
        ConnectorApproval(session, "The agent in your signed-in " + BrowserTool.Own.Name, BrowserTool.Server, name,
            JsonSerializer.SerializeToElement(new JsonObject { ["browser"] = BrowserTool.Own.Name, ["page"] = link.Address, ["control"] = link.Describe(RefArg(args["ref"]), args[name == "browser_type" ? "field" : "text"]?.ToString()), ["arguments"] = args.DeepClone() }),
            ct, reads: DeckTools.IsReadOnly(name), full: !Approvals.AsksIn(session.Permission));

    private async Task<string> OwnSignInHint(OwnBrowserClient link, CancellationToken ct)
    {
        var kind = await link.SignInKindAsync(ct);
        if (kind.Length == 0 || !Uri.TryCreate(link.Address, UriKind.Absolute, out var site)) return "";
        if (kind == "code") return $"\n\n[AgentDeck: this page asks for a code. Ask the person to type it in {BrowserTool.Own.Name}, then go on when they say it is done.]";
        return "\n\n[AgentDeck: this page asks for a sign-in. " + (Vault.Load(store).FirstOrDefault(e => Vault.HostMatches(e.Site, site.IdnHost)) is { } saved
            ? $"A login is saved as '{saved.Label}': type {{{{vault:{saved.Label}.username}}}} and {{{{vault:{saved.Label}.password}}}} into its boxes with browser_type.]"
            : $"Call browser_ask_login with site {site.IdnHost}, or ask the person to sign in themselves in {BrowserTool.Own.Name}.]");
    }
}
