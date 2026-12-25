using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

// The composer's two pickers: the LLM (Smart routing, ChatGPT, Claude, Grok, Qwen, DeepSeek, other local families)
// and, next to it, that LLM's models. Models this PC cannot use stay visible, greyed out, with the reason.
public partial class MainWindow
{
    private static readonly HttpClient xai = new() { Timeout = TimeSpan.FromSeconds(15) };
    internal string[] grokModels = [];
    private const string OtherAgents = "Other agents";

    /// <summary>Which LLM a routing choice belongs to.</summary>
    internal static string ProviderOfChoice(string choice) =>
        choice.StartsWith("Codex") ? "ChatGPT" : choice.StartsWith("Claude") ? "Claude" : choice.StartsWith("Grok · ") || choice == "Grok Build" ? "Grok" : choice == "Gemini CLI" ? "Gemini"
        : choice is "Factory droid" or "Hermes" or "Ultron" || AcpClient.IsPick(choice) ? OtherAgents
        : ModelCatalog.ProviderOf(choice.StartsWith("Ollama · ") ? choice[9..] : choice);

    internal string[] LlmProviders() => ModelCatalog.Providers
        .Concat(roster.Models.Where(m => m.Completion).Select(m => ModelCatalog.ProviderOf(m.Name)).Order())
        .Append(OtherAgents).Distinct().ToArray();

