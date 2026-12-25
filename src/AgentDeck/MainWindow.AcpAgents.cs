using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

// Agents the person added themselves: any program that speaks the Agent Client Protocol. Nothing here starts one by itself. It runs when it is added, and when the person picks it.
public partial class MainWindow
{
    private const string AddedAgentsKey = "acp-agents";

    /// <summary>Start commands read on each program's own help page, as examples to copy.</summary>
    private const string AgentCommands = "opencode acp\ngoose acp\nqwen --acp\nkimi acp\ngemini --acp\nagy acp\ncopilot --acp --stdio\ngrok agent stdio";

    private AcpAgent[] AddedAgents() => store.Load<AcpAgent[]?>(AddedAgentsKey, null) ?? [];
    private AcpAgent? AddedAgent(string? pick) => AcpClient.IsPick(pick) ? AddedAgents().FirstOrDefault(a => AcpClient.Prefix + a.Name == pick) : null;

    private string? AddedAgentBlocker(string pick) => AddedAgent(pick) is not { } agent ? $"You removed {pick[AcpClient.Prefix.Length..]} from AgentDeck. Pick another agent."
        : File.Exists(agent.Command) ? null : $"{agent.Name} is not where it was when you added it. Remove it in Settings, Providers and add it again.";

    /// <summary>Routes this message to an added agent. In Ask and Plan mode it asks through the cards of whichever session is running then.</summary>
    private (Agent Agent, LocalModel? Model) PickAddedAgent(string pick)
    {
        if (AddedAgentBlocker(pick) is { } why) throw new InvalidOperationException(why);
        AcpClient.Picked.Value = new(AddedAgent(pick)!, () => NativeRunFor(Agent.Acp, "", null, WorkspaceSession.Current.Value!));
        return (Agent.Acp, null);
    }

    /// <summary>A typed start command as the program and its arguments. Double quotes keep words together and nothing else is special. Empty when a quote is left open.</summary>
    internal static string[] CommandWords(string line)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        bool quoted = false, any = false;
        foreach (var c in line)
        {
            if (c == '"') { quoted = !quoted; any = true; }
            else if (quoted || !char.IsWhiteSpace(c)) { word.Append(c); any = true; }
            else if (any) { words.Add(word.ToString()); word.Clear(); any = false; }
        }
        if (any) words.Add(word.ToString());
        return quoted ? [] : [.. words];
    }

    /// <summary>Adds an agent after it started once and said hello. Null when it was added, else why not.</summary>
    internal async Task<string?> AddAgentAsync(string name, string line, CancellationToken ct)
    {
        name = name.Trim();
        if (name.Length is < 2 or > 40 || name.Contains('·') || name.Any(char.IsControl)) return "Give it a name of 2 to 40 characters.";
        if (AddedAgents().Any(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) return $"You already added {name}. Remove it first, or pick another name.";
        if (Thinker.Parse(name) is not null || RoutingIntent.Resolve(name, [.. Thinkers, .. ExtraThinkers, .. agentProfiles.Select(a => a.Name)]) is not null) return $"AgentDeck already has an agent called {name}. Pick another name.";
        if (CommandWords(line) is not [{ Length: > 0 } program, .. var args]) return "Type the command that starts it, for example: opencode acp";
        if (ToolPath.Resolve(program) is not { } file) return $"AgentDeck did not find {program} on this PC. Install it first, or type the full path of its .exe or .cmd file.";
        if (!ToolPath.Carries(file, args)) return "Windows starts this program through a script that reads some characters as something else. Use a command without quotes and without & | < > ^ % ! ( )";
        if (GoingDark.Turn.Dark(settings.GoingDark)) return "Going Dark is on, and this program may go online when it starts. Turn Going Dark off first.";
        var agent = new AcpAgent(Guid.NewGuid().ToString("N")[..12], name, file, args);
        try { await AcpClient.CheckAsync(agent, ct); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { return ex.Message; }
        catch (System.ComponentModel.Win32Exception) { return $"Windows could not start {file}."; }
        store.Save(AddedAgentsKey, AddedAgents().Append(agent).ToArray());
        RefreshAgents(); RefreshChips();
        return null;
    }

    /// <summary>Null when it was removed, else why not.</summary>
    private string? RemoveAddedAgent(string id)
    {
        if (AcpClient.Running(id)) return "It is working now. Stop it first, then remove it.";
        store.Save(AddedAgentsKey, AddedAgents().Where(a => a.Id != id).ToArray());
        RefreshAgents(); RefreshChips(); // a chat that had it picked goes back to Smart routing
        return null;
    }

    /// <summary>The added agents on the Providers page, and the form to add one.</summary>
    private UIElement[] AddedAgentRows()
    {
        TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Res("Muted"), FontSize = 12, LineHeight = 18, Margin = new Thickness(0, 0, 0, 8) };
        var rows = new StackPanel();
        var result = Note("");
        void Paint()
        {
            rows.Children.Clear();
            foreach (var agent in AddedAgents())
            {
                var remove = new Button { Content = "Remove", Style = (Style)FindResource("QuietButton") };
                AutomationProperties.SetName(remove, $"Remove {agent.Name}");
                var refused = Note("");
                remove.Click += (_, _) => { if (RemoveAddedAgent(agent.Id) is { } why) refused.Text = why; else Paint(); };
                var row = StatusRow(agent.Name, File.Exists(agent.Command) ? StatusPill.Make(ConnState.Connected, "Added", agent.Name) : StatusPill.Make(ConnState.Failed, "Not found", agent.Name), remove);
                row.Children.Insert(1, Note("Starts " + AcpCopy.Line(agent.Command, agent.Args)));
                row.Children.Insert(2, refused);
                rows.Children.Add(row);
            }
        }
        Paint();

        var name = new TextBox { Tag = "Name, e.g. OpenCode", MaxLength = 40, Margin = new Thickness(0, 4, 0, 8) };
        AutomationProperties.SetName(name, "Agent name");
        var command = new TextBox { Tag = "e.g. opencode acp", Margin = new Thickness(0, 4, 0, 4) };
        AutomationProperties.SetName(command, "Start command");
        var found = Note("");
        command.TextChanged += (_, _) => found.Text = CommandWords(command.Text) is not [{ Length: > 0 } program, .. var args] ? ""
            : ToolPath.Resolve(program) is { } file ? "Starts " + AcpCopy.Line(file, args) : $"{program} is not on this PC yet.";
        var examples = new TextBox { Text = AgentCommands, IsReadOnly = true, AcceptsReturn = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Foreground = Res("Text"),
            FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, Margin = new Thickness(0, 0, 0, 8) };
        AutomationProperties.SetName(examples, "Commands to copy");
        var add = new Button { Content = "Add", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) };
        add.Click += async (_, _) =>
        {
            add.IsEnabled = false;
            result.Text = "Starting it once to see if it answers…";
            var why = await AddAgentAsync(name.Text, command.Text, CancellationToken.None);
            add.IsEnabled = true;
            result.Text = why ?? $"{name.Text.Trim()} is added. Pick it under the chat, in Other agents.";
            if (why is not null) return;
            name.Clear(); command.Clear();
            Paint();
        };
        return [rows, Fold("Add another agent", "OpenCode, goose, Qwen Code, Kimi Code, Copilot and others", "",
            Note("It must speak the Agent Client Protocol (ACP). Install it and sign in there first. Do not type a key here."),
            new TextBlock { Text = "Name" }, name, new TextBlock { Text = "Command that starts it" }, command, found,
            Note("Commands from each program's own help page, to copy:"), examples,
            new TextBlock { Text = AcpClient.Honest, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) }, add, result)];
    }
}
