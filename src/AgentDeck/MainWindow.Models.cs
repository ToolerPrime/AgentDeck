using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AgentDeck;

internal sealed record Hardware(double RamGb, double VramGb, string Gpu);
internal sealed record Quant(string Tag, long Bytes);
internal sealed record ModelPick(string Repo, long Downloads, int Likes, Quant? Quant, string Fit);

// Hugging Face model search: find GGUF models, size them against this PC, and pull the chosen quant through Ollama.
public partial class MainWindow
{
    private static readonly HttpClient Hub = new() { BaseAddress = new Uri("https://huggingface.co/"), DefaultRequestHeaders = { { "User-Agent", "AgentDeck" } }, Timeout = TimeSpan.FromSeconds(20) };
    // Best quality first; the first one that fits wins.
    private static readonly string[] QuantOrder = ["Q8_0", "Q6_K", "Q5_K_M", "Q4_K_M", "IQ4_XS", "Q4_K_S", "Q3_K_M", "Q3_K_S", "Q2_K"];
    private static readonly string[] Trusted = ["Qwen", "unsloth", "bartowski", "ggml-org", "lmstudio-community", "google", "microsoft", "meta-llama", "mistralai", "deepseek-ai", "ibm-granite", "nvidia"];
    private static readonly (string Label, string Query)[] Goals =
        [("Coding", "coder"), ("Chat", "instruct"), ("Reasoning", "reasoning"), ("Vision", "vl"), ("Small and fast", "1.5b")];
    private static Hardware? hardware;

    [GeneratedRegex(@"(?<![A-Za-z0-9])(I?Q\d(?:_[A-Z0-9]+)*|BF16|F16)(?=[.-])", RegexOptions.IgnoreCase)]
    private static partial Regex QuantTag();

