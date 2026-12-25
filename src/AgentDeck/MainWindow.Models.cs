using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AgentDeck;

internal sealed record Hardware(double RamGb, double VramGb, string Gpu, double AvailableRam = -1, double AvailableVram = -1)
{
    /// <summary>GPU memory a model may use: what is free now, else the card's total (AMD and Intel report no free figure here), else -1 for unknown.</summary>
    public double UsableVram => AvailableVram >= 0 ? AvailableVram : VramGb > 0 ? VramGb : -1;
}
internal sealed record Quant(string Tag, long Bytes, string? File = null, string? RepoPath = null);
internal sealed record ModelPick(string Repo, long Downloads, int Likes, Quant? Quant, string Fit, bool Media = false);

// Hugging Face model search: find GGUF models, size them against this PC, and pull the chosen quant through Ollama.
public partial class MainWindow
{
    private static readonly HttpClient Hub = new() { BaseAddress = new Uri("https://huggingface.co/"), DefaultRequestHeaders = { { "User-Agent", "AgentDeck" } }, Timeout = TimeSpan.FromSeconds(20) };
    // Best quality first; the first one that fits wins.
    private static readonly string[] QuantOrder = ["Q8_0", "Q6_K", "Q5_K_M", "Q4_K_M", "IQ4_XS", "Q4_K_S", "Q3_K_M", "Q3_K_S", "Q2_K"];
    private static readonly string[] Trusted = ["Qwen", "unsloth", "bartowski", "ggml-org", "lmstudio-community", "google", "microsoft", "meta-llama", "mistralai", "deepseek-ai", "ibm-granite", "nvidia"];
    // Tag null: GGUF chat models AgentDeck can download. A Hugging Face pipeline tag: image, video and audio models, sized but opened on the Hub.
    internal static readonly (string Label, string Query, string? Tag)[] Goals =
        [("Coding", "coder", null), ("Chat", "instruct", null), ("Reasoning", "reasoning", null), ("Vision", "vl", null), ("Small and fast", "1.5b", null),
         ("NVIDIA Nemotron", "nemotron", null), ("Uncensored", "uncensored", null), ("Abliterated", "abliterated", null),
         ("Image", "", "text-to-image"), ("Image edit", "", "image-to-image"), ("Video", "", "text-to-video"), ("Speech to text", "", "automatic-speech-recognition"),
         ("Text to speech", "", "text-to-speech"), ("Music", "", "text-to-audio"), ("Embeddings", "", "feature-extraction")];
    private static Hardware? hardware;

    [GeneratedRegex(@"(?<![A-Za-z0-9])(I?Q\d(?:_[A-Z0-9]+)*|BF16|F16)(?=[.-])", RegexOptions.IgnoreCase)]
    private static partial Regex QuantTag();

