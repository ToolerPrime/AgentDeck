using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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
            case "browser_elements": return await link.ElementsAsync(args["query"]?.ToString(), RefArg(args["from"]) ?? 0, Math.Clamp(RefArg(args["wait_seconds"]) ?? 3, 0, 30), ct);
            case "browser_click": return await link.ClickAsync(RefArg(args["ref"]), args["text"]?.ToString(), ct);
            case "browser_type": return await link.TypeAsync(RefArg(args["ref"]), args["field"]?.ToString(), Arg("text"), args["submit"]?.ToString() == "true", ct);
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

    /// <summary>The same order as the approval of Claude's and Codex's own-browser calls: Never allow rules, then reads without a card, then the card, which Full skips.</summary>
    // shortcut: a stand-in while ConnectorApproval (d6b4619) is on another branch. After that merge the body is one call to it with DeckTools.IsReadOnly(name) as reads and !AsksIn as full.
    private async Task<bool> OwnBrowserApproval(WorkspaceSession session, string name, JsonObject args, OwnBrowserClient link, CancellationToken ct)
    {
        var rules = agentProfiles.FirstOrDefault(a => a.Id == session.AgentId)?.BlockRules ?? [];
        var details = new JsonObject { ["task"] = session.Goal, ["browser"] = BrowserTool.Own.Name, ["page"] = link.Address, ["tool"] = name, ["control"] = link.Describe(RefArg(args["ref"])), ["arguments"] = args.DeepClone() };
        if (NeverAllowed(rules, $"{BrowserTool.Own.Name} browser {name} {link.Address} {details["control"]} {args.ToJsonString()}"))
        {
            ComposerStatus.Text = $"Not run: {name} matches one of this agent's Never allow rules.";
            return false;
        }
        if (DeckTools.IsReadOnly(name) || rules.Length == 0 && !Approvals.AsksIn(session.Permission)) return true;
        return await ReviewToolAction($"Use your {BrowserTool.Own.Name}?", $"The agent wants to use {name} in your {BrowserTool.Own.Name}, where it acts in the accounts you are signed in to. Review this action before allowing it once.",
            details, ct, always: rules.Length > 0) && session.Active && !ct.IsCancellationRequested;
    }

    /// <summary>Every word of a rule of four letters or more appears in the call. With any rule set, a call none of them covers is shown to the person, never assumed fine.</summary>
    internal static bool NeverAllowed(string[] rules, string call) => rules.Any(r =>
        Regex.Matches(r.ToLowerInvariant(), @"[\p{L}\p{N}]{4,}").Select(m => m.Value.TrimEnd('s')).Except(["never", "allow", "anything", "ever", "with", "from", "using", "thi", "that", "tool"]).ToArray() is { Length: > 0 } words
        && words.All(w => call.Contains(w, StringComparison.OrdinalIgnoreCase)));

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
