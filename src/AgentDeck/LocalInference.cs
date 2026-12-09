using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace AgentDeck;

internal static class LocalInference
{
    private static string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDeck");

    public static string ModelDirectory => Path.Combine(DataDirectory, "models");

    private static string ServerPath => Path.Combine(DataDirectory, "runtime", "llama.cpp-b13097", "llama-server.exe");

    public static async Task<LocalModel[]> DiscoverAsync(CancellationToken ct)
    {
        var gguf = File.Exists(ServerPath) && Directory.Exists(ModelDirectory)
            ? Directory.EnumerateFiles(ModelDirectory, "*.gguf")
                .Where(path => !Path.GetFileName(path).StartsWith("mmproj", StringComparison.OrdinalIgnoreCase))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .Select(path => new LocalModel($"GGUF · {Path.GetFileNameWithoutExtension(path)}", ["completion"]) { GgufPath = path })
                .ToArray()
            : [];

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            return [.. gguf, .. await OllamaClient.DiscoverAsync(timeout.Token)];
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return gguf;
        }
    }

    public static Task<AgentResult> RunAsync(LocalModel model, string prompt, Attachment[] images,
        Action<string> delta, CancellationToken ct, object? schema = null) =>
        model.GgufPath is null
            ? OllamaClient.RunAsync(model, prompt, images, delta, ct, schema)
            : RunGgufAsync(model.GgufPath, prompt, images, delta, ct, schema);

    private static async Task<AgentResult> RunGgufAsync(string path, string prompt, Attachment[] images,
        Action<string> delta, CancellationToken ct, object? schema)
    {
        if (images.Length != 0)
            throw new InvalidOperationException("This GGUF runtime supports text input.");
        if (!File.Exists(ServerPath) || !File.Exists(path))
            throw new InvalidOperationException("The portable runtime or GGUF file is missing. Refresh local models.");

        using var slot = await OllamaClient.AcquireInferenceSlotAsync(ct);
        ct.ThrowIfCancellationRequested();
        var key = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var port = ReservePort();
        var start = new ProcessStartInfo(ServerPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(ServerPath)!
        };
        foreach (var variable in start.Environment.Keys.Where(name => name.StartsWith("LLAMA_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(variable);
        start.Environment["LLAMA_API_KEY"] = key;
        foreach (var arg in new[] { "--host", "127.0.0.1", "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--model", path, "--ctx-size", "8192", "--parallel", "1", "--no-webui", "--no-slots", "--reasoning-budget", "0" })
            start.ArgumentList.Add(arg);

        using var server = Process.Start(start) ?? throw new InvalidOperationException("Could not start llama.cpp.");
        try
        {
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
                Timeout = Timeout.InfiniteTimeSpan
            };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
            await WaitUntilReadyAsync(server, http, ct);
            using var request = new HttpRequestMessage(HttpMethod.Post, "v1/chat/completions")
            {
                Content = JsonContent.Create(new
                {
                    messages = new[] { new { role = "user", content = LocalSkills.Augment(prompt) } },
                    stream = true,
                    stream_options = new { include_usage = true },
                    temperature = 0.2,
                    max_tokens = 1536,
                    response_format = schema is null ? null : new { type = "json_object", schema }
                }, options: new JsonSerializerOptions
                {
                    DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
                })
            };
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
                throw new InvalidOperationException($"llama.cpp: {TextSafety.Clean(error.Get("error").Str("message") ?? response.StatusCode.ToString())}");
            }
            return await ReadCompletionAsync(response, delta, ct);
        }
        finally
        {
            try
            {
                if (!server.HasExited)
                    server.Kill(entireProcessTree: true);
                await server.WaitForExitAsync();
            }
            catch (InvalidOperationException) when (server.HasExited) { }
        }
    }

    private static int ReservePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
        finally { listener.Stop(); }
    }

    private static async Task WaitUntilReadyAsync(Process server, HttpClient http, CancellationToken ct)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startup.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            while (!server.HasExited)
            {
                try
                {
                    using var response = await http.GetAsync("health", startup.Token);
                    if (response.IsSuccessStatusCode && !server.HasExited)
                        return;
                }
                catch (HttpRequestException) { }
                await Task.Delay(200, startup.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("llama.cpp timed out loading the model.");
        }
        throw new InvalidOperationException($"llama.cpp exited before loading the model (exit code {server.ExitCode}).");
    }

    private static async Task<AgentResult> ReadCompletionAsync(HttpResponseMessage response, Action<string> delta, CancellationToken ct)
    {
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        var text = new StringBuilder();
        int? input = null, output = null;
        while (await reader.ReadLineAsync(ct) is string line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal))
                continue;
            var data = line[5..].Trim();
            if (data == "[DONE]")
            {
                if (string.IsNullOrWhiteSpace(text.ToString()))
                    throw new InvalidOperationException("llama.cpp returned no answer.");
                return new AgentResult(TextSafety.Clean(text.ToString()), input, output);
            }
            using var document = JsonDocument.Parse(data);
            var chunk = document.RootElement;
            if (chunk.Get("error").Str("message") is string message)
                throw new InvalidOperationException($"llama.cpp: {TextSafety.Clean(message)}");
            if (chunk.Get("choices").Items().FirstOrDefault().Get("delta").Str("content") is { Length: > 0 } content)
            {
                text.Append(content);
                delta(content);
            }
            input = chunk.Get("usage").Int("prompt_tokens") ?? input;
            output = chunk.Get("usage").Int("completion_tokens") ?? output;
        }
        throw new InvalidOperationException("llama.cpp stream ended before completion.");
    }
}
