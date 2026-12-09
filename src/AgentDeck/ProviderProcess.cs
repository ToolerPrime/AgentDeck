using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace AgentDeck;

internal sealed class ProviderProcess : IDisposable
{
    private readonly Process process;
    private readonly Task<string> error;

    public ProviderProcess(string command, string cwd, IEnumerable<string> args, bool useWorkspaceTools = false)
    {
        var start = new ProcessStartInfo(ToolPath.Find(command) ?? throw new InvalidOperationException($"{command} executable was not found."))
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
                key is "CODEX_API_KEY" or "CLAUDECODE" or "OTEL_EXPORTER_OTLP_HEADERS")
                start.Environment.Remove(key);
        }
        if (command == "claude")
        {
            start.Environment["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1";
            start.Environment["DISABLE_AUTOUPDATER"] = "1";
        }
        start.Environment.Remove(EmbeddedBrowserMcp.PipeVariable);
        if (useWorkspaceTools && BrowserTool.EmbeddedPipe is string pipeName)
            start.Environment[EmbeddedBrowserMcp.PipeVariable] = pipeName;
        start.Environment.Remove(GitHubConnector.TokenVariable);
        if (useWorkspaceTools && GitHubConnector.Token is string token)
            start.Environment[GitHubConnector.TokenVariable] = token;
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {command}.");
        error = process.StandardError.ReadToEndAsync();
    }

    public Task SendAsync(object message, CancellationToken ct) =>
        process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), ct);

    public async Task WriteAndCloseAsync(string input, CancellationToken ct)
    {
        await process.StandardInput.WriteAsync(input.AsMemory(), ct);
        process.StandardInput.Close();
    }

    public Task<string> Errors => error;
    public async Task<string?> ReadLineAsync(CancellationToken ct) => await process.StandardOutput.ReadLineAsync(ct);
    public async Task<string> ReadAllAsync(CancellationToken ct) => await process.StandardOutput.ReadToEndAsync(ct);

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
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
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
