using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

// Usage button and panel: plan limits and 7-day amounts for Claude, Codex and local models side by side.
public partial class MainWindow
{
    private (string Plan, LimitWindow[] Windows, DateTimeOffset At)? codexUsage;
    private int? localModelCount;
    private bool claudeLimitsLoaded;
    private DateTimeOffset claudeLimitsTried, claudeLimitsRead;

    // Live Claude plan usage, at most once a minute: startup, after each run, the Refresh button and opening the limits window.
    private async Task RefreshClaudeLimitsAsync(bool force = false)
    {
        if (settings.ClaudePaused || !force && DateTimeOffset.Now - claudeLimitsTried < TimeSpan.FromMinutes(1)) return;
        claudeLimitsTried = DateTimeOffset.Now;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        if (!await ClaudeClient.ReadPlanUsageAsync(timeout.Token) || closed) return;
        claudeLimitsRead = DateTimeOffset.Now;
        RenderUsage();
    }

    private void ToggleUsage(object sender, RoutedEventArgs e)
    {
        CompactMailToggle.IsChecked = store.Load("compact-gmail", true);
        RenderUsage();
        // The composer ring opens the same limits window (5-hour and weekly bars) above itself; the header button drops it below.
        var ring = sender == UsageRing;
        UsagePopup.PlacementTarget = ring ? UsageRing : UsageButton;
        UsagePopup.Placement = ring ? System.Windows.Controls.Primitives.PlacementMode.Top : System.Windows.Controls.Primitives.PlacementMode.Bottom;
        UsagePopup.HorizontalOffset = ring ? -350 : -260;
        UsagePopup.VerticalOffset = ring ? -6 : 6;
        UsagePopup.IsOpen = !UsagePopup.IsOpen;
        if (UsagePopup.IsOpen) { _ = RefreshClaudeLimitsAsync(); _ = RefreshBalancesAsync(); }
        if (UsagePopup.IsOpen)
            Dispatcher.BeginInvoke(() => UsageRefresh.Focus(), System.Windows.Threading.DispatcherPriority.Input);
    }

    private void DismissUsageOnOutsideClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (UsagePopup.IsOpen && !UsageButton.IsMouseOver && !UsageRing.IsMouseOver && !UsagePopup.Child.IsMouseOver)
            UsagePopup.IsOpen = false;
    }

    private void UsageSettings(object sender, RoutedEventArgs e)
    {
        UsagePopup.IsOpen = false;
        EditSettings("Providers");
    }

    private void DismissUsageOnDeactivate(object? sender, EventArgs e) => UsagePopup.IsOpen = false;

    private void UsageKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Escape) return;
        UsagePopup.IsOpen = false;
        (UsagePopup.PlacementTarget as UIElement ?? UsageButton).Focus();
        e.Handled = true;
    }

    private void SaveUsagePreference(object sender, RoutedEventArgs e)
    {
        SaveSetting(sender == UsageAllowPaidApi
            ? settings with { AllowPaidApiAuto = UsageAllowPaidApi.IsChecked == true }
            : settings with { PreferSubscriptions = UsagePreferSubscriptions.IsChecked == true });
        RenderUsagePreferences();
    }

    private void RenderUsagePreferences()
    {
        UsagePreferSubscriptions.IsChecked = settings.PreferSubscriptions;
        UsageAllowPaidApi.IsChecked = settings.AllowPaidApiAuto;
        var active = UsagePreference.Apply(settings, LocalOnly, DarkRental);
        var plans = settings.PreferSubscriptions && !active.PreferSubscriptions
            ? "This chat or mode overrides the plan preference. " : "Plan limits still apply. ";
        UsagePreferenceNote.Text = plans + (active.AllowPaidApiAuto
            ? "Auto can spend API credits. "
            : "Auto skips paid API models. ") + "Explicit picks, CLI accounts and connected services can still incur charges.";
    }

    private void RenderUsage()
    {
        if (!claudeLimitsLoaded)
        {
            claudeLimitsLoaded = true;
            foreach (var (key, value) in store.Load<Dictionary<string, LimitWindow>>("claude-limits", []))
                ClaudeClient.Limits.TryAdd(key, value);
        }
        else if (!ClaudeClient.Limits.IsEmpty)
            store.Save("claude-limits", ClaudeClient.Limits.ToDictionary(x => x.Key, x => x.Value));

        // Windows whose reset time has passed are over: they no longer count, whatever they last said.
        var codexWindows = (codexUsage?.Windows ?? []).Where(Current).ToArray();
        var claudeWindows = ClaudeClient.Limits.Values.Where(Current).OrderBy(x => x.Label).ToArray();
        var codexMax = codexWindows.Max(x => x.UsedPercent);
        UpdateRing(new[] { codexMax, claudeWindows.Max(x => x.UsedPercent) }.Max());
        UsageButton.Content = codexMax is double m ? $"Usage · Codex {m:0}%" : "Usage";

        RenderUsagePreferences();
        UsageRows.Children.Clear();
        AddSection(Agent.Claude, settings.ClaudePaused ? "Claude · Paused" : "Claude", claudeWindows,
            "No limit data yet. AgentDeck reads Claude's 5-hour and weekly limits with your Claude Code sign-in.");
        AddSection(Agent.Codex, codexUsage is { } c ? $"Codex · {System.Globalization.CultureInfo.CurrentCulture.TextInfo.ToTitleCase(c.Plan)}" : "Codex", codexWindows,
            settings.CodexPaused ? "Codex is paused in Settings." : "No limit data yet. Select Refresh to read the ChatGPT plan limits.");
        AddSection(Agent.Ollama, localModelCount is int n ? $"Local models · {n} installed" : "Local models", [],
            "No plan limit. Local models run on this PC.", placeholder: false);
        AddBalanceSection();
        UsageUpdated.Text = string.Join(" · ", new[] { claudeLimitsRead == default ? null : $"Claude read {claudeLimitsRead:t}",
            codexUsage is { } u ? $"Codex read {u.At:t}" : null }.Where(x => x is not null).DefaultIfEmpty("Limits not read yet"));
    }

    private void AddSection(Agent agent, string title, LimitWindow[] windows, string empty, bool placeholder = true)
    {
        var muted = (Brush)FindResource("Muted");
        var section = new StackPanel { Margin = new Thickness(0, UsageRows.Children.Count == 0 ? 0 : 20, 0, 0) };
        var cutoff = DateTimeOffset.Now.AddDays(-7);
        var recent = usage.Where(x => x.Agent == agent && x.At >= cutoff).ToArray();
        var counted = recent.Where(x => x.Input.HasValue && x.Output.HasValue).ToArray();
        var amounts = $"{recent.Length} {(recent.Length == 1 ? "request" : "requests")}" + (counted.Length == 0 ? "" :
            $" · {Compact(counted.Sum(x => (long)x.Input!.Value))} in / {Compact(counted.Sum(x => (long)x.Output!.Value))} out");

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var right = new TextBlock { Text = amounts, Foreground = muted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(right, Dock.Right);
        header.Children.Add(right);
        header.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        section.Children.Add(header);

        if (windows.Length == 0)
            section.Children.Add(new TextBlock { Text = placeholder ? $"Placeholder: {empty}" : empty, Foreground = muted, FontSize = 12,
                TextWrapping = TextWrapping.Wrap, LineHeight = 18 });
        foreach (var window in windows)
            section.Children.Add(LimitRow(window, muted));
        UsageRows.Children.Add(section);
    }

    private FrameworkElement LimitRow(LimitWindow window, Brush muted)
    {
        var row = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        var line = new DockPanel();
        var detail = string.Join("  ", new[]
        {
            window.ResetsAt is { } at ? "Resets " + ResetText(at) : null,
            window.UsedPercent is double p ? $"{p:0}%" : window.Status,
        }.Where(x => !string.IsNullOrEmpty(x)));
        var right = new TextBlock { Text = detail, Foreground = muted, FontSize = 12 };
        DockPanel.SetDock(right, Dock.Right);
        line.Children.Add(right);
        line.Children.Add(new TextBlock { Text = window.Label, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 12, 0) });
        row.Children.Add(line);

        // Track and fill share one Grid; star widths split it by percent without measuring.
        var used = Math.Clamp(window.UsedPercent ?? 0, 0, 100);
        var bar = new Grid { Height = 4, Margin = new Thickness(0, 6, 0, 0) };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(used, 0.0001), GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(100 - used, 0.0001), GridUnitType.Star) });
        var track = new Border { Background = (Brush)FindResource("Control"), CornerRadius = new CornerRadius(2) };
        Grid.SetColumnSpan(track, 2);
        bar.Children.Add(track);
        bar.Children.Add(new Border { Background = used >= 90 ? (Brush)FindResource("Bad") : (Brush)FindResource("Mint"), CornerRadius = new CornerRadius(2),
            Visibility = window.UsedPercent is null ? Visibility.Collapsed : Visibility.Visible });
        row.Children.Add(bar);
        System.Windows.Automation.AutomationProperties.SetName(row, $"{window.Label}, {detail}");
        return row;
    }

    private static string ResetText(DateTimeOffset at)
    {
        var local = at.ToLocalTime();
        return local.Date == DateTime.Today ? $"at {local:h:mm tt}" : $"{local:ddd h:mm tt}";
    }

    private static string Compact(long value) => value switch
    {
        >= 1_000_000 => $"{value / 1_000_000d:0.#}M",
        >= 1_000 => $"{value / 1_000d:0.#}K",
        _ => value.ToString("N0"),
    };
}
