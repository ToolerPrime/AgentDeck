using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

/// <summary>Where a connection, sign-in, key, engine or tunnel stands. Saved means saved but not checked yet.</summary>
internal enum ConnState { Connected, Saved, NotConnected, Failed, Checking }

internal sealed record ConnStatus(ConnState State, string Text);

/// <summary>The one small chip every connection uses to say its current state in plain words.</summary>
internal static class StatusPill
{
    internal const string Checking = "Checking\u2026";

    internal static Border Make(ConnState state, string text, string subject)
    {
        var pill = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 2, 8, 2), VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left, Child = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 260 } };
        Set(pill, state, text, subject);
        return pill;
    }

    internal static Border Make(ConnStatus status, string subject) => Make(status.State, status.Text, subject);

    internal static void Set(Border pill, ConnStatus status, string subject) => Set(pill, status.State, status.Text, subject);

    internal static void Set(Border pill, ConnState state, string text, string subject)
    {
        var label = (TextBlock)pill.Child;
        label.Text = text;
        pill.Tag = state;
        pill.ToolTip = text; // a long reason is trimmed in the chip
        Color? tint = state switch
        {
            ConnState.Connected => Color.FromRgb(0x41, 0xCB, 0x7E),
            ConnState.Failed => Color.FromRgb(0xFF, 0x61, 0x61),
            ConnState.Saved or ConnState.Checking => Color.FromRgb(0xE5, 0xB5, 0x67),
            _ => null,
        };
        if (tint is { } c) { label.Foreground = new SolidColorBrush(c); pill.Background = new SolidColorBrush(Color.FromArgb(31, c.R, c.G, c.B)); }
        else { label.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); pill.Background = new SolidColorBrush(Color.FromArgb(15, 255, 255, 255)); }
        // "OpenRouter: not connected"; a reason that starts with the service's own name keeps its capital.
        AutomationProperties.SetName(pill, $"{subject}: {(text.Length == 0 || text.StartsWith(subject, StringComparison.Ordinal) ? text : char.ToLowerInvariant(text[0]) + text[1..])}");
    }

    /// <summary>Shows a cached answer at once, else Checking, then the live answer when it lands. Never blocks the window.</summary>
    internal static void Watch(Border pill, string subject, Task<ConnStatus> check, Action<ConnStatus>? landed = null)
    {
        Latest.AddOrUpdate(pill, check);
        if (check.IsCompleted) { var now = LiveCheck.Result(check); Set(pill, now, subject); landed?.Invoke(now); return; }
        Set(pill, ConnState.Checking, Checking, subject);
        check.ContinueWith(t => pill.Dispatcher.InvokeAsync(() =>
        {
            if (Latest.TryGetValue(pill, out var latest) && latest != t) return; // a newer check (another address typed) owns the pill now
            var now = LiveCheck.Result(t); Set(pill, now, subject); landed?.Invoke(now);
        }), TaskScheduler.Default);
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Border, Task<ConnStatus>> Latest = new();
}

/// <summary>Cheap live checks behind the pills: off the UI thread, one per service a minute, never logging or showing a key.</summary>
internal static class LiveCheck
{
    private static readonly ConcurrentDictionary<string, (DateTime At, Task<ConnStatus> Check)> Recent = new();
    internal static readonly TimeSpan Fresh = TimeSpan.FromSeconds(60);

    internal static Task<ConnStatus> Run(string id, Func<Task<ConnStatus>> check)
    {
        if (Recent.TryGetValue(id, out var hit) && DateTime.UtcNow - hit.At < Fresh) return hit.Check;
        var task = Task.Run(check);
        Recent[id] = (DateTime.UtcNow, task);
        return task;
    }

    /// <summary>Drops cached answers for a service after a sign-in, a new key or a disconnect, so the next look checks again.</summary>
    internal static void Forget(string prefix)
    {
        foreach (var id in Recent.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) Recent.TryRemove(id, out _);
    }

    internal static ConnStatus Result(Task<ConnStatus> check) => check.IsCompletedSuccessfully ? check.Result : new(ConnState.Failed, "Check did not finish");

    /// <summary>What an HTTP answer means for a saved key: 2xx connected, 401 or 403 the key failed, no answer could not reach.</summary>
    internal static ConnStatus FromHttp(string service, HttpStatusCode? code) => code switch
    {
        null => new(ConnState.Failed, "Could not reach " + service),
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new(ConnState.Failed, "Key not accepted"),
        { } ok when (int)ok is >= 200 and < 300 => new(ConnState.Connected, "Connected"),
        { } other => new(ConnState.Failed, $"{service} answered {(int)other}"),
    };

    /// <summary>One cheap authenticated GET. The key only ever travels in the Authorization header.</summary>
    internal static async Task<ConnStatus> KeyAsync(string service, string? key, Uri url, HttpMessageHandler? handler = null)
    {
        if (string.IsNullOrWhiteSpace(key)) return new(ConnState.NotConnected, "Not connected");
        try
        {
            using var http = Venice.Client(key, TimeSpan.FromSeconds(8), handler);
            using var answer = await http.GetAsync(url);
            return FromHttp(service, answer.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { return FromHttp(service, null); }
    }

    internal static Task<ConnStatus> OpenRouterKey(string? key, HttpMessageHandler? handler = null) => KeyAsync("OpenRouter", key, new Uri(OpenRouter.Base, "key"), handler);

    internal static Task<ConnStatus> VeniceKey(string? key, HttpMessageHandler? handler = null) => KeyAsync("Venice", key, new Uri(Venice.Base, "api_keys/rate_limits"), handler);

    /// <summary>Obsidian's Local REST API answers GET / with authenticated true or false; nothing answering means Obsidian is closed.</summary>
    internal static async Task<ConnStatus> ObsidianAsync(string? key, HttpMessageHandler? handler = null)
    {
        if (string.IsNullOrWhiteSpace(key)) return new(ConnState.NotConnected, "Optional plugin off");
        foreach (var address in new[] { "https://127.0.0.1:27124/", "http://127.0.0.1:27123/" })
            try
            {
                // The plugin's certificate is self-signed; it is accepted only because this address is this PC's own loopback.
                using var http = Venice.Client(key, TimeSpan.FromSeconds(3), handler ?? new SocketsHttpHandler { UseProxy = false, SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true } }, new Uri(address));
                using var answer = await http.GetAsync("");
                if (answer.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return new(ConnState.Failed, "Key not accepted");
                using var json = JsonDocument.Parse(await answer.Content.ReadAsStringAsync());
                return json.RootElement.TryGetProperty("authenticated", out var signedIn) && signedIn.ValueKind == JsonValueKind.True
                    ? new(ConnState.Connected, "Connected") : new(ConnState.Failed, "Key not accepted");
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException) { }
        return new(ConnState.Failed, "Obsidian not open");
    }

    /// <summary>True when a local server answers HTTP at all (any status), for Ollama, LM Studio and the like.</summary>
    internal static async Task<bool> Answers(Uri url)
    {
        try
        {
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(3) };
            using var answer = await http.GetAsync(url);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { return false; }
    }

    /// <summary>True when something listens on this PC's port, like Tor's SOCKS port.</summary>
    internal static async Task<bool> Listening(int port)
    {
        using var tcp = new TcpClient();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await tcp.ConnectAsync(IPAddress.Loopback, port, limit.Token); return true; }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException) { return false; }
    }
}
