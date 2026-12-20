using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

// Remaining credit for the pay-as-you-go accounts AgentDeck can reach: rented-GPU providers and keyed LLM APIs.
// Subscriptions (Claude, Codex) have no dollar balance; their limits already show in the usage panel.
public partial class MainWindow
{
    private readonly Dictionary<string, string> balances = new();
    private DateTimeOffset balancesTried;
    private bool balancesBusy;

    // Fetched when the usage panel opens, at most once every few minutes unless forced by the Refresh button.
    private async Task RefreshBalancesAsync(bool force = false)
    {
        if (balancesBusy || !force && DateTimeOffset.Now - balancesTried < TimeSpan.FromMinutes(3)) return;
        balancesBusy = true; balancesTried = DateTimeOffset.Now;
        try
        {
            void Set(string name, string text) => Dispatcher.Invoke(() => { balances[name] = text; if (UsagePopup.IsOpen) RenderUsage(); });
            async Task One(string name, Func<CancellationToken, Task<double?>> fetch)
            {
                using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                try { Set(name, await fetch(ct.Token) is { } usd ? $"${usd:0.00}" : "unavailable"); }
                catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or OperationCanceledException or JsonException or System.Security.Cryptography.CryptographicException)
                { Set(name, "unavailable"); }
            }
            var jobs = new List<Task>();
            string GpuKey(string p) => Connectors.Unprotect(store.Load($"gpu-key:{p}", ""));
            if (store.Load("gpu-key:Vast.ai", "").Length > 0) jobs.Add(One("Vast.ai GPU", c => GpuRental.BalanceAsync("Vast.ai", GpuKey("Vast.ai"), c)));
            if (store.Load("gpu-key:RunPod", "").Length > 0) jobs.Add(One("RunPod GPU", c => GpuRental.BalanceAsync("RunPod", GpuKey("RunPod"), c)));
            if (Vault.Key(OpenRouter.KeyName) is { } ork) jobs.Add(One("OpenRouter", c => OpenRouterBalanceAsync(ork, c)));
            if (Vault.Key(Venice.KeyName) is { } vk) jobs.Add(One("Venice", c => VeniceBalanceAsync(vk, c)));
            await Task.WhenAll(jobs);
        }
        finally { balancesBusy = false; }
    }

    private static async Task<double?> OpenRouterBalanceAsync(string key, CancellationToken ct)
    {
        using var http = OpenRouter.Client(key, TimeSpan.FromSeconds(8));
        using var r = await http.GetAsync("credits", ct); r.EnsureSuccessStatusCode();
        var data = JsonNode.Parse(await r.Content.ReadAsStringAsync(ct))?["data"];
        return (data?["total_credits"]?.GetValue<double>() ?? 0) - (data?["total_usage"]?.GetValue<double>() ?? 0);
    }

    private static async Task<double?> VeniceBalanceAsync(string key, CancellationToken ct)
    {
        using var http = Venice.Client(key, TimeSpan.FromSeconds(8));
        using var r = await http.GetAsync("api_keys/rate_limits", ct); r.EnsureSuccessStatusCode();
        return JsonNode.Parse(await r.Content.ReadAsStringAsync(ct))?["data"]?["balances"]?["USD"]?.GetValue<double?>();
    }

    private void AddBalanceSection()
    {
        if (balances.Count == 0) return;
        var muted = (Brush)FindResource("Muted");
        var section = new StackPanel { Margin = new Thickness(0, UsageRows.Children.Count == 0 ? 0 : 20, 0, 0) };
        section.Children.Add(new TextBlock { Text = "Balances", FontSize = 13, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        foreach (var (name, text) in balances.OrderBy(b => b.Key))
        {
            var line = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var val = new TextBlock { Text = text, Foreground = muted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(val, Dock.Right); line.Children.Add(val);
            line.Children.Add(new TextBlock { Text = name, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis });
            System.Windows.Automation.AutomationProperties.SetName(line, $"{name} balance {text}");
            section.Children.Add(line);
        }
        UsageRows.Children.Add(section);
    }
}