    internal List<ModelOption> ModelOptions(string provider)
    {
        var s = Effective();
        var list = new List<ModelOption>();
        // What each engine's own toolkit covers, on top of AgentDeck's shared tools (browser, files, voice, transcripts, routines, apps).
        string[] codexKit = ["Web search", "Browse", "Code run", "Files", "Docs", "Vision", "Reasoning"], claudeKit = ["Browse", "Code run", "Files", "Docs", "Reasoning"],
            grokKit = ["Web search", "Browse", "Code run", "Reasoning"];
        var hermes = HermesClient.Installed(HermesSettings);
        switch (provider)
        {
            case "ChatGPT":
                var codexWhy = ToolPath.Find("codex") is null ? "Codex is not installed" : !roster.Codex ? "Codex is not signed in" : s.CodexPaused ? "Codex is paused or past its limit in Settings" : null;
                list.Add(new(provider, "Codex", "Default", codexKit, 92, codexWhy, ModelCatalog.GoodAt("codex")));
                list.AddRange(codexModels.Select(m => new ModelOption(provider, "Codex · " + m.Id, m.Label, codexKit, ModelCatalog.CodexScore(m.Id), codexWhy, ModelCatalog.GoodAt(m.Id))));
                break;
            case "Claude":
                var claudeWhy = ToolPath.Find("claude") is null ? "Claude Code is not installed" : !roster.Claude ? "Claude Code is not signed in" : s.ClaudePaused ? "Claude is paused or past its limit in Settings"
                    : !s.ClaudeCreditsOff ? "tick the usage credits box in Settings, Providers" : null;
                list.AddRange(ModelCatalog.Claude.Select(c => new ModelOption(provider, "Claude · " + c.Id, c.Label, claudeKit, c.Score, claudeWhy, ModelCatalog.GoodAt(c.Id))));
                break;
            case "Grok":
                // xAI's own CLI, signed in with a SuperGrok, X Premium or Cursor account instead of an API key: no key to paste, so it
                // leads the list. With Grok tools on in Settings it runs AgentDeck's tools; the API models below need an xAI key and Hermes.
                list.Add(new(provider, "Grok Build", "Grok Build (your Grok sign-in, no API key)", s.GrokTools ? ["Web search", "Reasoning", "Tools"] : ["Web search", "Reasoning"], 95, ToolPath.Find("grok") is null ? "Grok Build is not installed" : null));
                var grokWhy = !HermesClient.Installed(HermesSettings) ? "needs Hermes (Settings, Hermes) to run with tools" : store.Load<string?>("xai-key", null) is null ? "add an xAI API key first" : null;
                list.AddRange((grokModels.Length > 0 ? grokModels : ["grok-4"]).Select(id => new ModelOption(provider, "Grok · " + id, id, grokKit, 90, grokWhy, ModelCatalog.GoodAt(id))));
                break;
            case "Gemini":
                list.Add(new(provider, "Gemini CLI", "Gemini CLI (your Google sign-in)", ["Web search", "Reasoning"], 88, ToolPath.Find("gemini") is null ? "Gemini CLI is not installed (npm install -g @google/gemini-cli)" : null));
                break;
            case OtherAgents:
                list.Add(new(provider, "Ultron", "Watts", ["Tools", "Browse", "Files"], 70, UltronClient.Blocker(UltronSettings, s, false)));
                list.Add(new(provider, "Hermes", "Hermes (your Hermes model)", ["Tools", "Browse"], 60, HermesClient.Installed(HermesSettings) ? null : "Hermes is not set up (Settings, Hermes)"));
                list.Add(new(provider, "Factory droid", "Factory droid", ["Tools"], 80, ToolPath.Find("droid") is null ? "droid is not installed" : null));
                list.AddRange(AddedAgents().Select(a => new ModelOption(provider, AcpClient.Prefix + a.Name, a.Name, ["Tools"], 80, File.Exists(a.Command) ? null : "the program is not where it was")));
                break;
            default:
                foreach (var m in roster.Models.Where(m => m.Completion && ModelCatalog.ProviderOf(m.Name) == provider).OrderByDescending(ModelCatalog.Score))
                {
                    var off = settings.OffModels?.Contains(m.Id) == true || settings.OffModels?.Contains(m.Name) == true;
                    list.Add(new(provider, m.ViaOllama ? "Ollama · " + m.Label : m.Label, m.Label,
                        hermes && m.ViaOllama && m.ContextTokens >= 64000 ? [.. ModelCatalog.LocalTags(m), "Hermes tools"] : ModelCatalog.LocalTags(m), ModelCatalog.Score(m),
                        s.LocalPaused && m.Source != Venice.Source ? "local models are paused in Settings" : off ? "turned off in Settings, Providers" : null, ModelCatalog.GoodAt(m.Name, m)));
                }
                break;
        }
        foreach (var (p, name) in ModelCatalog.Suggested.Where(x => x.Provider == provider && roster.Models.All(m => m.Name != x.Name && m.Name != x.Name + ":latest")))
            list.Add(new(provider, "", name, ModelCatalog.Uncensored(name) ? ["Uncensored"] : [], 0, ModelCatalog.RentalGb(name) is > 0 and var gb ? $"Rental only · Find compute · {gb} GB" : "not installed · ollama pull " + name, ModelCatalog.GoodAt(name)));
        return list;
    }

