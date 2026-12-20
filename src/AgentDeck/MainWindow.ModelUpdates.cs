using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace AgentDeck;

internal static class WeeklyOllama
{
    internal const long GiB = 1L << 30;
    internal static bool Fits(long bytes, Hardware pc, long freeDisk) =>
        bytes is > 0 and <= 6 * GiB && freeDisk >= bytes + 10 * GiB &&
        pc.AvailableRam >= 8 + bytes / (double)GiB &&
        Math.Min(pc.AvailableVram, pc.VramGb) >= 2 + bytes / (double)GiB;

    // A curated catalog, never a tag supplied by a prompt, third-party publisher or search result.
    internal static string[] Missing(IEnumerable<LocalModel> models, IEnumerable<string> excluded)
    {
        var local = models.Where(m => m.Source == "local").ToArray();
        var skip = excluded.Concat(local.Select(m => m.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var tools = local.Where(m => m.Completion && m.Capabilities.Contains("tools")).ToArray();
        var candidates = new List<string>();
        if (!local.Any(m => m.Name.StartsWith("nemotron-3-nano:4b", StringComparison.OrdinalIgnoreCase)))
            candidates.Add("nemotron-3-nano:4b");
        if (!tools.Any(m => m.Parameters is >= 3 and <= 5 || m.Bytes is > 0 and <= 4 * GiB))
            candidates.Add("qwen3.5:4b");
        if (!tools.Any(m => m.Vision && m.Parameters is >= 7 and <= 10))
            candidates.Add("qwen3-vl:8b");
        return candidates.Where(t => !skip.Contains(t)).ToArray();
    }

    internal static long ManifestSize(JsonElement manifest)
    {
        if (manifest.GetProperty("schemaVersion").GetInt32() != 2) return 0;
        var size = manifest.GetProperty("config").GetProperty("size").GetInt64();
        if (size <= 0) return 0;
        var weights = false;
        foreach (var layer in manifest.GetProperty("layers").EnumerateArray())
        {
            var bytes = layer.GetProperty("size").GetInt64();
            if (bytes < 0) return 0;
            size = checked(size + bytes);
            if (layer.Str("mediaType") == "application/vnd.ollama.image.model" && bytes > 0) weights = true;
        }
        return weights ? size : 0;
    }

    [ComImport, Guid("DCB00008-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INetworkCostManager { void GetCost(out uint cost, nint destination); }

    internal static bool Unmetered()
    {
        var type = Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"), true)!;
        var manager = (INetworkCostManager)Activator.CreateInstance(type)!;
        try { manager.GetCost(out var cost, 0); return cost == 1; } // unrestricted, with no roaming or over-limit flags
        finally { Marshal.ReleaseComObject(manager); }
    }
}

public partial class MainWindow
{
    private CancellationTokenSource? weeklyLoop;
    private const string WeeklyEnabled = "weekly-ollama-enabled", WeeklyLast = "weekly-ollama-checked";

    private void StartModelUpdates()
    {
        if (weeklyLoop is not null || FindName("WeeklyModelUpdates") is not CheckBox toggle) return;
        toggle.IsChecked = store.Load(WeeklyEnabled, true);
        toggle.ToolTip = "Only missing small Nemotron or Qwen models on unmetered connections. Never replaces a model. Turn off to cancel.";
        Closed += (_, _) => weeklyLoop?.Cancel();
        if (toggle.IsChecked == true) _ = ModelUpdateLoopAsync();
    }

    private void ToggleModelUpdates(object sender, RoutedEventArgs e)
    {
        var enabled = ((CheckBox)sender).IsChecked == true;
        store.Save(WeeklyEnabled, enabled);
        weeklyLoop?.Cancel();
        if (enabled) _ = ModelUpdateLoopAsync();
    }

    private bool CanUpdateModels() => settings.SetupComplete && !settings.LocalPaused && !settings.GoingDark &&
        !LocalOnly && !installing && !preparing && live.Count == 0 && !routineRunning && !teamWorkerBusy &&
        objectivesRunning == 0 && OllamaClient.Address.IsLoopback &&
        System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Online;

    private async Task ModelUpdateLoopAsync()
    {
        using var lifetime = weeklyLoop = new CancellationTokenSource();
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(2), lifetime.Token);
            while (!lifetime.IsCancellationRequested)
            {
                try
                {
                    if (CanUpdateModels() && DateTimeOffset.UtcNow - store.Load(WeeklyLast, DateTimeOffset.MinValue) >= TimeSpan.FromDays(7))
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                        timeout.CancelAfter(TimeSpan.FromMinutes(45));
                        await CheckModelUpdatesAsync(timeout.Token);
                    }
                }
                catch (Exception ex) when (!lifetime.IsCancellationRequested) { Log("Weekly Ollama check skipped. " + ShortError(ex)); }
                await Task.Delay(TimeSpan.FromHours(3), lifetime.Token);
            }
        }
        catch (Exception) when (lifetime.IsCancellationRequested) { }
        finally { if (ReferenceEquals(weeklyLoop, lifetime)) weeklyLoop = null; }
    }

    private async Task CheckModelUpdatesAsync(CancellationToken ct)
    {
        if (OllamaModelFolder() is not { } folder || !Path.IsPathFullyQualified(folder) ||
            !Directory.Exists(folder) || !WeeklyOllama.Unmetered()) return;
        for (var dir = new DirectoryInfo(folder); dir is not null; dir = dir.Parent)
            if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
        var drive = new DriveInfo(Path.GetPathRoot(folder)!);
        if (!drive.IsReady || drive.DriveType != DriveType.Fixed) return;
        if (SuggestDeclined.Any(d => d.Key is "chat" or "tools" or "vision" && d.Value > DateTimeOffset.Now.AddDays(-30))) return;
        using var web = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
            { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 1024 * 1024 };
        async Task<string[]> Installed() => (await web.GetFromJsonAsync<JsonElement>(new Uri(OllamaClient.Address, "api/tags"), ct))
            .GetProperty("models").EnumerateArray().Select(m => m.GetProperty("name").GetString()!).ToArray();
        var known = await Installed();
        var candidates = WeeklyOllama.Missing(roster.Models, known.Concat(settings.OffModels ?? []));
        if (candidates.Length == 0) { ct.ThrowIfCancellationRequested(); store.Save(WeeklyLast, DateTimeOffset.UtcNow); return; }
        foreach (var tag in candidates)
        {
            if (!CanUpdateModels()) return;
            var parts = tag.Split(':');
            using var response = await web.GetAsync($"https://registry.ollama.ai/v2/library/{parts[0]}/manifests/{parts[1]}", ct);
            if (!response.IsSuccessStatusCode) continue;
            using var metadata = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            var manifest = metadata.RootElement;
            var bytes = WeeklyOllama.ManifestSize(manifest);
            var pc = await Task.Run(DetectHardware, ct);
            if (!WeeklyOllama.Fits(bytes, pc, drive.AvailableFreeSpace)) continue;
            if ((await Installed()).Contains(tag, StringComparer.OrdinalIgnoreCase) ||
                !CanUpdateModels() || !WeeklyOllama.Unmetered() || settings.OffModels?.Contains(tag) == true) return;
            ct.ThrowIfCancellationRequested();
            // Reserve the week before the first pull, even on a disconnect or cancellation.
            store.Save(WeeklyLast, DateTimeOffset.UtcNow);
            Log($"Weekly Ollama download started for {tag} ({bytes / (double)WeeklyOllama.GiB:0.0} GiB).");
            await OllamaClient.PullAsync(tag, _ => { }, ct);
            ct.ThrowIfCancellationRequested();
            var found = (await OllamaClient.DiscoverAsync(ct)).FirstOrDefault(m => m.Name == tag);
            ct.ThrowIfCancellationRequested();
            if (found is null) { Log($"Ollama did not confirm {tag} in its local inventory."); return; }
            if (!roster.Models.Any(m => m.Id == found.Id)) roster = roster with { Models = [.. roster.Models, found] };
            RefreshLocalModels();
            RenderUsage();
            Log($"Weekly Ollama download completed for {tag}.");
            return;
        }
        ct.ThrowIfCancellationRequested();
        store.Save(WeeklyLast, DateTimeOffset.UtcNow);
        Log("Weekly Ollama check skipped downloads because of memory or disk limits.");
    }
}
