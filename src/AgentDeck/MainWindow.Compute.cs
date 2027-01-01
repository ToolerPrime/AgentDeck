using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

public partial class MainWindow
{
    private List<ComputeNode> computeNodes = [];
    private ComputeProbe[] computeProbes = [];
    private ComputeHost? computeHost;
    private string routeLine = "";

    private void InitCompute()
    {
        InitCloud();
        InitMemory();
        computeNodes = store.Load<List<ComputeNode>>("compute-nodes", []);
        ComputeDevices.Configure(computeNodes);
        InitGpu();
        Loaded += async (_, _) => await MonitorVastAsync();
        ApplyComputeShare();
        Closed += (_, _) => { computeHost?.Dispose(); ComfyUi.Stop(); try { if (torProcess is { HasExited: false }) torProcess.Kill(); } catch (InvalidOperationException) { } };
    }

    private void ApplyComputeShare()
    {
        computeHost?.Dispose(); computeHost = null;
        var share = store.Load("compute-share", new ComputeShare());
        if (!share.On) return;
        try
        {
            var key = Connectors.Unprotect(store.Load("compute-share-key", ""));
            computeHost = new ComputeHost(share, key, grants: BorrowGrants().Select(g => Connectors.Unprotect(g.ProtectedKey)))
            {
                Tools = (name, args, ct) => Dispatcher.InvokeAsync(async () =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (activeRun is not null || preparing) return "Error: the owner is busy with another task.";
                    if (!await ReviewToolAction("Remote browser request", "A paired computer requests " + name + " in this computer's browser.", args, ct, always: true)) return "Error: the owner declined this action.";
                    await OpenBrowserForAgentAsync();
                    if (name == "browser_screenshot") return await CaptureBrowserToolAsync(true);
                    // This PC's own saved secrets come out here, before the page leaves for the paired PC (and any screen it runs).
                    return Vault.Scrub(await AgentTool(name, args, ct), Vault.Secrets(store));
                }).Task.Unwrap()
            };
        }
        catch (Exception ex) { ComposerStatus.Text = "Device sharing: " + ShortError(ex); }
    }

    private async Task<bool> ReviewToolAction(string title, string prompt, JsonObject args, CancellationToken ct, Action? allowReads = null, bool always = false, bool persistent = false, bool phone = false)
    {
        var detail = TextSafety.Clean(args.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        var alone = WorkspaceSession.Current.Value is { Unattended: true }; // a run nobody watches always asks, as a card in its own chat and never as a window over the person's work
        // A campaign card shows its own summary, subject and body, so its longer escaped copy of them is not a reason to refuse it.
        if (detail.Length > 32000 && args["campaign"] is null)
        {
            // Never approve what cannot be shown, but say so: callers only hear "declined".
            var large = $"Not run: {title} is too large to review ({detail.Length:N0} characters).";
            if (!alone) ComposerStatus.Text = large;
            else WorkspaceSession.Current.Value!.NotAllowed.Value++;
            Log(large);
            return false;
        }
        if (!always && !alone && (settings.BypassPermissions || WorkspaceSession.SafetyDisengaged(WorkspaceSession.Current.Value, persistent) && !PhoneRun(WorkspaceSession.Current.Value))) return true; // Bypass permissions: no approval cards, except a request from another computer and a message or call that costs money
        // In the task's own chat the request is a card in the conversation (an editable draft for an email or text), like Grok's;
        // anywhere else it stays a dialog so it is never missed.
        if (alone || WorkspaceSession.Current.Value is { } asking && project?.Id == asking.ProjectId && IsVisible) return await ReviewCard(title, prompt, args, detail, ct, allowReads, phone);
        using var over = WorkspaceSession.UntilOver(ct); ct = over.Token; // the run can end while the question is open
        var body = new StackPanel { Margin = new Thickness(22) };
        body.Children.Add(new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap, FontSize = 15, Margin = new Thickness(0, 0, 0, 12) });
        body.Children.Add(new TextBox { Text = detail, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var allow = new Button { Content = "Allow once", Style = (Style)FindResource("QuietButton"), Margin = new Thickness(0, 0, 8, 0) };
        var deny = new Button { Content = "Decline", Style = (Style)FindResource("QuietButton"), IsCancel = true };
        buttons.Children.Add(allow); buttons.Children.Add(deny); body.Children.Add(buttons);
        if (allowReads is not null) buttons.Children.Add(GrantReadsButton(allowReads, () => allow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
        var dialog = new Window { Owner = LiveOwner(this), Title = title, Content = body, Width = 600, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        allow.Click += (_, _) => dialog.DialogResult = true; deny.Click += (_, _) => dialog.DialogResult = false;
        using var cancelled = ct.Register(() => Dispatcher.BeginInvoke(() => { if (dialog.IsVisible) dialog.Close(); }));
        if (ct.IsCancellationRequested) return false;
        var chat = WorkspaceSession.Current.Value?.ProjectId;
        var resume = HoldRunClock(chat) // the review waits on the person, so its time is not the agent's
            + OpenAsk(chat, title, prompt + "\n\n" + detail, take: !phone ? null : (yes, _) => { if (!dialog.IsVisible) return ""; dialog.DialogResult = yes; return null; });
        try { return dialog.ShowDialog() == true && !ct.IsCancellationRequested; }
        finally { resume(); }
    }

    private static Button GrantReadsButton(Action grant, Action accept)
    {
        var button = new Button { Content = "Allow Gmail reads for this task", Margin = new Thickness(8, 0, 0, 0) };
        button.Click += (_, _) => { grant(); accept(); };
        return button;
    }

    private Task<bool> ReviewInline(string title, string prompt, JsonObject args, string detail, CancellationToken ct) =>
        ReviewCard(title, prompt, args, detail, ct, null);

    // Each card waits on its own task, never a nested frame: nested frames unwind last in, first out, so one open card held back another's answer.
    private async Task<bool> ReviewCard(string title, string prompt, JsonObject args, string detail, CancellationToken ct, Action? allowReads, bool phone = false)
    {
        using var over = WorkspaceSession.UntilOver(ct); ct = over.Token;
        var draft = args["to"] is not null && args["text"] is not null;
        var campaign = draft && args["campaign"] is not null; // one card for a whole list: no To box, and the numbers and samples above the words
        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = campaign ? "Email campaign" : draft ? (args["service"]?.ToString() == "phone" ? "Text message" : "Email") : title, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        var fields = new Dictionary<string, TextBox>();
        TextBox Field(string label, string key, bool multi = false)
        {
            var box = new TextBox { Text = args[key]?.ToString() ?? "", AcceptsReturn = multi, TextWrapping = TextWrapping.Wrap, MinHeight = multi ? 140 : 30, MaxHeight = multi ? 360 : 60,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 2, 0, 8) };
            System.Windows.Automation.AutomationProperties.SetName(box, label);
            body.Children.Add(new TextBlock { Text = label, Foreground = (Brush)FindResource("Muted"), FontSize = 12 });
            body.Children.Add(box);
            return fields[key] = box;
        }
        if (draft)
        {
            if (args["from_identity"] is { } from) body.Children.Add(new TextBlock { Text = "From  " + from, Foreground = (Brush)FindResource("Muted"), FontSize = 12, Margin = new Thickness(0, 0, 0, 8) });
            if (campaign) body.Children.Add(new TextBox { Text = args["summary"]?.ToString() ?? "", IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 280,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, 0, 8) });
            else Field("To", "to");
            if (args["service"]?.ToString() != "phone") Field("Subject", "subject");
            Field(args["service"]?.ToString() == "phone" ? "Message" : "Body", "text", true);
        }
        else
        {
            body.Children.Add(new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
            var details = new Expander { Header = "Details", Content = new TextBox { Text = detail, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 260,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12 }, Margin = new Thickness(0, 0, 0, 8) };
            details.Expanded += (_, _) => Dispatcher.InvokeAsync(() =>
            {
                if (details.IsVisible) ConversationScroll.ScrollToEnd();
            }, System.Windows.Threading.DispatcherPriority.Loaded);
            body.Children.Add(details);
        }
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Decide(bool yes) => done.TrySetResult(yes);
        var yes = new Button { Content = campaign ? "Send campaign" : draft ? (args["service"]?.ToString() == "phone" ? "Send text" : "Send") : "Allow once", Style = (Style)FindResource("QuietButton"), Margin = new Thickness(8, 0, 0, 0), IsDefault = false };
        var no = new Button { Content = draft ? "Discard" : "Decline", Style = (Style)FindResource("QuietButton") };
        yes.Click += (_, _) => Decide(true); no.Click += (_, _) => Decide(false);
        var choices = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Children = { no, yes } };
        if (allowReads is not null) choices.Children.Add(GrantReadsButton(allowReads, () => Decide(true)));
        body.Children.Add(choices);
        var card = new Border { Child = body, MaxWidth = 680, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(14, 4, 0, 12), Padding = new Thickness(16, 12, 16, 12),
            CornerRadius = new CornerRadius(14), BorderBrush = (Brush)FindResource("Mint"), BorderThickness = new Thickness(1), Background = (Brush)FindResource("Control") };
        System.Windows.Automation.AutomationProperties.SetName(card, title);
        var detach = AttachPendingCard(card, WorkspaceSession.Current.Value?.ProjectId ?? project?.Id);
        Notify(NotifyEvent.Question, title);
        var resume = HoldRunClock(WorkspaceSession.Current.Value?.ProjectId) // the review waits on the person, so its time is not the agent's
            + OpenAsk(WorkspaceSession.Current.Value?.ProjectId, title, prompt + "\n\n" + detail, take: !phone || draft ? null : (yes, _) => done.TrySetResult(yes) ? null : ""); // never allowReads: from the phone it is this once
        var asking = WorkspaceSession.Current.Value;
        if (asking is not null) asking.NotAllowed.Value++; // until it is allowed
        SayNoLater(asking, () => Decide(false));
        bool ok;
        using (ct.Register(() => Dispatcher.BeginInvoke(() => Decide(false))))
            ok = await done.Task;
        resume();
        detach();
        Conversation.Children.Remove(card);
        if (!ok || ct.IsCancellationRequested) return false;
        if (asking is not null) asking.NotAllowed.Value--;
        foreach (var (key, box) in fields) args[key] = box.Text; // what the owner edited is what goes out
        return true;
    }

    private async Task<ComputeProbe[]> RefreshComputeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await Task.WhenAll(computeNodes.Where(n => n.On).Select(n => ComputeDevices.ProbeAsync(n, timeout.Token)));
    }

    private async Task<string> RemoteWorkspaceTool(string name, JsonObject args, WorkspaceSession session, CancellationToken ct)
    {
        var selected = store.Load("compute-tool-target", "");
        var node = computeNodes.FirstOrDefault(n => n.Id == selected && n.On) ?? throw new InvalidOperationException("Choose a paired tool device in Settings.");
        using var client = ComputeDevices.Client(node);
        using var response = await client.PostAsJsonAsync("agentdeck/tools", new { name, arguments = args, task = session.Id, goal = session.Goal }, ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"Remote tools refused ({(int)response.StatusCode}). The owner must enable browser sharing and approve the action.");
        var result = await response.Content.ReadFromJsonAsync<JsonObject>(ct);
        AgentActivity.Report(ActivityKind.Browser, node.Name + " · " + name);
        var text = result?["result"]?.GetValue<string>() ?? "Error: no remote tool result.";
        if (name == "browser_screenshot" && !text.StartsWith("Error:", StringComparison.Ordinal))
        {
            var shot = JsonNode.Parse(text);
            var encoded = shot?["image"]?.GetValue<string>() ?? throw new InvalidOperationException("Remote screenshot contained no image data.");
            if (encoded.Length > 28 * 1024 * 1024) throw new InvalidOperationException("Remote screenshot is too large.");
            var folder = System.IO.Path.Combine(data, "browser-shots"); System.IO.Directory.CreateDirectory(folder);
            var path = System.IO.Path.Combine(folder, Guid.NewGuid().ToString("N") + ".png");
            await System.IO.File.WriteAllBytesAsync(path, Convert.FromBase64String(encoded), ct);
            session.CapturedImage = path; AddCapturedImage(path, session, "Remote browser screenshot");
            return JsonSerializer.Serialize(new { path });
        }
        // The other computer hashed the file where it was saved; the receipt keeps which computer that is, and the path stays a path there.
        // It is not a file on this PC, so it never stands in for one a task needs here.
        if (name == "browser_download" && text.StartsWith("{\"saved\"", StringComparison.Ordinal) && JsonNode.Parse(text) is JsonObject saved)
        {
            saved["machine"] = node.Name;
            saved["device"] = node.Id;
            saved["note"] = $"Verified on device {node.Name}, not transferred to this PC.";
            text = saved.ToJsonString();
            session.RecordDownload(text);
        }
        return text;
    }

    /// <summary>Codex is signed in and not paused, so its image tool can be used.</summary>
    private bool CodexImages => codexUsage is not null && !Effective().CodexPaused;

    private async Task<string> GenerateImageForTask(JsonObject args, WorkspaceSession session, CancellationToken ct)
    {
        if (PrivateRouting.RequestsGpuRender(session.Goal)) throw new InvalidOperationException(PrivateRouting.MissingRenderer);
        if (project?.Id != session.ProjectId && !live.ContainsKey(session.ProjectId)) // a live run's results follow it to its own chat
            throw new InvalidOperationException("Return to the original chat to start this render.");
        var result = await RenderAndAttachAsync(args, session, ct);
        session.ImageAttached = true;
        return result;
    }

    private async Task<string> RenderAndAttachAsync(JsonObject args, WorkspaceSession session, CancellationToken ct)
    {
        var provider = store.Load("image-provider", new ImageProvider());
        var prompt = args["prompt"]?.GetValue<string>() ?? ""; var model = args["model"]?.GetValue<string>(); var folder = System.IO.Path.Combine(data, "generated");
        var localOnly = DelegationChain.LocalOnlyRun.Value || session.ProjectId is { } here && IsLocalOnly(here) || ModelCatalog.Explicit().IsMatch(session.Goal + " " + prompt);
        var previous = args["previous"] is JsonObject last ? last.Deserialize<ImagePrompts>() : null;
        if (localOnly && OpenRouter.WantsImage(model, session.Goal + " " + prompt))
            throw new InvalidOperationException("This image requires a local renderer. OpenRouter runs off this PC.");
        if (localOnly && ComfyUi.IsServer(provider) && !ComputeDevices.Endpoint(provider.Url).IsLoopback)
            throw new InvalidOperationException("This image requires a local renderer. The configured ComfyUI server is remote.");
        if (ImageGeneration.UsesComfy(provider, session.Goal, model, previous is not null || ComfyUi.LastPicture(live.GetValueOrDefault(session.ProjectId)?.Entries ?? entries), ComfyFolder is not null, CodexImages && !localOnly, preferLocal: !session.Attachments.Any(a => a.Width > 0)))
            try { return await ComfyImageAsync(provider, prompt, args["negative_prompt"]?.GetValue<string>(), model, previous, session, folder, ct); }
            finally { if (!session.Unattended) ComposerStatus.Text = ""; } // "Rendering" must not outlive a stopped or failed picture
        if (!localOnly && OpenRouter.WantsImage(model, session.Goal + " " + prompt) && Vault.Key(OpenRouter.KeyName) is null)
            throw new InvalidOperationException("Connect OpenRouter in Settings to use its image models.");
        var openRouter = !localOnly && Vault.Key(OpenRouter.KeyName) is { } && (OpenRouter.WantsImage(model, session.Goal + " " + prompt)
            || model is null or "auto" && Effective().AllowPaidApiAuto && !CodexImages && !provider.On && OpenRouter.DefaultImage() is not null);
        if (openRouter && !OpenRouter.MaySpend(Effective().AllowPaidApiAuto, model, session.Goal)) throw new InvalidOperationException(OpenRouter.Unasked);
        var codex = !openRouter && ImageGeneration.UsesCodex(provider, session.Goal, model);
        if (localOnly && (codex || ComputeDevices.Endpoint(provider.Url) is not { IsLoopback: true }))
            throw new InvalidOperationException("This image requires a local renderer. The selected provider runs off this PC.");
        string path;
        if (openRouter)
        {
            var pick = OpenRouter.FindImage(model) ?? throw new InvalidOperationException("No OpenRouter image model is available. Refresh models after connecting OpenRouter.");
            path = await OpenRouter.GenerateImageAsync(Vault.Key(OpenRouter.KeyName)!, pick.Server!.Model, prompt, folder, ct);
        }
        else if (codex)
        {
            if (!CodexImages) throw new InvalidOperationException("Codex cannot make images right now. Sign in to Codex and turn it on in Settings, or set up an image provider in Settings, Devices and sharing.");
            if (prompt.Trim().Length is < 1 or > 12000) throw new InvalidOperationException("Image prompts must contain 1 to 12,000 characters.");
            path = await ImageGeneration.SaveAsync(await CodexClient.GenerateImageAsync(Workspace, prompt.Trim(), session.Attachments.Where(a => a.Width > 0).ToArray(), ct), folder, ct);
        }
        else path = await ImageGeneration.GenerateAsync(provider, prompt, folder, ct);
        return AddGenerated(path, openRouter ? "Generated image · OpenRouter" : codex ? "Generated image · Codex" : "Generated image");
    }

    /// <summary>video_generate: a short clip on this PC's ComfyUI (Wan 2.2, or LTX 2.5 with sound). model "higgsfield" renders it on
    /// Higgsfield instead (paid, cloud), which a local-only chat or Going Dark refuses.</summary>
    private async Task<string> GenerateVideoForTask(JsonObject args, WorkspaceSession session, CancellationToken ct)
    {
        var prompt = (args["prompt"]?.GetValue<string>() ?? "").Trim();
        if (prompt.Length is < 1 or > 6000) throw new InvalidOperationException("Video prompts must contain 1 to 6,000 characters.");
        var all = session.Goal + "\n" + prompt;
        if (ModelCatalog.Minor().IsMatch(all) && ModelCatalog.Explicit().IsMatch(all)) throw new InvalidOperationException("AgentDeck does not make sexual content involving minors.");
        void Say(string text)
        {
            if (project?.Id == session.ProjectId && !session.Unattended) ComposerStatus.Text = text;
            Track(session.ProjectId, new("Tools", text));
        }
        var model = args["model"]?.GetValue<string>() is "wan" or "ltx" or "higgsfield" ? args["model"]!.GetValue<string>() : "auto";
        var seconds = args["seconds"]?.GetValue<int>() is int s ? Math.Clamp(s, 2, 10) : VideoGeneration.Seconds(session.Goal);
        var aspect = args["aspect"]?.GetValue<string>() is "16:9" or "9:16" or "1:1" ? args["aspect"]!.GetValue<string>() : VideoGeneration.AspectOf(session.Goal);
        var prompts = new VideoPrompts(prompt, args["negative_prompt"]?.GetValue<string>()?.Trim() ?? "", seconds, aspect, Random.Shared.NextInt64(1, 1L << 48));
        if (PrivateRouting.RequestsGpuRender(session.Goal)) throw new InvalidOperationException(PrivateRouting.MissingRenderer);
        if (model == "higgsfield")
        {
            if (DelegationChain.LocalOnlyRun.Value || session.ProjectId is { } here && IsLocalOnly(here) || ModelCatalog.Explicit().IsMatch(all)) throw new InvalidOperationException("This chat is local-only (or Going Dark is on), so Higgsfield, a cloud service, is not used. Ask for a local video instead.");
            if (!session.Goal.Contains("Higgsfield", StringComparison.OrdinalIgnoreCase) ||
                routineRunning || silentPrompt || jarvisWorking || project?.Id != session.ProjectId ||
                DeckBox.Show(this, "Send this video prompt to Higgsfield? This uses paid cloud credits.", "Confirm paid video",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                throw new InvalidOperationException("Higgsfield requires a direct request and confirmation. Nothing was sent.");
            ct.ThrowIfCancellationRequested();
            if (DelegationChain.LocalOnlyRun.Value || IsLocalOnly(session.ProjectId) || !session.Active) throw new InvalidOperationException("Session changed. Nothing was sent.");
            if (Vault.Key(Higgsfield.KeyIdName) is not { } id || Vault.Key(Higgsfield.SecretName) is not { } secret)
                throw new InvalidOperationException("Higgsfield needs HF_API_KEY_ID and HF_API_KEY_SECRET under Settings > Keys and logins (console.higgsfield.ai).");
            try
            {
                Say($"Sending a {Math.Max(seconds, 3)} second video to Higgsfield…");
                var clip = await Higgsfield.GenerateAsync(id, secret, prompts, System.IO.Path.Combine(data, "generated"), Say, ct);
                return AddGenerated(clip, $"Generated video · Higgsfield · Kling 4.5\n\nPrompt: {prompt}\n\nLength: {Math.Max(seconds, 3)} s · {aspect}");
            }
            finally { if (!session.Unattended) ComposerStatus.Text = ""; }
        }
        var provider = store.Load("image-provider", new ImageProvider());
        var server = ComfyUi.IsServer(provider) ? ComputeDevices.Endpoint(provider.Url) : ComfyUi.Local;
        Say("ComfyUI on this PC | Checking renderer");
        if (!server.IsLoopback && (DelegationChain.LocalOnlyRun.Value || session.ProjectId is { } projectId && IsLocalOnly(projectId) || ModelCatalog.Explicit().IsMatch(session.Goal)))
            throw new InvalidOperationException("This task requires ComfyUI on this PC. The configured server is remote.");
        try
        {
            await ComfyUi.EnsureAsync(server, ComfyFolder, Say, ct);
            var unets = await VideoGeneration.UnetsAsync(server, ct);
            var folder = System.IO.Path.Combine(data, "generated");
            if (VideoGeneration.PrefersLtx(model, session.Goal + "\n" + prompt))
            {
                var ltx = VideoGeneration.Ltx(unets, await VideoGeneration.ChoicesAsync(server, "CLIPLoader", "clip_name", ct), await VideoGeneration.ChoicesAsync(server, "VAELoader", "vae_name", ct));
                if (ltx is (string unet, string encoder, string videoVae, string audioVae))
                {
                    Say($"Rendering a {seconds} second video with sound on LTX 2.5…");
                    var clip = await VideoGeneration.ComfyAsync(server, VideoGeneration.LtxGraph(unet, encoder, videoVae, audioVae, prompts), folder, ct);
                    return AddGenerated(clip, $"Generated video · ComfyUI · LTX 2.5 (with sound)\n\nPrompt: {prompt}\n\nLength: {seconds} s · {aspect} · Seed: {prompts.Seed}");
                }
                var missing = ltx.Unet is null ? "an LTX 2.5 GGUF in models/unet" : ltx.Encoder is null ? "gemma4-12b-with-proj-ltx-2.5 (text_encoders; the plain Gemma file lacks the LTX projection)" : ltx.VideoVae is null ? "ltx-2.5-video-vae (vae)" : "ltx-2.5-audio-vae (vae)";
                if (model == "ltx") throw new InvalidOperationException($"LTX 2.5 is not complete on this ComfyUI: add {missing} from huggingface.co/Lightricks/LTX-2.5, then ask again. Nothing was sent to a cloud service.");
                Say($"LTX 2.5 is missing {missing}; using Wan 2.2 (no sound)…");
            }
            var wan = VideoGeneration.Pick(unets, ImageGeneration.ContentFamily(session.Goal) is null ? all : session.Goal)
                ?? throw new InvalidOperationException("ComfyUI has no local video model. Add Wan2.2-TI2V-5B-Q8_0.gguf to its unet folder (with umt5_xxl_fp8_e4m3fn_scaled and Wan2.2_VAE) and the ComfyUI-GGUF node, then ask again. Nothing was sent to a cloud service.");
            Say($"Rendering a {seconds} second video with Wan 2.2…");
            var path = await VideoGeneration.ComfyAsync(server, wan, prompts, folder, ct);
            return AddGenerated(path, $"Generated video · ComfyUI · Wan 2.2\n\nPrompt: {prompt}\n\nLength: {seconds} s · {aspect} · Seed: {prompts.Seed}");
        }
        finally { if (!session.Unattended) ComposerStatus.Text = ""; }
    }

    private string AddGenerated(string path, string text)
    {
        if (Media.VideoType(System.IO.Path.GetExtension(path)) || AudioType(System.IO.Path.GetExtension(path)))
        {
            AddEntry(new Entry("AgentDeck", text, [new Attachment(System.IO.Path.GetFileName(path), path, new System.IO.FileInfo(path).Length, 0, 0)]));
            AgentActivity.Report(ActivityKind.File, path);
            if (AudioType(System.IO.Path.GetExtension(path))) PlayAudio(path);
            return JsonSerializer.Serialize(new { path, bytes = new System.IO.FileInfo(path).Length }) + "\nSaved: " + path;
        }
        var image = new System.Windows.Media.Imaging.BitmapImage(new Uri(path));
        if (image.PixelWidth <= 0 || image.PixelHeight <= 0)
            throw new InvalidOperationException("The renderer returned an unreadable picture.");
        var attachment = new Attachment(System.IO.Path.GetFileName(path), path, new System.IO.FileInfo(path).Length, image.PixelWidth, image.PixelHeight);
        AddEntry(new Entry("AgentDeck", text, [attachment]));
        AgentActivity.Report(ActivityKind.File, path);
        return JsonSerializer.Serialize(new { path, image.PixelWidth, image.PixelHeight });
    }

    private string? ComfyFolder => ComfyUi.Folder(store.Load("comfyui-folder", ""));

    /// <summary>A picture from ComfyUI: the user's own prompts word for word when they gave any, else prompts a local model writes from what they said.</summary>
    private async Task<string> ComfyImageAsync(ImageProvider provider, string asked, string? negative, string? model, ImagePrompts? previous, WorkspaceSession session, string folder, CancellationToken ct)
    {
        void Say(string text)
        {
            if (project?.Id == session.ProjectId && !session.Unattended) ComposerStatus.Text = text;
            Track(session.ProjectId, new("Tools", text));
        }
        var server = ComfyUi.IsServer(provider) ? ComputeDevices.Endpoint(provider.Url) : ComfyUi.Local;
        Say("ComfyUI on this PC | Checking renderer");
        if (!server.IsLoopback && (DelegationChain.LocalOnlyRun.Value || session.ProjectId is { } projectId && IsLocalOnly(projectId) || ModelCatalog.Explicit().IsMatch(session.Goal)))
            throw new InvalidOperationException("This task requires ComfyUI on this PC. The configured server is remote.");
        await ComfyUi.EnsureAsync(server, ComfyFolder, Say, ct);
        var wanted = ComfyUi.ModelNamed(session.Goal) ?? (model is null or "auto" or "comfyui" or "codex" ? previous?.Model is { Length: > 0 } same ? same : provider.Model : model);
        var typed = ComfyUi.Manual(session.Goal);
        var style = typed is null ? ImageGeneration.ContentFamily(session.Goal) ?? ImageGeneration.ContentFamily(asked)
            : ImageGeneration.ContentFamily(typed.Positive);
        var localVram = server.IsLoopback ? (hardware ??= await Task.Run(DetectHardware, ct)).VramGb : 0;
        var file = ImageGeneration.ComfyPick(wanted, style, await ComfyUi.ModelsAsync(server, ct), localVram);
        ImagePrompts prompts; string? note = null;
        if (typed is { Positive.Length: > 0 }) prompts = typed;
        // Hermes waits for this tool while holding the inference slot. A second Ollama call here
        // would wait for Hermes forever. Its tool argument already contains the image prompt.
        else if (negative is { Length: > 0 } || session.HermesHoldsInference || previous is null && session.Needs.ImageGeneration && !session.Needs.Explicit && MainWindow.ImageOnly(session.Needs) && typed is null)
            prompts = new(asked.Trim(), negative?.Trim() ?? "", ComfyUi.ShapeOf(session.Goal));
        else if (previous is not null && ComfyUi.WantsAnother(session.Goal)) prompts = previous with { Seed = 0 };
        else
        {
            var request = ComfyUi.Plain(asked);
            try
            {
                if (PromptWriter() is not { } writer || localVram is > 0 and <= 12.5 && !writer.Loaded && (writer.Bytes == 0 || writer.Bytes > 3L * 1024 * 1024 * 1024)) throw new InvalidOperationException("no lightweight local prompt writer is available");
                Say($"Writing the prompts with {writer.Name}…");
                prompts = await ComfyUi.WriteAsync(request, ImageGeneration.ComfyFamily(file), previous, async (messages, stop) => (await OllamaClient.ChatAsync(writer, messages, [], stop)).Message.Str("content") ?? "", ct);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Net.Http.HttpRequestException or JsonException)
            {
                note = $"Your own words were used as the prompt, because it could not be written for you ({ShortError(ex).TrimEnd('.')}).";
                prompts = previous is null ? new(request) : previous with { Positive = previous.Positive.TrimEnd('.', ' ') + ". " + request };
            }
            if (typed is { Negative.Length: > 0 }) prompts = prompts with { Negative = typed.Negative };
            if (ComfyUi.ShapeOf(session.Goal) is var shape and not "square") prompts = prompts with { Shape = shape };
        }
        if (prompts.Positive.Length is < 1 or > 12000) throw new InvalidOperationException("Image prompts must contain 1 to 12,000 characters.");
        var all = session.Goal + "\n" + prompts.Positive;
        if (ModelCatalog.Explicit().IsMatch(all) && ModelCatalog.Minor().IsMatch(all)) throw new InvalidOperationException("AgentDeck does not make sexual content involving minors.");
        prompts = prompts with { Seed = prompts.Seed > 0 ? prompts.Seed : Random.Shared.NextInt64(1, 1L << 48), Model = ImageGeneration.ComfyLabel(file) };
        Say($"ComfyUI on this PC | Rendering with {prompts.Model}…");
        var path = await ImageGeneration.ComfyAsync(server, file, prompts, folder, ct);
        if (project?.Id != session.ProjectId && !live.ContainsKey(session.ProjectId))
            throw new InvalidOperationException("The chat changed during rendering. The image was saved but was not attached to another chat. Saved at " + path);
        return AddGenerated(path, ComfyUi.Describe(prompts) + (note is null ? "" : "\n\n" + note));
    }

    /// <summary>The local model that writes image prompts: Ultron's when it runs on this PC, else the user's default or the best fit.</summary>
    private LocalModel? PromptWriter()
    {
        if (settings.LocalPaused) return null;
        var able = roster.Models.Where(m => m is { Source: "local", Completion: true, ViaOllama: true } && (m.Loaded || m.Parameters < 20 && m.Bytes < 16L * 1024 * 1024 * 1024) && settings.OffModels?.Contains(m.Name) != true).ToArray();
        var ultron = UltronSettings;
        return able.FirstOrDefault(m => UltronClient.OnThisPc(ultron) && m.Name == ultron.Model) ?? (PickUltronModel(able, settings.LocalModel) is { } name ? able.FirstOrDefault(m => m.Name == name) : null);
    }

    /// <summary>Puts prompts in the composer for the user to write or change; they are then rendered word for word.</summary>
    private void EditImagePrompts(ImagePrompts prompts)
    {
        Prompt.Text = $"Use ComfyUI{(ImageGeneration.ComfyChoices.FirstOrDefault(c => c == ComfyUi.ModelNamed(prompts.Model)) is { } model ? " with " + model : "")}{(prompts.Shape == "square" ? "" : $", {prompts.Shape} format")}\npositive: {prompts.Positive}\nnegative: {prompts.Negative}";
        Prompt.CaretIndex = Prompt.Text.IndexOf("\nnegative:", StringComparison.Ordinal);
        Prompt.Focus();
        ComposerStatus.Text = "Edit either prompt and send. They are used exactly as written; leave negative empty if you don't need it.";
    }

    // Older entry points open the same page inside Settings, so unsaved edits on other pages survive.
    private void EditCompute() => EditSettings("Devices and sharing");

    // Paired devices, sharing, ComfyUI and image generation. Each part saves on its own button; a refresh rebuilds only this host.
    private void BuildComputePage(StackPanel body)
    {
        body.Children.Clear();
        TextBlock Hint(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(0, 6, 0, 10), FontSize = 12 };
        TextBox Input(string text, string name) { var input = new TextBox { Text = text, MinHeight = 32, Margin = new Thickness(0, 4, 0, 8) }; System.Windows.Automation.AutomationProperties.SetName(input, name); return input; }
        var state = Hint("");
        var name = Input("", "Device name"); var url = Input("", "Private HTTPS device URL"); var key = new PasswordBox { MinHeight = 32, Margin = new Thickness(0, 4, 0, 8) };
        System.Windows.Automation.AutomationProperties.SetName(key, "Pairing key");
        var add = new Button { Content = "Pair and test device", Style = (Style)FindResource("QuietButton") };
        add.Click += async (_, _) =>
        {
            add.IsEnabled = false;
            try
            {
                if (name.Text.Trim().Length == 0 || key.Password.Length < 32) throw new InvalidOperationException("Provide a device name and its pairing key.");
                var node = new ComputeNode(Guid.NewGuid().ToString("N"), name.Text.Trim(), ComputeDevices.Endpoint(url.Text).ToString(), Connectors.Protect(key.Password));
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(7)); var probe = await ComputeDevices.ProbeAsync(node, timeout.Token);
                if (probe.Manifest is null) throw new InvalidOperationException(probe.Status);
                computeProbes = computeProbes.Append(probe).ToArray();
                computeNodes.Add(node); store.Save("compute-nodes", computeNodes); ComputeDevices.Configure(computeNodes); UpdateHealth(); BuildComputePage(body);
            }
            catch (Exception ex) { state.Text = ShortError(ex); }
            finally { add.IsEnabled = true; }
        };
        Section(body, "Paired inference devices", Hint("Use models on another consenting computer. Models run there; your project and tools stay here unless you separately select a remote tool device."));
        foreach (var node in computeNodes)
        {
            var on = new CheckBox { Content = new TextBlock { Text = node.Name + " · " + (computeProbes.FirstOrDefault(p => p.Node.Id == node.Id)?.Status ?? "Not checked"), TextWrapping = TextWrapping.Wrap }, IsChecked = node.On };
            on.Click += (_, _) => { computeNodes = computeNodes.Select(n => n.Id == node.Id ? n with { On = on.IsChecked == true } : n).ToList(); store.Save("compute-nodes", computeNodes); ComputeDevices.Configure(computeNodes); UpdateHealth(); };
            body.Children.Add(on);
        }
        Section(body, "Add a computer", Hint("Name"), name, Hint("Tailscale Serve HTTPS URL (use port 8443 for compute)"), url, Hint("Pairing key, encrypted for your Windows account"), key, add, state);
        var target = new ComboBox { Style = (Style)FindResource("DeckComboBox"), ItemsSource = computeNodes.Where(n => n.On).Prepend(new ComputeNode("", "No remote tool device", "", "")).ToArray(), DisplayMemberPath = "Name", SelectedValuePath = "Id", SelectedValue = store.Load("compute-tool-target", "") };
        target.SelectionChanged += (_, _) => store.Save("compute-tool-target", target.SelectedValue as string ?? "");
        Section(body, "Remote browser target", target, Hint("Only used when you explicitly request the remote browser. The owner approves actions. Desktop control is not enabled by inference sharing."));

        var share = store.Load("compute-share", new ComputeShare());
        var sharing = new CheckBox { Content = "Share selected local models", IsChecked = share.On };
        var browser = new CheckBox { Content = new TextBlock { Text = "Allow paired browser requests, with owner approval", TextWrapping = TextWrapping.Wrap }, IsChecked = share.Browser };
        var choices = roster.Models.Where(m => m.Source == "local").Select(m => new CheckBox { Content = m.Name, Tag = m.Name, IsChecked = share.Models?.Contains(m.Name) == true }).ToArray();
        var saveShare = new Button { Content = "Save sharing", Style = (Style)FindResource("QuietButton") };
        saveShare.Click += (_, _) =>
        {
            var models = choices.Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToArray();
            if (sharing.IsChecked == true && models.Length == 0) { state.Text = "Select at least one model to share."; return; }
            if (store.Load("compute-share-key", "").Length == 0) store.Save("compute-share-key", Connectors.Protect(ComputeHost.NewKey()));
            store.Save("compute-share", new ComputeShare(sharing.IsChecked == true, models, share.ContextTokens, browser.IsChecked == true)); ApplyComputeShare();
            state.Text = computeHost is null ? "Sharing stopped or unavailable. Check the status above." : "Host running on loopback. Configure private Tailscale Serve to pair.";
        };
        var copy = new Button { Content = "Copy pairing key", Style = (Style)FindResource("QuietButton"), Margin = new Thickness(0, 6, 0, 0) };
        copy.Click += (_, _) => { var saved = store.Load("compute-share-key", ""); if (saved.Length > 0) Clipboard.SetText(Connectors.Unprotect(saved)); else state.Text = "Save sharing before copying a key."; };
        var rotate = new Button { Content = "Revoke existing pairing keys", Style = (Style)FindResource("QuietButton"), Margin = new Thickness(0, 6, 0, 0) };
        rotate.Click += (_, _) => { store.Save("compute-share-key", Connectors.Protect(ComputeHost.NewKey())); ApplyComputeShare(); state.Text = "Previous keys revoked. Pair clients again with the new key."; };
        Section(body, "Share this computer", [sharing, .. choices, browser, saveShare, copy, rotate, Hint("Private transport setup on this computer: tailscale serve --bg --https=8443 http://127.0.0.1:47822\nAgentDeck must stay open. No public listener or firewall rule is created. Phone access on port 443 is separate.")]);

        var image = store.Load("image-provider", new ImageProvider());
        var enabled = new CheckBox { Content = new TextBlock { Text = "Enable image generation (provider charges may apply)", TextWrapping = TextWrapping.Wrap }, IsChecked = image.On };
        var endpoint = Input(image.Url, "Image API base URL"); var model = Input(image.Model, "Image model"); var imageKey = new PasswordBox { MinHeight = 32 };
        System.Windows.Automation.AutomationProperties.SetName(imageKey, "Image API key");
        var saveImage = new Button { Content = "Save image provider", Style = (Style)FindResource("QuietButton"), Margin = new Thickness(0, 10, 0, 0) };
        saveImage.Click += (_, _) =>
        {
            try
            {
                if (enabled.IsChecked == true && model.Text.Trim().Length == 0) throw new InvalidOperationException("Choose an image model.");
                var endpointUrl = endpoint.Text.Trim().Length > 0 ? ComputeDevices.Endpoint(endpoint.Text).ToString() : "";
                if (enabled.IsChecked == true && endpointUrl.Length == 0) throw new InvalidOperationException("Provide an image API base URL.");
                store.Save("image-provider", new ImageProvider(enabled.IsChecked == true, endpointUrl, model.Text.Trim(), imageKey.Password.Length == 0 ? image.ProtectedKey : Connectors.Protect(imageKey.Password))); state.Text = "Image provider saved.";
            }
            catch (Exception ex) { state.Text = ShortError(ex); }
        };
        var everything = new CheckBox { Content = new TextBlock { Text = "Make every image with ComfyUI unless I name another", TextWrapping = TextWrapping.Wrap }, IsChecked = ComfyUi.IsServer(image), Margin = new Thickness(0, 0, 0, 4) };
        var comfyFolder = Input(store.Load("comfyui-folder", "") is { Length: > 0 } set ? set : ComfyFolder ?? "", "ComfyUI folder");
        var saveComfy = new Button { Content = "Save ComfyUI", Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Left };
        var comfyState = Hint(ComfyFolder is { } at ? "Found at " + at + "." : "Not found on this PC.");
        saveComfy.Click += (_, _) =>
        {
            var typed = comfyFolder.Text.Trim().Trim('"');
            if (typed.Length > 0 && ComfyUi.Layout(typed) is null) { comfyState.Text = "That folder has no ComfyUI that can be started. Choose the one that holds python_embeded, or a checkout with a .venv folder."; return; }
            store.Save("comfyui-folder", typed);
            VideoGeneration.LocalReady = () => ComfyUi.Folder(typed) is not null;
            if (everything.IsChecked == true) store.Save("image-provider", new ImageProvider(true, ComfyUi.Local.ToString(), "auto"));
            else if (ComfyUi.IsServer(image)) store.Save("image-provider", new ImageProvider());
            BuildComputePage(body);
        };
        Section(body, "ComfyUI on this PC", comfyState, Hint("Free and private. Say \"use ComfyUI to make a lighthouse at dusk, no people\": a local model writes the positive and negative prompts, and AgentDeck starts ComfyUI when it is needed. To write them yourself, type /image, or use the pencil under a finished picture."),
            everything, Hint("Folder (blank finds it)"), comfyFolder, saveComfy);
        Section(body, "Image generation", enabled, Hint("OpenAI-compatible API base URL, including /v1/ if required. The provider must support images/generations with PNG base64 output. Without a provider, images come from Codex on your ChatGPT plan; say \"use Codex\" to pick it any time."), endpoint,
            Hint("Model"), model, Hint("API key (leave blank to keep saved key)"), imageKey, saveImage);
    }
}

public partial class MainWindow
{
    // Read-only mesh view for agents. Submitting or cancelling work stays with the owner's own controls, so agent calls cannot grant themselves anything.
    private async Task<string> MeshTool(string name, System.Text.Json.Nodes.JsonObject args)
    {
        var roster = EffectiveRoster();
        if (name == "mesh_list_nodes")
        {
            var probes = await RefreshComputeAsync();
            return System.Text.Json.JsonSerializer.Serialize(new
            {
                thisPc = new { codex = roster.Codex && !settings.CodexPaused, claude = roster.Claude && !settings.ClaudePaused, localModels = roster.Models.Where(m => m.Source == "local").Select(m => m.Label), localComfyOnline = await ComfyUi.UpAsync(ComfyUi.Local) },
                devices = probes.Select(p => new { p.Node.Name, p.Status, latencyMs = Math.Round(p.LatencyMs), device = p.Manifest?.Device,
                    inferenceOnly = p.Node.Kind == "ollama", rendererPaired = false,
                    vramGb = p.Node.Kind == "ollama" ? (double?)p.Node.Gb : null,
                    ramGb = p.Node.Kind == "ollama" ? null : p.Manifest?.RamGb, freeRamGb = p.Node.Kind == "ollama" ? null : p.Manifest?.AvailableRamGb,
                    busy = p.Manifest?.Busy, browser = p.Manifest?.Browser, models = p.Manifest?.Models.Select(m => m.Name) }),
            });
        }
        var task = args["task"]?.GetValue<string>() ?? "";
        if (task.Trim().Length == 0) return "Error: give the task to route.";
        var needs = TaskNeeds.Analyze(task, null, false);
        string choice;
        try
        {
            var access = WorkspaceAccessFor(project?.Root);
            CapabilityRouter.CheckAccess(needs, access);
            choice = CapabilityRouter.Select(Effective(), roster, needs, access, usage, DateTimeOffset.Now).Describe();
        }
        catch (InvalidOperationException ex) { choice = "None: " + ex.Message; }
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            needs = needs.Describe(), choice,
            considered = CapabilityRouter.Consider(Effective(), roster, needs, DateTimeOffset.Now).Select(c => new { c.Name, excluded = c.Excluded ?? "eligible" }),
        });
    }
}
