using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentDeck;

internal sealed record CampaignRecipient(string Email, Dictionary<string, string> Fields);
/// <summary>The connected account a campaign sends from. Account is "agentmail" or "gmail"; Identity is the inbox id or the Composio account name.</summary>
internal sealed record CampaignSender(string Account, string? Identity, string From);

/// <summary>One approved campaign as saved in DeckStore. The recipients and words are a copy of what the person approved, so a later change to the file changes nothing.</summary>
internal sealed class Campaign
{
    public string Id { get; set; } = "";
    public string Project { get; set; } = "";
    public string? AgentId { get; set; }
    public string Account { get; set; } = "";
    public string? Identity { get; set; }
    public string From { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Body { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public int DailyLimit { get; set; }
    public List<CampaignRecipient> Recipients { get; set; } = [];
    public int Invalid { get; set; }
    public int Duplicate { get; set; }
    public int Suppressed { get; set; }
    /// <summary>The next recipient. Moved past one before it is sent, so nobody is ever sent twice.</summary>
    public int Next { get; set; }
    public int Sent { get; set; }
    public Dictionary<string, int> Failures { get; set; } = [];
    public bool Sending { get; set; }
    /// <summary>running, waiting (daily limit), paused (something failed), stopped (by the person) or done.</summary>
    public string State { get; set; } = "running";
    public string? Why { get; set; }
    public DateTimeOffset? ResumeAt { get; set; }
}

/// <summary>Email campaigns: one approval, then one message per recipient through the account's ordinary send call, paced and capped. Nothing here logs addresses or words.</summary>
internal static class EmailCampaigns
{
    public const string Footer = "Reply STOP or unsubscribe and you will not get more of these.";
    public const int DefaultDailyLimit = 400, GmailLimit = 450, OtherLimit = 10_000, MaxRecipients = 10_000, MaxBody = 6000, MaxSubject = 300;
    private const string Saved = "email-campaigns", Blocked = "email-suppressed";
    private const string Unconfirmed = "no clear answer, may have been sent", Rejected = "rejected by the provider";

    internal static List<Campaign> All(DeckStore store) => store.Load<List<Campaign>>(Saved, []);
    internal static Campaign? Find(DeckStore store, string id) => All(store).FirstOrDefault(c => c.Id == id);

    internal static void Save(DeckStore store, Campaign campaign)
    {
        var all = All(store);
        var at = all.FindIndex(c => c.Id == campaign.Id);
        if (at < 0) all.Add(campaign);
        else
        {
            if (all[at].State == "stopped" && campaign.State != "done") campaign.State = "stopped"; // Stop wins over a send that was under way
            all[at] = campaign;
        }
        store.Save(Saved, all);
    }

    /// <summary>Sets a saved campaign's state, past the rule that a stop is kept.</summary>
    internal static Campaign? Set(DeckStore store, string id, string state, string? why = null)
    {
        var all = All(store);
        if (all.FirstOrDefault(c => c.Id == id) is not { } campaign) return null;
        campaign.State = state; campaign.Why = why; campaign.ResumeAt = null;
        store.Save(Saved, all);
        return campaign;
    }

    internal static HashSet<string> Suppressed(DeckStore store) => new(store.Load<List<string>>(Blocked, []), StringComparer.OrdinalIgnoreCase);
    internal static void SaveSuppressed(DeckStore store, IEnumerable<string> addresses) =>
        store.Save(Blocked, addresses.Select(a => a.Trim().ToLowerInvariant()).Where(Valid).Distinct().ToList());
    internal static bool Suppress(DeckStore store, string address)
    {
        if (!Valid(address.Trim())) return false;
        SaveSuppressed(store, Suppressed(store).Append(address));
        return true;
    }

    /// <summary>One plain address with a dotted domain, so a cell can never become two recipients.</summary>
    internal static bool Valid(string address)
    {
        if (address.Any(c => char.IsWhiteSpace(c) || c is ',' or ';' or '<' or '>')) return false;
        try { Communications.Recipient("email", address); }
        catch (InvalidOperationException) { return false; }
        return address[(address.LastIndexOf('@') + 1)..].Contains('.');
    }

    private static string Column(string name) => Regex.Replace(name.Trim().ToLowerInvariant(), @"[^\p{L}\p{N}]+", "_").Trim('_');

    internal static (List<CampaignRecipient> Keep, int Invalid, int Duplicate, int Suppressed, string[] Columns) Recipients(string csv, HashSet<string> suppressed)
    {
        csv = csv.TrimStart('\uFEFF');
        // The CSV reader works line by line: a value that spans two lines would end up in the wrong columns.
        if (csv.Split('\n').Any(line => line.Count(c => c == '"') % 2 != 0))
            throw new InvalidOperationException("A value in the list spans two lines or has an unmatched quote. Keep each recipient on one line.");
        var rows = DocumentMaker.Rows(csv);
        var columns = rows.Count > 0 ? rows[0].Select(Column).ToArray() : [];
        var email = Array.IndexOf(columns, "email");
        if (email < 0) throw new InvalidOperationException("The list needs a header row with an email column.");
        var keep = new List<CampaignRecipient>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int invalid = 0, duplicate = 0, blocked = 0;
        foreach (var row in rows.Skip(1))
        {
            var address = email < row.Length ? row[email].Trim() : "";
            if (!Valid(address)) { invalid++; continue; }
            if (!seen.Add(address)) { duplicate++; continue; }
            if (suppressed.Contains(address)) { blocked++; continue; }
            var fields = new Dictionary<string, string>();
            for (var i = 0; i < columns.Length && i < row.Length; i++) fields[columns[i]] = row[i];
            keep.Add(new(address, fields));
        }
        return (keep, invalid, duplicate, blocked, columns);
    }

    private static readonly Regex Placeholder = new(@"\{\{\s*([^{}|]+?)\s*(?:\|([^{}]*))?\}\}");

    /// <summary>Fills {{column}} and {{column|default}} from one row. A missing or empty value takes the default, else nothing.</summary>
    internal static string Fill(string template, Dictionary<string, string> fields) => Placeholder.Replace(template, m =>
        fields.TryGetValue(Column(m.Groups[1].Value), out var value) && value.Length > 0 ? value : m.Groups[2].Value.Trim());

    internal static (string Subject, string Text) Message(Campaign campaign, CampaignRecipient to) =>
        (Regex.Replace(Fill(campaign.Subject, to.Fields), @"[\r\n]+", " ").Trim(), Fill(campaign.Body, to.Fields).TrimEnd() + "\n\n" + Footer);

    private static void Check(string subject, string body)
    {
        if (string.IsNullOrWhiteSpace(subject) || subject.Length > MaxSubject) throw new InvalidOperationException($"Give a subject of at most {MaxSubject} characters.");
        if (string.IsNullOrWhiteSpace(body) || body.Length > MaxBody) throw new InvalidOperationException($"Give a body of at most {MaxBody:N0} characters.");
    }

    private static DateTimeOffset[] Recent(DeckStore store, string key, DateTimeOffset now) =>
        store.Load<List<DateTimeOffset>>(key, []).Where(t => t > now.AddHours(-24)).Order().ToArray();
    private static string LogKey(string account, string? identity) => "email-sent-log:" + account + ":" + identity;

    private static string Duration(int count, int limit, int today)
    {
        if (count <= today)
        {
            var minutes = Math.Max(1, (int)Math.Ceiling(count * 7.5 / 60));
            return $"about {minutes} minute{(minutes == 1 ? "" : "s")}";
        }
        var days = 1 + (int)Math.Ceiling((count - today) / (double)limit);
        return $"about {days} days, because of the daily limit";
    }

    /// <summary>Checks the list, asks once and saves the campaign. Run is the id to start sending, null when nothing is to be sent. Nothing is sent here.</summary>
    internal static async Task<(string Reply, string? Run)> StartAsync(DeckStore store, JsonObject args, CampaignSender sender, string projectId, string? agentId, string csv,
        Func<string, string, JsonObject, Task<bool>> approve, DateTimeOffset? at = null)
    {
        var subject = args["subject"]?.ToString() ?? "";
        var body = args["body"]?.ToString() ?? "";
        Check(subject, body);
        var limit = int.TryParse(args["daily_limit"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var asked) && asked > 0 ? asked : DefaultDailyLimit;
        limit = Math.Min(limit, sender.Account == "gmail" ? GmailLimit : OtherLimit);
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { sender.Account, sender.Identity ?? "", subject, body, csv }))));
        var earlier = All(store).LastOrDefault(c => c.Project == projectId && c.Fingerprint == fingerprint);
        if (earlier is { State: not "done" })
        {
            if (earlier.State == "running") return ($"This campaign is already under way. {Summary(earlier)}", earlier.Id);
            if (earlier.State == "stopped" && !await approve("Resume the campaign you stopped?", "You stopped this campaign. Send to the rest of the list?",
                    new JsonObject { ["summary"] = Summary(earlier) })) return ("Error: the user declined. Nothing more was sent.", null);
            var resumed = Set(store, earlier.Id, "running")!;
            return ($"Resumed without sending anyone twice. {Summary(resumed)}", resumed.Id);
        }
        var (keep, invalid, duplicate, suppressed, columns) = Recipients(csv, Suppressed(store));
        var dropped = $"{invalid} invalid, {duplicate} duplicate, {suppressed} on the do-not-email list";
        if (keep.Count == 0) return ($"Error: no one to send to. Dropped: {dropped}.", null);
        if (keep.Count > MaxRecipients) return ($"Error: the list has more than {MaxRecipients:N0} recipients. Split it.", null);
        var campaign = new Campaign
        {
            Id = Guid.NewGuid().ToString("N")[..8], Project = projectId, AgentId = agentId, Account = sender.Account, Identity = sender.Identity, From = sender.From,
            Subject = subject, Body = body, Fingerprint = fingerprint, DailyLimit = limit, Recipients = keep, Invalid = invalid, Duplicate = duplicate, Suppressed = suppressed,
        };
        string Sample(int i)
        {
            var (s, text) = Message(campaign, keep[i]);
            return $"To: {keep[i].Email}\nSubject: {s}\n\n{(text.Length > 1500 ? text[..1500] + "\n[cut in this preview]" : text)}";
        }
        var missing = Placeholder.Matches(subject + "\n" + body).Select(m => m.Groups[1].Value).Where(n => !columns.Contains(Column(n))).Distinct().ToArray();
        var today = Math.Max(0, limit - Recent(store, LogKey(sender.Account, sender.Identity), at ?? DateTimeOffset.Now).Length);
        var summary = $"{keep.Count:N0} recipients, one email each. Dropped: {dropped}.\nDaily limit {limit}. Sending takes {Duration(keep.Count, limit, today)}." +
            (missing.Length > 0 ? "\nThe list has no column for: " + string.Join(", ", missing) + ". The default, or nothing, is used." : "") +
            (earlier is not null ? "\nThis exact campaign already finished once. Allowing it sends it to these people again." : "") +
            "\nEvery email ends with: " + Footer +
            (sender.Account == "gmail" ? "\nGmail through Composio cannot add a List-Unsubscribe header." : "") +
            "\n\nFirst recipient\n" + Sample(0) + (keep.Count > 1 ? "\n\nAnother recipient\n" + Sample(1) : "");
        var card = new JsonObject { ["campaign"] = true, ["from_identity"] = sender.From, ["to"] = $"{keep.Count} recipients", ["subject"] = subject, ["text"] = body, ["summary"] = summary };
        if (!await approve("Approve email campaign", "One approval sends the whole campaign. Check the sender, words and numbers.", card))
            return ("Error: the user declined the campaign. Nothing was sent.", null);
        // The card's subject and body can be edited; what the person left there is what goes out.
        campaign.Subject = card["subject"]?.ToString() ?? "";
        campaign.Body = card["text"]?.ToString() ?? "";
        Check(campaign.Subject, campaign.Body);
        Save(store, campaign);
        return ($"Campaign {campaign.Id} approved: {keep.Count:N0} recipients from {sender.From}. Dropped: {dropped}. It sends in the background, about one email every 5 to 10 seconds, " +
            $"at most {limit} a day. Use email_campaign_status to report progress or stop it. Do not send these emails yourself.", campaign.Id);
    }

    /// <summary>Whether a send failed because of the account (sign-in or quota), so every further one would fail too.</summary>
    // A recipient the provider refuses (blocked, bounced before, suppressed) is that recipient's failure, not the account's, so it does not pause the campaign.
    internal static bool AccountProblem(string error) =>
        !Regex.IsMatch(error, "MessageRejected|recipient.{0,40}(blocked|suppress|bounce)", RegexOptions.IgnoreCase) && Regex.IsMatch(error,
        @"\b(401|402|403|429)\b|unauthori[sz]|forbidden|authenticat|authori[sz]ation|invalid_grant|quota|rate.?limit|limit (was |has been )?(exceeded|reached)|did not accept that key|not connected|no active connect|token.{0,20}expired|insufficient|suspended",
        RegexOptions.IgnoreCase);

    /// <summary>Sends until the list is done, the daily limit is reached, something goes wrong or it is stopped. Progress is saved around every email.</summary>
    internal static async Task RunAsync(DeckStore store, string id, Func<Campaign, string, string, string, Task> send, Func<Campaign, string?> blocked, CancellationToken stop,
        Func<TimeSpan, CancellationToken, Task>? delay = null, Func<DateTimeOffset>? clock = null)
    {
        delay ??= Task.Delay;
        clock ??= () => DateTimeOffset.Now;
        var failedInARow = 0;
        while (!stop.IsCancellationRequested && Find(store, id) is { State: "running" } campaign)
        {
            if (campaign.Sending) // AgentDeck closed in the middle of this email: never send it again
            {
                campaign.Sending = false;
                Count(campaign, Unconfirmed);
                Save(store, campaign);
            }
            if (campaign.Next >= campaign.Recipients.Count) { campaign.State = "done"; campaign.Why = null; Save(store, campaign); return; }
            if (blocked(campaign) is { } why) { Pause(store, campaign, why); return; }
            var to = campaign.Recipients[campaign.Next];
            if (Suppressed(store).Contains(to.Email)) { campaign.Next++; campaign.Suppressed++; Save(store, campaign); continue; }
            var key = LogKey(campaign.Account, campaign.Identity);
            var recent = Recent(store, key, clock());
            if (recent.Length >= campaign.DailyLimit)
            {
                campaign.State = "waiting";
                campaign.ResumeAt = recent[recent.Length - campaign.DailyLimit].AddHours(24);
                campaign.Why = "the daily limit of " + campaign.DailyLimit + " was reached";
                Save(store, campaign);
                return;
            }
            var (subject, text) = Message(campaign, to);
            campaign.Next++; campaign.Sending = true;
            Save(store, campaign);
            store.Save(key, recent.Append(clock()).ToList());
            try
            {
                await send(campaign, to.Email, subject, text);
                campaign.Sending = false; campaign.Sent++; failedInARow = 0;
                Save(store, campaign);
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or OperationCanceledException or JsonException)
            {
                campaign.Sending = false;
                if (ex is InvalidOperationException && AccountProblem(ex.Message))
                {
                    campaign.Next--; // refused before it went out: this one is tried again on resume
                    Pause(store, campaign, "the account refused the send (sign-in or quota)");
                    return;
                }
                Count(campaign, ex is InvalidOperationException ? Rejected : Unconfirmed);
                if (++failedInARow >= 3) { Pause(store, campaign, "three sends failed in a row"); return; }
                Save(store, campaign);
            }
            if (campaign.Next >= campaign.Recipients.Count) continue;
            try { await delay(TimeSpan.FromMilliseconds(Random.Shared.Next(5000, 10_000)), stop); }
            catch (OperationCanceledException) { return; }
        }
    }

    private static void Count(Campaign campaign, string reason) => campaign.Failures[reason] = campaign.Failures.GetValueOrDefault(reason) + 1;
    private static void Pause(DeckStore store, Campaign campaign, string why) { campaign.State = "paused"; campaign.Why = why; Save(store, campaign); }

    internal static string Summary(Campaign c)
    {
        var failed = c.Failures.Values.Sum();
        var state = c.State switch
        {
            "done" => "finished",
            "waiting" => $"waiting until {c.ResumeAt?.ToLocalTime():g} ({c.Why}); it goes on by itself while AgentDeck is open",
            "paused" => $"paused because {c.Why}; ask to resume it",
            "stopped" => "stopped",
            _ => "running",
        };
        return $"Campaign {c.Id} is {state}. Sent {c.Sent}, failed {failed}" + (failed > 0 ? " (" + string.Join(", ", c.Failures.Select(f => $"{f.Value} {f.Key}")) + ")" : "") +
            $", skipped {c.Invalid + c.Duplicate + c.Suppressed} ({c.Invalid} invalid, {c.Duplicate} duplicate, {c.Suppressed} unsubscribed), remaining {c.Recipients.Count - c.Next}.";
    }

    // ---- the two send calls ----

    /// <summary>One email through AgentMail, by the same call as the communications tool, with the unsubscribe header.</summary>
    internal static async Task SendAgentMailAsync(CommunicationAccount account, string from, string to, string subject, string text, HttpClient? client = null) =>
        await Communications.Act("email", account, "send", new JsonObject { ["to"] = to, ["subject"] = subject, ["text"] = text }, CancellationToken.None, client,
            from.Contains('@') ? new JsonObject { ["List-Unsubscribe"] = $"<mailto:{from}?subject=unsubscribe>" } : null);

    private static async Task<(JsonNode? Result, string? Error)> GmailAsync(string key, string tool, JsonObject arguments, string? account, HttpClient? client)
    {
        var call = new JsonObject { ["tool_slug"] = tool, ["arguments"] = arguments };
        if (account is { Length: > 0 }) call["account"] = account;
        var reply = await Connectors.ConnectCallAsync(key, "COMPOSIO_MULTI_EXECUTE_TOOL", new { tools = new[] { call }, sync_response_to_workbench = false },
            CancellationToken.None, client, whole: true);
        var item = (reply?["data"]?["results"] as JsonArray)?.FirstOrDefault();
        var response = item?["response"];
        var error = item?["error"]?.ToString() ?? (response?["successful"]?.ToString() == "false" ? response["error"]?.ToString() ?? "Gmail refused it" : null)
            ?? (reply?["successful"]?.ToString() == "false" ? reply["error"]?.ToString() ?? "Composio refused it" : null);
        return (response, error is { Length: > 0 } ? error : null);
    }

    /// <summary>One email through the person's Gmail on their Composio connection.</summary>
    internal static async Task SendGmailAsync(string key, string? account, string to, string subject, string text, HttpClient? client = null)
    {
        var (result, error) = await GmailAsync(key, "GMAIL_SEND_EMAIL", new JsonObject { ["recipient_email"] = to, ["subject"] = subject, ["body"] = text, ["is_html"] = false }, account, client);
        if (error is not null) throw new InvalidOperationException("Gmail: " + error);
        if (result is null) throw new JsonException("Gmail gave no result.");
    }

    /// <summary>The Gmail account's own address, which also shows that it is connected. Null when the reply names none.</summary>
    internal static async Task<string?> GmailAddressAsync(string key, string? account, HttpClient? client = null)
    {
        var (result, error) = await GmailAsync(key, "GMAIL_GET_PROFILE", new JsonObject(), account, client);
        if (error is not null) throw new InvalidOperationException("Gmail: " + error);
        return Named(result, "emailAddress");
    }

    private static string? Named(JsonNode? node, string name) => node switch
    {
        JsonObject o => o[name] is JsonValue v && v.TryGetValue<string>(out var text) ? text : o.Select(p => Named(p.Value, name)).FirstOrDefault(t => t is not null),
        JsonArray a => a.Select(n => Named(n, name)).FirstOrDefault(t => t is not null),
        _ => null,
    };
}
