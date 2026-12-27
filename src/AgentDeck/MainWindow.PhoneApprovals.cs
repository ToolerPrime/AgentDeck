using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace AgentDeck;

/// <summary>The one phone that may use the phone page. Only a hash of its secret is kept, so nothing saved on this PC can stand in for the phone.
/// Push: where its alerts go, encrypted for this Windows account, or null while they are off.</summary>
internal sealed record PairedPhone(string Hash, DateTimeOffset At, string? Push = null);

/// <summary>Something an agent waits for the person on. OnPhone: the phone shows all of it and may answer. Otherwise the phone only names it and this PC has to.</summary>
internal sealed record PhoneAsk(string Id, string ChatId, string Title, bool OnPhone);

// Which phone may use the phone page, and what it may answer there. RemoteAnswer in MainWindow.Remote.cs asks here before it shows or changes anything.
public partial class MainWindow
{
    internal const string PhoneCookie = "__Host-agentdeck"; // with this name a browser takes the cookie only over HTTPS and sends it to this address alone
    private const int PairTries = 5;
    private static readonly TimeSpan PairTime = TimeSpan.FromMinutes(2);
    private static readonly IPNetwork[] Tailnet = [IPNetwork.Parse("100.64.0.0/10"), IPNetwork.Parse("fd7a:115c:a1e0::/48")];
    private PairedPhone? phone; // read on request threads, so kept in memory; loaded with the connectors
    private (string Code, DateTime Until, int Tries)? pairing; // the code on this PC's screen, UI thread only
    internal Func<IEnumerable<IPAddress>> OwnAddresses = () => NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address); // tests swap this out

    /// <summary>Whether Tailscale says the request comes from this PC, or does not name exactly one device on the tailnet. An agent on this PC can open the
    /// page's address too, signed in as you, so it must never be able to answer its own question.</summary>
    internal bool RemoteFromHere(string? forwardedFor) => !IPAddress.TryParse(forwardedFor, out var from) || !Tailnet.Any(n => n.Contains(from))
        || OwnAddresses().Any(own => own.GetAddressBytes().AsSpan().SequenceEqual(from.GetAddressBytes()));

    private static string PhoneHash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
    internal bool PhonePaired(string? secret) => secret is not null && phone is { } p && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(PhoneHash(secret)), Encoding.UTF8.GetBytes(p.Hash));

    private void SetPhone(PairedPhone? paired, string? log = null)
    {
        phone = paired;
        store.Save("paired-phone", paired);
        Log(log ?? (paired is null ? "Phone forgotten" : "Phone paired"));
    }

    /// <summary>Puts a new code on this PC's screen. It works once, for two minutes and five tries.</summary>
    private void OpenPairing() => pairing = (RandomNumberGenerator.GetInt32(1_000_000).ToString("D6"), DateTime.UtcNow + PairTime, 0);

    /// <summary>The secret for a phone whose owner typed the code on this PC's screen, or why not. It takes the place of a phone paired before.</summary>
    internal (string? Secret, string Why) PairPhone(string typed)
    {
        if (pairing is not { } open || DateTime.UtcNow >= open.Until)
        {
            pairing = null;
            return (null, "No code is open. Press Pair a phone on the PC to get one.");
        }
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(typed), Encoding.UTF8.GetBytes(open.Code)))
        {
            var left = PairTries - open.Tries - 1;
            pairing = left > 0 ? open with { Tries = open.Tries + 1 } : null;
            return (null, left > 0 ? $"That is not the code. Tries left: {left}." : "That is not the code. Press Pair a phone on the PC to get a new one.");
        }
        pairing = null;
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        SetPhone(new PairedPhone(PhoneHash(secret), DateTimeOffset.Now));
        return (secret, "");
    }

    // Take hands the phone's answer to the card on this PC. Null: it counted. Empty: the card already had an answer. Anything else: why it was not taken, and the card stays.
    // Over: the run that asks has ended, so no answer counts any more.
    private sealed record OpenCard(PhoneAsk Ask, string Detail, string Note, string[]? Options, Func<bool, string?, string?>? Take, CancellationToken Over)
    {
        public string Seen { get; } = PhoneHash(string.Join('\0', [Ask.Title, Detail, Note, .. Options ?? []])); // the page works this out from what it shows
    }
    private readonly List<OpenCard> openCards = []; // UI thread only, oldest first

    /// <summary>Everything agents are waiting for the person on now.</summary>
    internal IReadOnlyCollection<PhoneAsk> OpenAsks => openCards.Select(c => c.Ask).ToArray();

    /// <summary>Lists something that waits for the person, until the returned action is called. Only a caller that marks it safe for the phone passes take, and it
    /// must then pass every word its card shows. Without take, or when the phone cannot show those words whole, the phone gets a short title and nothing else. For a
    /// hidden chat it gets not even that.
    /// options: the answers a question offers, null for a yes or no.</summary>
    internal Action OpenAsk(string? chat, string title, string detail = "", string note = "", string[]? options = null, Func<bool, string?, string?>? take = null)
    {
        var (id, owner) = (Guid.NewGuid().ToString("N"), chat ?? "");
        var run = WorkspaceSession.Current.Value;
        string[] secrets = [.. Vault.Secrets(store), .. run?.Codes ?? []];
        var over = run?.Over ?? default;
        var hidden = projects.Any(p => p.Id == owner && p.Hidden);
        var card = take is not null && !hidden && PhoneSafe(string.Join('\n', [title, detail, note, .. options ?? []]), owner, secrets)
            ? new OpenCard(new PhoneAsk(id, owner, title, true), detail, note, options, take, over)
            : new OpenCard(new PhoneAsk(id, owner, hidden ? "An agent needs you" : PhoneTitle(title, secrets), false), "", "", null, null, over);
        openCards.Add(card);
        over.Register(() => Dispatcher.BeginInvoke(() => openCards.Remove(card)));
        _ = AlertPhoneAsync(card);
        return () => openCards.Remove(card);
    }

    private static string PhoneTitle(string title, string[] secrets)
    {
        var plain = string.Concat(Approvals.Scrub(Vault.Scrub(TextSafety.Clean(title), secrets)).EnumerateRunes().Where(r => r.Value != '\n' && !Hidden(r)));
        return plain.Length > 80 ? plain[..80] + "…" : plain;
    }

    /// <summary>Whether the phone can show a text whole and exactly as this PC does, and without giving a secret away. In doubt it cannot.</summary>
    internal static bool PhoneSafe(string text, string chat, IReadOnlyList<string> secrets)
    {
        if (text.Length > 2000 || text.Replace("\r\n", "\n").EnumerateRunes().Any(Hidden)) return false;
        // Quotes do not hide a secret, "--token x" says the same as "token=x", and the chat's own id is as long as a key but is not one.
        var bare = Regex.Replace(Regex.Replace(chat.Length == 0 ? text : text.Replace(chat, ""), "[\"']", ""), @"(?<=\s--?[\w-]+)[ \t]+", "=");
        return Approvals.Scrub(bare) == bare && TextSafety.Clean(text) == text && Vault.Scrub(text, secrets) == text
            && !Vault.HasPlaceholder(text) && !text.Contains("[redacted]") && !text.Contains("[vault secret]");
    }

    // A character a browser may leave out or show in another place than this PC does, such as one that turns the reading direction around.
    private static bool Hidden(Rune r) => r.Value is not ('\n' or '\t') && (r == Rune.ReplacementChar || Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format
        or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);

    /// <summary>Whether a message from the phone started or changed the run this session works in. Then no words turn its approvals or download cards off, whoever typed them.</summary>
    private bool PhoneRun(WorkspaceSession? session) => session is not null && live.GetValueOrDefault(session.ProjectId)?.Phone == true;
    private bool Unreviewed(WorkspaceSession? session) => session?.DownloadsUnreviewed == true && !PhoneRun(session);

    // ---- who does the work ----

    private const string OnlyStricter = "From the phone, agents can only be held back more, not less. Change this one on the PC.";
    /// <summary>Whether a pick asks less before it acts than the agent on now, or may take work off this PC that stays on it now.</summary>
    private bool Looser(string pick) => Looser(pick, ActiveAgent ?? SoloAssigned(project!));
    private bool Looser(string pick, AgentProfile? now)
    {
        static int Freedom(AgentProfile? agent) => Array.IndexOf([Approvals.ReadOnly, Approvals.Ask, Approvals.AutoReview, Approvals.JevReview, Approvals.RunEverything], Approvals.Of(agent));
        var next = ProfileFor(pick);
        // Sure to stay: not one that picks its model itself, an engine pointed at another address, or a model on another computer ("model @ device") or in Ollama's cloud.
        var stays = Thinker.Parse(next.Thinker) is { Auto: false } && ThinkerBlocker(next.Thinker, true, next) is null && !next.Thinker.Contains(" @ ") && !RuntimeAttestation.RemoteModelName(next.Thinker);
        // An added agent may act without asking first, so only this PC picks one.
        return AcpClient.IsPick(next.Thinker) && next.Thinker != now?.Thinker || Freedom(next) > Freedom(now) || Thinker.Parse(now?.Thinker) is { Cloud: false, Auto: false } && !stays;
    }

    /// <summary>The same for a setting: one that asks less, lets more in, may cost money or sends more off this PC.</summary>
    private static bool Looser(string name, Settings now, Settings next)
    {
        static bool Added(string[]? before, string[]? after) => (after ?? []).Except(before ?? [], StringComparer.OrdinalIgnoreCase).Any();
        static int Freedom(Settings s) => Array.IndexOf(["never", "ask", "risky", "always"], s.ComputerUse);
        return name switch
        {
            nameof(Settings.ComputerUse) => Freedom(next) > Freedom(now),
            nameof(Settings.PermissionMode) => Array.IndexOf(RunModes, next.PermissionMode) > Array.IndexOf(RunModes, now.PermissionMode),
            nameof(Settings.TrustedDownloadSites) => Added(now.TrustedDownloadSites, next.TrustedDownloadSites),
            nameof(Settings.SearxngUrl) => next.SearxngUrl is { Length: > 0 },
            nameof(Settings.JevRouting) => next.JevRouting,
            nameof(Settings.JevPrivacy) => !next.JevPrivacy,
            nameof(Settings.PreferSubscriptions) => !next.PreferSubscriptions,
            _ => SettingWarning(name, Shown(typeof(Settings).GetProperty(name)!.GetValue(next))) is not null,
        };
    }

    /// <summary>The same for a routing instruction: "local only" lifted, a saved preference or the learned policy changed, or a looser pick. "Local only" itself
    /// takes a cloud agent off the chat, which may be the one that is held back more.</summary>
    private bool Looser(RoutingIntent intent) => intent.Action is RoutingIntent.Auto or RoutingIntent.Remember or RoutingIntent.Forget || intent is { Action: RoutingIntent.Policy, Task: "rollback" }
        || intent.Target is { } pick && Looser(pick) || intent.Action == RoutingIntent.LocalOnly && ActiveAgent is { } now && IsCloudPick(now.Thinker) && Looser(SmartRouting);

    /// <summary>The same for who leads a project: a rule lifted, a stopped service back, a role taken from a model on this PC, or a looser agent named.</summary>
    private bool Looser(ProjectLeadership before, ProjectLeadership next)
    {
        static string[] Names(ProjectLeadership p) => [.. new[] { p.Lead, p.Advisor, p.Reviewer }.OfType<string>(), .. p.Workers ?? []];
        return next.Local < before.Local || (before.Stopped ?? []).Except(next.Stopped ?? []).Any() || before.Local != LocalPolicy.Any && (next.Escalate ?? []).Except(before.Escalate ?? []).Any()
            || Names(next).Except(Names(before)).Any(Looser) || Names(before).Except(Names(next)).Any(name => !IsCloudPick(ProfileFor(name).Thinker));
    }

    /// <summary>An answer from the phone. It counts for one card that is still open and marked for the phone, and only when the phone showed exactly the words on this PC.
    /// It never does more than that card's own "once" button.</summary>
    internal (int Status, string Why) AnswerAsk(string id, string seen, bool allow, string? text)
    {
        const string gone = "This was already answered, or it ended.";
        if (openCards.Find(c => c.Ask.Id == id) is not { Over.IsCancellationRequested: false } card) return (410, gone);
        if (card.Take is null) return (403, "Answer this one on the PC.");
        if (seen != card.Seen) return (409, "This changed. Read it again.");
        if (card.Take(allow, text) is { } why) return why.Length == 0 ? (410, gone) : (422, why);
        openCards.Remove(card);
        if (card.Options is not null && live.GetValueOrDefault(card.Ask.ChatId) is { } run) run.Phone = true; // words from the phone are in this run now
        Log("Answered from the phone"); // never what was asked: the log is a file
        return (200, "");
    }

    // ---- alerts ----

    internal TimeSpan AlertAfter = TimeSpan.FromSeconds(20); // tests shorten the wait
    internal Func<HttpRequestMessage, Task<HttpStatusCode>> SendPush = PhonePush.SendAsync; // and swap out the push services

    /// <summary>This PC's own key for signing alerts, made the first time it is needed.</summary>
    internal ECDsa PushKey()
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (store.Load<string?>("push-key", null) is { } saved)
            try { key.ImportPkcs8PrivateKey(Convert.FromBase64String(Connectors.Unprotect(saved)), out _); return key; }
            catch (Exception ex) when (ex is CryptographicException or FormatException) { } // saved under another Windows user: the phone turns alerts on again with a new one
        store.Save("push-key", Connectors.Protect(Convert.ToBase64String(key.ExportPkcs8PrivateKey())));
        return key;
    }

    /// <summary>Turns alerts on for the paired phone, with the address its browser got for them, or off. Returns why not.</summary>
    private string SetAlerts(string? address)
    {
        if (address is not null && !PhonePush.Allowed(address)) return "This browser cannot get alerts from AgentDeck. Use Chrome on Android, or the Home Screen page on an iPhone.";
        SetPhone(phone! with { Push = address is null ? null : Connectors.Protect(address) }, address is null ? "Phone alerts turned off" : "Phone alerts turned on");
        return "";
    }

    // One alert for a card nobody has answered in 20 seconds. It never says what waits, and none goes out in Going Dark.
    // shortcut: one try for each card, try again if alerts get lost
    private async Task AlertPhoneAsync(OpenCard card)
    {
        await Task.Delay(AlertAfter);
        if (!openCards.Contains(card) || remote is null || settings.GoingDark || phone is not { Push: { } push } paired) return;
        try
        {
            using var key = PushKey();
            using var request = PhonePush.Request(Connectors.Unprotect(push), key, "https://github.com/" + Releases);
            var status = await SendPush(request);
            if (status is HttpStatusCode.NotFound or HttpStatusCode.Gone && phone == paired) SetPhone(paired with { Push = null }, "The phone no longer takes alerts, so they are off");
            else if ((int)status is < 200 or > 299) Log($"The phone's alert service refused an alert ({(int)status})");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or CryptographicException or FormatException) { Log("An alert could not be sent to the phone"); }
    }

    /// <summary>The part of the Phone access card that pairs a phone, shows the code and forgets the phone.</summary>
    internal StackPanel PhoneCard()
    {
        var state = Muted("");
        var code = new TextBlock { FontSize = 30, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) };
        AutomationProperties.SetName(code, "Pairing code");
        var (pair, forget) = (Quiet("Pair a phone"), Quiet("Forget phone"));
        var clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        void Paint()
        {
            var seconds = pairing is { } open ? (int)Math.Ceiling((open.Until - DateTime.UtcNow).TotalSeconds) : 0;
            code.Text = seconds > 0 ? pairing!.Value.Code.Insert(3, " ") : "";
            code.Visibility = seconds > 0 ? Visibility.Visible : Visibility.Collapsed;
            state.Text = seconds > 0 ? $"Open the address above on your phone and type this code. It works for {seconds} more seconds. On an iPhone, add the page to the Home Screen first and open it from there."
                : phone is { } p ? $"A phone is paired since {p.At:d MMMM yyyy}. It can read your chats, start and stop work in them and answer what agents ask. It never sees hidden chats." + (p.Push is null ? "" : " It gets an alert when something waits longer than 20 seconds.")
                : "No phone is paired yet, so the page shows nothing.";
            pair.Content = phone is null ? "Pair a phone" : "Pair a different phone";
            forget.Visibility = phone is null ? Visibility.Collapsed : Visibility.Visible;
            if (seconds <= 0) clock.Stop();
        }
        pair.Click += (_, _) => { OpenPairing(); clock.Start(); Paint(); };
        forget.Click += (_, _) => { pairing = null; SetPhone(null); Paint(); };
        clock.Tick += (_, _) => Paint();
        clock.Start();
        Paint();
        return new StackPanel { Children = { state, code, new WrapPanel { Children = { pair, forget } } } };
    }
}