    internal static Hardware DetectHardware()
    {
        var memory = ComputeHost.Memory();
        var ram = memory.Total > 0 ? memory.Total : GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1073741824.0;
        try
        {
            using var smi = Process.Start(new ProcessStartInfo("nvidia-smi", "--query-gpu=name,memory.total,memory.free --format=csv,noheader,nounits")
                { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
            if (!smi.WaitForExit(3000)) { smi.Kill(true); return new Hardware(ram, 0, "GPU detection timed out", memory.Available); }
            var line = smi.StandardOutput.ReadLine();
            if (line?.Split(',') is [var name, var mb, var free] && double.TryParse(mb, out var vram) && double.TryParse(free, out var available))
                return new Hardware(ram, vram / 1024, name.Trim(), memory.Available, available / 1024);
        }
        catch (System.ComponentModel.Win32Exception) { } // no NVIDIA driver: read AMD / Intel cards from the display driver's registry entry
        return AdapterVram() is ({ } gpu, var gb) ? new Hardware(ram, gb, gpu, memory.Available) : new Hardware(ram, 0, "Dedicated GPU capacity unavailable", memory.Available);
    }

    // The driver records dedicated memory as a 64-bit qwMemorySize; the WMI AdapterRAM field stops at 4 GB.
    internal static (string? Gpu, double Gb) AdapterVram()
    {
        try
        {
            using var display = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            return display?.GetSubKeyNames().Where(n => n.Length == 4 && char.IsDigit(n[0])).Select(n =>
            {
                using var key = display.OpenSubKey(n);
                return (Gpu: key?.GetValue("DriverDesc") as string, Gb: key?.GetValue("HardwareInformation.qwMemorySize") is long bytes ? bytes / 1073741824.0 : 0);
            }).OrderByDescending(a => a.Gb).FirstOrDefault(a => a.Gb >= 1) ?? (null, 0);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException) { return (null, 0); }
    }

    // ponytail: 1.5 GB covers context and runtime for ~8k tokens; long contexts need more.
    internal static string Fit(long bytes, Hardware pc)
    {
        var gb = bytes / 1073741824.0 + 1.5;
        if (bytes <= 0) return "Size unavailable";
        return gb <= (pc.AvailableVram >= 0 ? Math.Min(pc.AvailableVram, pc.VramGb) : pc.VramGb) ? "Runs on your GPU" : gb <= (pc.AvailableRam >= 0 ? Math.Min(pc.AvailableRam, pc.RamGb * 0.7) : pc.RamGb * 0.7) ? "Fits in RAM (slower, CPU)" : "Too big for this PC";
    }

    private static readonly HttpClient ResidentModels = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { BaseAddress = OllamaClient.Address, Timeout = TimeSpan.FromSeconds(1.5) };
    private readonly Dictionary<string, string> placedModels = []; // chat id to the model on this PC it was last given

    /// <summary>GPU memory this model could use, counting what idle Ollama models hold: they are evicted to load it. Null when that cannot be read.
    /// Both readings are taken now, one after the other: the model list can be minutes old, and adding old sizes to new free memory counts it twice.</summary>
    private Hardware? HardwareWithIdleModels(LocalModel model)
    {
        if (!OllamaClient.Address.IsLoopback) return null; // its models are not in this PC's GPU
        JsonElement loaded;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "api/ps");
            using var response = ResidentModels.Send(request);
            if (!response.IsSuccessStatusCode) return null;
            using var body = response.Content.ReadAsStream();
            loaded = JsonSerializer.Deserialize<JsonElement>(body);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException or System.IO.IOException) { return null; }
        return DetectHardware() is { VramGb: > 0, AvailableVram: >= 0 } now ? CreditIdleModels(now, model, loaded, ModelInUse, OllamaClient.Owned.Keys) : null;
    }

    /// <summary>Adds back the GPU memory of loaded Ollama models that make room for this one, never past the card's total. This model's own weights count too.
    /// Only an Ollama model makes Ollama evict any idle one; before another runtime loads, AgentDeck unloads just the models it loaded itself (owned).</summary>
    internal static Hardware CreditIdleModels(Hardware pc, LocalModel model, JsonElement loaded, Func<string, bool> inUse, ICollection<string> owned)
    {
        if (pc.VramGb <= 0 || pc.AvailableVram < 0) return pc;
        double held = 0;
        foreach (var item in loaded.Get("models").Items())
        {
            if (item.Str("name") is not { } name || item.Get("size_vram") is not { ValueKind: JsonValueKind.Number } size || !size.TryGetInt64(out var bytes) || bytes <= 0) continue;
            var own = model.ViaOllama && name.Equals(model.Name, StringComparison.OrdinalIgnoreCase);
            if (own || !inUse(name) && (model.ViaOllama || owned.Contains(name))) held += bytes / 1073741824d;
        }
        return pc with { AvailableVram = Math.Min(pc.VramGb, pc.AvailableVram + held) };
    }

    // Hermes and Ultron run a model under an agentdeck- alias that does not name it, so while anything runs every alias counts as used.
    private bool ModelInUse(string name) =>
        (live.Count > 0 || !stepSessions.IsEmpty) && name.StartsWith("agentdeck-", StringComparison.OrdinalIgnoreCase)
        || live.Keys.Any(id => placedModels.TryGetValue(id, out var used) && used.Equals(name, StringComparison.OrdinalIgnoreCase))
        || ResourceGovernor.Shared.Active.Any(l => l.Local && name.Equals(l.Model, StringComparison.OrdinalIgnoreCase));

    internal static Quant? BestQuant(IEnumerable<Quant> quants, Hardware pc)
    {
        var ranked = quants.Where(q => Array.IndexOf(QuantOrder, q.Tag.ToUpperInvariant()) >= 0).OrderBy(q => Array.IndexOf(QuantOrder, q.Tag.ToUpperInvariant())).ToArray();
        return ranked.FirstOrDefault(q => Fit(q.Bytes, pc) == "Runs on your GPU")
            ?? ranked.FirstOrDefault(q => q.Tag.Equals("Q4_K_M", StringComparison.OrdinalIgnoreCase) && Fit(q.Bytes, pc) != "Too big for this PC")
            ?? ranked.LastOrDefault(q => Fit(q.Bytes, pc) != "Too big for this PC")
            ?? ranked.LastOrDefault();
    }

