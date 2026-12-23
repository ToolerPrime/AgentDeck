using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

// Ultron, AgentDeck's primary agent: setup, its Settings page, and the two things it asks the window for (approval, a stronger agent).
public partial class MainWindow
{
    internal UltronOptions UltronSettings => store.Load("ultron-runtime", new UltronOptions());
    /// <summary>Ultron as this agent runs it: on the agent's own local worker model when it names one, else on the model in Settings.
    /// A named model that is missing is still used, so the run fails with its name instead of moving to a subscription.</summary>
    internal UltronOptions UltronFor(AgentProfile? agent) => OwnUltronModel(agent) is { } worker
        ? UltronSettings with { Model = roster.Models.FirstOrDefault(m => m.Label == worker || m.Name == worker || m.Id == worker)?.Name ?? worker, Secret = null,
            BaseUrl = worker.StartsWith(RuntimeAttestation.ModelPrefix, StringComparison.Ordinal) ? UltronClient.ManagedUrl : UltronClient.OllamaUrl }
        : UltronSettings;
    /// <summary>The local model this Ultron agent is pinned to, or null. Such an agent is not offered ask_agent either: it never spends a subscription.</summary>
    internal static string? OwnUltronModel(AgentProfile? agent) => agent is { Thinker: "Ultron", Worker: { Length: > 0 } worker } && worker != AgentKit.Auto ? worker : null;
    private UltronOptions UltronFor(string? agentId) => UltronFor(agentProfiles.FirstOrDefault(a => a.Id == agentId));
    private string UltronHome => Path.Combine(data, "ultron");
    private string UltronSummary() { var o = UltronSettings; return !UltronClient.Installed(o) ? "Not set up" : !o.On ? "Off" : (o.Primary ? "Primary agent · " : "On · ") + o.Model; }

    private void ShowUltron(object sender, RoutedEventArgs e) => EditSettings("Ultron");

    /// <summary>The approval gate for an engine's own tools. The session is set here because the call comes from the engine's reader, not the chat's flow.</summary>
    private async Task<(bool Ok, string Why)> ApproveForAsync(WorkspaceSession session, string title, string detail, bool ask)
    {
        if (!session.Active) return (false, "Error: this task has ended.");
        WorkspaceSession.Current.Value = session;
        return await ApproveAsync(title, detail, ask);
    }

    /// <summary>Claude Code or Codex, when signed in, not paused and allowed in this delegation chain.</summary>
    private McpPick? StrongerAgent(DelegationChain? chain = null) => new[] { (Id: "claude", On: roster.Claude), (Id: "codex", On: roster.Codex) }.Where(a => a.On)
        .Select(a => McpAgents.Resolve(a.Id, Effective(), roster.Models, chain ?? DelegationChain.Current, ToolPath.Find)).FirstOrDefault(p => p.Refusal is null);

    private async Task<string> AskStrongerAgentAsync(WorkspaceSession session, string task, CancellationToken ct)
    {
        if (!session.Active || StrongerAgent(ChildChain(session.ProjectId)) is not { } pick) return "Error: no stronger agent is available right now. Answer with what you know and say what is missing.";
        var (child, why) = StartChild(session, task, pick, false);
        if (child is null) return why;
        routeTrace?.Ok($"Ultron handed part of this to {pick.Label}");
        return await FinishChildAsync(child, ct);
    }

    /// <summary>The user's own default, else the model Ultron was tested with, else the smallest fit. DeepSeek R1 and uncensored remixes list tools but rarely call them.</summary>
    internal static string? PickUltronModel(LocalModel[] models, string? preferred)
    {
        var local = models.Where(m => m.Source == "local").ToArray();
        var able = local.Where(m => m.Name == preferred || !m.Name.Contains("deepseek-r1", StringComparison.OrdinalIgnoreCase) && !ModelCatalog.Uncensored(m.Name)).ToArray();
        return HermesClient.Pick(able, preferred ?? "qwen3.5:9b") ?? HermesClient.Pick(local, preferred);
    }

