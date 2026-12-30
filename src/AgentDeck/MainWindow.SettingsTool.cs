using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDeck;

// settings_list and settings_update: an agent changes AgentDeck's settings when asked in the chat ("trust nexusmods for downloads").
// Every change goes through ApproveAsync with the old and new value on the card, so a web page cannot talk an agent into changing them.
public partial class MainWindow
{
    // Folders AgentDeck installs updates or runs programs from stay out of an agent's reach: one approved card would let it run anything.
    // BypassPermissions is the person's own switch in the effort menu: it would turn off every approval card after this one.
    // Going Dark is the person's own switch in Settings: an agent never turns it on (it changes routing and capture) or reads the tunnel path.
    // OwnBrowser is the person's own pick of which signed-in browser agents attach to, and OwnBrowserFirst of whether browser tasks go there by default.
    private static readonly string[] HiddenSettings = ["SetupComplete", "UpdateFolder", "GodsEyeDir", "WorldMonitorDir", "GoingDark", "GoingDarkTor", "TorMode", "TorDir", "VpnClient", "WireguardConf", "GoingDarkAllowRental", "TelemetryOff", "AllowPaidApiAuto", "BypassPermissions", "OwnBrowser", "OwnBrowserFirst"];

    internal static Dictionary<string, string[]> SettingChoices() => new()
    {
        ["ComputerUse"] = ["risky", "ask", "always", "never"],
        ["PermissionMode"] = RunModes,
        ["Mode"] = Coordinator.Modes,
        ["Effort"] = Smart.Efforts,
        ["OutputStyle"] = Smart.OutputStyles,
        ["Theme"] = Appearance.Themes,
        ["JarvisVoice"] = JarvisVoices,
        ["JarvisEngine"] = [.. VoiceEngines.Select(v => v.Id)],
    };

    /// <summary>What a change means for safety or money, said on the approval card.</summary>
    internal static string? SettingWarning(string name, string value) => (name, value.ToLowerInvariant()) switch
    {
        ("ClaudeCreditsOff", "false") => "This lets AgentDeck spend paid Claude credits.",
        ("ComputerUse", "always") => "Agents will use any app on this PC without asking.",
        ("BrowserControl", "true") => "Agents will click and type on any site in the Browser tab without asking.",
        ("BrowserAccess", "true") => "Agents can connect to your own browser.",
        ("PermissionMode", "full") => "Agents will make changes without asking first.",
        ("JevScreen", "false") => "Web pages and files will no longer be screened for hidden instructions.",
        ("JevPressCheck", "false") => "Jev will no longer add approval cards for clicks the built-in rules let through.",
        _ => null,
    };

    private static string Shown(object? value) => value switch
    {
        null => "(not set)",
        bool b => b ? "true" : "false",
        string[] { Length: 0 } => "(none)",
        string[] list => string.Join(", ", list),
        string { Length: 0 } => "(blank)",
        _ => value.ToString() ?? "",
    };

    internal static string SettingsList(Settings s)
    {
        var choices = SettingChoices();
        return "AgentDeck settings, name = current value. Change one with settings_update (lists take change add or remove).\n" + string.Join('\n',
            typeof(Settings).GetProperties().Where(p => !HiddenSettings.Contains(p.Name)).Select(p =>
                $"{p.Name} = {Shown(p.GetValue(s))}" + (choices.TryGetValue(p.Name, out var c) ? "  (one of: " + string.Join(", ", c) + ")"
                    : p.PropertyType.IsEnum ? "  (one of: " + string.Join(", ", Enum.GetNames(p.PropertyType)) + ")" : "")));
    }