    internal static Quant[] Quants(JsonElement tree)
    {
        var files = tree.Items().Select(f => (Path: f.Str("path") ?? "", Size: f.Get("size").ValueKind == JsonValueKind.Number ? f.Get("size").GetInt64() : 0))
            .Where(f => f.Size > 0 && f.Path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) && !f.Path.Contains("mmproj", StringComparison.OrdinalIgnoreCase)).ToArray();
        var candidates = new List<Quant>();
        foreach (var file in files.Where(f => !Regex.IsMatch(f.Path, @"-\d{5}-of-\d{5}")))
        {
            var tag = QuantTag().Match(System.IO.Path.GetFileName(file.Path)).Value;
            if (tag.Length > 0) candidates.Add(new(tag.ToUpperInvariant(), file.Size, System.IO.Path.GetFileName(file.Path), file.Path));
        }
        foreach (var group in files.Where(f => Regex.IsMatch(f.Path, @"-\d{5}-of-\d{5}")).GroupBy(f => Regex.Replace(f.Path, @"-\d{5}-of-\d{5}", "")))
        {
            var total = int.Parse(Regex.Match(group.First().Path, @"-\d{5}-of-(\d{5})").Groups[1].Value);
            var parts = group.Select(f => int.Parse(Regex.Match(f.Path, @"-(\d{5})-of-\d{5}").Groups[1].Value)).Distinct().Order().ToArray();
            var tag = QuantTag().Match(System.IO.Path.GetFileName(group.Key)).Value;
            if (tag.Length > 0 && total <= 1000 && parts.SequenceEqual(Enumerable.Range(1, total))) candidates.Add(new(tag.ToUpperInvariant(), group.Sum(f => f.Size)));
        }
        return candidates.GroupBy(q => q.Tag).Select(g => g.OrderBy(q => q.File is null).ThenBy(q => q.Bytes).First()).ToArray();
    }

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

    // Image, video and audio models for ComfyUI or Python: the largest weight file is what has to fit in memory.
    internal static async Task<ModelPick[]> SearchMedia(string tag, string query, Hardware pc, CancellationToken ct)
    {
        var search = query.Length > 0 ? $"&search={Uri.EscapeDataString(query)}" : "";
        using var list = JsonDocument.Parse(await Hub.GetStringAsync($"api/models?pipeline_tag={Uri.EscapeDataString(tag)}{search}&sort=downloads&direction=-1&limit=12", ct));
        var repos = list.RootElement.EnumerateArray()
            .Select(m => (Id: m.GetProperty("id").GetString()!, Downloads: m.TryGetProperty("downloads", out var d) ? d.GetInt64() : 0, Likes: m.TryGetProperty("likes", out var l) ? l.GetInt32() : 0)).ToArray();
        var picks = await Task.WhenAll(repos.Select(async repo =>
        {
            try
            {
                using var info = JsonDocument.Parse(await Hub.GetStringAsync($"api/models/{repo.Id}?blobs=true", ct));
                var gated = info.RootElement.Get("gated").ValueKind == JsonValueKind.String;
                var largest = info.RootElement.Get("siblings").Items()
                    .Select(f => (Path: f.Str("rfilename") ?? "", Size: f.Get("size").ValueKind == JsonValueKind.Number ? f.Get("size").GetInt64() : 0))
                    .Where(f => f.Path.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase) || f.Path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(f => f.Size).LastOrDefault();
                var quant = largest.Size > 0 ? new Quant(gated ? "gated" : "weights", largest.Size, System.IO.Path.GetFileName(largest.Path), largest.Path) : null;
                return new ModelPick(repo.Id, repo.Downloads, repo.Likes, quant, quant is null ? "No safetensors or GGUF weights" : Fit(quant.Bytes, pc), Media: true);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException) { return new ModelPick(repo.Id, repo.Downloads, repo.Likes, null, "Could not read files", Media: true); }
        }));
        return picks.OrderBy(p => p.Fit switch { "Runs on your GPU" => 0, "Fits in RAM (slower, CPU)" => 1, _ => 2 }).ThenByDescending(p => p.Downloads).ToArray();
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
        body.Children.Add(new TextBlock { Text = $"Available RAM: {pc.AvailableRam:0.0} GiB. Fit is a memory estimate with a 1.5 GiB runtime allowance, not a speed or quality benchmark. Longer contexts need more memory. Gated/private HF models require access on your Hugging Face account and Ollama's SSH key setup.", TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("Muted"), FontSize = 12, Margin = new Thickness(4, 0, 0, 12) });
        var access = new Button { Content = "Hugging Face access and Ollama setup…", Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Left };
        access.Click += (_, _) => Process.Start(new ProcessStartInfo("https://huggingface.co/docs/hub/en/ollama") { UseShellExecute = true }); body.Children.Add(access);
        var search = new TextBox { Style = (Style)FindResource("SearchBox"), Tag = "Search Hugging Face models", Text = query ?? "" };
        System.Windows.Automation.AutomationProperties.SetName(search, "Search Hugging Face models");
        var goals = new WrapPanel { Margin = new Thickness(0, 8, 0, 4) };
        var results = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        var status = new TextBlock { Foreground = (Brush)FindResource("Muted"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 8, 0, 0) };
        CancellationTokenSource? running = null;
        string? tag = null; // set by a media chip; typing a new search goes back to chat models
        search.TextChanged += (_, _) => tag = null;
        async Task Run()
        {
            var text = search.Text.Trim();
            if (text.Length == 0 && tag is null) return;
            running?.Cancel();
            running = new CancellationTokenSource();
            var ct = running.Token;
            results.Children.Clear();
            status.Text = "Searching Hugging Face and sizing each model for this PC…";
            try
            {
                var picks = tag is null ? await SearchModels(text, pc, ct) : await SearchMedia(tag, text, pc, ct);
                if (ct.IsCancellationRequested) return;
                status.Text = picks.Length == 0 ? "No models matched. Try a family name like qwen, llama, gemma or phi." : tag is null ? "Best fits for this PC first. Downloads go through Ollama."
                    : "Most downloaded first, sized by their largest weight file. These run in ComfyUI or Python, so they open on Hugging Face.";
                foreach (var pick in picks)
                {
                    var card = ModelCard(pick);
                    results.Children.Add(card);
                    Motion.Enter(card, 6);
                }
            }
            catch (OperationCanceledException) { if (!ct.IsCancellationRequested) status.Text = "Hugging Face took too long to answer. Try again."; } // a timeout, not a newer search
            catch (HttpRequestException ex) { status.Text = "Hugging Face did not answer: " + ex.Message; }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException) { status.Text = "Hugging Face sent an answer AgentDeck could not read. Check the connection and try again."; }
        }
        search.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await Run(); } };
        foreach (var (label, text, goalTag) in Goals)
        {
            var chip = new Button { Content = label, Style = (Style)FindResource("QuietButton"), Padding = new Thickness(10, 4, 10, 4), FontSize = 12, BorderBrush = (Brush)FindResource("Line") };
            chip.Click += async (_, _) => { search.Text = text; tag = goalTag; await Run(); };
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
            _ => ((Brush)FindResource("Bad"), pick.Fit),
        };
        var stack = new StackPanel();
        var heading = new DockPanel();
        if (Brand.Slug(pick.Repo) == "nvidia")
        {
            var logo = Brand.Badge(pick.Repo);
            logo.Margin = new Thickness(0, 0, 8, 0);
            logo.ToolTip = pick.Repo.Contains("nemotron", StringComparison.OrdinalIgnoreCase) ? "NVIDIA Nemotron family" : "NVIDIA";
            heading.Children.Add(logo);
        }
        heading.Children.Add(new TextBlock { Text = pick.Repo, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(heading);
        var meta = $"{pick.Downloads:N0} downloads · {pick.Likes:N0} likes" + (pick.Quant is { } q ? $" · {q.Tag} {q.Bytes / 1073741824.0:0.0} GB" : "");
        stack.Children.Add(new TextBlock { Text = meta, Foreground = (Brush)FindResource("Muted"), FontSize = 12, Margin = new Thickness(0, 4, 0, 8), TextWrapping = TextWrapping.Wrap });
        var actions = new DockPanel();
        var pill = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(8, 2, 8, 3), BorderBrush = fitBrush, BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = fitText, Foreground = fitBrush, FontSize = 12 } };
        DockPanel.SetDock(pill, Dock.Left);
        actions.Children.Add(pill);
        var progress = new TextBlock { Foreground = (Brush)FindResource("Muted"), FontSize = 12, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
        if (pick.Media)
        {
            var open = new Button { Content = pick.Quant?.Tag == "gated" ? "Open (needs access)" : "Open on Hugging Face", Style = (Style)FindResource("QuietButton"), Padding = new Thickness(10, 4, 10, 4),
                HorizontalAlignment = HorizontalAlignment.Right, BorderBrush = (Brush)FindResource("Line"), ToolTip = pick.Quant is { } w ? $"Largest file {w.File}" : null };
            open.Click += (_, _) => Process.Start(new ProcessStartInfo($"https://huggingface.co/{pick.Repo}") { UseShellExecute = true });
            DockPanel.SetDock(open, Dock.Right);
            actions.Children.Add(open);
        }
        else if (pick.Quant is { } big && pick.Fit == "Too big for this PC")
        {
            // Blocked, not warned: a model past this PC's memory pages to disk or crashes the GPU driver.
            var blocked = new Button { Content = "Too big to install", IsEnabled = false, Style = (Style)FindResource("QuietButton"), Padding = new Thickness(10, 4, 10, 4), HorizontalAlignment = HorizontalAlignment.Right };
            System.Windows.Controls.ToolTipService.SetShowOnDisabled(blocked, true);
            var pc = hardware ??= DetectHardware();
            blocked.ToolTip = $"{big.Tag} needs about {big.Bytes / 1073741824.0 + 1.5:0} GB; this PC has {pc.VramGb:0} GB VRAM and {pc.RamGb:0} GB RAM. Pick a smaller quant or model.";
            DockPanel.SetDock(blocked, Dock.Right);
            actions.Children.Add(blocked);
        }
        else if (pick.Quant is { } quant)
        {
            var tag = $"hf.co/{pick.Repo}:{quant.File ?? quant.Tag}";
            var get = new Button { Content = "Download and use", Style = (Style)FindResource("QuietButton"), Padding = new Thickness(10, 4, 10, 4), HorizontalAlignment = HorizontalAlignment.Right,
                BorderBrush = (Brush)FindResource("Line"), ToolTip = $"ollama pull {tag}" };
            var cancel = new Button { Content = "Cancel download", Visibility = Visibility.Collapsed, Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Left };
            get.Click += async (_, _) =>
            {
                get.IsEnabled = false;
                progress.Text = "Starting download…";
                using var timeout = new CancellationTokenSource(TimeSpan.FromHours(3));
                cancel.Visibility = Visibility.Visible; cancel.Tag = timeout;
                try
                {
                    await OllamaClient.PullAsync(tag, line => Dispatcher.InvokeAsync(() => progress.Text = line), timeout.Token);
                    var models = await LocalInference.DiscoverAsync(timeout.Token); // the whole list: it replaces the roster's
                    var installed = models.FirstOrDefault(m => m.Name.Equals(tag, StringComparison.OrdinalIgnoreCase)) ?? throw new InvalidOperationException("Download completed but Ollama has not exposed this model. Refresh health and select it once it appears.");
                    if (!installed.Completion) throw new InvalidOperationException("The model downloaded but is not available for chat in this Ollama version.");
                    settings = settings with { LocalModel = installed.Id, LocalPaused = false }; store.Save("settings", settings);
                    roster = roster with { Models = models.Concat(ComputeDevices.Models(computeProbes)).ToArray() };
                    RefreshLocalModels();
                    RenderUsage();
                    RefreshAgents("Ollama · " + installed.Label);
                    progress.Text = $"Ready and selected: {installed.Name}. Detected capabilities: {string.Join(", ", installed.Capabilities)}. Set worker/orchestrator choices in Edit agent.";
                }
                catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or OperationCanceledException or JsonException)
                { progress.Text = ex is OperationCanceledException ? "Download canceled. Retry to resume cached layers." : ShortError(ex); }
                finally { get.IsEnabled = true; cancel.Tag = null; cancel.Visibility = Visibility.Collapsed; }
            };
            cancel.Click += (_, _) => (cancel.Tag as CancellationTokenSource)?.Cancel(); stack.Children.Add(cancel);
            DockPanel.SetDock(get, Dock.Right);
            actions.Children.Add(get);
        }
        actions.Children.Add(new FrameworkElement());
        stack.Children.Add(actions);
        stack.Children.Add(progress);
        return new Border { Child = stack, Background = (Brush)FindResource("Canvas"), BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14), Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 0, 0, 8) };
    }

}