    internal static Hardware DetectHardware()
    {
        var ram = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1073741824.0;
        try
        {
            using var smi = Process.Start(new ProcessStartInfo("nvidia-smi", "--query-gpu=name,memory.total --format=csv,noheader,nounits")
                { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
            var line = smi.StandardOutput.ReadLine();
            smi.WaitForExit(5000);
            if (line?.Split(',') is [var name, var mb] && double.TryParse(mb, out var vram))
                return new Hardware(ram, vram / 1024, name.Trim());
        }
        catch (System.ComponentModel.Win32Exception) { } // no NVIDIA driver: CPU and shared memory only
        return new Hardware(ram, 0, "No NVIDIA GPU found");
    }

    // ponytail: 1.5 GB covers context and runtime for ~8k tokens; long contexts need more.
    internal static string Fit(long bytes, Hardware pc)
    {
        var gb = bytes / 1073741824.0 + 1.5;
        return gb <= pc.VramGb ? "Runs on your GPU" : gb <= pc.RamGb * 0.7 ? "Fits in RAM (slower, CPU)" : "Too big for this PC";
    }

    internal static Quant? BestQuant(IEnumerable<Quant> quants, Hardware pc)
    {
        var ranked = quants.Where(q => Array.IndexOf(QuantOrder, q.Tag.ToUpperInvariant()) >= 0).OrderBy(q => Array.IndexOf(QuantOrder, q.Tag.ToUpperInvariant())).ToArray();
        return ranked.FirstOrDefault(q => Fit(q.Bytes, pc) == "Runs on your GPU")
            ?? ranked.FirstOrDefault(q => q.Tag.Equals("Q4_K_M", StringComparison.OrdinalIgnoreCase) && Fit(q.Bytes, pc) != "Too big for this PC")
            ?? ranked.LastOrDefault(q => Fit(q.Bytes, pc) != "Too big for this PC")
            ?? ranked.LastOrDefault();
    }

    internal static Quant[] Quants(JsonElement tree) => tree.EnumerateArray()
        .Select(f => (Path: f.GetProperty("path").GetString() ?? "", Size: f.TryGetProperty("size", out var s) ? s.GetInt64() : 0))
        .Where(f => f.Path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) && !f.Path.Contains("mmproj", StringComparison.OrdinalIgnoreCase))
        .Select(f => (Tag: QuantTag().Match(System.IO.Path.GetFileName(f.Path)).Value, f.Size, Split: Regex.IsMatch(f.Path, @"-\d{5}-of-\d{5}")))
        .Where(f => f.Tag.Length > 0)
        .GroupBy(f => f.Tag.ToUpperInvariant())
        // Some repos ship a quant both whole and split (00001-of-00003): prefer the whole file, else add the parts up.
        .Select(g => new Quant(g.Key, g.Any(f => !f.Split) ? g.Where(f => !f.Split).Min(f => f.Size) : g.Sum(f => f.Size)))
        .ToArray();

    internal static async Task<ModelPick[]> SearchModels(string query, Hardware pc, CancellationToken ct)
    {
        using var list = JsonDocument.Parse(await Hub.GetStringAsync($"api/models?search={Uri.EscapeDataString(query)}&filter=gguf&sort=downloads&direction=-1&limit=24", ct));
        var repos = list.RootElement.EnumerateArray()
            .Select(m => (Id: m.GetProperty("id").GetString()!, Downloads: m.TryGetProperty("downloads", out var d) ? d.GetInt64() : 0, Likes: m.TryGetProperty("likes", out var l) ? l.GetInt32() : 0))
            .OrderByDescending(m => Trusted.Contains(m.Id.Split('/')[0], StringComparer.OrdinalIgnoreCase)).ThenByDescending(m => m.Downloads)
            .Take(12).ToArray();
        var picks = await Task.WhenAll(repos.Select(async repo =>
        {
            try
            {
                using var tree = JsonDocument.Parse(await Hub.GetStringAsync($"api/models/{repo.Id}/tree/main?recursive=true", ct));
                var quant = BestQuant(Quants(tree.RootElement), pc);
                return new ModelPick(repo.Id, repo.Downloads, repo.Likes, quant, quant is null ? "No standard GGUF quant" : Fit(quant.Bytes, pc));
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException) { return new ModelPick(repo.Id, repo.Downloads, repo.Likes, null, "Could not read files"); }
        }));
        // Smart order: what runs well here first, then trusted publishers, then popularity.
        return picks.OrderBy(p => p.Fit switch { "Runs on your GPU" => 0, "Fits in RAM (slower, CPU)" => 1, _ => 2 })
            .ThenByDescending(p => Trusted.Contains(p.Repo.Split('/')[0], StringComparer.OrdinalIgnoreCase)).ThenByDescending(p => p.Downloads).ToArray();
    }

    private void FindModels(object sender, RoutedEventArgs e) => ShowModelSearch(null);

    internal void ShowModelSearch(string? query)
    {
        SettingsTitle.Text = "Find a model";
        var body = SettingsBody;
        body.Children.Clear();
        hardware ??= DetectHardware();
        var pc = hardware;
        body.Children.Add(new TextBlock { Text = $"This PC: {pc.Gpu}{(pc.VramGb > 0 ? $" · {pc.VramGb:0} GB VRAM" : "")} · {pc.RamGb:0} GB RAM", Foreground = (Brush)FindResource("Muted"),
            FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 0, 0, 12) });
        var search = new TextBox { Text = query ?? "", MinHeight = 34, VerticalContentAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(search, "Search Hugging Face models");
        var goals = new WrapPanel { Margin = new Thickness(0, 8, 0, 4) };
        var results = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        var status = new TextBlock { Foreground = (Brush)FindResource("Muted"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 8, 0, 0) };
        CancellationTokenSource? running = null;
        async Task Run()
        {
            var text = search.Text.Trim();
            if (text.Length == 0) return;
            running?.Cancel();
            running = new CancellationTokenSource();
            var ct = running.Token;
            results.Children.Clear();
            status.Text = "Searching Hugging Face and sizing each model for this PC…";
            try
            {
                var picks = await SearchModels(text, pc, ct);
                if (ct.IsCancellationRequested) return;
                status.Text = picks.Length == 0 ? "No GGUF models matched. Try a family name like qwen, llama, gemma or phi." : "Best fits for this PC first. For llama.cpp, add a GGUF file from Hugging Face through Settings.";
                foreach (var pick in picks)
                {
                    var card = ModelCard(pick);
                    results.Children.Add(card);
                    Motion.Enter(card, 6);
                }
            }
            catch (OperationCanceledException) { }
            catch (HttpRequestException ex) { status.Text = "Hugging Face did not answer: " + ex.Message; }
        }
        search.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await Run(); } };
        foreach (var (label, text) in Goals)
        {
            var chip = new Button { Content = label, Style = (Style)FindResource("QuietButton"), Padding = new Thickness(10, 4, 10, 4), FontSize = 12, BorderBrush = (Brush)FindResource("Line") };
            chip.Click += async (_, _) => { search.Text = text; await Run(); };
            goals.Children.Add(chip);
        }
        Section(body, "Search Hugging Face", new TextBlock { Text = "What do you want the model to do? Pick a goal or type a model name." }, search, goals);
        body.Children.Add(status);
        body.Children.Add(results);
        SettingsPanel.Visibility = Visibility.Visible;
        Motion.SlideIn(SettingsPanel);
        search.Focus();
        if (query is not null) _ = Run();
    }

    private Border ModelCard(ModelPick pick)
    {
        var (fitBrush, fitText) = pick.Fit switch
        {
            "Runs on your GPU" => ((Brush)FindResource("Mint"), "Runs on your GPU"),
            "Fits in RAM (slower, CPU)" => (new SolidColorBrush(Color.FromRgb(0xE8, 0xC2, 0x7C)), "Fits in RAM, slower"),
            _ => (Brushes.IndianRed, pick.Fit),
        };
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = pick.Repo, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        var meta = $"{pick.Downloads:N0} downloads · {pick.Likes:N0} likes" + (pick.Quant is { } q ? $" · {q.Tag} {q.Bytes / 1073741824.0:0.0} GB" : "");
        stack.Children.Add(new TextBlock { Text = meta, Foreground = (Brush)FindResource("Muted"), FontSize = 12, Margin = new Thickness(0, 4, 0, 8), TextWrapping = TextWrapping.Wrap });
        var actions = new DockPanel();
        var pill = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(8, 2, 8, 3), BorderBrush = fitBrush, BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = fitText, Foreground = fitBrush, FontSize = 11.5 } };
        DockPanel.SetDock(pill, Dock.Left);
        actions.Children.Add(pill);
        var progress = new TextBlock { Foreground = (Brush)FindResource("Muted"), FontSize = 11.5, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
        if (pick.Quant is { } quant)
        {
            var tag = $"hf.co/{pick.Repo}:{quant.Tag}";
            var get = new Button { Content = "Download with Ollama", Style = (Style)FindResource("QuietButton"), Padding = new Thickness(10, 4, 10, 4), HorizontalAlignment = HorizontalAlignment.Right,
                BorderBrush = (Brush)FindResource("Line"), ToolTip = $"ollama pull {tag}" };
            get.Click += async (_, _) =>
            {
                if (pick.Fit == "Too big for this PC" && MessageBox.Show(this, $"{pick.Repo} {quant.Tag} needs about {quant.Bytes / 1073741824.0 + 1.5:0} GB and will likely not run here. Download anyway?",
                    "Model too big", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
                get.IsEnabled = false;
                progress.Text = "Starting download…";
                var ok = await PullModel(tag, line => Dispatcher.InvokeAsync(() => progress.Text = line));
                progress.Text = ok ? $"Ready in Ollama as {tag}. Pick it as an agent's worker or the Ollama model in Settings." : progress.Text;
                get.IsEnabled = !ok;
                if (ok) RefreshHealth(this, new RoutedEventArgs());
            };
            DockPanel.SetDock(get, Dock.Right);
            actions.Children.Add(get);
        }
        actions.Children.Add(new FrameworkElement());
        stack.Children.Add(actions);
        stack.Children.Add(progress);
        return new Border { Child = stack, Background = (Brush)FindResource("Canvas"), BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14), Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 0, 0, 8) };
    }

    private static async Task<bool> PullModel(string tag, Action<string> report)
    {
        var start = new ProcessStartInfo("ollama") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, ArgumentList = { "pull", tag } };
        try
        {
            using var pull = Process.Start(start)!;
            // Ollama redraws its progress bar with carriage returns; report the latest state.
            async Task Pump(System.IO.StreamReader reader)
            {
                var buffer = new char[512];
                int read;
                while ((read = await reader.ReadAsync(buffer)) > 0)
                {
                    var text = Regex.Replace(new string(buffer, 0, read), @"\x1B\[[0-9;?]*[A-Za-z]", "");
                    var last = text.Split('\r', '\n').LastOrDefault(x => x.Trim().Length > 0);
                    if (last is not null) report(last.Trim());
                }
            }
            await Task.WhenAll(Pump(pull.StandardOutput), Pump(pull.StandardError), pull.WaitForExitAsync());
            return pull.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { report("Ollama is not installed or not on PATH."); return false; }
    }

    private CliPresence[] cliPresence = [];
    private System.Windows.Threading.DispatcherTimer? syncTimer;

    private void StartCliSync()
    {
        syncTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        syncTimer.Tick += async (_, _) => await RefreshCliSync();
        syncTimer.Start();
        _ = RefreshCliSync();
    }

    private async Task RefreshCliSync()
    {
        try { cliPresence = await Task.Run(() => CliSync.Scan()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        SyncStatus.Content = CliSync.Status(cliPresence);
    }

    private void ShowSyncSessions(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = SyncStatus };
        foreach (var session in cliPresence.SelectMany(p => p.Recent).OrderByDescending(s => s.When).Take(12))
        {
            var item = new MenuItem { Header = $"{session.Agent} · {Path.GetFileName(Path.TrimEndingDirectorySeparator(session.Folder))} · {session.When:MMM d, HH:mm}", ToolTip = session.Folder };
            item.Click += (_, _) => { if (activeRun is null) OpenProjectFolder(session.Folder); };
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = "No recent Codex or Claude Code sessions", IsEnabled = false });
        menu.IsOpen = true;
    }
}