    /// <summary>The settings after one change, and the change in words for the card. Checks the name, the type and the allowed values.</summary>
    internal static (Settings? Next, string Change, string? Warning, string? Error) ChangeSetting(Settings s, string? name, string? value, string? change)
    {
        var property = typeof(Settings).GetProperties().FirstOrDefault(p => p.Name.Equals(name?.Trim(), StringComparison.OrdinalIgnoreCase) && !HiddenSettings.Contains(p.Name));
        if (property is null) return (null, "", null, $"there is no setting called {name}. Call settings_list for the names.");
        var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
        var text = (value ?? "").Trim();
        var old = property.GetValue(s);
        object? next;
        string words;
        if (type == typeof(string[]))
        {
            string Clean(string item) => property.Name switch
            {
                nameof(Settings.TrustedDownloadSites) => DownloadSite(item.Contains("://") ? item : "https://" + item),
                nameof(Settings.LocalServers) => LocalServers.Parse(item) is null ? "" : item,
                nameof(Settings.SeoProxies) => ProxyRotation.Proxy(item) is null ? "" : item,
                _ => item,
            };
            var items = text.Split([',', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(i => (Raw: i, Clean: Clean(i))).ToArray();
            if (items.FirstOrDefault(i => i.Clean.Length == 0) is { Raw: { } bad }) return (null, "", null, $"{bad} is not a valid entry for {property.Name}.");
            var current = (string[]?)old ?? [];
            var kind = (change ?? "set").Trim().ToLowerInvariant();
            var list = (kind switch
            {
                "add" => current.Concat(items.Select(i => i.Clean)),
                "remove" => current.Where(c => !items.Any(i => i.Clean.Equals(c, StringComparison.OrdinalIgnoreCase))),
                _ => items.Select(i => i.Clean),
            }).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            next = list.Length == 0 ? null : list;
            words = kind is "add" or "remove" ? $"{property.Name}: {kind} {string.Join(", ", items.Select(i => i.Clean))}" : $"{property.Name} from {Shown(old)} to {Shown(next)}";
        }
        else
        {
            var valid = true;
            if (type == typeof(bool))
            {
                next = text.ToLowerInvariant() switch { "true" or "on" or "yes" or "enabled" or "enable" => true, "false" or "off" or "no" or "disabled" or "disable" => false, _ => null };
                valid = next is not null;
            }
            else if (type == typeof(int)) { next = int.TryParse(text, out var number) && number is >= 0 and <= 100_000 ? number : null; valid = next is not null; }
            else if (type.IsEnum) { next = Enum.GetNames(type).FirstOrDefault(n => n.Equals(text, StringComparison.OrdinalIgnoreCase)) is { } member ? Enum.Parse(type, member) : null; valid = next is not null; }
            else if (SettingChoices().TryGetValue(property.Name, out var allowed)) { next = allowed.FirstOrDefault(a => a.Equals(text, StringComparison.OrdinalIgnoreCase)); valid = next is not null; }
            else if (property.Name == nameof(Settings.LibraryPath)) { next = text.Length == 0 ? null : text; valid = text.Length == 0 || Directory.Exists(text); }
            else if (property.Name == nameof(Settings.LocalModel)) next = text.Length == 0 || text.Equals("automatic", StringComparison.OrdinalIgnoreCase) ? null : text;
            // The same checks the Settings window makes on save.
            else if (property.Name is nameof(Settings.UserBubble) or nameof(Settings.AgentBubble)) { next = text; valid = text.Length == 0 || Appearance.Parse(text) is not null; }
            else if (property.Name == nameof(Settings.SearxngUrl)) { next = WebSearch.Instance(text)?.AbsoluteUri; valid = text.Length == 0 || next is not null; }
            else next = text;
            if (!valid) return (null, "", null, $"{text} is not a valid value for {property.Name}." + (SettingChoices().TryGetValue(property.Name, out var options) ? " Use one of: " + string.Join(", ", options) + "." : ""));
            words = $"{property.Name} from {Shown(old)} to {Shown(next)}";
        }
        if (Shown(old) == Shown(next)) return (s, "", null, null);
        var node = JsonSerializer.SerializeToNode(s)!.AsObject();
        node[property.Name] = JsonSerializer.SerializeToNode(next, property.PropertyType);
        return (node.Deserialize<Settings>(), words, SettingWarning(property.Name, Shown(next)), null);
    }

    private async Task<string> SettingsToolAsync(string name, JsonObject args)
    {
        if (name == "settings_list") return SettingsList(settings);
        string? Arg(string key) => args[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : args[key]?.ToJsonString();
        var (_, change, warning, error) = ChangeSetting(settings, Arg("name"), Arg("value"), Arg("change"));
        if (error is not null) return "Error: " + error;
        if (change.Length == 0) return "No change: that setting already has that value.";
        var (ok, why) = await ApproveAsync("Change an AgentDeck setting?", change + (warning is null ? "" : "\n" + warning), true, persistent: true);
        if (!ok) return why;
        // Applied to the settings as they are now: they may have changed while the card waited.
        var (next, done, _, again) = ChangeSetting(settings, Arg("name"), Arg("value"), Arg("change"));
        if (again is not null) return "Error: " + again;
        if (done.Length == 0) return "No change: that setting already has that value.";
        ApplySettings(next!, done);
        Log("An agent changed a setting with approval");
        return "Changed " + done + "." + (done.StartsWith("Browser", StringComparison.Ordinal) ? " Restart AgentDeck for browser connections to pick it up." : "");
    }

    /// <summary>Saves one change made outside the Settings window and puts it to work. done is ChangeSetting's words for it.</summary>
    private void ApplySettings(Settings next, string done)
    {
        settings = next with { JevPrivacy = next.JevPrivacy && next.JevRouting };
        store.Save("settings", settings);
        if (done.StartsWith(nameof(Settings.PermissionMode), StringComparison.Ordinal)) RunMode.SelectedItem = settings.PermissionMode; // the composer's chip is what normal chats read
        LocalServers.Urls = settings.LocalServers ?? [];
        ApplyJarvis();
        FollowBrainSwitch();
        if (GoingDark.Effective(settings).BrainSearch && !Connectors.BrainUp) _ = StartBrainSearch(Library);
        BrowserTool.Enabled = settings.BrowserAccess && !settings.GoingDark;
        BrowserDriver.Control = BrowserTool.Control = settings.BrowserControl;
        CliAgent.GrokTools = settings.GrokTools;
        ApplyAppearance();
        UpdateHealth();
    }
}