    private void PickAgent(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = AgentChip, Placement = System.Windows.Controls.Primitives.PlacementMode.Top, VerticalOffset = -6 };
        var current = AgentPick.SelectedItem as string ?? SmartRouting;
        var currentProvider = current == SmartRouting || agentProfiles.Any(a => a.Name == current) ? current : ProviderOfChoice(current);
        foreach (var provider in LlmProviders().Prepend(SmartRouting))
        {
            var item = new MenuItem { Header = provider, Icon = Brand.Badge(provider == "ChatGPT" ? "Codex" : provider, 18), IsChecked = provider == currentProvider };
            item.Click += (_, _) => PickProvider(provider);
            menu.Items.Add(item);
        }
        var agents = agentProfiles.Where(a => !a.Archived).ToArray();
        if (agents.Length > 0)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = "Your agents", IsEnabled = false });
            foreach (var agent in agents)
            {
                var item = new MenuItem { Header = agent.Name, IsChecked = agent.Name == current };
                item.Click += (_, _) => SelectChoice(agent.Name, open: false);
                menu.Items.Add(item);
            }
        }
        menu.IsOpen = true;
    }

    /// <summary>Choosing an LLM keeps the model last used with it, or its first usable model. A model too big for this PC's graphics card is only a last resort; it can still be picked by name.</summary>
    internal void PickProvider(string provider)
    {
        if (provider == SmartRouting) { SelectChoice(SmartRouting); return; }
        store.Save("llm-provider", provider);
        var options = ModelOptions(provider);
        var last = store.Load<string?>("llm-model:" + provider, null);
        var tooBig = EffectiveRoster().Models.Except(FittingRoster().Models).Select(m => m.ViaOllama ? "Ollama · " + m.Label : m.Label).ToHashSet();
        var fitting = options.Where(o => o.Unavailable is null && o.Choice.Length > 0 && !tooBig.Contains(o.Choice)).ToArray();
        var choice = fitting.FirstOrDefault(o => o.Choice == last) ?? fitting.FirstOrDefault() ?? options.FirstOrDefault(o => o.Unavailable is null && o.Choice.Length > 0);
        if (choice is not null) SelectChoice(choice.Choice);
        else { ComposerStatus.Text = $"{provider}: no usable model yet. Open the model picker to see why."; RefreshChips(); PickModel(this, new RoutedEventArgs()); }
    }

    private void RememberChatChoice(string choice)
    {
        if (project is { } chat && string.IsNullOrEmpty(chat.Team) && !TeamScoped(chat.Id) && !routineRunning && !jarvisWorking)
            store.Save("chat-choice:" + chat.Id, choice);
    }

    internal static string? SavedChatChoice(string choice, IEnumerable<string> available) =>
        choice.Length > 0 && (PickedModel(choice) || available.Contains(choice)) ? choice : null;

    // open: false changes who answers in the chat you are in (the composer menu); the sidebar agent row opens that agent's own chat.
    internal void SelectChoice(string choice, bool open = true)
    {
        if (open && agentProfiles.FirstOrDefault(a => !a.Archived && a.Name == choice) is { } contact &&
            !OpenAgentConversation(contact)) return;
        if (AgentPick.ItemsSource is string[] items && !items.Contains(choice)) AgentPick.ItemsSource = items.Append(choice).ToArray();
        AgentPick.SelectedItem = choice;
        RememberChatChoice(choice);
        if (choice != SmartRouting && agentProfiles.All(a => a.Name != choice)) store.Save("llm-model:" + ProviderOfChoice(choice), choice);
        RefreshChips();
    }

    private async void PickModel(object sender, RoutedEventArgs e)
    {
        var current = AgentPick.SelectedItem as string ?? SmartRouting;
        var provider = current == SmartRouting || agentProfiles.Any(a => a.Name == current) ? store.Load("llm-provider", "ChatGPT") : ProviderOfChoice(current);
        if (provider == "Grok" && grokModels.Length == 0 && store.Load<string?>("xai-key", null) is { } key) await LoadGrokModels(key);
        var menu = new ContextMenu { PlacementTarget = ModelChip, Placement = System.Windows.Controls.Primitives.PlacementMode.Top, VerticalOffset = -6 };
        var options = ModelOptions(provider);
        var rows = new List<(MenuItem Item, string Text)>();
        if (options.Count > 8)
        {
            // Type to narrow a long model list: name, what it is good at and its tags all match.
            var filter = new TextBox { Style = (Style)FindResource("SearchBox"), Tag = "Search models", MinWidth = 300 };
            System.Windows.Automation.AutomationProperties.SetName(filter, "Search models");
            filter.TextChanged += (_, _) =>
            {
                var words = filter.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                foreach (var (row, text) in rows) row.Visibility = words.All(w => text.Contains(w, StringComparison.OrdinalIgnoreCase)) ? Visibility.Visible : Visibility.Collapsed;
            };
            filter.KeyDown += (_, k) =>
            {
                if (k.Key != System.Windows.Input.Key.Enter || rows.FirstOrDefault(r => r.Item.IsVisible && r.Item.IsEnabled).Item is not { } first) return;
                first.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); menu.IsOpen = false; k.Handled = true;
            };
            menu.Items.Add(new MenuItem { Header = filter, StaysOpenOnClick = true, Background = Brushes.Transparent, Padding = new Thickness(0) });
            menu.Opened += (_, _) => Dispatcher.BeginInvoke(() => filter.Focus(), System.Windows.Threading.DispatcherPriority.Input);
        }
        foreach (var option in options)
        {
            var header = new StackPanel();
            header.Children.Add(new TextBlock { Text = option.Label + (option.Score > 0 ? $"  ·  score {option.Score}" : ""), FontSize = 13 });
            if (option.GoodAt is { } good) header.Children.Add(new TextBlock { Text = "Good at: " + good, FontSize = 11.5 });
            var detail = option.Unavailable ?? string.Join(" · ", option.Tags);
            if (detail.Length > 0) header.Children.Add(new TextBlock { Text = detail, FontSize = 11, Foreground = (Brush)FindResource("Muted") });
            var item = new MenuItem { Header = header, IsChecked = option.Choice == current, IsEnabled = option.Unavailable is null, ToolTip = option.Unavailable };
            System.Windows.Automation.AutomationProperties.SetName(item, option.Label + (option.GoodAt is { } goodAt ? ", good at " + goodAt : "") + (option.Unavailable is { } why ? ", unavailable: " + why : ""));
            ToolTipService.SetShowOnDisabled(item, true);
            item.Click += (_, _) => SelectChoice(option.Choice);
            menu.Items.Add(item);
            rows.Add((item, $"{option.Label} {option.GoodAt} {string.Join(' ', option.Tags)}"));
        }
        if (provider == "Grok")
        {
            menu.Items.Add(new Separator());
            var add = new MenuItem { Header = store.Load<string?>("xai-key", null) is null ? "Add xAI API key…" : "Change xAI API key…" };
            add.Click += (_, _) => AskXaiKey();
            menu.Items.Add(add);
        }
        menu.IsOpen = true;
    }

    private async Task LoadGrokModels(string protectedKey)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.x.ai/v1/models");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Connectors.Unprotect(protectedKey));
            using var response = await xai.SendAsync(request);
            if (!response.IsSuccessStatusCode) { ComposerStatus.Text = $"xAI did not list models ({(int)response.StatusCode}). Check the key."; return; }
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            grokModels = json.RootElement.Get("data").Items().Select(m => m.Str("id") ?? "").Where(id => id.Contains("grok", StringComparison.OrdinalIgnoreCase)).Order().ToArray();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or System.Security.Cryptography.CryptographicException) { ComposerStatus.Text = "Could not reach xAI: " + ex.Message; }
    }

    private void AskXaiKey()
    {
        var box = new PasswordBox { MinHeight = 34, Margin = new Thickness(0, 8, 0, 12) };
        System.Windows.Automation.AutomationProperties.SetName(box, "xAI API key");
        var body = new StackPanel { Margin = new Thickness(22) };
        body.Children.Add(new TextBlock { Text = "Paste an xAI API key (console.x.ai). It is stored encrypted for your Windows account and used only for Grok requests.", TextWrapping = TextWrapping.Wrap });
        body.Children.Add(box);
        var save = new Button { Content = "Save", IsDefault = true, Padding = new Thickness(14, 6, 14, 6), HorizontalAlignment = HorizontalAlignment.Right };
        body.Children.Add(save);
        var dialog = new Window { Owner = LiveOwner(this), Title = "AgentDeck · xAI API key", Width = 440, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize, Background = (Brush)FindResource("Panel"), Content = body };
        save.Click += async (_, _) =>
        {
            if (box.Password.Trim().Length == 0) return;
            var key = Connectors.Protect(box.Password.Trim());
            store.Save("xai-key", key);
            dialog.Close();
            grokModels = [];
            await LoadGrokModels(key);
            PickProvider("Grok");
        };
        dialog.ShowDialog();
    }
}
