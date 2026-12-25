using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace AgentDeck;

internal sealed partial class ProviderProcess : IDisposable
{
    private readonly Process process;
    private readonly Task<string> error;
    private readonly bool killTree;

    /// <param name="stranger">A program the person added, which AgentDeck knows nothing about: no secret from this PC's settings reaches it, it ends with AgentDeck, and only the start of its error output is kept.</param>
    public ProviderProcess(string command, string cwd, IEnumerable<string> args, IReadOnlyDictionary<string, string>? environment = null, bool withoutConnectorSecrets = false, bool killTree = true, bool stranger = false)
    {
        this.killTree = killTree; // false for a worker that opens apps for the user: ending it must not close their windows
        var executable = Path.IsPathFullyQualified(command) && File.Exists(command) ? command : ToolPath.Find(command);
        var start = new ProcessStartInfo(executable ?? throw new InvalidOperationException($"{command} executable was not found."))
        {
            WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var key in start.Environment.Keys.ToArray())
        {
            if ((command == "git" && key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)) || key.StartsWith("OPENAI_", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("ANTHROPIC_", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("CLAUDE_CODE_", StringComparison.OrdinalIgnoreCase) ||
                key is "CODEX_API_KEY" or "CLAUDECODE" or "OTEL_EXPORTER_OTLP_HEADERS" ||
                (withoutConnectorSecrets && key.StartsWith("AGENTDECK_", StringComparison.OrdinalIgnoreCase)))
                start.Environment.Remove(key);
        }
        if (stranger) WithoutSecrets(start.Environment);
        // The delegation chain survives the scrub above and names the agent being started, so its own delegate_task calls cannot loop back.
        DelegationChain.Current.Stamp(start.Environment, Path.GetFileNameWithoutExtension(command).ToLowerInvariant());
        if (command == "claude")
        {
            start.Environment["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1";
            start.Environment["DISABLE_AUTOUPDATER"] = "1";
        }
        if (environment is not null)
            foreach (var (key, value) in environment) start.Environment[key] = value;
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {command}.");
        if (stranger) ProcessJob.Assign(process);
        error = stranger ? StartOfAsync(process.StandardError) : process.StandardError.ReadToEndAsync();
    }

    /// <summary>Takes out every setting that is named or shaped like a secret. shortcut: an agent that signs in with a key kept in a Windows variable cannot see it, upgrade when an added agent can be given its own key.</summary>
    internal static void WithoutSecrets(IDictionary<string, string?> environment)
    {
        foreach (var (key, value) in environment.ToArray())
            if (SecretName().IsMatch(key) || value is not null && (TextSafety.Clean(value) != value || AddressWithPassword().IsMatch(value))) environment.Remove(key);
    }
    [System.Text.RegularExpressions.GeneratedRegex(@"(?i)key|token|secret|passw|passphrase|credential|(?:^|_)(?:pwd|pat|auth|cookie|dsn)(?:_|$)|connection_?string")]
    private static partial System.Text.RegularExpressions.Regex SecretName();
    [System.Text.RegularExpressions.GeneratedRegex(@"://[^\s/@:]*:[^\s/@]+@")]
    private static partial System.Text.RegularExpressions.Regex AddressWithPassword();

    // The rest is read and thrown away, so a program that never stops writing neither waits for us nor fills the memory.
    private static async Task<string> StartOfAsync(StreamReader from)
    {
        var kept = new StringBuilder();
        var buffer = new char[4096];
        try
        {
            while (await from.ReadAsync(buffer.AsMemory()).ConfigureAwait(false) is > 0 and var read)
                if (kept.Length < 4000) kept.Append(buffer, 0, read);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        return kept.ToString();
    }

    private byte[] bytes = [];
    private int at, end;
    /// <summary>The next line, or null at the end. For a program AgentDeck does not know: a line longer than max ends the run instead of filling the memory.</summary>
    public async Task<string?> ReadLineAsync(int max, CancellationToken ct)
    {
        using var kill = ct.Register(Kill);
        using var line = new MemoryStream();
        if (bytes.Length == 0) bytes = new byte[32768];
        while (true)
        {
            if (at == end)
            {
                (at, end) = (0, 0);
                end = await process.StandardOutput.BaseStream.ReadAsync(bytes, ct);
                ct.ThrowIfCancellationRequested();
                if (end == 0) return line.Length == 0 ? null : Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length);
            }
            var found = Array.IndexOf(bytes, (byte)'\n', at, end - at);
            var until = found < 0 ? end : found;
            line.Write(bytes, at, until - at);
            at = found < 0 ? end : found + 1;
            if (line.Length > max) throw new InvalidOperationException("It sent more at once than AgentDeck reads.");
            if (found >= 0) return Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length);
        }
    }

    public Task SendAsync(object message, CancellationToken ct) =>
        process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), ct);

    public async Task WriteAndCloseAsync(string input, CancellationToken ct)
    {
        await process.StandardInput.WriteAsync(input.AsMemory(), ct);
        process.StandardInput.Close();
    }

    public Task<string> Errors => error;
    public bool Ended => process.HasExited;
    // Redirected stdout is a synchronous pipe on Windows, so a token alone cannot interrupt a read from a silent child. Kill it instead.
    public async Task<string?> ReadLineAsync(CancellationToken ct)
    {
        using var kill = ct.Register(Kill);
        var line = await process.StandardOutput.ReadLineAsync(ct);
        ct.ThrowIfCancellationRequested();
        return line;
    }

    public async Task<string> ReadAllAsync(CancellationToken ct)
    {
        using var kill = ct.Register(Kill);
        var text = await process.StandardOutput.ReadToEndAsync(ct);
        ct.ThrowIfCancellationRequested();
        return text;
    }

    private void Kill()
    {
        try { if (!process.HasExited) process.Kill(killTree); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    public async Task<int> ExitAsync(CancellationToken ct)
    {
        await process.WaitForExitAsync(ct);
        return process.ExitCode;
    }

    public async Task<Exception> FailureAsync(string label, CancellationToken ct)
    {
        var detail = TextSafety.Clean((await error.WaitAsync(ct)).Trim());
        return new InvalidOperationException(detail.Length == 0 ? $"{label} ended unexpectedly." : $"{label}: {detail[..Math.Min(700, detail.Length)]}");
    }

    public void Dispose()
    {
        try { Kill(); }
        finally { process.Dispose(); }
    }
}

internal static class Wire
{
    public static JsonElement Get(this JsonElement node, string key) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var value) ? value : default;
    public static string? Str(this JsonElement node, string key) =>
        node.Get(key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    public static int? Int(this JsonElement node, string key) =>
        node.Get(key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;
    public static bool True(this JsonElement node, string key) => node.Get(key).ValueKind == JsonValueKind.True;
    public static IEnumerable<JsonElement> Items(this JsonElement node) =>
        node.ValueKind == JsonValueKind.Array ? node.EnumerateArray().ToArray() : [];
}

internal static partial class TextSafety
{
    [System.Text.RegularExpressions.GeneratedRegex(
        @"(?im)-----BEGIN [^-]*PRIVATE KEY-----[\s\S]*?-----END [^-]*PRIVATE KEY-----|\b(?:sk-(?:ant-|proj-)?[A-Za-z0-9_-]{16,}|gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|AKIA[A-Z0-9]{16}|eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,})\b|(?<=Bearer )[A-Za-z0-9._~-]{12,}|(?<=(?:api[_-]?key|password|secret|access[_-]?token)[ \t]{0,8}[=:][ \t]{0,8})[^\s,;]{8,}")]
    private static partial System.Text.RegularExpressions.Regex Secrets();

    public static string Clean(string text) => Secrets().Replace(text, "[redacted]");

    // Reasoning models wrap their scratch work in <think>…</think> (the opening tag is sometimes missing). Show only the answer.
    public static string Answer(string text)
    {
        var end = text.LastIndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        if (end >= 0)
            return text[(end + "</think>".Length)..].Trim();
        var start = text.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        return start >= 0 ? text[..start].Trim() : text;
    }

    public static string Thinking(string text)
    {
        var end = text.LastIndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        var start = text.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        var from = start >= 0 && (end < 0 || start < end) ? start + "<think>".Length : 0;
        return end >= 0 ? text[from..end].Trim() : start >= 0 ? text[from..].Trim() : "";
    }
}
