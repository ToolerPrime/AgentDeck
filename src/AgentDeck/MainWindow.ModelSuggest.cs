using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

internal sealed record ModelIdea(string Kind, string Title, string Why, string Query);
internal sealed record DriveChoice(string Drive, string Folder, bool ViaOllama, long FreeBytes, long TotalBytes, bool Enough, string Note);

/// <summary>Decides, from what a message needs and what is installed, whether a local model worth adding is missing.</summary>
internal static class ModelAdvisor
{
    // ponytail: the search words per kind are a judgment call, not a benchmark. One table; edit here when a family proves better.
    public static ModelIdea? Suggest(TaskNeeds needs, string prompt, IReadOnlyCollection<LocalModel> installed, ICollection<string> declined)
    {
        var chat = installed.Where(m => m.Completion).ToArray();
        var code = needs.Edits || Regex.IsMatch(prompt, @"\b(code|function|bug|refactor|compile|stack trace|regex|sql|typescript|python|c#|javascript|unit test)\b", RegexOptions.IgnoreCase);
        ModelIdea? idea =
            needs.Vision && !chat.Any(m => m.Vision) ? new("vision", "Want a local model that can read images?", "None of your local models can look at pictures, so image messages need Codex.", "vl")
            : needs.Tools && !chat.Any(m => m.Capabilities.Contains("tools") && m.Parameters is 0 or >= 7) ? new("tools", "Want a local model that can use tools?", "None of your local models can reliably use the browser, files or downloads, so this kind of task needs Codex or Claude.", "qwen3 instruct")
            : code && !chat.Any(m => Regex.IsMatch(m.Name, "coder|code|devstral|codestral", RegexOptions.IgnoreCase)) ? new("coding", "Want a local model built for code?", "Your local models are general purpose. A coding model usually writes and fixes code better at the same size.", "coder")
            : chat.Length == 0 ? new("chat", "Want a free local model?", "You have no local model yet, so every message uses your Codex or Claude plan.", "instruct")
            : null;
        return idea is null || declined.Contains(idea.Kind) ? null : idea;
    }

    /// <summary>Where a model of this size can go. The Ollama drive keeps tool support; any other drive holds a plain GGUF file.</summary>
    public static DriveChoice[] Drives(IEnumerable<DriveSpace> drives, string? ollamaFolder, long bytes, bool ggufRuntime, bool singleFile)
    {
        var ollamaDrive = ollamaFolder is null ? null : Path.GetPathRoot(Path.GetFullPath(ollamaFolder));
        var room = bytes + 2L * 1073741824; // the file plus working space
        return drives.Select(d =>
        {
            var viaOllama = ollamaDrive is not null && d.Name.Equals(ollamaDrive, StringComparison.OrdinalIgnoreCase);
            var usable = viaOllama || ggufRuntime && singleFile;
            var enough = usable && d.FreeBytes >= room;
            var note = !usable ? "needs Ollama, which keeps its models on another drive" : d.FreeBytes < room ? "not enough room" : viaOllama ? "Ollama library · tools supported" : "plain file · chat only";
            return new DriveChoice(d.Name, viaOllama ? ollamaFolder! : Path.Combine(d.Name, "AgentDeck", "models"), viaOllama, d.FreeBytes, d.TotalBytes, enough, note);
        }).OrderByDescending(c => c.Enough).ThenByDescending(c => c.ViaOllama).ThenByDescending(c => c.FreeBytes).ToArray();
    }
}

// The model suggester: notices when a message needs a kind of local model that is missing, and offers one sized for this PC.
// One question at a time, like any agent question: yes or no, keep or replace, which drive.
public partial class MainWindow
{
    private readonly HashSet<string> suggestedThisSession = [];
    private Dictionary<string, DateTimeOffset> SuggestDeclined => store.Load("model-suggest-declined", new Dictionary<string, DateTimeOffset>());
    internal static string? OllamaModelFolder() => ToolPath.Find("ollama") is null ? null
        : Environment.GetEnvironmentVariable("OLLAMA_MODELS") ?? Environment.GetEnvironmentVariable("OLLAMA_MODELS", EnvironmentVariableTarget.User)
          ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ollama", "models");

