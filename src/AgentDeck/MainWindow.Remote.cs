using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace AgentDeck;

// Phone access: a small page on 127.0.0.1 that `tailscale serve` publishes to your tailnet only (never funnel).
// Requests must carry Tailscale's identity header, which only the serve proxy adds. The proxy adds it to every request from the owner's phone,
// so a change must also carry X-AgentDeck: another site's page cannot add that without a preflight this server never answers.
// The page and its API are in MainWindow.Phone.cs.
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
            var (bytes, type) = await AnswerPhoneAsync(request);
            response.ContentType = type;
            response.Headers["Content-Security-Policy"] = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src 'self'; font-src 'self'; connect-src 'self'; manifest-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
            response.Headers["X-Content-Type-Options"] = "nosniff";
            response.Headers["Referrer-Policy"] = "no-referrer";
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

}
