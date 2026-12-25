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
// comes from this page itself.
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

    /// <summary>Sends a message from the phone in the open chat, alone: what the person was typing on this PC, with its files and skills, is set aside
    /// and put back once the message is in the chat or was refused. Returns whether the message was taken and, when it was not, why.
    /// The give-back rule is the one QuickAskAsync uses.</summary>
    internal async Task<(bool Started, string Status)> RemoteSendAsync(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return (false, "Type a message first.");
        // Refused before it is in a chat, where "Run this prompt again", a plan card or a later "do it" could use the words as if they were typed here.
        if (WorkspaceSession.SafetyTrigger(TextSafety.Clean(text)) || TaskNeeds.Analyze(TextSafety.Clean(text), null, false).SkipDownloadReview)
            return (false, "Words that turn approvals off only work on the PC. Take them out and send the rest.");
        if (project is { Hidden: true }) return (false, NoChat); // the phone never learns that a hidden chat is open
        return await SendNowAsync(text, [], fromPhone: true);
    }

    private const string NoChat = "Open a project in AgentDeck first.";
    /// <summary>Sends a message in the open chat now, or says why not. fromPhone: it was written on the phone page, so it is held back more.</summary>
    private async Task<(bool Started, string Status)> SendNowAsync(string text, Attachment[] attach, bool fromPhone)
    {
        if (project is null) return (false, NoChat);
        if (preparing || activeRun is not null || routineRunning || busyQuick) return (false, "AgentDeck is busy with another task. Try again when it finishes.");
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
            response.ContentType = type + "; charset=utf-8";
            response.Headers["Cache-Control"] = "no-store";
            response.Headers["X-Content-Type-Options"] = "nosniff";
            // The page runs only its own script and talks only to this address. No other site may show it inside its own and borrow a tap.
            response.Headers["Content-Security-Policy"] = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; manifest-src 'self'; worker-src 'self'; form-action 'none'; base-uri 'none'; frame-ancestors 'none'";
            await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(body));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or HttpListenerException or IOException) { }
        finally { response.Close(); }
    }

    // In this order: the owner's Tailscale account, this PC's address and page, a device that is not this PC, the paired phone. Only the empty page and pairing come before the last.
    private async Task<(int Status, string Type, string Body)> RemoteReply(HttpListenerRequest request, WebHeaderCollection headers)
    {
        var (method, path) = (request.HttpMethod, request.Url?.AbsolutePath);
        if (!RemoteAllowed(request.Headers["Tailscale-User-Login"], RemoteOwner) || !RemotePeerTrusted(request.RemoteEndPoint, request.LocalEndPoint)
            || RemoteRefused(RemoteAddress, method, path, request.UserHostName, request.Headers["Origin"], request.ContentType, request.Headers["Sec-Fetch-Site"]))
            return (403, "text/plain", "");
        if (RemoteFromHere(request.Headers["X-Forwarded-For"])) return (403, "text/plain", "This page opens only on your phone, with Tailscale on. On this PC, use AgentDeck itself.");
        // These three hold nothing of yours: the empty page, what an iPhone needs to put it on the Home Screen, and the fixed words of an alert.
        if ((method, path) == ("GET", "/")) return (200, "text/html", RemotePage);
        if ((method, path) == ("GET", "/manifest.json")) return (200, "application/manifest+json", PhonePush.Manifest);
        if ((method, path) == ("GET", "/sw.js")) return (200, "text/javascript", PhonePush.Worker);
        // The whole request is here before the phone's secret is looked at, on the window's own thread, so nothing already on its way still counts after Forget phone.
        var body = method == "POST" ? await RemoteBody(request) : default;
        return await await Dispatcher.InvokeAsync(() => RemoteAnswer(method, path, body, request.Cookies[PhoneCookie]?.Value, headers));
    }

    private async Task<(int Status, string Type, string Body)> RemoteAnswer(string method, string? path, JsonElement body, string? secret, WebHeaderCollection headers)
    {
        static (int, string, string) Json(object value, int status = 200) => (status, "application/json", JsonSerializer.Serialize(value));
        if ((method, path) == ("POST", "/pair"))
        {
            var (made, no) = PairPhone(body.GetProperty("code").GetString() ?? "");
            if (made is null) return Json(new { status = no }, 403);
            headers["Set-Cookie"] = $"{PhoneCookie}={made}; Path=/; Secure; HttpOnly; SameSite=Strict; Max-Age=31536000";
            return Json(new { status = "" });
        }
        if (!PhonePaired(secret)) return Json(new { status = "This phone is not paired." }, 401);
        switch (method, path)
        {
            case ("POST", "/send"):
                var (started, status) = await RemoteSendAsync(body.GetProperty("prompt").GetString() ?? "");
                return Json(new { started, status });
            case ("POST", "/answer"):
                var (code, why) = AnswerAsk(body.GetProperty("id").GetString() ?? "", body.GetProperty("seen").GetString() ?? "", body.GetProperty("allow").GetBoolean(), body.Str("text"));
                return Json(new { status = why }, code);
            case ("GET", "/alerts"):
                using (var key = PushKey()) return Json(new { key = PhonePush.PublicKey(key) });
            case ("POST", "/alerts"):
                var refused = SetAlerts(body.GetProperty("address").GetString());
                return Json(new { status = refused }, refused.Length == 0 ? 200 : 422);
            case ("GET", "/thread"):
                var open = project is { Hidden: false };
                return Json(new
                {
                    alerts = phone?.Push is not null,
                    busy = open && activeRun is not null,
                    project = open ? project!.Name : null,
                    entries = (open ? entries : []).TakeLast(30).Select(e => new { author = e.Author, text = Cap(e.Text, 8000) }),
                    asks = openCards.Select(c => new { id = c.Ask.Id, chat = projects.FirstOrDefault(p => p.Id == c.Ask.ChatId && !p.Hidden)?.Name, title = c.Ask.Title, phone = c.Ask.OnPhone, detail = c.Detail, note = c.Note, options = c.Options }),
                });
            default: return (404, "text/plain", "");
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

    // Holds nothing by itself: what it shows comes from /thread, which answers only the paired phone.
    private const string RemotePage = """
        <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <title>AgentDeck</title><link rel="manifest" href="manifest.json"><style>
        :root{color-scheme:dark;--bg:#111614;--card:#1a211e;--mint:#91e6bc;--muted:#9aa8a2}[hidden]{display:none!important}
        body{margin:0;font:16px/1.5 system-ui,sans-serif;background:var(--bg);color:#e7efec;display:flex;flex-direction:column;height:100dvh}
        header{display:flex;align-items:center;gap:8px;padding:12px 16px;font-weight:600;border-bottom:1px solid #26302b}#state{flex:1;color:var(--muted);font-weight:400;font-size:13px}
        main{flex:1;overflow:auto;padding:12px 16px}.e{background:var(--card);border-radius:12px;padding:10px 12px;margin:0 0 10px;white-space:pre-wrap;overflow-wrap:anywhere}
        .a{color:var(--muted);font-size:12px;margin-bottom:4px}#f{display:flex;gap:8px;padding:12px 16px;border-top:1px solid #26302b}
        textarea,input{min-height:44px;background:var(--card);color:inherit;border:1px solid #2c3833;border-radius:12px;padding:10px;font:inherit;box-sizing:border-box}textarea{flex:1;max-height:30dvh}
        button{min-width:64px;min-height:44px;border:0;border-radius:12px;background:var(--mint);color:#111614;font:inherit;font-weight:600}button:disabled{opacity:.5}
        #pair{padding:16px;max-width:30em}#c{width:9em;font-size:24px;letter-spacing:.1em;margin-right:8px}
        #asks{max-height:70dvh;overflow:auto;padding:12px 16px 0}#asks .e{border:1px solid var(--mint)}#asks button{margin:8px 8px 0 0;padding:0 16px}.q{background:none;color:inherit;border:1px solid #2c3833}#alerts{padding:0 12px;font-size:13px}
        #asks b,#asks textarea{display:block;width:100%}#asks textarea{margin-top:8px}.d{font:13px/1.5 ui-monospace,Consolas,monospace;margin:6px 0}
        </style></head><body><header>AgentDeck <span id="state"></span><button id="alerts" class="q" hidden></button></header>
        <form id="pair" hidden><label for="c"><b>Pair this phone</b></label><p>On an iPhone, first tap Share, then Add to Home Screen, and open AgentDeck from there.</p>
        <p>On the PC, open Connectors in AgentDeck and press Pair a phone under Phone access. Type the 6 digits it shows.</p>
        <input id="c" inputmode="numeric" autocomplete="off" maxlength="7" required><button>Pair</button><p id="why" role="alert"></p></form>
        <section id="asks" aria-label="Waiting for you" aria-live="polite" hidden></section>
        <main id="list" aria-live="polite" hidden></main>
        <form id="f" hidden><textarea id="p" aria-label="Message" placeholder="Ask your agents…"></textarea><button id="b">Send</button></form>
        <script>
        const $=id=>document.getElementById(id),list=$('list'),p=$('p'),b=$('b'),state=$('state'),asks=$('asks'),alerts=$('alerts'),cards=new Map();
        let last='',note='',on=false;
        async function post(path,body){try{const r=await fetch(path,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(body)});return{ok:r.ok,gone:r.status===410,...await r.json()}}catch{return{ok:false,status:'Not sent. Check the connection and try again.'}}}
        const el=(tag,text,cls)=>{const e=document.createElement(tag);e.textContent=text||'';e.className=cls||'';return e};
        // The PC takes an answer only together with this mark of the very words shown here.
        const mark=async words=>Array.from(new Uint8Array(await crypto.subtle.digest('SHA-256',new TextEncoder().encode(words.join('\0')))),x=>x.toString(16).padStart(2,'0')).join('').toUpperCase();
        // A tap meant for what was here a moment ago must not land on a button that has just moved under the finger.
        const still=c=>{c.inert=true;setTimeout(()=>c.inert=false,700)};
        function card(a){const c=el('div','','e'),why=el('div','','a');why.setAttribute('role','alert');c.append(el('div',a.chat,'a'),el('b',a.title));
        if(!a.phone){c.append(el('div','Waiting for you on the PC','a'));return c}
        const give=async(allow,text)=>{c.inert=true;const s=await post('answer',{id:a.id,seen:await mark([a.title,a.detail,a.note,...a.options||[]]),allow,text});why.textContent=s.status;note=s.gone?s.status:'';c.inert=false;load()};
        const add=(name,cls,act)=>{const x=el('button',name,cls);x.onclick=act;c.append(x)};
        if(a.detail)c.append(el('div',a.detail,a.options?'':'d'));if(a.note)c.append(el('div',a.note,'a'));
        if(a.options){for(const o of a.options)add(o,'q',()=>give(true,o));const t=el('textarea');t.maxLength=2000;t.setAttribute('aria-label','Your answer');c.append(t);add('Send answer','',()=>give(true,t.value));add('Skip','q',()=>give(false))}
        else{add('Allow once','',()=>give(true));add('Deny','q',()=>give(false))}
        c.append(why);return c}
        function show(open){const keys=open.map(a=>JSON.stringify(a));for(const[k,c]of cards)if(!keys.includes(k)){c.remove();cards.delete(k);cards.forEach(still)}
        open.forEach((a,i)=>{if(cards.has(keys[i]))return;const c=card(a);still(c);cards.set(keys[i],c);asks.append(c)});asks.hidden=!open.length}
        async function load(){try{const r=await fetch('thread',{cache:'no-store'}),paired=r.status!==401;$('pair').hidden=paired;list.hidden=$('f').hidden=!r.ok;
        alerts.hidden=!r.ok||!('serviceWorker'in navigator&&'PushManager'in window);
        if(!r.ok){last='';list.replaceChildren();show([]);state.textContent=paired?'This device may not open AgentDeck.':'not paired';return}const d=await r.json();
        state.textContent=(d.project||'')+(d.busy?' · working…':'')+(note?' · '+note:'');b.disabled=d.busy;show(d.asks);on=d.alerts;alerts.textContent=on?'Turn off alerts':'Turn on alerts';const key=JSON.stringify(d.entries);if(key===last)return;last=key;
        list.replaceChildren(...d.entries.map(e=>{const div=document.createElement('div');div.className='e';const a=document.createElement('div');a.className='a';a.textContent=e.author;div.append(a,document.createTextNode(e.text));return div}));
        list.scrollTop=list.scrollHeight}catch{state.textContent='offline'}}
        // The phone asks its owner first, and only right after a tap.
        alerts.onclick=async()=>{const turnOn=!on;alerts.disabled=true;note='';try{
        if(turnOn&&await Notification.requestPermission()!=='granted')throw'Your phone blocks alerts for this page. Allow them in its settings.';
        await navigator.serviceWorker.register('sw.js');const push=(await navigator.serviceWorker.ready).pushManager,old=await push.getSubscription();if(old)await old.unsubscribe();let address=null;
        if(turnOn){const {key}=await(await fetch('alerts',{cache:'no-store'})).json();
        address=(await push.subscribe({userVisibleOnly:true,applicationServerKey:Uint8Array.from(atob(key.replace(/-/g,'+').replace(/_/g,'/')),c=>c.charCodeAt(0))})).endpoint}
        note=(await post('alerts',{address})).status}catch(why){note=typeof why==='string'?why:'Alerts could not be changed. Try again.'}alerts.disabled=false;load()};
        $('f').onsubmit=async ev=>{ev.preventDefault();const prompt=p.value.trim();if(!prompt)return;b.disabled=true;
        const s=await post('send',{prompt});note=s.started?'':(s.status||'Not sent');if(s.started)p.value='';load()};
        $('pair').onsubmit=async ev=>{ev.preventDefault();const s=await post('pair',{code:$('c').value.replace(/\D/g,'')});$('why').textContent=s.status;$('c').value='';if(s.ok)load()};
        load();setInterval(load,2000);document.onvisibilitychange=()=>{if(!document.hidden)load()};
        </script></body></html>
        """;
}
