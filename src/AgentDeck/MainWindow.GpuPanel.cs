using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace AgentDeck;

internal static class GpuWorkflows
{
    internal static LocalModel? Exact(IEnumerable<LocalModel> models, string source, string tag) =>
        models.FirstOrDefault(m => m.Source == source && m.Completion &&
            (m.Name.Equals(tag, StringComparison.OrdinalIgnoreCase) ||
             (!tag.Contains(':') && m.Name.Equals(tag + ":latest", StringComparison.OrdinalIgnoreCase))));

    internal static bool CanSelect(string? original, string? current, string? before, string? now, bool restricted, bool busy) =>
        !restricted && !busy && !string.IsNullOrEmpty(original) && original == current && before == now;

    internal static bool Supports(LocalModel m, int mode) => m.Completion && mode switch
    {
        0 => true,
        1 => m.Capabilities.Contains("tools"),
        2 => m.Vision,
        3 => m.Vision && m.Capabilities.Contains("tools"),
        _ => false
    };

    internal static bool ValidReply(JsonElement reply, string name) =>
        reply.Str("model") == name && reply.Get("done").ValueKind == JsonValueKind.True &&
        !string.IsNullOrWhiteSpace(reply.Get("message").Str("content"));
}

public partial class MainWindow
{
    private StackPanel GpuPanel(ComputeNode node, Window owner)
    {
        var panel = new StackPanel { Margin = new Thickness(0,8,0,16) };
        panel.Children.Add(new TextBlock { Text = node.Name, FontWeight = FontWeights.SemiBold, FontSize = 16 });
        var rentalId = node.Id.StartsWith("vast-existing-", StringComparison.Ordinal)
            ? node.Id["vast-existing-".Length..] : Rentals().FirstOrDefault(r => r.Provider == "Vast.ai" && r.NodeId == node.Id)?.Id;
        if (rentalId != null && PrivateRouting.Trustable(node)) panel.Children.Add(RemoteWorkspacePanel(node, rentalId, owner));
        var renderer = Muted("Ollama on this GPU | Checking local ComfyUI...");
        panel.Children.Add(renderer);
        async Task CheckRenderer()
        {
            var ready = await ComfyUi.UpAsync(ComfyUi.Local);
            renderer.Text = "GPU handles model inference. Media renderer on GPU: not paired. This PC's ComfyUI: " +
                (ready ? "online." : "offline or starting.") + " Terminal and files stay on this PC. Connectors use their own services.";
        }
        _ = CheckRenderer();
        var rate = Rentals().FirstOrDefault(r => r.NodeId == node.Id)?.PerHour ?? store.Load("gpu-rate:" + node.Id, 0d);
        panel.Children.Add(Muted($"{node.Gb:0.#} GiB VRAM   |   " + (rate > 0 ? $"Last rate ${rate:0.000}/hr   |   ${rate*24:0.00} per day before extras" : "Check provider for current rate")));
        if (node.Id.StartsWith("vast-existing-", StringComparison.Ordinal))
            panel.Children.Add(Muted("Closing AgentDeck leaves the instance running. Storage can still cost money while stopped."));
        if (node.Id.StartsWith("vast-existing-", StringComparison.Ordinal)) AddVastControls(panel,node,owner);
        if (rate > 0)
        {
            var budget = new TextBox { Text = "5", Width = 62, VerticalContentAlignment = VerticalAlignment.Center };
            var alert = Quiet("Set USD reminder");
            var row = new WrapPanel();
            row.Children.Add(budget); row.Children.Add(alert); panel.Children.Add(row);
            var note = Muted("Estimated spend from now while AgentDeck stays open. No automatic stop.");
            panel.Children.Add(note);
            alert.Click += (_, _) =>
            {
                if (!double.TryParse(budget.Text, out var dollars) || !double.IsFinite(dollars) || dollars <= 0 || dollars / rate > 720)
                { note.Text = "Enter a positive amount covering up to 30 days."; return; }
                var when = DateTimeOffset.Now.AddHours(dollars / rate);
                gpuReminders[node.Id] = (when, node.Name, dollars);
                note.Text = $"Reminder at {when:g} while AgentDeck stays open. Billing continues.";
            };
        }
        if (project is { } current && PrivateRouting.Trustable(node))
        {
            var trust = Quiet("");
            void PaintTrust() => trust.Content = privateDevices.GetValueOrDefault(current.Id) == node
                ? "Revoke this chat’s GPU access" : "Use this GPU for Smart routing in this chat";
            PaintTrust();
            trust.Click += (_, _) =>
            {
                if (project?.Id != current.Id || activeRun != null) return;
                if (privateDevices.GetValueOrDefault(current.Id) == node) privateDevices.Remove(current.Id);
                else if (!ChatLocalOnly(current.Id) && LeadershipFor(current.Id).Local != LocalPolicy.Strict &&
                    DeckBox.Show(owner, $"Trust {node.Name} in this chat until you revoke access or exit AgentDeck? Smart routing in both privacy modes may send prompts, history, attachments and tool results to this rented machine. Local tools still require their usual permissions.",
                    "Approve private GPU for this chat",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)==MessageBoxResult.Yes)
                    privateDevices[current.Id] = node;
                PaintTrust();
            };
            panel.Children.Add(trust);
            panel.Children.Add(Muted("Smart routing uses the approved GPU in this chat. Strict local chats stay on this PC. Image generation requires a separate renderer."));
        }
        var status = Muted("Checking remote inventory...");
        var memory = Muted("");
        var workflow = new ComboBox { Style = (Style)FindResource("DeckComboBox"), ItemsSource = new[] { "Chat, reasoning and code", "Coding agent with tools", "Image and document review", "Blender vision and tools" }, SelectedIndex = 0 };
        var picker = new ComboBox { Style = (Style)FindResource("DeckComboBox"), DisplayMemberPath = "Name", Margin = new Thickness(0,6,0,4) };
        var detail = Muted("");
        var actions = new WrapPanel();
        var refresh = Quiet("Refresh"); var test = Quiet("Test inference"); var use = Quiet("Use in chat"); var unload = Quiet("Unload from VRAM");
        foreach (var b in new[] {refresh,test,use,unload}) actions.Children.Add(b);
        var tag = new TextBox { MinHeight = 28 };
        System.Windows.Automation.AutomationProperties.SetName(tag, "Exact remote Ollama tag");
        var pull = Quiet("Download on remote GPU");
        var extra = new StackPanel();
        extra.Children.Add(Muted("Enter an exact Ollama tag. For downloads already in progress, wait and refresh above."));
        extra.Children.Add(tag); extra.Children.Add(pull);
        foreach (var control in new UIElement[] { memory,workflow,picker,detail,actions,status,new Expander { Header = "Add a remote model", Content = extra } }) panel.Children.Add(control);
        LocalModel[] models = [];
        void SelectModels()
        {
            var currentPick = Thinker.Parse(ActiveAgent?.Thinker)?.Model;
            var name = (picker.SelectedItem as LocalModel)?.Name ??
                models.FirstOrDefault(m => m.Label == currentPick || m.Id == currentPick)?.Name ??
                store.Load("gpu-last-model:" + node.Id, "");
            picker.ItemsSource = models.Where(m => GpuWorkflows.Supports(m, workflow.SelectedIndex)).ToArray();
            picker.SelectedItem = picker.Items.OfType<LocalModel>().FirstOrDefault(m => m.Name == name);
            if (picker.SelectedIndex < 0 && picker.Items.Count > 0 && name.Length == 0) picker.SelectedIndex = 0;
            if (picker.SelectedIndex < 0 && picker.Items.Count > 0)
            {
                Describe();
                detail.Text = $"Selected model {name} is unavailable for this workflow. Choose another model explicitly.";
                return;
            }
            Describe();
        }
        void Describe()
        {
            var m = picker.SelectedItem as LocalModel;
            test.IsEnabled = use.IsEnabled = unload.IsEnabled = m != null;
            detail.Text = m == null ? "No compatible model for this workflow. Refresh after the pull finishes." :
                $"{m.Bytes/1073741824d:0.0} GiB on disk   |   Reports {string.Join(", ", m.Capabilities)}";
        }
        workflow.SelectionChanged += (_, _) => SelectModels();
        picker.SelectionChanged += (_, _) => Describe();
        async Task Run(string label, Func<HttpClient,CancellationToken,Task<string>>? job = null)
        {
            if (!panel.IsEnabled) return;
            panel.IsEnabled = false; status.Text = label;
            if (job != null) gpuJobs.Add(node.Id);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(job == null ? 1 : 180));
            var ct = timeout.Token;
            try
            {
                using var client = ComputeDevices.Client(node);
                var result = job == null ? "" : await job(client,ct);
                var probe = await ComputeDevices.ProbeAsync(node,ct);
                models = ComputeDevices.Models([probe]);
                SelectModels();
                if (probe.Manifest == null) { status.Text = result + " " + probe.Status; memory.Text = "Offline"; return; }
                status.Text = $"{result} Inventory refreshed at {DateTime.Now:T}. {models.Length} fit the VRAM allowance.";
                memory.Text = "Ollama VRAM usage unavailable";
                using var shortWait = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                try
                {
                    var ps = await client.GetFromJsonAsync<JsonElement>("api/ps",shortWait.Token);
                    var entries = ps.Get("models").Items().ToArray();
                    if (ps.Get("models").ValueKind == JsonValueKind.Array)
                        memory.Text = entries.Length == 0 ? "Ollama has no models loaded" : "Loaded by Ollama | " + string.Join(", ", entries.Select(x => $"{x.Str("name")} {x.Get("size_vram").GetDouble()/1073741824d:0.0} GiB VRAM"));
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException) { }
                if (models.Any(m => !roster.Models.Any(r => r.Id == m.Id))) UpdateHealth();
            }
            catch (Exception ex) { status.Text = ShortError(ex); }
            finally { if (job != null) gpuJobs.Remove(node.Id); panel.IsEnabled = true; }
        }
        refresh.Click += async (_, _) => await Task.WhenAll(CheckRenderer(), Run("Checking remote inventory..."));
        test.Click += async (_, _) =>
        {
            if (picker.SelectedItem is not LocalModel m) return;
            await Run("Testing text inference on " + m.Name, async (client,ct) =>
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(TimeSpan.FromMinutes(3));
                using var response = await client.PostAsJsonAsync("api/chat", new { model=m.Name, stream=false, messages=new[] { new { role="user", content="Reply with just OK." } }, options=new { num_predict=256 } }, wait.Token);
                response.EnsureSuccessStatusCode();
                var reply = await response.Content.ReadFromJsonAsync<JsonElement>(wait.Token);
                if (!GpuWorkflows.ValidReply(reply,m.Name)) throw new InvalidOperationException("No completed text reply from the selected tag.");
                return "Text inference passed on " + m.Name + ".";
            });
        };
        use.Click += (_, _) =>
        {
            if (picker.SelectedItem is not LocalModel m) return;
            var choice = ModelOptions(ModelCatalog.ProviderOf(m.Name)).FirstOrDefault(o => o.Label == m.Label);
            if (choice == null || choice.Unavailable != null) { status.Text = choice?.Unavailable ?? "Refreshing the model picker. Try again shortly."; UpdateHealth(); return; }
            if (PrivateRouting.Trustable(node)) store.Save("gpu-setup-model", m.Name);
            store.Save("gpu-last-model:" + node.Id, m.Name); SelectChoice(choice.Choice); owner.Close();
        };
        unload.Click += async (_, _) =>
        {
            if (picker.SelectedItem is not LocalModel m || DeckBox.Show(owner, $"Unload {m.Name} on {node.Name}? This may affect other jobs. Files stay on disk.", "Unload remote model",MessageBoxButton.OKCancel,MessageBoxImage.Question) != MessageBoxResult.OK) return;
            await Run("Unloading...",async (client,ct) =>
            {
                using var response = await client.PostAsJsonAsync("api/generate",new { model=m.Name,keep_alive=0,stream=false },ct);
                response.EnsureSuccessStatusCode(); return "Unload requested.";
            });
        };
        pull.Click += async (_, _) =>
        {
            var name = tag.Text.Trim();
            if (name.Length is 0 or > 180 || name.Any(char.IsWhiteSpace)) { status.Text = "Enter an exact model tag."; return; }
            if (DeckBox.Show(owner,$"Download {name} to {node.Name}? This consumes remote disk and may incur network charges.","Remote download",MessageBoxButton.OKCancel,MessageBoxImage.Question) != MessageBoxResult.OK) return;
            await Run("Starting remote download...",async (client,ct) =>
            {
                await OllamaClient.PullAsync(name, s => status.Text = s, ct, client);
                return "Remote pull complete.";
            });
        };
        _ = Run("Checking remote inventory...");
        return panel;
    }

    private readonly Dictionary<string,(DateTimeOffset At,string Device,double Amount)> gpuReminders = [];
    private void CheckGpuReminders()
    {
        foreach (var item in gpuReminders.Where(x => x.Value.At <= DateTimeOffset.Now).ToArray())
        {
            gpuReminders.Remove(item.Key);
            Notify(NotifyEvent.Notification, $"{item.Value.Device} | ${item.Value.Amount:0.00} estimated runtime reminder. Check provider billing.");
        }
    }
}
