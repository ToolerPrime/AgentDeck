using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace AgentDeck;

internal sealed record BorrowGrant(string RequestId, string Login, string ProtectedKey);
internal sealed record DeviceChoice(string Id, string Name);
internal sealed record DeviceListing(bool Public = false, string Name = "", bool Saved = false);

// Accounts and sharing: shared chats and agents, the public device list, borrow requests the owner approves, rented GPUs,
// and the compute side of smart routing (a local model too big for this PC moves to a device that can run it, or asks).
public partial class MainWindow
{
    private DispatcherTimer? cloudTimer;
    private bool cloudPolling;
    private readonly HashSet<string> pushing = [], pushAgain = [];
    private int cloudTicks;
    private string lastCloudError = "", lastPushError = "";
    private readonly Dictionary<string, string> cloudSeen = [];
    private readonly Dictionary<string, Dictionary<string, string>> cloudSent = []; // per space: entry id to the hash of the text already sent
    private readonly HashSet<string> askedBorrow = [];
    private bool askingBorrow;
    private Dictionary<string, string> devicePrefs = [];

    private static string Shorten(string text, int max) => text.Length > max ? text[..max] : text;
    private static bool IsCloud(string? team) => team?.StartsWith("cloud:", StringComparison.Ordinal) == true;
    private static string SpaceId(string team) => team[(team.LastIndexOf(':') + 1)..];
    // Kept across restarts, so a fresh start does not send the whole history again. string.GetHashCode differs in every process.
    private Dictionary<string, string> SentIn(string space) => cloudSent.TryGetValue(space, out var sent) ? sent : cloudSent[space] = store.Load($"cloud-sent:{space}", new Dictionary<string, string>());
    private static string SentHash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    private List<BorrowGrant> BorrowGrants() => store.Load<List<BorrowGrant>>("borrow-grants", []);
    private List<RentedGpu> Rentals() => store.Load<List<RentedGpu>>("gpu-rentals", []);
    private DateTimeOffset lastActive = DateTimeOffset.Now;
    private DispatcherTimer? idleGpuClock;
    private bool stoppingIdle;

    private void InitCloud()
    {
        Cloud.Load(store);
        devicePrefs = store.Load("compute-prefer", new Dictionary<string, string>());
        cloudTimer = new DispatcherTimer(TimeSpan.FromSeconds(4), DispatcherPriority.Background, async (_, _) => await PollCloudAsync(), Dispatcher);
        PreviewKeyDown += (_, _) => lastActive = DateTimeOffset.Now; // typing a message or a command counts as use
        idleGpuClock = new DispatcherTimer(TimeSpan.FromMinutes(1), DispatcherPriority.Background, async (_, _) => await StopIdleRentalsAsync(), Dispatcher);
    }

