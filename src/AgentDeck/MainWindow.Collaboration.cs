using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;

namespace AgentDeck;

public partial class MainWindow
{
    // The local team key also carries the owner id. Only the creating PC binds a
    // local agent. Neither its configuration nor a remote execution grant travels.
    private const string RoomPrefix = "cloud:private:";
    private static bool IsRoom(string? key) => key?.StartsWith(RoomPrefix, StringComparison.Ordinal) == true;
    private static bool RoomAccountMatches(string key) => !IsRoom(key) ||
        (Cloud.Session is { } account && key.Split(':') is [_, _, _, var viewer, _] && viewer == account.UserId);
    private static bool Hosting(Project chat) => Cloud.Session is { } account && chat.Agents is [_]
        && chat.Team?.StartsWith(RoomPrefix + account.UserId + ":", StringComparison.Ordinal) == true;
    internal static bool AgentRequest(string text) => Regex.IsMatch(text, @"^@agent(?=$|[\s,:])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // A request from a guest still posts only text. A host must review it and submit a separate turn.
    internal static bool SharedPostOnly(string team, bool host, string prompt) =>
        (IsRoom(team) && !host) || (prompt.StartsWith('@') && !AgentRequest(prompt));

    private bool HandleSharedMessage(ref string prompt)
    {
        if (project is not { Team: { } team } chat || !IsCloud(team)) return false;
        if (chat.Hidden || Cloud.Session is not { } account || !RoomAccountMatches(team))
        {
            ComposerStatus.Text = chat.Hidden ? "Unhide the room before posting." : "Sign in with the account that joined this room to post here.";
            return true;
        }
        bool request = AgentRequest(prompt);
        if (SharedPostOnly(team, Hosting(chat), prompt))
        {
            if (draft.Count != 0)
            {
                ComposerStatus.Text = "Room messages are text only. Remove the attachments first.";
                return true;
            }
            AddEntry(new Entry("You", prompt, [], Sender: account.Login));
            Prompt.Clear();
            ComposerStatus.Text = request ? "The host can review your request before running it." : "Room message · no agent run";
            return true;
        }
        if (IsRoom(team) && chat.Agents is [var id] && ActiveAgent?.Id != id)
        {
            ComposerStatus.Text = "Reopen the room with its original host agent before asking it to run.";
            return true;
        }
        if (!request) return false;
        prompt = prompt[6..].TrimStart(' ', '\n', '\r', '\t', ',', ':');
        if (prompt.Length != 0) return false;
        ComposerStatus.Text = "Add a request after @agent.";
        return true;
    }

    private bool CanReviewSharedRequest(Entry entry) => project is { Hidden: false } room && Hosting(room)
        && entry.Origin != machine && entry.Author == "You" && AgentRequest(entry.Text);

    private void ReviewSharedRequest(Entry entry)
    {
        if (!CanReviewSharedRequest(entry) || !entries.Contains(entry)) return;
        if (Prompt.Text.Length != 0 || draft.Count > 0 || activeRun is not null)
        {
            ComposerStatus.Text = "Finish your current draft or run before reviewing a request.";
            return;
        }
        Prompt.Text = entry.Text;
        Prompt.CaretIndex = Prompt.Text.Length;
        Prompt.Focus();
        ComposerStatus.Text = $"Review @{entry.Sender}’s request. Sending runs your agent and shares the reply with everyone in this room.";
    }

    private async void InviteFriend(object sender, RoutedEventArgs e)
    {
        if (!await EnsureSignedInAsync() || Cloud.Session is not { } account) return;
        var host = ActiveAgent is { Id: not "model", Archived: false } named ? named : null;
        var current = project is { Hidden: false } selected && Hosting(selected) ? selected : null;
        var body = new StackPanel { Margin = new Thickness(22) };
        var login = new TextBox { MaxLength = 40, Margin = new Thickness(0, 6, 0, 6) };
        System.Windows.Automation.AutomationProperties.SetName(login, "Friend’s GitHub username");
        var invite = Quiet(current is null ? "Create private room and invite" : "Invite to this room");
        var status = Muted("");
        var rooms = new StackPanel();
        body.Children.Add(Muted($"Signed in as @{account.Login}. Your friend must sign in to AgentDeck once with GitHub."));
        body.Children.Add(Muted(current is not null ? $"Everyone invited to {current.Name} sees its entire history and future replies."
            : host is null ? "Choose a named agent to start a private room. You can open invitations below."
            : $"Start an empty room with {host.Name}. Your existing conversation, files and agent profile stay private. All new room messages and replies are shared."));
        body.Children.Add(new TextBlock { Text = "Friend’s GitHub username", Margin = new Thickness(0, 12, 0, 0) });
        body.Children.Add(login);
        body.Children.Add(invite);
        body.Children.Add(status);
        body.Children.Add(new TextBlock { Text = "Your private rooms and invitations", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 16, 0, 6) });
        body.Children.Add(Muted("Everyone sees @name messages. Use @agent for the host to review a request. Only the host can run the agent."));
        body.Children.Add(rooms);
        var dialog = Dialog("Invite a friend", body, 520);
        using var timeout = new CancellationTokenSource();
        dialog.Closed += (_, _) => timeout.Cancel();
        var ct = timeout.Token;

        Project RegisterRoom(string id, string owner, string name, string? agentId = null)
        {
            var team = RoomPrefix + owner + ":" + account.UserId + ":" + id;
            if (projects.FirstOrDefault(p => p.Team == team) is { } existing) return existing;
            var chat = new Project(Guid.NewGuid().ToString("N"), name, null, "Private room · @name for people · @agent for host review",
                Agents: agentId is null ? null : [agentId], Team: team);
            projects.Insert(0, chat);
            store.Save("projects", projects);
            RefreshSidebar();
            return chat;
        }

        void OpenRoom(Project chat)
        {
            if (chat.Hidden || chat.Archived) { status.Text = "Restore this room before opening it."; return; }
            ProjectsList.SelectedItem = chat;
            dialog.Close();
        }

        invite.IsEnabled = current is not null || host is not null;
        invite.Click += async (_, _) =>
        {
            var handle = login.Text.Trim().TrimStart('@');
            if (!Regex.IsMatch(handle, @"^[a-zA-Z0-9-]{1,39}$")) { status.Text = "Enter a GitHub username."; return; }
            invite.IsEnabled = false;
            try
            {
                var people = await Cloud.GetAsync($"rest/v1/profiles?github_login=ilike.{Cloud.Id(handle)}&select=id,github_login&limit=2", ct) as JsonArray;
                if (people is not { Count: 1 } || people[0]?["id"]?.ToString() is not { } friend || friend == account.UserId)
                { status.Text = "Choose another AgentDeck user. Ask them to sign in with GitHub first."; return; }
                if (current is null)
                {
                    var name = Shorten($"{host!.Name} · @{account.Login} + @{people[0]!["github_login"]}", 120);
                    var payload = new { kind = "project", name, @public = false };
                    var made = await Cloud.SendAsync(HttpMethod.Post, "rest/v1/spaces", payload, ct, "return=representation") as JsonArray;
                    if (made?[0]?["id"]?.ToString() is not { } id) throw new InvalidOperationException("Could not create a private room.");
                    current = RegisterRoom(id, account.UserId, name, host!.Id);
                    invite.Content = "Invite to this room";
                }
                var roomId = SpaceId(current.Team!);
                await Cloud.SendAsync(HttpMethod.Post, "rest/v1/space_members", new { space_id = roomId, user_id = friend }, ct, "resolution=ignore-duplicates,return=minimal");
                OpenRoom(current);
                ComposerStatus.Text = $"Invited @{handle}. They can open this room from Invite in AgentDeck.";
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or OperationCanceledException or JsonException)
            { status.Text = ShortError(ex); }
            finally { invite.IsEnabled = true; }
        };
        dialog.Loaded += async (_, _) =>
        {
            try
            {
                // RLS returns only rooms this account owns or has been added to.
                var available = await Cloud.GetAsync("rest/v1/spaces?public=eq.false&kind=eq.project&select=id,owner,name,profiles!spaces_owner_fkey(github_login)&order=created_at.desc&limit=100", ct) as JsonArray;
                foreach (var room in available?.OfType<JsonObject>() ?? [])
                {
                    var id = room["id"]!.ToString();
                    var owner = room["owner"]!.ToString();
                    var name = room["name"]!.ToString();
                    var open = Quiet($"Open {name} · host @{room["profiles"]?["github_login"]}");
                    open.Click += (_, _) => OpenRoom(RegisterRoom(id, owner, name));
                    rooms.Children.Add(open);
                }
                if (rooms.Children.Count == 0) rooms.Children.Add(Muted("No private rooms yet."));
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or OperationCanceledException or JsonException)
            { rooms.Children.Add(Muted(ShortError(ex))); }
        };
        dialog.ShowDialog();
    }
}
