using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace AgentDeck;

// Phone access: a small page on 127.0.0.1 that `tailscale serve` publishes to your tailnet only (never funnel).
// Requests must carry Tailscale's identity header, which only the serve proxy adds; a browser page cannot forge it
// cross-origin without a preflight this server never answers.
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
    // The header alone can be typed by any program on this PC; the connection must also come from the Tailscale service. Tests swap this out.
    internal Func<IPEndPoint?, IPEndPoint?, bool> RemotePeerTrusted = LoopbackPeer.FromService;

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
        if (project is null) return (false, "Open a project in AgentDeck first.");
        if (preparing || activeRun is not null || routineRunning || busyQuick) return (false, "AgentDeck is busy with another task. Try again when it finishes.");
        var chat = project.Id;
        var typed = Prompt.Text; var files = draft.ToArray(); var skills = selectedSkills;
        bool restored = false, sent = false;
        // Runs once: when the message is in the chat, or when the send ends without one.
        void Restore()
        {
            if (restored) return;
            restored = true;
            sent = activeRun is not null || !Prompt.Text.StartsWith(text, StringComparison.Ordinal); // the composer gives back a message it did not take
            var since = sent ? Prompt.Text : Prompt.Text[text.Length..].TrimStart('\r', '\n');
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
        }
        draft.Clear(); RefreshDraft();
        selectedSkills = []; RefreshSkillsLabel();
        Prompt.Text = text;
        var send = SubmitWithModeAsync(default, Restore);
        // A project run keeps the composer until it ends, so the draft goes back as soon as that run has the message. The phone is answered then too, not when the run ends.
        while (!restored && !send.IsCompleted)
        {
            if (liveObjectives.ContainsKey(chat)) Restore();
            else await Task.Delay(100);
        }
        Restore();
        if (send.IsFaulted) return (false, "Could not send: " + ShortError(send.Exception!.GetBaseException()));
        return (sent, sent ? "" : ComposerStatus.Text is { Length: > 0 } why ? why : "The message was not sent.");
    }

    private async Task ServeRemote(HttpListenerContext context)
    {
        var (request, response) = (context.Request, context.Response);
        try
        {
            if (!RemoteAllowed(request.Headers["Tailscale-User-Login"], RemoteOwner) || !RemotePeerTrusted(request.RemoteEndPoint, request.LocalEndPoint))
            {
                response.StatusCode = 403;
                return;
            }
            string body, type = "application/json";
            if (request.HttpMethod == "POST" && request.Url?.AbsolutePath == "/send")
            {
                using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
                var prompt = JsonDocument.Parse(await reader.ReadToEndAsync()).RootElement.GetProperty("prompt").GetString() ?? "";
                var (started, status) = await await Dispatcher.InvokeAsync(() => RemoteSendAsync(prompt));
                body = JsonSerializer.Serialize(new { started, status });
            }
            else if (request.Url?.AbsolutePath == "/thread")
                body = await Dispatcher.InvokeAsync(() => JsonSerializer.Serialize(new
                {
                    busy = activeRun is not null,
                    project = project?.Name,
                    entries = entries.TakeLast(30).Select(e => new { author = e.Author, text = Cap(e.Text, 8000) }),
                }));
            else
                (body, type) = (RemotePage, "text/html; charset=utf-8");
            var bytes = Encoding.UTF8.GetBytes(body);
            response.ContentType = type;
            response.Headers["Cache-Control"] = "no-store";
            await response.OutputStream.WriteAsync(bytes);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or HttpListenerException or IOException)
        {
            response.StatusCode = 400;
        }
        finally { response.Close(); }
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

    private const string RemotePage = """
        <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <title>AgentDeck</title><style>
        :root{color-scheme:dark;--bg:#111614;--card:#1a211e;--mint:#91e6bc;--muted:#9aa8a2}
        body{margin:0;font:16px/1.5 system-ui,sans-serif;background:var(--bg);color:#e7efec;display:flex;flex-direction:column;height:100dvh}
        header{padding:12px 16px;font-weight:600;border-bottom:1px solid #26302b}#state{color:var(--muted);font-weight:400;font-size:13px}
        main{flex:1;overflow:auto;padding:12px 16px}.e{background:var(--card);border-radius:12px;padding:10px 12px;margin:0 0 10px;white-space:pre-wrap;overflow-wrap:anywhere}
        .a{color:var(--muted);font-size:12px;margin-bottom:4px}form{display:flex;gap:8px;padding:12px 16px;border-top:1px solid #26302b}
        textarea{flex:1;min-height:44px;max-height:30dvh;background:var(--card);color:inherit;border:1px solid #2c3833;border-radius:12px;padding:10px;font:inherit}
        button{min-width:64px;min-height:44px;border:0;border-radius:12px;background:var(--mint);color:#111614;font-weight:600}button:disabled{opacity:.5}
        </style></head><body><header>AgentDeck <span id="state"></span></header><main id="list" aria-live="polite"></main>
        <form id="f"><textarea id="p" aria-label="Message" placeholder="Ask your agents…"></textarea><button id="b">Send</button></form>
        <script>
        const list=document.getElementById('list'),p=document.getElementById('p'),b=document.getElementById('b'),state=document.getElementById('state');
        let last='',note='';
        async function load(){try{const r=await fetch('thread',{cache:'no-store'});const d=await r.json();
        state.textContent=(d.project||'')+(d.busy?' · working…':'')+(note?' · '+note:'');b.disabled=d.busy;const key=JSON.stringify(d.entries);if(key===last)return;last=key;
        list.replaceChildren(...d.entries.map(e=>{const div=document.createElement('div');div.className='e';const a=document.createElement('div');a.className='a';a.textContent=e.author;div.append(a,document.createTextNode(e.text));return div}));
        list.scrollTop=list.scrollHeight}catch{state.textContent='offline'}}
        document.getElementById('f').onsubmit=async ev=>{ev.preventDefault();const prompt=p.value.trim();if(!prompt)return;b.disabled=true;
        const r=await fetch('send',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({prompt})});
        const s=await r.json();note=s.started?'':(s.status||'Not sent');if(s.started)p.value='';load()};
        load();setInterval(load,2000);
        </script></body></html>
        """;
}