    /// <summary>Called after a reply. Quiet unless something is really missing; never asks twice in a session or within 30 days of a "no".</summary>
    private async Task SuggestModelAsync(TaskNeeds needs, string prompt, bool asked = false)
    {
        if (settings.LocalPaused && !asked) return;
        var declined = asked ? [] : SuggestDeclined.Where(d => d.Value > DateTimeOffset.Now.AddDays(-30)).Select(d => d.Key).ToArray();
        var idea = ModelAdvisor.Suggest(needs, prompt, roster.Models.Where(m => m.Source == "local").ToArray(), declined);
        if (idea is null) { if (asked) ShowModelSearch(null); return; }
        if (!asked && !suggestedThisSession.Add(idea.Kind)) return;
        var ollamaFolder = OllamaModelFolder();
        if (ollamaFolder is null && !LocalInference.RuntimeInstalled) { if (asked) ShowModelSearch(idea.Query); return; }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var pc = hardware ??= await Task.Run(DetectHardware);
            var wanted = pc.VramGb > 0 ? "Runs on your GPU" : "Fits in RAM (slower, CPU)";
            var have = roster.Models.Select(m => m.Name).ToArray();
            var pick = (await SearchModels(idea.Query, pc, timeout.Token)).FirstOrDefault(p => p.Quant is not null && p.Fit == wanted
                && Trusted.Contains(p.Repo.Split('/')[0], StringComparer.OrdinalIgnoreCase) && !have.Any(n => n.Contains(p.Repo, StringComparison.OrdinalIgnoreCase)));
            if (pick is null) { if (asked) ShowModelSearch(idea.Query); return; }
            ModelSuggestCard(idea, pick, ollamaFolder);
            WattsEvent("idea");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException or InvalidOperationException or KeyNotFoundException)
        { if (asked) ComposerStatus.Text = "Could not look up models right now: " + ShortError(ex); } // a suggestion is optional; offline just means no card
    }

    /// <summary>An option row with a letter chip, like the agent question cards.</summary>
    private Button LetterChoice(int index, string text, string? detail = null, bool enabled = true)
    {
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold });
        if (detail is not null) words.Children.Add(new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 2, 0, 0) }.Themed(TextBlock.ForegroundProperty, "Muted"));
        var chip = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = ((char)('A' + index)).ToString(), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }.Themed(TextBlock.ForegroundProperty, "Muted") };
        chip.SetResourceReference(Border.BackgroundProperty, "Panel"); chip.SetResourceReference(Border.BorderBrushProperty, "Line");
        var row = new DockPanel();
        DockPanel.SetDock(chip, Dock.Left);
        row.Children.Add(chip); row.Children.Add(words);
        var button = new Button { Content = row, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(10, 8, 14, 8), Margin = new Thickness(0, 0, 0, 6),
            MinHeight = 44, IsEnabled = enabled };
        button.SetResourceReference(Control.BackgroundProperty, "Canvas"); button.SetResourceReference(Control.ForegroundProperty, "Text");
        System.Windows.Automation.AutomationProperties.SetName(button, detail is null ? text : text + ". " + detail);
        return button;
    }

    internal void ModelSuggestCard(ModelIdea idea, ModelPick pick, string? ollamaFolder)
    {
        var quant = pick.Quant!;
        var size = quant.Bytes / 1073741824d;
        var card = (StackPanel)RenderEntry(new Entry("AgentDeck · Model suggestion", idea.Why, [])).Parent;
        var step = new StackPanel { Margin = new Thickness(0, 10, 0, 0), Tag = "model-suggest" };
        card.Children.Add(step);
        void Show(string title, string? note, params UIElement[] items)
        {
            step.Children.Clear();
            step.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, note is null ? 10 : 4) });
            if (note is not null) step.Children.Add(new TextBlock { Text = note, TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(0, 0, 0, 10) });
            foreach (var item in items) step.Children.Add(item);
            ConversationScroll.ScrollToEnd();
        }
        var about = $"{pick.Repo} · {quant.Tag} · {size:0.0} GB download · {(pick.Fit == "Runs on your GPU" ? "runs on your GPU" : "fits in memory, slower")}";
        var current = roster.Models.FirstOrDefault(m => m.Source == "local" && (m.Id == settings.LocalModel || m.Name == settings.LocalModel))
            ?? roster.Models.Where(m => m.Source == "local" && m.Bytes > 0).OrderByDescending(m => m.Loaded).ThenBy(m => m.Bytes).FirstOrDefault();

        void AskDrive(LocalModel? replace)
        {
            var choices = ModelAdvisor.Drives(NativeTools.Drives(), ollamaFolder, quant.Bytes, LocalInference.RuntimeInstalled, quant.File is not null);
            var rows = choices.Select((c, i) =>
            {
                var row = LetterChoice(i, $"{c.Drive}   {c.FreeBytes / 1073741824d:N0} GB free of {c.TotalBytes / 1073741824d:N0} GB", c.Note + (c.Enough ? $" · {(c.FreeBytes - quant.Bytes) / 1073741824d:N0} GB left after" : ""), c.Enough);
                row.Click += async (_, _) => await InstallSuggestedAsync(pick, c, replace, Show);
                return (UIElement)row;
            }).ToArray();
            Show("Which drive should it go on?", $"The download is {size:0.0} GB." + (replace is null ? "" : $" {replace.Name} is removed only after the new model is ready, which frees {replace.Bytes / 1073741824d:0.0} GB."),
                choices.Any(c => c.Enough) ? rows : [.. rows, new TextBlock { Text = "No drive has enough room. Free some space, then ask again with /model.", TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("Muted") }]);
        }
        void AskKeep()
        {
            if (current is null) { AskDrive(null); return; }
            var both = LetterChoice(0, "Keep both", $"{current.Name} stays installed");
            both.Click += (_, _) => AskDrive(null);
            var swap = LetterChoice(1, $"Replace {current.Name}", $"Deletes it after the new one works · frees {current.Bytes / 1073741824d:0.0} GB");
            swap.Click += (_, _) => AskDrive(current);
            Show("Keep your current model too?", about, both, swap);
        }
        var yes = LetterChoice(0, "Yes, set it up", about);
        yes.Click += (_, _) => AskKeep();
        var no = LetterChoice(1, "No, not now", "I will not ask about this again for 30 days");
        no.Click += (_, _) =>
        {
            var declined = SuggestDeclined; declined[idea.Kind] = DateTimeOffset.Now; store.Save("model-suggest-declined", declined);
            Show("Okay, staying with what you have.", "Type /model any time to see a suggestion again.");
        };
        Show(idea.Title, null, yes, no);
    }

    private bool installing;
    private async Task InstallSuggestedAsync(ModelPick pick, DriveChoice drive, LocalModel? replace, Action<string, string?, UIElement[]> show)
    {
        if (installing) return;
        installing = true;
        var quant = pick.Quant!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromHours(4));
        var progress = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("Muted"), Text = "Starting download…" };
        var cancel = new Button { Content = "Cancel download", Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
        cancel.Click += (_, _) => timeout.Cancel();
        show($"Downloading to {drive.Drive}", $"{pick.Repo} · {quant.Tag} · {quant.Bytes / 1073741824d:0.0} GB. You can keep chatting while this runs.", [progress, cancel]);
        void Report(string line) => Dispatcher.InvokeAsync(() => progress.Text = line);
        try
        {
            string wanted;
            if (drive.ViaOllama)
            {
                wanted = $"hf.co/{pick.Repo}:{quant.File ?? quant.Tag}";
                await OllamaClient.PullAsync(wanted, Report, timeout.Token);
            }
            else
            {
                var link = new Uri($"https://huggingface.co/{pick.Repo}/resolve/main/{Uri.EscapeDataString(quant.RepoPath ?? quant.File!).Replace("%2F", "/")}");
                var saved = await NativeTools.DownloadAsync(link, drive.Folder, Report, timeout.Token, name: quant.File);
                // Independent check before anything is selected or deleted: the right size and a real GGUF file.
                var magic = new byte[4];
                await using (var file = File.OpenRead(saved.Path)) await file.ReadExactlyAsync(magic, timeout.Token);
                if (saved.Bytes != quant.Bytes || System.Text.Encoding.ASCII.GetString(magic) != "GGUF")
                {
                    File.Delete(saved.Path);
                    throw new DownloadVerificationException("The downloaded file is not the model that was listed, so it was not kept.");
                }
                AddModelFolder(drive.Folder);
                wanted = "GGUF · " + Path.GetFileNameWithoutExtension(saved.Path);
            }
            var models = await LocalInference.DiscoverAsync(timeout.Token);
            var installed = models.FirstOrDefault(m => m.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("The download finished but the model is not showing yet. Nothing was removed. Refresh local models and pick it once it appears.");
            if (!installed.Completion) throw new InvalidOperationException("The model downloaded but cannot chat in this setup. Nothing was removed.");
            settings = settings with { LocalModel = installed.Id, LocalPaused = false }; store.Save("settings", settings);
            var removed = "";
            if (replace is not null && replace.Id != installed.Id)
            {
                try
                {
                    if (replace.GgufPath is { } path) File.Delete(path); else await OllamaClient.DeleteAsync(replace.Name, timeout.Token);
                    models = models.Where(m => m.Id != replace.Id).ToArray();
                    removed = $" {replace.Name} was removed.";
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException) { removed = $" {replace.Name} could not be removed ({ShortError(ex)}), so it is still installed."; }
            }
            roster = roster with { Models = models.Concat(ComputeDevices.Models(computeProbes)).ToArray() };
            RefreshLocalModels(); RenderUsage(); RefreshAgents();
            show($"{installed.Name} is ready", $"Installed on {drive.Drive}, verified and set as your default local model.{removed}" + (drive.ViaOllama ? "" : " It runs without Ollama, for chat."), []);
            Log($"Model installed: {installed.Name} on {drive.Drive}.{removed}");
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or OperationCanceledException or JsonException or IOException)
        {
            show(ex is OperationCanceledException ? "Download cancelled" : "The model was not installed",
                (ex is OperationCanceledException ? "Nothing was changed." : ShortError(ex) + " Nothing was removed.") + " Type /model to try again; a download picks up where it stopped.", []);
        }
        finally { installing = false; }
    }

    private void AddModelFolder(string folder)
    {
        var folders = store.Load("model-folders", Array.Empty<string>());
        if (!folders.Contains(folder, StringComparer.OrdinalIgnoreCase)) store.Save("model-folders", folders = [.. folders, folder]);
        LocalInference.ExtraFolders = folders;
    }
}

internal static class ThemeRefs
{
    /// <summary>Binds a property to a theme brush by name, so a theme switch repaints it (FindResource copies the brush once).</summary>
    public static T Themed<T>(this T element, DependencyProperty property, string key) where T : FrameworkElement { element.SetResourceReference(property, key); return element; }
}
