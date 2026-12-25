using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace AgentDeck;

// Phone access: a small page on 127.0.0.1 that `tailscale serve` publishes to your tailnet only (never funnel).
// Tailscale's proxy adds the identity header to every request from a signed-in device, so also to one that another website open on that phone
// sends. The header says whose phone asks, never which page: RemoteRefused checks that the request names this PC's own address and that a change
// comes from this page itself. MainWindow.Phone.cs has what the page shows and does, Phone/index.html is the page.
public partial class MainWindow
{
    // Tests and a second copy set AGENTDECK_REMOTE_PORT so they do not fight the installed app for the port.
    internal static readonly int RemotePort = int.TryParse(Environment.GetEnvironmentVariable("AGENTDECK_REMOTE_PORT"), out var port) && port is > 1024 and < 65536 ? port : 47821;
    private HttpListener? remote;

    // Only the tailnet account that turned phone access on: a tailnet can hold other people, and shared machines reach it too.
    internal static bool RemoteAllowed(string? login, string? owner) =>
        !string.IsNullOrWhiteSpace(login) && !string.IsNullOrWhiteSpace(owner) && string.Equals(login.Trim(), owner.Trim(), StringComparison.OrdinalIgnoreCase);
    private string? remoteOwner; // read on request threads, so kept in memory; loaded with the connectors
    internal string? RemoteOwner { get => remoteOwner; set { remoteOwner = value; store.Save("remote-owner", value); } }
    // The work going on now comes from a message from the phone. An async local, so it also holds in what that message starts later, such as a goal's first run.
    internal static readonly AsyncLocal<bool> FromPhone = new();
    private string? remoteAddress; // where Tailscale serves the page, such as https://pc.example.ts.net/; the only place requests may name
    internal string? RemoteAddress { get => remoteAddress; set { remoteAddress = value; store.Save("remote-address", value); } }
    // The header alone can be typed by any program on this PC; the connection must also come from the Tailscale service. Tests swap this out.
    internal Func<IPEndPoint?, IPEndPoint?, bool> RemotePeerTrusted = LoopbackPeer.FromService;

