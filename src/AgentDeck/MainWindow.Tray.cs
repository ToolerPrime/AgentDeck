using System.Windows;
using System.Windows.Controls;

namespace AgentDeck;

/// <summary>
/// The X can keep AgentDeck running in the notification area instead of quitting, so routines, running tasks and Jarvis carry on with no
/// window. The choice ("close-behavior": ask, tray or quit) is asked once and changed in Settings, Look and sound.
/// </summary>
public partial class MainWindow
{
    private System.Windows.Forms.NotifyIcon? tray;
    private bool quitting; // the person chose to quit, so the close is not asked about again

    /// <summary>True when the X was answered by hiding to the tray or by cancelling: the window must not close.</summary>
    private bool KeepRunningOnClose()
    {
        if (quitting || unloadedOnExit || Application.Current is not App { IsTestHost: false }) return false;
        var choice = store.Load("close-behavior", "ask");
        if (choice == "ask") choice = AskCloseBehavior();
        if (choice == "tray") { HideToTray(); return true; }
        if (choice != "quit") return true; // the question was dismissed: stay open
        quitting = true;
        return false;
    }

    private string AskCloseBehavior()
    {
        var body = new StackPanel { Margin = new Thickness(22) };
        body.Children.Add(new TextBlock { Text = "Close AgentDeck, or keep it running?", FontSize = 17, FontWeight = FontWeights.SemiBold });
        body.Children.Add(Muted("Keep running hides the window in the notification area by the clock. Routines, running tasks and Jarvis carry on, and loaded models stay in memory. Quit stops everything and unloads every local model in Ollama and LM Studio, also ones another program is using."));
        var remember = new CheckBox { Content = "Do this every time (change it in Settings, Look and sound)", Margin = new Thickness(0, 10, 0, 0) };
        var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        var dialog = Dialog("Close AgentDeck", body, 520);
        var choice = "";
        foreach (var (label, pick) in new[] { ("Keep running in the tray", "tray"), ("Quit", "quit"), ("Cancel", "") })
        {
            var button = Quiet(label); button.Click += (_, _) => { choice = pick; dialog.Close(); }; buttons.Children.Add(button);
        }
        body.Children.Add(buttons); body.Children.Add(remember);
        dialog.ShowDialog();
        if (choice.Length > 0 && remember.IsChecked == true) store.Save("close-behavior", choice);
        return choice;
    }

    private void HideToTray()
    {
        if (tray is null)
        {
            var menu = new System.Windows.Forms.ContextMenuStrip();
            menu.Items.Add("Open AgentDeck", null, (_, _) => RestoreFromTray());
            menu.Items.Add("Quit AgentDeck", null, (_, _) => { quitting = true; RestoreFromTray(); Close(); }); // shown again so a running task's "close again" notice is seen
            tray = new System.Windows.Forms.NotifyIcon { Text = "AgentDeck (running)", ContextMenuStrip = menu,
                Icon = Environment.ProcessPath is { } exe ? System.Drawing.Icon.ExtractAssociatedIcon(exe) : System.Drawing.SystemIcons.Application };
            tray.MouseClick += (_, e) => { if (e.Button == System.Windows.Forms.MouseButtons.Left) RestoreFromTray(); };
            Closed += (_, _) => { tray?.Dispose(); tray = null; }; // a tray icon left behind lingers until the mouse passes over it
        }
        tray.Visible = true;
        Hide();
    }

    /// <summary>Brings the window back: from the tray icon, or when AgentDeck is started again while it is hidden.</summary>
    internal void RestoreFromTray()
    {
        if (tray is not null) tray.Visible = false;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>The Settings control for what the X does.</summary>
    private ComboBox CloseBehaviorPick()
    {
        var labels = new[] { ("ask", "Ask me each time"), ("tray", "Keep running in the tray"), ("quit", "Quit AgentDeck") };
        var pick = new ComboBox { ItemsSource = labels.Select(l => l.Item2).ToArray(), Style = (Style)FindResource("DeckComboBox"), Margin = new Thickness(0, 4, 0, 8),
            SelectedIndex = Math.Max(0, Array.FindIndex(labels, l => l.Item1 == store.Load("close-behavior", "ask"))) };
        System.Windows.Automation.AutomationProperties.SetName(pick, "When I close the window");
        pick.SelectionChanged += (_, _) => { if (pick.SelectedIndex >= 0) store.Save("close-behavior", labels[pick.SelectedIndex].Item1); };
        return pick;
    }
}