    /// <summary>One step for the user: install the pinned runtime if missing, pick a local model, check it starts, turn it on.</summary>
    internal async Task<UltronOptions> SetUpUltronAsync(Action<string> report, UltronOptions wanted, CancellationToken ct)
    {
        var options = wanted;
        if (!UltronClient.Installed(options))
        {
            var destination = Path.Combine(data, "runtimes", "ultron"); Directory.CreateDirectory(destination);
            report("Installing Ultron. This takes a minute or two and needs internet, Git and uv.");
            using var cli = new ProviderProcess("powershell", destination, ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(AppContext.BaseDirectory, "Ultron", "install.ps1"), "-Destination", destination]);
            await cli.ReadAllAsync(ct); if (await cli.ExitAsync(ct) != 0) throw await cli.FailureAsync("Ultron installation", ct);
            options = options with { Source = Path.Combine(destination, "source"), Python = Path.Combine(destination, "python", "Scripts", "python.exe") };
            store.Save("ultron-runtime", UltronSettings with { Source = options.Source, Python = options.Python }); // the install is kept even if a step below fails
        }
        if (options.Model.Length == 0)
            options = options with { Model = PickUltronModel(roster.Models, settings.LocalModel) ?? throw new InvalidOperationException("Ultron is installed but needs a model. Pick GPT or Claude on your subscription below, or add a local model that can use tools with /model in any chat.") };
        options = options with { On = true };
        if (UltronClient.OnSubscription(options) && UltronClient.Blocker(options, settings, false) is { } paused) throw new InvalidOperationException(paused);
        report("Checking Ultron…");
        await UltronClient.CheckAsync(options, UltronHome, ct);
        store.Save("ultron-runtime", options);
        return options;
    }

    private void BuildUltronPage(StackPanel body)
    {
        var saved = UltronSettings;
        TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("Muted"), FontSize = 12, Margin = new Thickness(0, 4, 0, 8) };
        TextBox Field(string label, string value) { var field = new TextBox { Text = value, MinHeight = 34, Margin = new Thickness(0, 4, 0, 10) }; AutomationProperties.SetName(field, label); return field; }
        CheckBox Switch(string text, bool on) => new() { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, IsChecked = on, Margin = new Thickness(0, 6, 0, 2) };
        string Ready() => !UltronClient.Installed(saved) ? "Ultron is AgentDeck's primary agent: it opens apps, works websites in its own browser window, finds files and remembers what you ask it to. It is not set up on this PC yet."
            : !saved.On ? "Ultron is installed but turned off. AgentDeck routes work as it did before."
            : saved.Primary ? $"Ultron takes everyday requests first, with {saved.Model}. Coding, images, connected apps and hard tasks go to your other agents."
            : $"Ultron is on with {saved.Model}. Pick Ultron under the chat to use it.";
        var status = Note(Ready());
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        string? failed = null; // the last setup or check error, shown on the pill until the next try
        ConnStatus State() => failed is { } why ? new(ConnState.Failed, why) : !UltronClient.Installed(saved) ? new(ConnState.NotConnected, "Not set up")
            : !saved.On ? new(ConnState.NotConnected, "Off") : new(ConnState.Connected, saved.Primary ? "On, primary agent" : "On");
        var pill = StatusPill.Make(State(), "Ultron");
        pill.Margin = new Thickness(0, 0, 0, 6);
        var names = roster.Models.Where(m => m is { Source: "local", Completion: true, ViaOllama: true } && m.Capabilities.Contains("tools")).Select(m => m.Name).ToArray();
        var ggufNames = roster.Models.Where(m => m.GgufPath is not null).Select(m => m.Name).ToArray(); // served by AgentDeck's own managed llama-server
        var gguf = new ComboBox { Style = (Style)FindResource("DeckComboBox"), ItemsSource = ggufNames, Margin = new Thickness(0, 4, 0, 10) };
        AutomationProperties.SetName(gguf, "GGUF model Ultron uses");
        var local = new ComboBox { Style = (Style)FindResource("DeckComboBox"), ItemsSource = names, Margin = new Thickness(0, 4, 0, 10) };
        AutomationProperties.SetName(local, "Model Ultron uses");
        var planNames = UltronClient.Subscriptions.Select(s => s.Model).ToArray();
        var plan = new ComboBox { Style = (Style)FindResource("DeckComboBox"), ItemsSource = planNames, Margin = new Thickness(0, 4, 0, 10) };
        AutomationProperties.SetName(plan, "Subscription model Ultron uses");
        var primary = Switch("Primary agent: take everyday requests first on Smart routing", saved.Primary);
        var desktop = Switch("Let Ultron use the mouse and keyboard", saved.Desktop);
        var talk = Switch("Talk with Ultron: say \u201CUltron\u201D or click his red button, then ask", saved.Talk);
        var readReplies = Switch("Read his answers to typed messages out loud too", saved.ReadReplies);
        var forJarvis = Switch("Let Jarvis use Ultron's brain and tools", saved.ForJarvis);
        var jarvisReads = Switch("Let Jarvis read answers to typed messages out loud", saved.JarvisReads);
        var voice = new ComboBox { Style = (Style)FindResource("DeckComboBox"), ItemsSource = JarvisVoices.Select(JarvisVoiceName).ToArray(), SelectedItem = JarvisVoiceName(saved.Voice), Margin = new Thickness(0, 4, 0, 10) };
        AutomationProperties.SetName(voice, "Ultron's voice");
        var hear = new Button { Content = "Hear Ultron", Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Left };
        hear.Click += async (_, _) =>
        {
            hear.IsEnabled = false;
            if (!File.Exists(KokoroModel)) hear.Content = "Downloading the voice once (164 MB)\u2026";
            await LoadVoiceAsync(null);
            hear.Content = "Hear Ultron"; hear.IsEnabled = true;
            await SayAsync("I am awake. Your machine is in good hands. Tell me what you want done.", who: "Ultron", show: false);
        };
        var endpoint = Field("Ultron model endpoint", saved.BaseUrl); var customModel = Field("Ultron model name", saved.Model);
        var secret = new PasswordBox { MinHeight = 34, Margin = new Thickness(0, 4, 0, 10) }; AutomationProperties.SetName(secret, "Ultron model API key");
        var setup = new Button { HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(14, 8, 14, 8), Background = (Brush)FindResource("Mint"), Foreground = (Brush)FindResource("Canvas") };
        var off = new Button { Content = "Turn Ultron off", Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
        var cancel = new Button { Content = "Cancel", Style = (Style)FindResource("QuietButton"), Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Left };
        var save = new Button { Content = "Save and check", HorizontalAlignment = HorizontalAlignment.Left };
        CancellationTokenSource? pending = null;
        cancel.Click += (_, _) => pending?.Cancel();
        var refreshing = false;
        void Refresh()
        {
            refreshing = true;
            StatusPill.Set(pill, State(), "Ultron");
            setup.Content = !UltronClient.Installed(saved) ? "Set up Ultron" : saved.On ? "Check Ultron" : "Turn Ultron on";
            off.Visibility = saved.On ? Visibility.Visible : Visibility.Collapsed;
            local.SelectedItem = saved.BaseUrl == UltronClient.OllamaUrl && names.Contains(saved.Model) ? saved.Model : null;
            gguf.SelectedItem = UltronClient.IsManagedGguf(saved) && ggufNames.Contains(saved.Model) ? saved.Model : null;
            plan.SelectedItem = UltronClient.Subscriptions.Where(s => s.Url == saved.BaseUrl).Select(s => s.Model).FirstOrDefault();
            primary.IsChecked = saved.Primary; desktop.IsChecked = saved.Desktop; talk.IsChecked = saved.Talk; readReplies.IsChecked = saved.ReadReplies; forJarvis.IsChecked = saved.ForJarvis; jarvisReads.IsChecked = saved.JarvisReads;
            endpoint.Text = saved.BaseUrl; customModel.Text = saved.Model;
            refreshing = false;
        }
        async Task Run(UltronOptions wanted)
        {
            if (pending is not null) return;
            setup.IsEnabled = local.IsEnabled = gguf.IsEnabled = plan.IsEnabled = save.IsEnabled = primary.IsEnabled = desktop.IsEnabled = off.IsEnabled = false; cancel.Visibility = Visibility.Visible;
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(15)); pending = deadline;
            failed = null; StatusPill.Set(pill, ConnState.Checking, StatusPill.Checking, "Ultron");
            try { saved = await SetUpUltronAsync(text => status.Text = text, wanted, deadline.Token); ApplyJarvis(); secret.Clear(); status.Text = Ready(); }
            catch (Exception ex) { saved = UltronSettings; status.Text = ex is OperationCanceledException ? "Cancelled. Your Ultron settings were not changed." : ShortError(ex); if (ex is not OperationCanceledException) failed = ShortError(ex); }
            finally { pending = null; setup.IsEnabled = local.IsEnabled = gguf.IsEnabled = plan.IsEnabled = save.IsEnabled = primary.IsEnabled = desktop.IsEnabled = off.IsEnabled = true; cancel.Visibility = Visibility.Collapsed; Refresh(); }
        }
        setup.Click += async (_, _) => await Run(saved);
        local.SelectionChanged += async (_, _) => { if (!refreshing && local.SelectedItem is string name) { var next = saved with { Model = name, BaseUrl = UltronClient.OllamaUrl, Secret = null }; if (UltronClient.Installed(saved)) await Run(next); else saved = next; } };
        gguf.SelectionChanged += async (_, _) => { if (!refreshing && gguf.SelectedItem is string name) { var next = saved with { Model = name, BaseUrl = UltronClient.ManagedUrl, Secret = null }; if (UltronClient.Installed(saved)) await Run(next); else saved = next; } };
        plan.SelectionChanged += async (_, _) =>
        {
            if (refreshing || plan.SelectedIndex < 0) return;
            var pick = UltronClient.Subscriptions[plan.SelectedIndex];
            var next = saved with { Model = pick.Model, BaseUrl = pick.Url, Secret = null };
            if (UltronClient.Installed(saved)) await Run(next); else saved = next;
        };
        void Keep(UltronOptions next) { if (refreshing) return; saved = next; store.Save("ultron-runtime", saved); status.Text = Ready(); Refresh(); }
        primary.Click += (_, _) => Keep(saved with { Primary = primary.IsChecked == true });
        desktop.Click += (_, _) => Keep(saved with { Desktop = desktop.IsChecked == true });
        talk.Click += (_, _) => { Keep(saved with { Talk = talk.IsChecked == true }); ApplyJarvis(); };
        readReplies.Click += (_, _) => { Keep(saved with { ReadReplies = readReplies.IsChecked == true }); if (saved.ReadReplies) _ = LoadVoiceAsync(null); else StopVoice(); };
        forJarvis.Click += (_, _) => Keep(saved with { ForJarvis = forJarvis.IsChecked == true });
        jarvisReads.Click += (_, _) => { Keep(saved with { JarvisReads = jarvisReads.IsChecked == true }); if (saved.JarvisReads) _ = LoadVoiceAsync(null); else StopVoice(); };
        voice.SelectionChanged += (_, _) => Keep(saved with { Voice = JarvisVoices[Math.Max(0, voice.SelectedIndex)] });
        off.Click += (_, _) => { Keep(saved with { On = false }); UltronClient.Stop(); ApplyJarvis(); };
        save.Click += async (_, _) => await Run(saved with { BaseUrl = endpoint.Text.Trim().TrimEnd('/'), Model = customModel.Text.Trim(), Secret = secret.Password.Length > 0 ? Connectors.Protect(secret.Password)
            : endpoint.Text.Trim().TrimEnd('/') == saved.BaseUrl ? saved.Secret : null }); // a saved key never goes to a different endpoint
        body.Children.Add(status);
        Section(body, "Ultron", pill, setup, cancel, off, Note("Model Ultron uses"), local, Note("Runs on this PC with a 32K context. A stronger model follows long instructions better; 9B or larger is a good start."),
            Note("Or a GGUF model served by AgentDeck's own runtime, with Ollama stopped"), gguf,
            Note("Or GPT or Claude on your subscription. Auto picks the provider and model for each task: a light GPT model for quick asks, a stronger one (or Claude) for hard ones"), plan,
            Note("Uses your Codex (ChatGPT) or Claude Code sign-in, never API credits. Each step Ultron takes is one request on that plan, and your messages and tool results go to OpenAI or Anthropic. Slower per step than a local model; chats set to local models only will not use it."));
        Section(body, "What it may do", primary, desktop,
            Note("Mouse and keyboard control asks once per app and never works in terminals, File Explorer, system windows, code editors or AgentDeck itself. Sites you did not name, closing apps, moving files, purchases and power actions always follow the chat's approval setting."));
        Section(body, "Voice", talk, readReplies, Note("Voice"), voice, hear,
            Note("He listens for his name with Windows speech recognition, writes down what you say with Whisper and speaks, all on this PC. The voice downloads once (164 MB). Say \u201CUltron, stop\u201D to cut him off or cancel a run, or \u201CUltron, stop listening\u201D to close the mic."));
        Section(body, "Jarvis", forJarvis, jarvisReads,
            Note("Jarvis keeps his name, voice and look, and Ultron's engine does the work, except Skyrim modding. Screen control works for him too, with the switch above. Ultron gets the HUD's weather, markets and headlines when you speak to him. Tasks Ultron cannot take go to your other agents as before. If you turn on both read-aloud switches, Ultron reads his own answers and Jarvis reads the rest."));
        body.Children.Add(Fold("Advanced", "Another model endpoint", "", Note("OpenAI-compatible endpoint. An endpoint other than Ollama on this PC counts as a cloud model: your messages and tool results go there, and chats set to local models only will not use Ultron."), endpoint,
            Note("Model name"), customModel, Note("API key (blank keeps the saved one for the same endpoint)"), secret, save));
        Refresh();
    }
}