    // A rented GPU bills by the hour, so it is stopped once nothing has been typed and no chat, routine or worker has run for the idle limit.
    private async Task StopIdleRentalsAsync()
    {
        if (gpuJobs.Count > 0 || routineRunning || preparing || live.Count > 0 || teamWorkerBusy || objectivesRunning > 0) { lastActive = DateTimeOffset.Now; return; }
        var limit = store.Load("gpu-idle-minutes", 15);
        if (stoppingIdle || limit <= 0 || DateTimeOffset.Now - lastActive < TimeSpan.FromMinutes(limit) || Rentals() is not { Count: > 0 } rentals) return;
        stoppingIdle = true;
        try
        {
            foreach (var rental in rentals)
                try { await StopRentalAsync(rental); Notify(NotifyEvent.Notification, $"Stopped the rented {rental.Gpu} after {limit} idle minutes. Billing has ended."); }
                catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or OperationCanceledException or System.Security.Cryptography.CryptographicException)
                { Log($"Could not stop the idle {rental.Gpu}: {ShortError(ex)} Stop it on the {rental.Provider} website so billing ends."); }
        }
        finally { stoppingIdle = false; lastActive = DateTimeOffset.Now; } // a failed stop is retried after another idle period, not every minute
    }

    // "Run local models on": per project first, then the account-wide choice. An offline device does not hide every model.
    private string PreferredDevice() => project is { } p && devicePrefs.TryGetValue(p.Id, out var mine) ? mine : devicePrefs.GetValueOrDefault("", "");
    private bool OnPreferredDevice(LocalModel model) => PreferredDevice() is not { Length: > 0 } device || model.Source == device || device != "local" && !computeNodes.Any(n => n.On && n.Id == device);
    private void PreferDevice(string scope, string device)
    {
        if (device.Length == 0) devicePrefs.Remove(scope); else devicePrefs[scope] = device;
        store.Save("compute-prefer", devicePrefs); RefreshOverview();
    }
    private DeviceChoice[] DeviceChoices() =>
        [new("", "Automatic (smart routing picks)"), new("local", "This computer"), .. computeNodes.Where(n => n.On).Select(n => new DeviceChoice(n.Id, n.Name))];

    private Window Dialog(string title, UIElement content, double width = 620) => new()
    {
        Owner = LiveOwner(this), Title = title, Width = width, MaxHeight = 760, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
        Background = (Brush)FindResource("Canvas"), Foreground = (Brush)FindResource("Text"),
        Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
    };
    private TextBlock Muted(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("Muted"), FontSize = 12, Margin = new Thickness(0, 4, 0, 8) };
    private Button Quiet(string text) => new() { Content = text, Style = (Style)FindResource("QuietButton"), Margin = new Thickness(0, 4, 8, 4), HorizontalAlignment = HorizontalAlignment.Left };

    private async Task<bool> EnsureSignedInAsync()
    {
        if (Cloud.Session is not null) return true;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            if (GitAccounts.Count == 0) foreach (var imported in await GitHubSync.Import(timeout.Token)) if (!GitDisconnected.Contains(imported.Login, StringComparer.OrdinalIgnoreCase)) SaveGitAccount(imported);
            var account = GitAccounts.FirstOrDefault() ?? throw new InvalidOperationException("Connect GitHub first: Settings > GitHub, or run gh auth login.");
            var session = await Cloud.SignInAsync(Connectors.Unprotect(account.Secret), timeout.Token);
            ComposerStatus.Text = "Signed in to AgentDeck as " + session.Login + ".";
            if (store.Load("apps-owner", "") != session.UserId) DropAppsServer();
            _ = RefreshAppsAsync();
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or OperationCanceledException or JsonException or System.Security.Cryptography.CryptographicException)
        { ComposerStatus.Text = "Sign-in: " + ShortError(ex); return false; }
    }

    // The apps server's device key belongs to the account that made it, so it goes when that account signs out.
    private void DropAppsServer()
    {
        if (!Connectors.Personal) Connectors.Connected.Clear();
        connectors = connectors.Where(c => c.Id != Connectors.AppsId).ToList();
        store.Save("connectors", connectors);
        Connectors.Apply(Connectors.ForAgents(connectors));
        RefreshOverview();
    }

    private async Task PollCloudAsync()
    {
        if (cloudPolling || Cloud.Session is null) return;
        cloudPolling = true;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            if (project is { Hidden: false, Team: { } team } current && IsCloud(team) && RoomAccountMatches(team) && activeRun is null)
            {
                await PullSpaceAsync(current, timeout.Token);
                if (project?.Id == current.Id && !project.Hidden) PushSpace(team, entries); // also retries what failed to send
            }
            if (cloudTicks++ % 4 == 0) await PollBorrowsAsync(timeout.Token);
            if (cloudTicks % 15 == 1) await PublishDeviceAsync(timeout.Token);
            lastCloudError = "";
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or OperationCanceledException or JsonException)
        {
            if (ShortError(ex) is var error && error != lastCloudError) Log("AgentDeck account: " + (lastCloudError = error));
        }
        finally { cloudPolling = false; }
    }

    // Pages by (time, id): one upload stamps all its rows with the same time, so time alone would skip the rest of a batch cut by the page limit.
    internal static string PullFilter(string cursor)
    {
        var cut = cursor.IndexOf('|');
        if (cut < 0) return "at=gt." + Cloud.Id(cursor);
        static string Quote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        var at = Quote(cursor[..cut]);
        return "or=" + Cloud.Id($"(at.gt.{at},and(at.eq.{at},id.gt.{Quote(cursor[(cut + 1)..])}))");
    }

    // Shared chats: each message is one row; edits (a streamed reply growing) re-send the row and the server moves its time forward.
    private async Task PullSpaceAsync(Project shared, CancellationToken ct)
    {
        var space = SpaceId(shared.Team!);
        var since = cloudSeen.GetValueOrDefault(space) ?? store.Load($"cloud-seen:{space}", "1970-01-01T00:00:00Z"); // kept across restarts: a fresh start must not pull the whole room back over a compacted chat
        var rows = await Cloud.GetAsync($"rest/v1/messages?space_id=eq.{Cloud.Id(space)}&{PullFilter(since)}&order=at.asc,id.asc&limit=500&select=id,author,entry,at,profiles!messages_author_fkey(github_login)", ct) as JsonArray ?? new JsonArray();
        if (rows.Count == 0) return;
        if (project?.Id != shared.Id || project.Hidden || activeRun is not null) return;
        var incoming = new List<Entry>();
        foreach (var row in rows.OfType<JsonObject>())
        {
            Entry? entry;
            try { entry = row["entry"]?.Deserialize<Entry>(); }
            catch (JsonException) { continue; }
            if (entry is not { Text: not null, Author: not null } || row["id"]?.ToString() is not { } id ||
                row["author"]?.ToString() is not { } author) continue;
            if (entry.Origin == machine && author == Cloud.Session?.UserId)
            {
                SentIn(space).TryAdd(id, SentHash(entry.Text));
                continue;
            }
            var login = row["profiles"]?["github_login"]?.ToString() ?? "member";
            // Only trust server-owned identity and row ids. No local file paths or
            // agent metadata from a guest, even if a custom client supplies them.
            var guest = IsRoom(shared.Team) && !shared.Team!.StartsWith(RoomPrefix + author + ":", StringComparison.Ordinal);
            var person = guest || entry.Author == "You";
            incoming.Add(new Entry(person ? "You" : entry.Author, entry.Text, [], entry.At, Id: id,
                Origin: "cloud:" + author, Sender: person ? login : null));
        }
        cloudSeen[space] = $"{rows[^1]!["at"]}|{rows[^1]!["id"]}";
        store.Save($"cloud-seen:{space}", cloudSeen[space]);
        if (incoming.Count == 0) return;
        var changed = false;
        foreach (var entry in incoming)
            if (entries.FindIndex(e => e.Id == entry.Id) is >= 0 and var at && entries[at].Text != entry.Text) { entries[at] = entry; changed = true; }
        changed |= TeamChat.Merge(entries, incoming);
        if (!changed) return;
        store.Save($"entries:{shared.Id}", entries);
        RenderAll();
    }

    private async void PushSpace(string team, List<Entry> list)
    {
        if (settings.GoingDark || Cloud.Session is not { } account || !RoomAccountMatches(team)) return;
        var space = SpaceId(team);
        var guest = IsRoom(team) && !team.StartsWith(RoomPrefix + account.UserId + ":", StringComparison.Ordinal);
        if (!pushing.Add(space)) { pushAgain.Add(space); return; }
        try
        {
            var sent = SentIn(space);
            do
            {
                pushAgain.Remove(space);
                var fresh = list.Where(e => e.Origin == machine && (!guest || e.Author == "You") &&
                    e.Id is not null && (!sent.TryGetValue(e.Id, out var hash) || hash != SentHash(e.Text))).ToArray();
                if (fresh.Length == 0) break;
                // Attachments stay on this PC: their paths mean nothing elsewhere.
                await Cloud.SendAsync(HttpMethod.Post, "rest/v1/messages?on_conflict=id", fresh.Select(e => new { id = e.Id, space_id = space, entry = e with { Attachments = [], Steps = null, Proof = null } }).ToArray(),
                    CancellationToken.None, "resolution=merge-duplicates,return=minimal");
                foreach (var e in fresh) sent[e.Id!] = SentHash(e.Text);
                store.Save($"cloud-sent:{space}", sent);
                lastPushError = "";
            } while (!settings.GoingDark && pushAgain.Contains(space) && Cloud.Session?.UserId == account.UserId);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or OperationCanceledException or JsonException)
        {
            var error = ShortError(ex);
            if (error == lastPushError) return; // every poll retries: say it once
            Log("Shared chat did not send: " + (lastPushError = error));
            if (project?.Team == team) ComposerStatus.Text = "Room message saved locally. Sync failed. " + error;
        }
        finally { pushing.Remove(space); }
    }

    private void ReplaceProject(Project updated)
    {
        projects[projects.FindIndex(p => p.Id == updated.Id)] = updated;
        store.Save("projects", projects);
        if (project?.Id == updated.Id) project = updated;
        ProjectsList.Items.Refresh();
    }

    /// <summary>Makes a chat (or a chat with an agent) public: anyone signed in can find it, join, and talk in it.</summary>
    internal async Task ShareChatAsync(string projectId, AgentProfile? agent = null)
    {
        if (!await EnsureSignedInAsync()) return;
        var chat = Current(projectId);
        if (chat.Hidden) { ComposerStatus.Text = "Hidden chats are never shared. Unhide it first."; return; }
        if (IsRoom(chat.Team)) { ComposerStatus.Text = "Use Invite to add someone to this private room."; return; }
        if (IsCloud(chat.Team)) { ComposerStatus.Text = chat.Name + " is already shared. Others find it in Settings > Devices and sharing > Browse."; return; }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var body = new Dictionary<string, object?> { ["kind"] = agent is null ? "project" : "agent", ["name"] = Shorten(agent?.Name ?? chat.Name, 120), ["public"] = true, ["agent"] = agent is null ? null : AgentPackage(agent) };
            var made = (await Cloud.SendAsync(HttpMethod.Post, "rest/v1/spaces", body, timeout.Token, "return=representation") as JsonArray)?[0] ?? throw new InvalidOperationException("The share was not created.");
            ReplaceProject(chat with { Team = "cloud:" + made["id"] });
            if (project?.Id == chat.Id) { entries = entries.Select(x => Stamp(x)).ToList(); SaveEntries(); }
            ComposerStatus.Text = $"{chat.Name} is public. Anyone signed in to AgentDeck can join it from Settings > Devices and sharing > Browse shared chats and agents.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or OperationCanceledException) { ComposerStatus.Text = ShortError(ex); }
    }

    internal async void ShareAgent(AgentProfile agent)
    {
        var chat = new Project(Guid.NewGuid().ToString("N"), agent.Name + " (shared)", null, "General", Agents: [agent.Id]);
        projects.Insert(0, chat); store.Save("projects", projects); RefreshSidebar();
        await ShareChatAsync(chat.Id, agent);
        ProjectsList.SelectedItem = projects.FirstOrDefault(p => p.Id == chat.Id);
    }

    // An agent travels as its profile plus its markdown files (soul, memory, notes); pictures and connections stay home.
    private object AgentPackage(AgentProfile agent)
    {
        var folder = AgentFolder(agent);
        var files = Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.md").Select(f => new FileInfo(f)).Where(f => f.Length < 64 * 1024).Take(12)
            .ToDictionary(f => f.Name, f => File.ReadAllText(f.FullName)) : new Dictionary<string, string>();
        return new { profile = agent with { Archived = false, Connections = null, EmailInbox = null, PhoneNumber = null, Repository = null }, files };
    }

    /// <summary>A profile from another person keeps its persona only. What it may do without asking, which tools, skills and files it gets, and where it
    /// connects are this PC owner's choices, so they start at the safe defaults.</summary>
    internal static AgentProfile Received(AgentProfile sent) => sent with { Approvals = Approvals.Ask, AllowRules = null, BlockRules = null, UseComputer = false, Skills = null,
        Files = null, Connections = null, Repository = null, EmailInbox = null, PhoneNumber = null, Onboarding = false, Archived = false, Zephyr = false };

    private void InstallAgent(JsonNode package)
    {
        if (package["profile"]?.Deserialize<AgentProfile>() is not { Id.Length: > 0 and <= 40, Name.Length: > 0 and <= 80 } sent || sent.Id.Any(c => !char.IsLetterOrDigit(c))) return;
        // An agent this PC already has is never replaced by one from outside: its profile, soul and memory stay the owner's.
        if (agentProfiles.FirstOrDefault(a => a.Id == sent.Id) is { } mine) { RefreshAgents(mine.Name); return; }
        var agent = Received(sent);
        agentProfiles.Add(agent);
        store.Save("agents", agentProfiles);
        var folder = AgentFolder(agent); Directory.CreateDirectory(folder);
        foreach (var (name, text) in (package["files"] as JsonObject ?? new JsonObject()).Take(12))
            if (Path.GetFileName(name) == name && name.EndsWith(".md", StringComparison.OrdinalIgnoreCase) && text?.ToString() is { Length: <= 64 * 1024 } body) File.WriteAllText(Path.Combine(folder, name), body);
        RefreshAgents(agent.Name);
    }

    private void BrowseShared()
    {
        var list = new StackPanel { Margin = new Thickness(22) };
        var state = Muted("Loading…");
        list.Children.Add(new TextBlock { Text = "Shared chats and agents", FontSize = 18, FontWeight = FontWeights.SemiBold });
        list.Children.Add(Muted("Join one to chat in it. Each person's messages run on their own agents and computer; everyone sees the whole conversation."));
        list.Children.Add(state);
        var dialog = Dialog("Browse shared chats and agents", list);
        dialog.Loaded += async (_, _) =>
        {
            if (!await EnsureSignedInAsync()) { state.Text = "Sign in first."; return; }
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var spaces = await Cloud.GetAsync("rest/v1/spaces?public=eq.true&select=id,kind,name,agent,profiles!spaces_owner_fkey(github_login)&order=created_at.desc&limit=100", timeout.Token) as JsonArray ?? new JsonArray();
                state.Text = spaces.Count == 0 ? "Nothing is shared yet. Share a chat or an agent from its right-click menu." : "";
                foreach (var space in spaces.OfType<JsonNode>())
                {
                    var id = space["id"]!.ToString();
                    var joined = projects.FirstOrDefault(p => p.Team == "cloud:" + id);
                    var join = Quiet(joined is null ? "Join" : "Open");
                    var row = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
                    DockPanel.SetDock(join, Dock.Right); row.Children.Add(join);
                    row.Children.Add(new TextBlock { Text = $"{space["name"]} · {(space["kind"]?.ToString() == "agent" ? "agent" : "chat")} · by {space["profiles"]?["github_login"]}", VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
                    join.Click += async (_, _) =>
                    {
                        if (joined is null)
                        {
                            try { await Cloud.SendAsync(HttpMethod.Post, "rest/v1/space_members", new { space_id = id }, CancellationToken.None, "resolution=ignore-duplicates,return=minimal"); }
                            catch (InvalidOperationException ex) when (ex.Message.Contains("duplicate")) { }
                            string[]? agents = null;
                            if (space["agent"] is { } package) { InstallAgent(package); agents = package["profile"]?["Id"]?.ToString() is { } agentId ? [agentId] : null; }
                            joined = new Project(Guid.NewGuid().ToString("N"), space["name"]!.ToString(), null, "General", Agents: agents, Team: "cloud:" + id);
                            projects.Insert(0, joined); store.Save("projects", projects); RefreshSidebar();
                        }
                        ProjectsList.SelectedItem = joined;
                        if (joined.Agents is [var agentPick] && agentProfiles.FirstOrDefault(a => a.Id == agentPick) is { } picked) AgentPick.SelectedItem = picked.Name;
                        dialog.Close();
                    };
                    list.Children.Add(row);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or OperationCanceledException) { state.Text = ShortError(ex); }
        };
        dialog.ShowDialog();
    }

    // This computer on the public device list: specs only. Using it still needs the owner's yes for each request.
    private async Task PublishDeviceAsync(CancellationToken ct)
    {
        var listing = store.Load("device-listing", new DeviceListing());
        if (!listing.Saved) return;
        hardware ??= await Task.Run(DetectHardware, ct);
        var share = store.Load("compute-share", new ComputeShare());
        var specs = new
        {
            gpu = hardware.Gpu, vram_gb = Math.Round(hardware.VramGb, 1), ram_gb = Math.Round(hardware.RamGb, 1), cpus = Environment.ProcessorCount,
            models = roster.Models.Where(m => m.Source == "local").Take(64).Select(m => new { name = m.Name, gb = Math.Round(m.Bytes / 1073741824d, 1) }), shared = share.On ? share.Models ?? [] : []
        };
        var name = listing.Name.Trim().Length > 0 ? Shorten(listing.Name.Trim(), 80) : Environment.MachineName;
        await Cloud.SendAsync(HttpMethod.Post, "rest/v1/devices?on_conflict=owner,machine", new Dictionary<string, object> { ["machine"] = machine, ["name"] = name, ["specs"] = specs, ["public"] = listing.Public, ["last_seen"] = DateTimeOffset.UtcNow },
            ct, "resolution=merge-duplicates,return=minimal");
    }

    private async Task PollBorrowsAsync(CancellationToken ct)
    {
        var me = Cloud.Session!.UserId;
        var rows = (await Cloud.GetAsync("rest/v1/borrow_requests?order=created_at.desc&limit=60&select=id,status,task,model,grant_url,grant_key,requester,devices(name,owner,machine),profiles!borrow_requests_requester_fkey(github_login,name)", ct) as JsonArray ?? new JsonArray()).OfType<JsonNode>().ToArray();
        var seen = store.Load<HashSet<string>>("borrow-seen", []);
        foreach (var row in rows)
        {
            var id = row["id"]!.ToString(); var status = row["status"]?.ToString(); var device = row["devices"]?["name"]?.ToString() ?? "a device";
            var nodeId = "b" + id.Replace("-", "");
            if (row["devices"]?["owner"]?.ToString() == me && row["requester"]?.ToString() != me)
            {
                if (status == "pending" && row["devices"]?["machine"]?.ToString() == machine && !askingBorrow && askedBorrow.Add(id))
                {
                    askingBorrow = true;
                    _ = Dispatcher.InvokeAsync(() => AnswerBorrowAsync(row)); // outside this poll: the owner may take minutes to answer, and shared chats keep syncing meanwhile
                }
                if (status is "ended" or "denied" && BorrowGrants().Any(g => g.RequestId == id)) { store.Save("borrow-grants", BorrowGrants().Where(g => g.RequestId != id).ToList()); ApplyComputeShare(); }
                continue;
            }
            if (row["requester"]?.ToString() != me) continue;
            if (status == "approved" && row["grant_url"]?.ToString() is { Length: > 0 } url && row["grant_key"]?.ToString() is { Length: >= 32 } key && computeNodes.All(n => n.Id != nodeId) && seen.Add(id))
            {
                try
                {
                    computeNodes.Add(new ComputeNode(nodeId, device + " (borrowed)", ComputeDevices.Endpoint(url).ToString(), Connectors.Protect(key)));
                    store.Save("compute-nodes", computeNodes); ComputeDevices.Configure(computeNodes); UpdateHealth();
                    Notify(NotifyEvent.Notification, $"You can now use {device}. Its models show up in routing.");
                }
                catch (InvalidOperationException ex) { Log("Borrowed device has an unusable address: " + ShortError(ex)); }
            }
            else if (status == "denied" && seen.Add(id)) Notify(NotifyEvent.Notification, $"The owner of {device} said no to: {row["task"]}");
            else if (status == "ended" && computeNodes.Any(n => n.Id == nodeId))
            {
                computeNodes.RemoveAll(n => n.Id == nodeId); store.Save("compute-nodes", computeNodes); ComputeDevices.Configure(computeNodes); UpdateHealth();
                Log($"Access to {device} ended.");
            }
        }
        store.Save("borrow-seen", seen);
    }

    // The owner sees who is asking, for what, and which model, then says yes or no. Yes issues a key for this request only.
    private async Task AnswerBorrowAsync(JsonNode row)
    {
        try { await DecideBorrowAsync(row); }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or OperationCanceledException or JsonException)
        {
            askedBorrow.Remove(row["id"]!.ToString()); // still pending: the next poll asks again
            Log("Compute request: " + ShortError(ex));
            DeckBox.Show(this, "Your answer did not reach the account. If the request is still open, AgentDeck asks you again.\n\n" + ShortError(ex), "Compute request");
        }
        finally { askingBorrow = false; }
    }

    private async Task DecideBorrowAsync(JsonNode row)
    {
        var id = row["id"]!.ToString(); var who = row["profiles"]?["github_login"]?.ToString() ?? "Someone"; var model = row["model"]?.ToString() ?? "";
        Notify(NotifyEvent.Question, $"{who} wants to use this computer.");
        var answer = DeckBox.Show(this, $"{who} wants to use this computer ({row["devices"]?["name"]}).\n\nTask: {row["task"]}\nModel: {(model.Length > 0 ? model : "any model you share")}\n\n" +
            "Approve gives them a key for this request only. You can end it any time in Settings > Devices and sharing.", "Compute request", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Cancel) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        if (answer == MessageBoxResult.No) { await Cloud.RpcAsync("decide_borrow", new { request = id, approve = false }, timeout.Token); return; }
        var url = store.Load("compute-public-url", "");
        if (url.Length == 0) { DeckBox.Show(this, "Add this computer's Tailscale Serve address in Settings > Devices and sharing first, then approve again from the next request.", "Compute request"); return; }
        var share = store.Load("compute-share", new ComputeShare());
        var local = roster.Models.Where(m => m.Source == "local").Select(m => m.Name).ToHashSet();
        var models = (share.Models ?? []).Concat(local.Contains(model) ? new[] { model } : []).Distinct().ToArray();
        if (models.Length == 0) { DeckBox.Show(this, "Choose at least one model to share in Settings > Devices first.", "Compute request"); return; }
        if (store.Load("compute-share-key", "").Length == 0) store.Save("compute-share-key", Connectors.Protect(ComputeHost.NewKey()));
        var key = ComputeHost.NewKey();
        store.Save("borrow-grants", BorrowGrants().Where(g => g.RequestId != id).Append(new BorrowGrant(id, who, Connectors.Protect(key))).ToList());
        store.Save("compute-share", share with { On = true, Models = models });
        ApplyComputeShare();
        try { await Cloud.RpcAsync("decide_borrow", new { request = id, approve = true, url, key }, timeout.Token); }
        catch (InvalidOperationException)
        {
            // Refused, so nobody has this key. After a lost reply the grant stays: the approval may have gone through.
            store.Save("borrow-grants", BorrowGrants().Where(g => g.RequestId != id).ToList());
            store.Save("compute-share", share);
            ApplyComputeShare();
            throw;
        }
        Log($"{who} can now use this computer for: {row["task"]}");
    }

    private async Task EndGrantAsync(BorrowGrant grant)
    {
        store.Save("borrow-grants", BorrowGrants().Where(g => g.RequestId != grant.RequestId).ToList());
        ApplyComputeShare();
        try { await Cloud.RpcAsync("end_borrow", new { request = grant.RequestId }, CancellationToken.None); }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException) { Log("Ended locally; the account did not update: " + ShortError(ex)); }
    }

    // Rough: a Q4_K_M model plus its context needs about 0.7 GB per billion params, so VRAM maps to a friendly max model size.
    private static string ModelTier(double vramGb) => vramGb switch
    {
        >= 140 => "180B+", >= 78 => "~120B", >= 44 => "~70B", >= 30 => "~34B", >= 20 => "~27B", >= 14 => "~13B", >= 8 => "~8B", _ => "small"
    };
    private static string GpuCapability(double vramGb, double biggestGb, string? biggestName)
    {
        var fits = biggestGb > 0 && biggestName is { Length: > 0 }
            ? vramGb >= biggestGb ? $" \u00B7 runs your {biggestName} fully on GPU" : $" \u00B7 still too small for your {biggestName} ({biggestGb:0} GB)"
            : "";
        return $"Runs models up to {ModelTier(vramGb)}, fast on the GPU{fits}";
    }

    /// <summary>Friends' public computers and rentable GPUs in one place. Task and model prefill the request when routing sent the user here.</summary>
    internal void FindCompute(string task = "", LocalModel? model = null)
    {
        var body = new StackPanel { Margin = new Thickness(22) };
        var need = model is { Bytes: > 0 } ? model.Bytes / 1073741824d + 1.5 : 0;
        body.Children.Add(new TextBlock { Text = "GPU Manager", FontSize = 18, FontWeight = FontWeights.SemiBold });
        body.Children.Add(Muted(model is null ? "Pair a running rental during a download. Check models here when the download finishes." : $"{model.Name} needs about {need:0} GB. Pick a computer or GPU with at least that much memory."));
        if (!settings.GoingDark)
            foreach (var pending in unpairedVast)
                body.Children.Add(Muted($"Detected {pending.Gpu} #{pending.Id} at USD {pending.PerHour:0.000}/hr. Use Find my existing Vast.ai rentals to verify and pair this instance."));
        var paired = new StackPanel();
        body.Children.Add(paired);
        body.Children.Add(new TextBlock { Text = "Connect a GPU", FontWeight = FontWeights.SemiBold, FontSize = 15 });
        var provider = new ComboBox { Style = (Style)FindResource("DeckComboBox"), ItemsSource = new[] { "RunPod", "Vast.ai" }, SelectedIndex = 1, Width = 160, HorizontalAlignment = HorizontalAlignment.Left };
        var key = new PasswordBox { MinHeight = 30, Margin = new Thickness(0, 6, 0, 6) };
        System.Windows.Automation.AutomationProperties.SetName(key, "Provider API key");
        // Default to the biggest local model so VRAM and prices match what the user actually runs; fall back to an uncensored one if there are no local models.
        var biggest = model ?? roster.Models.Where(m => m.Source == "local" && m.Bytes > 0).OrderByDescending(m => m.Bytes).FirstOrDefault();
        var needGb = ComputeDevices.RequiredGb(biggest?.Bytes ?? 0);
        var vram = new TextBox { Text = (needGb > 0 ? Math.Max(8, Math.Ceiling(needGb)) : 32).ToString("0"), Width = 80, HorizontalAlignment = HorizontalAlignment.Left };
        var currentTag = Thinker.Parse(ActiveAgent?.Thinker)?.Model;
        var selectedPeer = roster.Models.FirstOrDefault(m => m.ViaOllama && computeNodes.Any(n => n.Id == m.Source && PrivateRouting.Trustable(n))
            && (m.Label == currentTag || m.Id == currentTag));
        var savedTag = store.Load("gpu-setup-model", "");
        var preferredTag = model?.Name ?? selectedPeer?.Name ?? (savedTag.Length > 0 ? savedTag : biggest?.Name);
        var setup = new CheckBox { Content = "Test the selected Vast model and use it in this chat when ready", IsChecked = true,
            Margin = new Thickness(0, 6, 0, 4) };
        var rentModel = new TextBox { Text = preferredTag ?? "huihui_ai/Qwen4-abliterated:35b-a3b-UD-Q4_K_M", MinHeight = 30, Margin = new Thickness(0, 4, 0, 6) };
        System.Windows.Automation.AutomationProperties.SetName(rentModel, "Ollama model to put on it");
        System.Windows.Automation.AutomationProperties.SetName(vram, "Minimum GPU memory in GB");
        var pin = new CheckBox { Content = new TextBlock { Text = "Run all local models on this GPU, not just ones too big for this PC", TextWrapping = TextWrapping.Wrap }, Margin = new Thickness(0, 6, 0, 0) };
        var prices = Quiet("Search GPUs");
        var gpuSearch = new TextBox { MinHeight = 30, Margin = new Thickness(0, 4, 0, 6), ToolTip = "Exact Vast GPU model, e.g. RTX_5090 or H100_SXM. Leave blank for all." };
        System.Windows.Automation.AutomationProperties.SetName(gpuSearch, "GPU model search");
        var usOnly = new CheckBox { Content = "US hosts only (Vast.ai)", IsChecked = true, Margin = new Thickness(0, 4, 0, 6) };
        var existing = Quiet("Find my existing Vast.ai rentals");
        var existingRows = new StackPanel();
        var cheapest = Quiet("Rent the cheapest that fits"); cheapest.IsEnabled = false;
        var offers = new StackPanel(); var rentState = Muted("");
        body.Children.Add(provider);
        body.Children.Add(new TextBlock { Text = "API key (saved encrypted for your Windows account; leave empty to reuse)", Margin = new Thickness(0, 6, 0, 0) }); body.Children.Add(key);
        body.Children.Add(existing); body.Children.Add(existingRows);
        body.Children.Add(rentState);
        body.Children.Add(new TextBlock { Text = "Rent another GPU", FontWeight = FontWeights.SemiBold, FontSize = 15, Margin = new Thickness(0,16,0,6) });
        body.Children.Add(Muted("New paid instance. Skip this section if you already have a rental."));
        body.Children.Add(new TextBlock { Text = "Minimum GPU memory (GB)" }); body.Children.Add(vram);
        body.Children.Add(new TextBlock { Text = "GPU model (optional, e.g. RTX_5090, H100_SXM)" }); body.Children.Add(gpuSearch); body.Children.Add(usOnly);
        Window dialog = null!; GpuOffer[] lastOffers = []; int searchRevision = 0; bool searching = false, renting = false; // forward-declared: the preset chips below call DoPrices, which captures these
        var pcVram = (hardware ??= DetectHardware()).VramGb;
        body.Children.Add(Muted(pcVram > 0
            ? $"This PC's GPU: {pcVram:0} GB, runs up to {ModelTier(pcVram)} locally now. A rented GPU runs bigger models on its own memory, not this PC's."
            : "No CUDA GPU detected here, so local models run on CPU (slow). A rented GPU runs them fast on its own memory."));
        var presets = new WrapPanel { Margin = new Thickness(0, 2, 0, 6) };
        presets.Children.Add(new TextBlock { Text = "Size for:", Foreground = (Brush)FindResource("Muted"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 2, 0) });
        foreach (var (gb, label) in new[] { (24, "24 GB · ~34B"), (48, "48 GB · ~70B"), (80, "80 GB · ~120B"), (141, "141 GB · 180B+") })
        {
            var chip = Quiet(label); chip.Click += async (_, _) => { vram.Text = gb.ToString(); await DoPrices(); };
            presets.Children.Add(chip);
        }
        body.Children.Add(presets);
        body.Children.Add(new TextBlock { Text = "Ollama model to put on it (any name from ollama.com, for example huihui_ai/gemma-4-abliterated:26b)", Margin = new Thickness(0, 6, 0, 0) }); body.Children.Add(rentModel);
        var rentalPresets = new WrapPanel();
        foreach (var (_, tag) in ModelCatalog.Suggested.Where(x => ModelCatalog.RentalGb(x.Name) > 0))
        {
            var preset = Quiet($"{tag} · {ModelCatalog.RentalGb(tag)} GB");
            preset.Click += (_, _) => { rentModel.Text = tag; vram.Text = ModelCatalog.RentalGb(tag).ToString(); offers.Children.Clear(); };
            rentalPresets.Children.Add(preset);
        }
        body.Children.Add(rentalPresets);
        body.Children.Add(setup);
        body.Children.Add(Muted("New Vast rentals install the model automatically. The test uses synthetic messages. Future turns can send this chat and tool results to the GPU. Windows tools stay on this PC."));
        body.Children.Add(pin);
        var rentRow = new WrapPanel(); rentRow.Children.Add(prices); rentRow.Children.Add(cheapest);
        body.Children.Add(rentRow); body.Children.Add(offers);
        var taskBox = new TextBox { Text = Shorten(task, 2000), MinHeight = 54, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, Margin = new Thickness(0, 4, 0, 10) };
        System.Windows.Automation.AutomationProperties.SetName(taskBox, "What you want it to do");
        body.Children.Add(new TextBlock { Text = "What you want it to do (the owner sees this)" }); body.Children.Add(taskBox);

        var friends = new StackPanel(); var friendState = Muted("Loading public computers…");
        body.Children.Add(new TextBlock { Text = "Friends' computers", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0) });
        body.Children.Add(friendState); body.Children.Add(friends);


        dialog = Dialog("GPU Manager", body, 700);
        void ShowPaired()
        {
            paired.Children.Clear();
            foreach (var n in computeNodes.Where(n => n.On && n.Kind == "ollama"))
                paired.Children.Add(GpuPanel(n, dialog));
        }
        ShowPaired();

        string ProviderKey()
        {
            var name = (string)provider.SelectedItem; var saved = store.Load($"gpu-key:{name}", "");
            if (key.Password.Length > 0) { store.Save($"gpu-key:{name}", Connectors.Protect(key.Password)); return key.Password; }
            return saved.Length > 0 ? Connectors.Unprotect(saved) : throw new InvalidOperationException($"Paste your {name} API key first.");
        }
        double RentalMinimum()
        {
            var name = rentModel.Text.Trim();
            var known = string.Equals(name, biggest?.Name, StringComparison.OrdinalIgnoreCase) ? biggest :
                roster.Models.FirstOrDefault(m => m.Source == "local" && m.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            var minimum = double.TryParse(vram.Text, out var gb) && double.IsFinite(gb) && gb > 0 ? gb : 8;
            return Math.Max(ModelCatalog.RentalGb(name), Math.Max(minimum, ComputeDevices.RequiredGb(known?.Bytes ?? 0)));
        }
        async Task RentOffer(GpuOffer offer)
        {
            if (renting || searching || !lastOffers.Contains(offer) || offer.Provider != (string)provider.SelectedItem || (usOnly.IsChecked == true && offer.Provider == "Vast.ai" && !GpuRental.IsUs(offer.Location))) return;
            if (!double.IsFinite(offer.VramGb) || offer.VramGb < RentalMinimum())
            {
                rentState.Text = $"Choose a GPU with at least {Math.Ceiling(RentalMinimum())} GB including runtime headroom. Refresh prices to see matching offers.";
                return;
            }
            var requested = rentModel.Text.Trim();
            var auto = offer.Provider == "Vast.ai" && setup.IsChecked == true && requested.Length > 0;
            var targetChat = auto ? project?.Id : null;
            var before = AgentPick.SelectedItem as string;
            var details = requested.Length == 0 ? "" : $"\nModel: {requested}" +
                (auto ? "\nTest it and select it for this chat. Future messages, history and tool results may go to this GPU." : "");
            if (DeckBox.Show(dialog, $"Rent {offer.Gpu} on {offer.Provider} at about ${offer.PerHour:0.00} per hour?{details}\n\nLocation: {offer.Note}. Storage and bandwidth may cost extra. Your {offer.Provider} account is billed until you terminate the instance.",
                "Rent a GPU", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            renting = true; offers.IsEnabled = false; cheapest.IsEnabled = false; prices.IsEnabled = false;
            try { await RentAsync(offer, ProviderKey(), requested.Length > 0 ? requested : null, text => rentState.Text = text, pin.IsChecked == true, targetChat, before); if (dialog.IsVisible) dialog.Close(); }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or OperationCanceledException or JsonException or System.Security.Cryptography.CryptographicException) { rentState.Text = ShortError(ex); }
            finally { renting = false; offers.IsEnabled = true; prices.IsEnabled = true; cheapest.IsEnabled = lastOffers.Length > 0; }
        }
        async Task DoPrices()
        {
            if (renting || searching) return;
            searching = true; var revision = searchRevision; var selectedProvider = (string)provider.SelectedItem; var search = gpuSearch.Text; bool region = selectedProvider == "Vast.ai" && usOnly.IsChecked == true;
            lastOffers = []; prices.IsEnabled = false; cheapest.IsEnabled = false; offers.Children.Clear(); rentState.Text = "Checking live prices.";
            try
            {
                var apiKey = ProviderKey();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                var minimum = RentalMinimum();
                var found = await GpuRental.OffersAsync(selectedProvider, apiKey, minimum, timeout.Token, search, region);
                if (revision != searchRevision) return;
                lastOffers = found.Where(o => double.IsFinite(o.VramGb) && o.VramGb >= minimum).OrderBy(o => o.PerHour).ToArray();
                rentState.Text = lastOffers.Length == 0 ? "No matching offers. Change the GPU model, region or minimum VRAM and search again." : "Cheapest first. Live estimated hourly rates; storage and bandwidth may be extra.";
                foreach (var offer in lastOffers)
                {
                    var rent = Quiet("Rent"); rent.VerticalAlignment = VerticalAlignment.Center;
                    var dock = new DockPanel(); DockPanel.SetDock(rent, Dock.Right); dock.Children.Add(rent);
                    var info = new StackPanel();
                    info.Children.Add(new TextBlock { Text = $"{offer.Gpu} \u00B7 {offer.VramGb:0} GB \u00B7 ${offer.PerHour:0.00}/hr", FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                    info.Children.Add(new TextBlock { Text = GpuCapability(offer.VramGb, minimum, rentModel.Text.Trim()), Foreground = (Brush)FindResource("Blue"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 0) });
                    info.Children.Add(new TextBlock { Text = offer.Note, Foreground = (Brush)FindResource("Muted"), FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 1, 0, 0) });
                    dock.Children.Add(info);
                    rent.Click += async (_, _) => await RentOffer(offer);
                    offers.Children.Add(new Border { Background = (Brush)FindResource("Panel"), BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 0, 0, 8), Child = dock });
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or OperationCanceledException or JsonException or System.Security.Cryptography.CryptographicException) { rentState.Text = ShortError(ex); }
            finally { searching = false; prices.IsEnabled = true; cheapest.IsEnabled = lastOffers.Length > 0; }
        }
        void InvalidateOffers()
        {
            searchRevision++; lastOffers = []; offers.Children.Clear(); cheapest.IsEnabled = false;
            rentState.Text = "Search again to apply the changed filters.";
        }
        gpuSearch.TextChanged += (_, _) => InvalidateOffers(); vram.TextChanged += (_, _) => InvalidateOffers(); rentModel.TextChanged += (_, _) => InvalidateOffers();
        usOnly.Click += (_, _) => InvalidateOffers(); key.PasswordChanged += (_, _) => InvalidateOffers();
        provider.SelectionChanged += (_, _) => { usOnly.IsEnabled = (string)provider.SelectedItem == "Vast.ai"; setup.IsEnabled = existing.IsEnabled = usOnly.IsEnabled; existingRows.Children.Clear(); InvalidateOffers(); };
        async Task ListVastRentals()
        {
            if (renting || searching || (string)provider.SelectedItem != "Vast.ai") return;
            existing.IsEnabled = false; existingRows.Children.Clear();
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                var instances = await GpuRental.InstancesAsync(ProviderKey(), timeout.Token);
                if ((string)provider.SelectedItem != "Vast.ai") return;
                existingRows.Children.Add(Muted(instances.Length == 0 ? "No Vast.ai instances on this account." : "Existing rentals (no new rental is purchased). Website rentals remain managed on Vast.ai; disconnecting does not stop billing."));
                foreach (var instance in instances)
                {
                    var rented = Rentals().FirstOrDefault(r => r.Provider == "Vast.ai" && r.Id == instance.Id);
                    var nodeId = rented?.NodeId ?? "vast-existing-" + instance.Id;
                    var connected = computeNodes.Any(n => n.Id == nodeId && n.On);
                    var row = new StackPanel { Margin = new Thickness(0, 4, 0, 8) };
                    row.Children.Add(Muted($"#{instance.Id} · {instance.Gpu} · {instance.VramGb:0} GB · {instance.Location} · {instance.Status} · ${instance.PerHour:0.00}/hr"));
                    if (connected)
                    {
                        store.Save("gpu-rate:" + nodeId, instance.PerHour);
                        row.Children.Add(Muted("Paired. Open the model controls above."));
                        if (rented is null) // AgentDeck's own rentals already have Stop, which ends them and their billing
                        {
                            var stop = Quiet("Stop instance"); var remove = Quiet("Remove from AgentDeck");
                            var controls = new WrapPanel(); controls.Children.Add(stop); controls.Children.Add(remove); row.Children.Add(controls);
                            stop.Click += async (_, _) =>
                            {
                                if (DeckBox.Show(dialog, $"Stop {instance.Gpu} #{instance.Id} on Vast.ai? This interrupts anything running on it, including other apps. Storage can still cost money while stopped.",
                                    "Stop instance", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
                                stop.IsEnabled = false;
                                try
                                {
                                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                                    await GpuRental.PauseExistingAsync(instance.Id, ProviderKey(), deadline.Token);
                                    limits.Remove(nodeId); ShowPaired();
                                    rentState.Text = $"Vast.ai acknowledged stop for #{instance.Id}. Verify billing in the console.";
                                }
                                catch (Exception ex)
                                {
                                    rentState.Text = $"Stop unconfirmed for #{instance.Id}. Check Vast.ai immediately. {ShortError(ex)}"; stop.IsEnabled = true;
                                    if (!dialog.IsVisible) Notify(NotifyEvent.Notification, rentState.Text);
                                }
                            };
                            remove.Click += (_, _) =>
                            {
                                if (DeckBox.Show(dialog, $"Remove {instance.Gpu} #{instance.Id} from AgentDeck? This does not stop the instance or its billing, and it turns off any auto-stop limit set here.",
                                    "Remove from AgentDeck", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
                                computeNodes.RemoveAll(n => n.Id == nodeId); store.Save("compute-nodes", computeNodes); ComputeDevices.Configure(computeNodes); UpdateHealth();
                                limits.Remove(nodeId);
                                if (PreferredDevice() == nodeId) PreferDevice("", "");
                                existingRows.Children.Remove(row); ShowPaired(); ShowGpu();
                                rentState.Text = $"Removed #{instance.Id} from AgentDeck. Its status and billing on Vast.ai are unchanged.";
                            };
                        }
                        ShowPaired();
                    }
                    else if (instance.Status == "running" && instance.Url is not null)
                    {
                        var token = new PasswordBox { MinHeight = 28 }; System.Windows.Automation.AutomationProperties.SetName(token, "Existing rental Ollama API token");
                        var fingerprint = new TextBox { MinHeight = 28 }; System.Windows.Automation.AutomationProperties.SetName(fingerprint, "TLS certificate fingerprint for self-signed Ollama server");
                        row.Children.Add(Muted("Ollama proxy API token (not your Vast.ai account key)")); row.Children.Add(token);
                        row.Children.Add(Muted("TLS SHA-256 fingerprint, required for self-signed certificates; use the fingerprint from your instance console")); row.Children.Add(fingerprint);
                        var connect = Quiet("Connect existing rental"); row.Children.Add(connect);
                        connect.Click += async (_, _) =>
                        {
                            connect.IsEnabled = false;
                            try
                            {
                                var secret = token.Password.Length > 0 ? token.Password : rented is { ProtectedToken.Length: > 0 } ? Connectors.Unprotect(rented.ProtectedToken) : "";
                                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                                var node = await GpuRental.ConnectExistingAsync(instance, secret, fingerprint.Text, deadline.Token);
                                node = node with { Id = nodeId };
                                computeNodes.RemoveAll(n => n.Id == nodeId); computeNodes.Add(node);
                                store.Save("compute-nodes", computeNodes); ComputeDevices.Configure(computeNodes); UpdateHealth();
                                if (rented is not null) store.Save("gpu-rentals", Rentals().Select(r => r.Id == rented.Id && r.Provider == "Vast.ai" ? r with { Url = node.Url } : r).ToList());
                                if (pin.IsChecked == true) PreferDevice("", node.Id);
                                store.Save("gpu-rate:" + node.Id, instance.PerHour); unpairedVast = unpairedVast.Where(x => x.Id != instance.Id).ToArray(); ShowPaired(); token.Clear(); connect.Content = "Connected"; rentState.Text = "Existing GPU connected. Choose it in Devices and sharing; no new rental was purchased."; ShowGpu();
                            }
                            catch (Exception ex) { rentState.Text = ShortError(ex); connect.IsEnabled = true; }
                        };
                    }
                    else row.Children.Add(Muted("Start the instance on Vast.ai with an authenticated HTTPS Ollama API exposed on port 11434, then refresh."));
                    existingRows.Children.Add(row);
                }
            }
            catch (Exception ex) { rentState.Text = ShortError(ex); }
            finally { existing.IsEnabled = (string)provider.SelectedItem == "Vast.ai"; }
        }
        existing.Click += async (_, _) => await ListVastRentals();
        dialog.Loaded += async (_, _) =>
        {
            if (!settings.GoingDark && store.Load("gpu-key:Vast.ai", "").Length > 0) await ListVastRentals();
        };
        prices.Click += async (_, _) => await DoPrices();
        cheapest.Click += async (_, _) => { if (lastOffers.Length == 0) await DoPrices(); if (lastOffers.Length > 0) await RentOffer(lastOffers[0]); };
        dialog.Loaded += async (_, _) =>
        {
            if (Cloud.Session is null) { friendState.Text = "Sign in to see friends' computers."; return; }
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var me = Cloud.Session!.UserId;
                var devices = (await Cloud.GetAsync("rest/v1/devices?public=eq.true&select=id,name,specs,last_seen,owner,profiles!devices_owner_fkey(github_login)&order=last_seen.desc&limit=100", timeout.Token) as JsonArray ?? new JsonArray())
                    .OfType<JsonNode>().Where(d => d["owner"]?.ToString() != me).ToArray();
                friendState.Text = devices.Length == 0 ? "No one has listed a computer yet." : "Specs as each owner's AgentDeck last reported them.";
                foreach (var device in devices)
                {
                    var specs = device["specs"];
                    var seenAt = DateTimeOffset.TryParse(device["last_seen"]?.ToString(), out var at) ? at : DateTimeOffset.MinValue;
                    var online = DateTimeOffset.UtcNow - seenAt < TimeSpan.FromMinutes(5);
                    var models = (specs?["models"] as JsonArray ?? new JsonArray()).Select(m => m?["name"]?.ToString()).OfType<string>().Take(6);
                    var ask = Quiet("Ask to use");
                    var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) }; DockPanel.SetDock(ask, Dock.Right); row.Children.Add(ask);
                    row.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
                        Text = $"{device["name"]} · {device["profiles"]?["github_login"]} · {(online ? "online" : "offline")}\n{specs?["gpu"]} · {specs?["vram_gb"]} GB VRAM · {specs?["ram_gb"]} GB RAM · {specs?["cpus"]} CPUs\nModels: {string.Join(", ", models)}" });
                    ask.Click += async (_, _) =>
                    {
                        if (taskBox.Text.Trim().Length == 0) { friendState.Text = "Say what you want it to do first; the owner sees it."; taskBox.Focus(); return; }
                        try
                        {
                            await Cloud.SendAsync(HttpMethod.Post, "rest/v1/borrow_requests", new { device_id = device["id"]!.ToString(), task = Shorten(taskBox.Text.Trim(), 2000), model = Shorten(model?.Name ?? "", 200) }, CancellationToken.None, "return=minimal");
                            ask.IsEnabled = false; ask.Content = "Asked";
                            friendState.Text = $"Asked {device["profiles"]?["github_login"]}. You get a notice when they answer; the computer then shows up in routing.";
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException) { friendState.Text = ShortError(ex); }
                    };
                    friends.Children.Add(row);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or OperationCanceledException) { friendState.Text = ShortError(ex); }
        };
        dialog.ShowDialog();
    }

    private async Task RentAsync(GpuOffer offer, string apiKey, string? model, Action<string> status, bool pinForAll = false, string? targetChat = null, string? before = null)
    {
        status($"Starting {offer.Gpu} on {offer.Provider}…");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(45));
        var token = ComputeHost.NewKey(); // the machine answers only requests that carry this (Vast.ai's proxy checks it)
        var id = await GpuRental.LaunchAsync(offer, apiKey, token, timeout.Token);
        var rental = new RentedGpu(offer.Provider, id, "r" + new string(id.Where(char.IsLetterOrDigit).ToArray()), offer.Gpu, offer.PerHour, DateTimeOffset.Now, ProtectedToken: Connectors.Protect(token), VramGb: offer.VramGb);
        store.Save("gpu-rentals", Rentals().Append(rental).ToList()); // saved first, so Stop works even if this window closes
        ShowGpu();
        gpuJobs.Add(rental.NodeId);
        var connected = false;
        try
        {
            (string Url, string Pin)? address = null;
            for (int tries = 0, refused = 0, failed = 0; address is null; tries++)
            {
                if (tries > 120) throw new InvalidOperationException("The machine did not come up in 20 minutes.");
                status($"Waiting for the machine to boot ({tries * 10}s)…");
                await Task.Delay(TimeSpan.FromSeconds(10), timeout.Token);
                try { address = await GpuRental.AddressAsync(rental, apiKey, token, timeout.Token); refused = failed = 0; }
                catch (UnauthorizedAccessException) when (++refused < 6) { } // the proxy can answer before it has its token; a minute of refusals is a real failure, not booting
                catch (Exception ex) when (GpuRental.Transient(ex, timeout.Token) && ++failed < 6) { } // one busy or dropped status call is not a dead machine
            }
            var (url, pin) = address.Value;
            var node = new ComputeNode(rental.NodeId, $"{offer.Gpu} (rented, {offer.Provider})", url, Connectors.Protect(token), true, "ollama", offer.VramGb, pin);
            if (!Rentals().Contains(rental)) return;
            if (model is { Length: > 0 })
            {
                var inventory = await ComputeDevices.ProbeAsync(node, timeout.Token);
                if (GpuWorkflows.Exact(ComputeDevices.Models([inventory]), node.Id, model) is null)
                    await GpuRental.PullAsync(node, model, status, timeout.Token);
            }
            var probe = await ComputeDevices.ProbeAsync(node, timeout.Token);
            if (probe.Manifest is null || model is { Length: > 0 } && !probe.Manifest.Models.Any(m => string.Equals(m.Name, model, StringComparison.OrdinalIgnoreCase) || string.Equals(m.Name, model + ":latest", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Rental exists, but the requested model is not verified ready and within GPU capacity. Check it in Vast.ai/RunPod or stop it in Devices and sharing to end billing.");
            if (!Rentals().Contains(rental)) return;
            store.Save("gpu-rentals", Rentals().Select(r => r == rental ? r with { Url = url } : r).ToList());
            computeNodes.Add(node); connected = true;
            store.Save("compute-nodes", computeNodes); ComputeDevices.Configure(computeNodes); UpdateHealth();
            if (pinForAll) PreferDevice("", node.Id); // "run all local models on this GPU"
            ShowGpu();
            var summary = $"{offer.Gpu} connected. Open GPU Manager to select a model.";
            if (offer.Provider == "Vast.ai" && model is { Length: > 0 })
            {
                store.Save("gpu-setup-model", model);
                if (targetChat != null)
                    summary = await PrepareVastChatAsync(probe, model, targetChat, before, status, timeout.Token);
            }
            Notify(NotifyEvent.Notification, summary);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A machine AgentDeck never connected to is of no use to the user and would bill unseen: end it now and say which happened.
            var ended = false;
            if (!connected && Rentals().Contains(rental))
                try { await StopRentalAsync(rental); ended = true; } catch (Exception stop) when (stop is not OutOfMemoryException) { Log("Could not stop failed rental: " + ShortError(stop)); }
            ShowGpu();
            throw new InvalidOperationException((ended ? $"Rental #{id} did not become usable, so AgentDeck stopped it and billing has ended. "
                : $"Rental #{id} may still be billing. Check GPU Manager before renting again. ") + ShortError(ex), ex);
        }
        finally { gpuJobs.Remove(rental.NodeId); lastActive = DateTimeOffset.Now; }
    }

    private async Task<string> PrepareVastChatAsync(ComputeProbe probe, string tag, string chat, string? before, Action<string> status, CancellationToken ct)
    {
        var node = probe.Node;
        bool Eligible() => computeNodes.Contains(node) && PrivateRouting.Trustable(node) &&
            GpuWorkflows.CanSelect(chat, project?.Id, before, AgentPick.SelectedItem as string,
                settings.GoingDark || settings.LocalPaused || ChatLocalOnly(chat) || LeadershipFor(chat).Local == LocalPolicy.Strict,
                preparing || activeRun != null);
        var models = ComputeDevices.Models([probe]);
        var match = GpuWorkflows.Exact(models, node.Id, tag);
        var skip = $"{node.Name} paired. Chat unchanged. Choose a model in GPU Manager.";
        if (!Eligible() || match == null || RuntimeAttestation.RemoteModelName(match.Name) ||
            settings.OffModels?.Any(x => x == match.Id || x == match.Name) == true) return skip;
        status($"Testing {match.Name} on {node.Name} without sending chat history.");
        using var test = CancellationTokenSource.CreateLinkedTokenSource(ct);
        test.CancelAfter(TimeSpan.FromMinutes(4));
        if (match.Capabilities.Contains("tools"))
        {
            var result = await CapabilityProbe.RunAsync(match, LocalInference.ChatFor(match), null, test.Token, quick: true);
            if (!computeNodes.Contains(node)) return skip;
            CapabilityProbe.Remember(result);
            if (!result.ToolsWork) return $"Tool test failed for {match.Name}. {skip}";
        }
        else
        {
            using var client = ComputeDevices.Client(node);
            using var reply = await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(client,"api/chat",
                new { model = match.Name, stream = false, messages = new[] { new { role = "user", content = "Reply OK." } }, options = new { num_predict = 128 } }, test.Token);
            reply.EnsureSuccessStatusCode();
            using var payload = JsonDocument.Parse(await reply.Content.ReadAsStringAsync(test.Token));
            if (!GpuWorkflows.ValidReply(payload.RootElement, match.Name)) return skip;
        }
        if (!Eligible()) return skip;
        roster = roster with { Models = [.. roster.Models.Where(x => x.Source != node.Id), .. models] };
        RefreshLocalModels();
        var choice = ModelOptions(ModelCatalog.ProviderOf(match.Name)).FirstOrDefault(o => o.Label == match.Label);
        if (choice == null || choice.Unavailable != null || !Eligible()) return skip;
        store.Save("gpu-last-model:" + node.Id, match.Name);
        SelectChoice(choice.Choice);
        return $"{match.Label} selected. " + (match.Capabilities.Contains("tools") ? "Tool test passed." : "Chat tested. No native tools advertised.");
    }

    private async Task StopRentalAsync(RentedGpu rental)
    {
        var saved = store.Load($"gpu-key:{rental.Provider}", "");
        if (saved.Length == 0) throw new InvalidOperationException($"No {rental.Provider} key saved. Stop it on the {rental.Provider} website.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await GpuRental.StopAsync(rental, Connectors.Unprotect(saved), timeout.Token);
        store.Save("gpu-rentals", Rentals().Where(r => r.Id != rental.Id).ToList());
        computeNodes.RemoveAll(n => n.Id == rental.NodeId); store.Save("compute-nodes", computeNodes); ComputeDevices.Configure(computeNodes); UpdateHealth();
        if (PreferredDevice() == rental.NodeId) PreferDevice("", ""); // un-pin a stopped GPU so routing falls back
        ShowGpu();
    }

    // Compute routing: a local model that does not fit this PC runs on a connected device that has it, or the user picks where.
    private LocalModel? PlaceModel(LocalModel model, string task, Roster? eligible = null, Hardware? currentHardware = null)
    {
        if (model.Source == "local" && ModelCatalog.RentalGb(model.Name) > 0)
        {
            ComposerStatus.Text = $"{model.Name} requires a rented GPU. Choose Find compute in Devices.";
            if (!LocalOnly) FindCompute(task, model);
            return null;
        }
        if (model.Source == "local" && project is { } chat) placedModels[chat.Id] = model.Name;
        if (model.Source != "local" || model.Bytes <= 0 || !store.Load("compute-fit-check", true)) return model;
        // Reuse only the sample for this dispatch. The Devices page can be hours out of date.
        var pc = currentHardware ?? DetectHardware();
        var need = model.Bytes / 1073741824d + 1.5;
        var exceedsCapacity = pc.VramGb > 0 && need > pc.VramGb;
        // Resident weights already count against reported free VRAM. Do not charge for them twice.
        if (model.Loaded && !exceedsCapacity) return model;
        var fit = Fit(model.Bytes, pc);
        // An idle Ollama model gives its memory up to the next one, so it is no reason to stop.
        if (fit != "Runs on your GPU" && !exceedsCapacity && pc.AvailableVram >= 0 && HardwareWithIdleModels(model) is { } room) fit = Fit(model.Bytes, room);
        if (fit == "Runs on your GPU" || pc.VramGb <= 0 && fit == "Fits in RAM (slower, CPU)") return model;

        // A busy GPU must not silently turn a local request into a network request.
        // Only offer matching connected devices from this turn's filtered inventory.
        var local = LocalOnly || PreferredDevice() == "local";
        var elsewhere = local ? null : eligible?.Models.FirstOrDefault(m =>
            m.Source != "local" && m.Name == model.Name && model.Capabilities.All(c => m.Capabilities.Contains(c))
            && computeNodes.Any(n => n.On && n.Id == m.Source && (n.Gb <= 0 || n.Gb >= need)));
        var body = new StackPanel { Margin = new Thickness(22) };
        body.Children.Add(new TextBlock { Text = $"Not enough free memory for {model.Name}", TextWrapping = TextWrapping.Wrap, FontSize = 17, FontWeight = FontWeights.SemiBold });
        var gpu = pc.AvailableVram >= 0 ? $" and {pc.AvailableVram:0.0} of {pc.VramGb:0.0} GB of GPU memory free"
            : pc.VramGb > 0 ? $" and a {pc.VramGb:0.0} GB GPU" : "";
        body.Children.Add(Muted($"It needs about {need:0.0} GB. This PC has {pc.AvailableRam:0.0} GB of RAM free{gpu}. Running it here could use the CPU, slow down other apps or fail."));
        var choice = "";
        var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        var dialog = Dialog("Not enough free memory", body, 560);
        var options = new List<(string Label, string Pick)>();
        if (elsewhere is not null) options.Add(($"Send to {elsewhere.Device}", "connected"));
        if (!local)
        {
            options.Add(("Use a friend's computer", "friend"));
            options.Add(("Rent a GPU", "rent"));
        }
        if (!exceedsCapacity) options.Add(("Run here anyway (slow)", "here"));
        options.Add(("Cancel", ""));
        foreach (var (label, pick) in options)
        {
            var button = Quiet(label); button.Click += (_, _) => { choice = pick; dialog.Close(); }; buttons.Children.Add(button);
        }
        var never = new CheckBox { Content = "Stop checking (turn back on in Settings > Devices and sharing)", Margin = new Thickness(0, 10, 0, 0) };
        body.Children.Add(buttons); body.Children.Add(never);
        dialog.ShowDialog();
        if (never.IsChecked == true) store.Save("compute-fit-check", false);
        if (choice is "friend" or "rent") { FindCompute(task, model); ComposerStatus.Text = "Send again once the computer or GPU is connected."; }
        if (choice == "connected" && !LocalOnly && PreferredDevice() != "local") return elsewhere;
        return choice == "here" ? model : null;
    }

    internal void BuildAccountPage(StackPanel page)
    {
        var who = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
        var sign = Quiet("");
        var accountPill = StatusPill.Make(ConnState.NotConnected, "Not signed in", "AgentDeck account");
        accountPill.Margin = new Thickness(0, 0, 0, 6);
        void Paint() { StatusPill.Set(accountPill, Cloud.Session is { } signedIn ? new(ConnState.Connected, "Signed in as " + signedIn.Login) : new ConnStatus(ConnState.NotConnected, "Not signed in"), "AgentDeck account"); who.Text = Cloud.Session is { } s ? $"Signed in as {s.Login} with GitHub." : "Not signed in. Sign in to share chats and agents, list this computer, and borrow friends' computers."; sign.Content = Cloud.Session is null ? "Sign in with GitHub" : "Sign out"; }
        sign.Click += async (_, _) => { if (Cloud.Session is null) await EnsureSignedInAsync(); else { Cloud.SignOut(); DropAppsServer(); } Paint(); };
        Paint();
        Section(page, "Account", accountPill, who, sign);

        var browse = Quiet("Browse shared chats and agents"); browse.Click += (_, _) => BrowseShared();
        Section(page, "Shared chats and agents", Muted("Share a chat or an agent from its right-click menu. People who join chat in the same conversation; each message runs on the sender's own agents."), browse);

        var listing = store.Load("device-listing", new DeviceListing());
        var listed = new CheckBox { Content = new TextBlock { Text = "List this computer publicly (name, GPU, memory and model names only)", TextWrapping = TextWrapping.Wrap }, IsChecked = listing.Public };
        var name = new TextBox { Text = listing.Name.Length > 0 ? listing.Name : Environment.MachineName, MinHeight = 30, Margin = new Thickness(0, 4, 0, 8) };
        System.Windows.Automation.AutomationProperties.SetName(name, "Name shown to others");
        var address = new TextBox { Text = store.Load("compute-public-url", ""), MinHeight = 30, Margin = new Thickness(0, 4, 0, 8) };
        System.Windows.Automation.AutomationProperties.SetName(address, "Address friends use to reach this computer");
        var state = Muted("");
        var save = Quiet("Save listing");
        save.Click += async (_, _) =>
        {
            try
            {
                if (address.Text.Trim().Length > 0) store.Save("compute-public-url", ComputeDevices.Endpoint(address.Text).ToString()); else store.Save("compute-public-url", "");
                store.Save("device-listing", new DeviceListing(listed.IsChecked == true, name.Text.Trim(), true));
                if (!await EnsureSignedInAsync()) return;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await PublishDeviceAsync(timeout.Token);
                state.Text = listed.IsChecked == true ? "Listed. Requests come to you as a prompt with the task; nothing runs until you approve." : "Hidden from the public list.";
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or OperationCanceledException) { state.Text = ShortError(ex); }
        };
        var grants = new StackPanel();
        foreach (var grant in BorrowGrants())
        {
            var end = Quiet("End"); var row = new DockPanel(); DockPanel.SetDock(end, Dock.Right); row.Children.Add(end);
            row.Children.Add(new TextBlock { Text = grant.Login + " can use this computer", VerticalAlignment = VerticalAlignment.Center });
            end.Click += async (_, _) => { await EndGrantAsync(grant); grants.Children.Remove(row); };
            grants.Children.Add(row);
        }
        Section(page, "This computer", listed, new TextBlock { Text = "Name others see" }, name, new TextBlock { Text = "Address friends use (your Tailscale Serve HTTPS URL, port 8443)" }, address,
            Muted("Friends reach it over Tailscale: share this machine with them from the Tailscale admin console. Approving a request turns on model sharing for the model they asked for."), save, state, grants);

        var device = new ComboBox { Style = (Style)FindResource("DeckComboBox"), ItemsSource = DeviceChoices(), DisplayMemberPath = "Name", SelectedValuePath = "Id", SelectedValue = devicePrefs.GetValueOrDefault("", "") };
        System.Windows.Automation.AutomationProperties.SetName(device, "Run local models on");
        device.SelectionChanged += (_, _) => PreferDevice("", device.SelectedValue as string ?? "");
        var fit = new CheckBox { Content = new TextBlock { Text = "Check that a local model fits this PC before running it; if not, use a connected device that has it or ask (friend's computer or rented GPU)", TextWrapping = TextWrapping.Wrap }, IsChecked = store.Load("compute-fit-check", true) };
        fit.Click += (_, _) => store.Save("compute-fit-check", fit.IsChecked == true);
        var find = Quiet("GPU Manager / Find compute"); find.Click += (_, _) => FindCompute();
        var rentals = new StackPanel();
        foreach (var rental in Rentals())
        {
            var stop = Quiet("Stop"); var row = new DockPanel(); DockPanel.SetDock(stop, Dock.Right); row.Children.Add(stop);
            var hours = (DateTimeOffset.Now - rental.Started).TotalHours;
            row.Children.Add(new TextBlock { Text = $"{rental.Gpu} on {rental.Provider} · running {hours:0.0} h · about ${hours * rental.PerHour:0.00} so far", VerticalAlignment = VerticalAlignment.Center });
            stop.Click += async (_, _) =>
            {
                try { await StopRentalAsync(rental); rentals.Children.Remove(row); }
                catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or OperationCanceledException) { state.Text = ShortError(ex); }
            };
            rentals.Children.Add(row);
        }
        var idle = new TextBox { Text = store.Load("gpu-idle-minutes", 15).ToString(), Width = 80, HorizontalAlignment = HorizontalAlignment.Left };
        System.Windows.Automation.AutomationProperties.SetName(idle, "Stop rented GPUs after this many idle minutes");
        idle.LostFocus += (_, _) => { if (int.TryParse(idle.Text, out var minutes) && minutes >= 0) store.Save("gpu-idle-minutes", minutes); else idle.Text = store.Load("gpu-idle-minutes", 15).ToString(); };
        Section(page, "Compute", new TextBlock { Text = "Run local models on" }, device, Muted("Projects can override this from their right-click menu."), fit, find, rentals,
            new TextBlock { Text = "Stop rented GPUs after this many idle minutes (no typing, chats, routines or workers; 0 = never)" }, idle);
    }

    private string AccountSummary() => Cloud.Session is { } s ? $"{s.Login}{(Rentals().Count > 0 ? $", {Rentals().Count} rented GPU" : "")}" : "Not signed in";

    internal MenuItem DeviceMenu(string projectId)
    {
        var menu = new MenuItem { Header = "Run on device" };
        var current = (devicePrefs.TryGetValue(projectId, out var chosen) ? chosen : null);
        foreach (var (id, label) in DeviceChoices().Select(c => (c.Id, c.Name)))
        {
            var item = new MenuItem { Header = id.Length == 0 ? "Same as Settings" : label, IsCheckable = true, IsChecked = (current ?? "") == id };
            item.Click += (_, _) => PreferDevice(projectId, id);
            menu.Items.Add(item);
        }
        return menu;
    }
}