    /// <summary>Whether a request is refused for where it was sent or which page sent it. The browser writes these headers itself and no page can change
    /// them. Another name in Host is a hostile site that points at this PC. A change must come from this page: the browser names it in Origin and, when it
    /// knows how, in Sec-Fetch-Site, and a plain form cannot send JSON. A missing Origin is refused too.</summary>
    internal static bool RemoteRefused(string? address, string method, string? path, string? host, string? origin, string? contentType, string? fetchSite)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var served) || !string.Equals(host, served.Authority, StringComparison.OrdinalIgnoreCase)) return true;
        if ((method, path) == ("GET", "/")) return false; // a link or a bookmark may open the page; everything else is asked for by the page
        if (fetchSite is not (null or "same-origin")) return true;
        return method != "GET" && (method != "POST" || origin != served.GetLeftPart(UriPartial.Authority)
            || !string.Equals(contentType?.Split(';')[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase));
    }

    internal void StartRemote()
    {
        if (remote is not null) return;
        remote = new HttpListener();
        remote.Prefixes.Add($"http://127.0.0.1:{RemotePort}/");
        remote.Start();
        _ = Task.Run(async () =>
        {
            while (remote is { IsListening: true } listener)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync(); }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }
                _ = Task.Run(() => ServeRemote(context));
            }
        });
    }

    internal void StopRemote()
    {
        remote?.Close();
        remote = null;
    }

    /// <summary>Opens a chat on this PC and sends a message from the phone there, alone: what the person was typing on this PC, with its files and skills, is set aside
    /// and put back once the message is in the chat or was refused. Returns whether the message was taken and, when it was not, why.
    /// The give-back rule is the one QuickAskAsync uses.</summary>
    internal async Task<(bool Started, string Status)> RemoteSendAsync(string? chat, string text)
    {
        text = text.Trim();
        if (text.Length == 0) return (false, "Type a message first.");
        // Refused before it is in a chat, where "Run this prompt again", a plan card or a later "do it" could use the words as if they were typed here.
        if (WorkspaceSession.SafetyTrigger(TextSafety.Clean(text)) || TaskNeeds.Analyze(TextSafety.Clean(text), null, false).SkipDownloadReview)
            return (false, "Words that turn approvals off only work on the PC. Take them out and send the rest.");
        return PhoneOpen(chat) is { Length: > 0 } why ? (false, why) : await SendNowAsync(text, [], fromPhone: true);
    }

    private const string PcBusy = "AgentDeck is busy with another task. Try again when it finishes.";
    /// <summary>Sends a message in the open chat now, or says why not. fromPhone: it was written on the phone page, so it is held back more.</summary>
    private async Task<(bool Started, string Status)> SendNowAsync(string text, Attachment[] attach, bool fromPhone)
    {
        if (project is null) return (false, "Open a project in AgentDeck first.");
        if (preparing || activeRun is not null || routineRunning || busyQuick) return (false, PcBusy);
        // A project run keeps the composer until it ends, so the draft goes back as soon as that run has the message. The phone is answered then too, not when the run ends.
        var chat = project.Id;
        ComposerStatus.Text = ""; // the caller hears why its message was not sent, never what stood here before, such as a hidden chat's name
        var (sent, error) = await SendAsideAsync(text, attach, null, () => liveObjectives.ContainsKey(chat) || live.GetValueOrDefault(chat) is { Locked: true }, fromPhone: fromPhone);
        if (error is not null) return (false, "Could not send: " + ShortError(error));
        return (sent, sent ? "" : ComposerStatus.Text is { Length: > 0 } why ? why : "The message was not sent.");
    }

    /// <summary>Sends a message that did not come from the composer. What was typed, attached and picked there comes back as soon as <paramref name="taken"/> says
    /// the message is under way, or when the send ends. A message that was not taken is dropped with its files.</summary>
    private async Task<(bool Sent, Exception? Error)> SendAsideAsync(string text, Attachment[] attached, string? mode, Func<bool> taken, Action? onSent = null, bool fromPhone = false)
    {
        var chat = project!.Id;
        var typed = Prompt.Text; var files = draft.ToArray(); var skills = selectedSkills;
        bool restored = false, sent = false;
        // Runs once: when the message is in the chat, or when the send ends without one.
        void Restore()
        {
            if (restored) return;
            restored = true;
            sent = activeRun is not null || !Prompt.Text.StartsWith(text, StringComparison.Ordinal); // the composer gives back a message it did not take
            var since = sent ? Prompt.Text : Prompt.Text[text.Length..].TrimStart('\r', '\n');
            if (!sent) draft.RemoveAll(attached.Contains);
            if (project?.Id != chat) // the send moved to another chat: the draft waits in its own
            {
                if (typed.Length > 0 || files.Length > 0 || skills.Length > 0) chatDrafts[chat] = (typed, files, skills);
                else chatDrafts.Remove(chat);
                Prompt.Text = since;
            }
            else
            {
                Prompt.Text = typed.Length == 0 || since.Length == 0 ? typed + since : typed + Environment.NewLine + since;
                draft.InsertRange(0, files);
                selectedSkills = skills;
                RefreshSkillsLabel();
            }
            Prompt.CaretIndex = Prompt.Text.Length;
            RefreshDraft();
            if (sent) onSent?.Invoke();
        }
        draft.Clear(); draft.AddRange(attached); RefreshDraft();
        selectedSkills = []; RefreshSkillsLabel();
        Prompt.Text = text;
        FromPhone.Value = fromPhone;
        var send = SubmitWithModeAsync(default, Restore, mode);
        FromPhone.Value = false;
        while (!restored && !send.IsCompleted)
        {
            if (taken()) Restore();
            else await Task.Delay(100);
        }
        // A button's run keeps Fix it off until it ends; the phone does not wait.
        if (onSent is not null || !restored) { try { await send; } catch (Exception) when (send.IsFaulted) { } }
        Restore();
        return (sent, send.IsFaulted ? send.Exception!.GetBaseException() : null);
    }

    private async Task ServeRemote(HttpListenerContext context)
    {
        var response = context.Response;
        response.StatusCode = 400; // unless a reply was worked out
        try
        {
            var (status, type, body) = await RemoteReply(context.Request, response.Headers);
            response.StatusCode = status;
            response.ContentType = type;
            response.Headers["Cache-Control"] = "no-store";
            response.Headers["X-Content-Type-Options"] = "nosniff";
            // The page runs only its own script and talks only to this address. No other site may show it inside its own and borrow a tap.
            response.Headers["Content-Security-Policy"] = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src 'self'; connect-src 'self'; manifest-src 'self'; worker-src 'self'; form-action 'none'; base-uri 'none'; frame-ancestors 'none'";
            await response.OutputStream.WriteAsync(body);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or HttpListenerException or IOException) { }
        finally { response.Close(); }
    }

    // In this order: the owner's Tailscale account, this PC's address and page, a device that is not this PC, the paired phone. Only the empty page and pairing come before the last.
    private async Task<(int Status, string Type, byte[] Body)> RemoteReply(HttpListenerRequest request, WebHeaderCollection headers)
    {
        static (int, string, byte[]) Text(int status, string type, string body) => (status, type + "; charset=utf-8", Encoding.UTF8.GetBytes(body));
        var (method, path) = (request.HttpMethod, request.Url?.AbsolutePath);
        if (!RemoteAllowed(request.Headers["Tailscale-User-Login"], RemoteOwner) || !RemotePeerTrusted(request.RemoteEndPoint, request.LocalEndPoint)
            || RemoteRefused(RemoteAddress, method, path, request.UserHostName, request.Headers["Origin"], request.ContentType, request.Headers["Sec-Fetch-Site"]))
            return Text(403, "text/plain", "");
        if (RemoteFromHere(request.Headers["X-Forwarded-For"])) return Text(403, "text/plain", "This page opens only on your phone, with Tailscale on. On this PC, use AgentDeck itself.");
        // These four hold nothing of yours: the empty page, what a phone needs to put it on the Home Screen, and the fixed words of an alert.
        if ((method, path) == ("GET", "/")) return Text(200, "text/html", PhonePage.Value);
        if ((method, path) == ("GET", "/manifest.json")) return Text(200, "application/manifest+json", PhonePush.Manifest);
        if ((method, path) == ("GET", "/icon.png")) return (200, "image/png", PhoneIcon.Value);
        if ((method, path) == ("GET", "/sw.js")) return Text(200, "text/javascript", PhonePush.Worker);
        // The whole request is here before the phone's secret is looked at, on the window's own thread, so nothing already on its way still counts after Forget phone.
        var body = method == "POST" ? await RemoteBody(request) : default;
        var (status, value) = await await Dispatcher.InvokeAsync(() => RemoteAnswer(method, path, request.QueryString["chat"], body, request.Cookies[PhoneCookie]?.Value, headers));
        var json = JsonSerializer.Serialize(value);
        // The page asks every two seconds and says what it has. The same again is not sent: on mobile data that is nearly all of it.
        return status == 200 && request.QueryString["have"] == PhoneHash(json) ? Text(204, "application/json", "") : Text(status, "application/json", json);
    }

    private async Task<(int Status, object Value)> RemoteAnswer(string method, string? path, string? chat, JsonElement body, string? secret, WebHeaderCollection headers)
    {
        if ((method, path) == ("POST", "/pair"))
        {
            var (made, no) = PairPhone(body.GetProperty("code").GetString() ?? "");
            if (made is null) return (403, new { status = no });
            headers["Set-Cookie"] = $"{PhoneCookie}={made}; Path=/; Secure; HttpOnly; SameSite=Strict; Max-Age=31536000";
            return (200, new { status = "" });
        }
        if (!PhonePaired(secret)) return (401, new { status = "This phone is not paired." });
        switch (method, path)
        {
            case ("GET", "/chats"): return (200, PhoneChats());
            case ("GET", "/thread"): return (200, PhoneThread(chat));
            case ("POST", "/new"): return (200, new { id = AddChat().Id });
            case ("POST", "/send"):
                var (started, status) = await RemoteSendAsync(body.GetProperty("chat").GetString(), body.GetProperty("prompt").GetString() ?? "");
                return (200, new { started, status });
            case ("POST", "/stop"):
                return (200, new { status = PhoneChat(body.GetProperty("chat").GetString()) is { } running && StopRun(running.Id) ? "" : "Nothing is running in this chat." });
            case ("POST", "/answer"):
                var (code, why) = AnswerAsk(body.GetProperty("id").GetString() ?? "", body.GetProperty("seen").GetString() ?? "", body.GetProperty("allow").GetBoolean(), body.Str("text"));
                return (code, new { status = why });
            case ("GET", "/alerts"):
                using (var key = PushKey()) return (200, new { key = PhonePush.PublicKey(key) });
            case ("POST", "/alerts"):
                var refused = SetAlerts(body.GetProperty("address").GetString());
                return (refused.Length == 0 ? 200 : 422, new { status = refused });
            default: return (404, new { });
        }
    }

    // shortcut: a message from the phone is under 1 MB, raise it if someone has to send more
    private static async Task<JsonElement> RemoteBody(HttpListenerRequest request)
    {
        var bytes = new byte[1 << 20];
        var read = await request.InputStream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false);
        return read < bytes.Length ? JsonDocument.Parse(bytes.AsMemory(0, read)).RootElement : throw new InvalidOperationException("The message is too long.");
    }

    /// <summary>The tailnet address of this PC and the login name of the account it is signed in with, from `tailscale status --json`.</summary>
    internal static (string Address, string? Owner) TailscaleSelf(string statusJson)
    {
        var root = JsonDocument.Parse(statusJson).RootElement;
        var self = root.GetProperty("Self");
        var owner = self.TryGetProperty("UserID", out var id) && root.TryGetProperty("User", out var users) && users.TryGetProperty(id.ToString(), out var user)
            && user.TryGetProperty("LoginName", out var login) ? login.GetString() : null;
        return ($"https://{self.GetProperty("DNSName").GetString()?.TrimEnd('.')}/", owner);
    }

    // Runs `tailscale serve --bg` for the local page and returns the tailnet address and the signed-in account.
    internal static async Task<(string Address, string? Owner)> TailscaleServeAsync(bool? on)
    {
        if (ToolPath.Find("tailscale") is not { } exe)
            throw new InvalidOperationException("Tailscale is not installed. Get it at tailscale.com/download and sign in.");
        async Task<string> Run(params string[] args)
        {
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) start.ArgumentList.Add(a);
            using var p = Process.Start(start)!;
            var output = await p.StandardOutput.ReadToEndAsync();
            var error = await p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            if (p.ExitCode != 0) throw new InvalidOperationException("tailscale: " + Cap((error + output).Trim(), 400));
            return output;
        }
        if (on == false)
        {
            await Run("serve", "--https=443", "off");
            return ("", null);
        }
        if (on == true) await Run("serve", "--bg", "--https=443", $"http://127.0.0.1:{RemotePort}"); // null: only read who is signed in
        return TailscaleSelf(await Run("status", "--json"));
    }
}
