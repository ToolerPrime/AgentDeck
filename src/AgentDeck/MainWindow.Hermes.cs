using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

public partial class MainWindow
{
    private HermesOptions HermesSettings => store.Load("hermes-runtime", new HermesOptions());
    /// <summary>Hermes as set up in Settings, or the exact xAI model on xAI's own API with the person's xAI key.</summary>
    private HermesOptions HermesFor(string? xaiModel) => xaiModel is null ? HermesSettings
        : HermesSettings with { On = true, Model = xaiModel, BaseUrl = Thinker.XaiUrl, Secret = store.Load<string?>("xai-key", null) };
    private string HermesProfile(string? agentId, string chatId) => Path.Combine(data, "hermes-profiles", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(agentId ?? "chat:" + chatId)))[..24]);
    private string HermesSummary() { var saved = HermesSettings; return !HermesClient.Installed(saved) ? "Not set up" : saved.On ? "On · " + saved.Model : "Off"; }
    /// <summary>Hermes is part of AgentDeck, so it lives in Settings; every older entry point lands on that page.</summary>
    private void ShowHermes(object sender, RoutedEventArgs e) => EditSettings("Hermes");

    private async Task CheckHermesAsync(HermesOptions options, CancellationToken ct)
    {
        HermesClient.Validate(options);
        using var cli = new ProviderProcess(options.Python, options.Source, ["-c", "import run_agent; import mcp; import tools.mcp.manager; print('AGENTDECK_HERMES_READY')"], new Dictionary<string, string> { ["PYTHONUTF8"] = "1", ["HERMES_HOME"] = HermesProfile(null, "health") });
        var result = await cli.ReadAllAsync(ct);
        if (await cli.ExitAsync(ct) != 0 || !result.Contains("AGENTDECK_HERMES_READY")) throw await cli.FailureAsync("Hermes runtime check", ct);
    }

    /// <summary>One step for the user: install the managed runtime if missing, pick a local model, check it, turn it on.</summary>
    internal async Task<HermesOptions> SetUpHermesAsync(Action<string> report, string? model, CancellationToken ct)
    {
        var saved = HermesSettings;
        if (!HermesClient.Installed(saved))
        {
            var destination = Path.Combine(data, "runtimes", "hermes"); Directory.CreateDirectory(destination);
            report("Installing Hermes. This takes a few minutes and needs internet, Git and uv.");
            using var cli = new ProviderProcess("powershell", destination, ["-NoProfile", "-File", Path.Combine(AppContext.BaseDirectory, "Hermes", "install.ps1"), "-Destination", destination]);
            await cli.ReadAllAsync(ct); if (await cli.ExitAsync(ct) != 0) throw await cli.FailureAsync("Hermes installation", ct);
            saved = saved with { Source = Path.Combine(destination, "source"), Python = Path.Combine(destination, "python", "Scripts", "python.exe") };
            store.Save("hermes-runtime", saved); // the install is kept even if the model step below fails
        }
        var local = roster.Models.Where(m => m.Source == "local").ToArray();
        model ??= saved.Model.Length > 0 ? saved.Model : HermesClient.Pick(local, settings.LocalModel)
            ?? throw new InvalidOperationException("Hermes is installed but needs a local model. Add one with /model in any chat, then come back.");
        var options = saved with { On = true, Model = model };
        if (local.Any(m => m.Name == model)) options = options with { BaseUrl = new HermesOptions().BaseUrl };
        report("Checking Hermes…");
        await CheckHermesAsync(options, ct);
        store.Save("hermes-runtime", options);
        return options;
    }

    private void BuildHermesPage(StackPanel body)
    {
        var saved = HermesSettings;
        TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("Muted"), FontSize = 12, Margin = new Thickness(0, 4, 0, 8) };
        TextBox Field(string label, string value) { var field = new TextBox { Text = value, MinHeight = 34, Margin = new Thickness(0, 4, 0, 10) }; System.Windows.Automation.AutomationProperties.SetName(field, label); return field; }
        var auto = new CheckBox { Content = new TextBlock { Text = "Let Smart routing pick Hermes for local agent tasks", TextWrapping = TextWrapping.Wrap }, IsChecked = saved.Auto, Margin = new Thickness(0, 6, 0, 8) };
        var source = Field("Hermes source folder", saved.Source); var python = Field("Hermes Python interpreter", saved.Python);
        var endpoint = Field("Hermes model endpoint", saved.BaseUrl); var customModel = Field("Hermes model name", saved.Model);
        var secret = new PasswordBox { MinHeight = 34, Margin = new Thickness(0, 4, 0, 10) }; System.Windows.Automation.AutomationProperties.SetName(secret, "Hermes model API key");
        string Ready(HermesOptions o) => !HermesClient.Installed(o) ? "Hermes is AgentDeck's built-in agent runtime. It is not set up on this PC yet."
            : o.On ? $"Hermes is on and uses {o.Model}. Pick Hermes as an agent's thinker, or let Smart routing use it."
            : "Hermes is installed but turned off.";
        var status = Note(Ready(saved));
        string? failed = null; // the last setup error, shown on the pill until the next try
        ConnStatus State() => failed is { } why ? new(ConnState.Failed, why) : !HermesClient.Installed(saved) ? new(ConnState.NotConnected, "Not set up")
            : saved.On ? new(ConnState.Connected, "On") : new(ConnState.NotConnected, "Off");
        var pill = StatusPill.Make(State(), "Hermes");
        pill.Margin = new Thickness(0, 0, 0, 6);
        var names = roster.Models.Where(m => m.Source == "local" && m.Completion).Select(m => m.Name).ToArray();
        var local = new ComboBox { Style = (Style)FindResource("DeckComboBox"), ItemsSource = names, SelectedItem = names.Contains(saved.Model) ? saved.Model : null, Margin = new Thickness(0, 4, 0, 10) };
        System.Windows.Automation.AutomationProperties.SetName(local, "Model Hermes uses");
        var setup = new Button { HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(14, 8, 14, 8), Background = (Brush)FindResource("Mint"), Foreground = (Brush)FindResource("Canvas") };
        var off = new Button { Content = "Turn Hermes off", Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
        var cancel = new Button { Content = "Cancel", Style = (Style)FindResource("QuietButton"), Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Left }; CancellationTokenSource? pending = null;
        cancel.Click += (_, _) => pending?.Cancel();
        void Refresh()
        {
            StatusPill.Set(pill, State(), "Hermes");
            setup.Content = !HermesClient.Installed(saved) ? "Set up Hermes" : saved.On ? "Check Hermes" : "Turn Hermes on";
            off.Visibility = saved.On ? Visibility.Visible : Visibility.Collapsed;
            source.Text = saved.Source; python.Text = saved.Python; endpoint.Text = saved.BaseUrl; customModel.Text = saved.Model;
        }
        async Task Run(string? model)
        {
            if (pending is not null) return; setup.IsEnabled = local.IsEnabled = false; cancel.Visibility = Visibility.Visible;
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(20)); pending = deadline;
            failed = null; StatusPill.Set(pill, ConnState.Checking, StatusPill.Checking, "Hermes");
            try { saved = await SetUpHermesAsync(text => status.Text = text, model, deadline.Token); status.Text = Ready(saved); if (names.Contains(saved.Model)) local.SelectedItem = saved.Model; }
            catch (Exception ex) { saved = HermesSettings; status.Text = ex is OperationCanceledException ? "Cancelled. Nothing was changed." : ShortError(ex); if (ex is not OperationCanceledException) failed = ShortError(ex); }
            finally { pending = null; setup.IsEnabled = local.IsEnabled = true; cancel.Visibility = Visibility.Collapsed; Refresh(); }
        }
        setup.Click += async (_, _) => await Run(local.SelectedItem as string);
        local.SelectionChanged += async (_, _) => { if (pending is null && local.SelectedItem is string name && name != saved.Model && HermesClient.Installed(saved)) await Run(name); };
        off.Click += (_, _) => { saved = saved with { On = false }; store.Save("hermes-runtime", saved); status.Text = Ready(saved); Refresh(); };
        body.Children.Add(status);
        Section(body, "Hermes", pill, setup, cancel, off, Note("Model Hermes uses"), local, Note("Hermes needs a model with 64K context. AgentDeck prepares that from the model you pick and leaves the original untouched."));
        var choose = new Button { Content = "Use existing Hermes checkout…", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 8) };
        choose.Click += (_, _) => { var dialog = new OpenFolderDialog { Title = "Choose the Hermes source folder containing run_agent.py" }; if (dialog.ShowDialog(this) == true) { source.Text = dialog.FolderName; var candidate = Path.Combine(dialog.FolderName, ".venv", "Scripts", "python.exe"); if (File.Exists(candidate)) python.Text = candidate; } };
        var browsePython = new Button { Content = "Choose Python interpreter…", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 8) };
        browsePython.Click += (_, _) => { var dialog = new OpenFileDialog { Title = "Choose Hermes' prepared Python interpreter", Filter = "Python executable|python.exe" }; if (dialog.ShowDialog(this) == true) python.Text = dialog.FileName; };
        var save = new Button { Content = "Save advanced settings", HorizontalAlignment = HorizontalAlignment.Left };
        save.Click += async (_, _) =>
        {
            save.IsEnabled = false;
            try
            {
                var options = saved with { Source = source.Text.Trim(), Python = python.Text.Trim(), Model = customModel.Text.Trim(), BaseUrl = endpoint.Text.Trim().TrimEnd('/'), Secret = secret.Password.Length > 0 ? Connectors.Protect(secret.Password) : saved.Secret, Auto = auto.IsChecked == true };
                if (options.On) { using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60)); await CheckHermesAsync(options, deadline.Token); }
                store.Save("hermes-runtime", options); saved = options; secret.Clear(); status.Text = "Advanced settings saved. " + Ready(saved); Refresh();
            }
            catch (Exception ex) { status.Text = ShortError(ex); }
            finally { save.IsEnabled = true; }
        };
        var test = new Button { Content = "Run read-only model and tool check", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
        test.Click += async (_, _) =>
        {
            if (preparing || activeRun is not null || project is null) { status.Text = "Finish the active task and choose a chat before running the check."; return; }
            preparing = true; test.IsEnabled = save.IsEnabled = ProjectsList.IsEnabled = false;
            var previous = workspaceSession; var previousScope = WorkspaceSession.Current.Value;
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3)); WorkspaceSession? scope = null;
            try
            {
                var options = HermesSettings; HermesClient.Validate(options);
                scope = new WorkspaceSession { ToolPipe = taskToolPipe, Root = project.Root, ProjectId = project.Id, Hermes = options, HermesHome = HermesProfile(null, "runtime-check"),
                    Needs = TaskNeeds.Analyze("List routines", null, false), RestrictTools = ["routine_list"], Stop = deadline.Token,
                    Invoke = (name, args, ct) => Dispatcher.InvokeAsync(() => WorkspaceTool(name, args, scope!, ct)).Task.Unwrap() };
                workspaceSession = scope; WorkspaceSession.Current.Value = scope;
                status.Text = "Checking the saved model and real read-only AgentDeck tool path…";
                await HermesClient.RunAsync("Use the provided routine_list tool once. Report how many routines the tool returned, then stop. Do not create or modify anything.", _ => { }, deadline.Token);
                if (scope.SuccessfulCalls == 0) throw new InvalidOperationException("The model did not execute the required read-only tool.");
                status.Text = "Live model response and authenticated AgentDeck tool execution passed. No routines were modified.";
            }
            catch (Exception ex) { status.Text = ShortError(ex); }
            finally { scope?.Dispose(); workspaceSession = previous; WorkspaceSession.Current.Value = previousScope; preparing = false; test.IsEnabled = save.IsEnabled = ProjectsList.IsEnabled = true; }
        };
        body.Children.Add(Fold("Advanced", "Own Hermes copy, remote model, live check", "", auto, choose, Note("Source folder"), source, Note("Python interpreter"), python, browsePython,
            Note("Model name"), customModel, Note("Model endpoint (OpenAI compatible)"), endpoint, Note("Model API key (blank keeps the saved one)"), secret, save, test));
        Refresh();
    }
}
