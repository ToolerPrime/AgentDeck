using AgentDeck;

// Pure logic of the managed llama.cpp runtime: warm-server reuse key, start retries, tool-capable GGUF models. No llama-server is started.
internal static class GgufRuntimeChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); Console.WriteLine("PASS: " + message); }

    public static void Run()
    {
        var a = LocalInference.ServerKey.Of(@"C:\Models\Qwen3.5-4B-Q4_K_M.gguf", 16384);
        Check(a == LocalInference.ServerKey.Of(@"c:\models\qwen3.5-4b-q4_k_m.gguf", 16384), "The same model file and context reuse the warm server, whatever the path's letter case");
        Check(a != LocalInference.ServerKey.Of(@"C:\Models\Other-7B-Q4_K_M.gguf", 16384) && a != LocalInference.ServerKey.Of(@"C:\Models\Qwen3.5-4B-Q4_K_M.gguf", 8192),
            "A different model file or context size restarts the server");

        var tries = 0;
        while (LocalInference.ShouldRetryStart(tries, true)) tries++;
        Check(tries == LocalInference.MaxStartRetries && tries == 2, "A server that exits before it answers is started again on a new port at most twice");
        Check(!LocalInference.ShouldRetryStart(0, false), "A slow load is not retried");

        Check(LocalInference.IdleTimeout == TimeSpan.FromMinutes(10), "The warm server stops after ten idle minutes");

        var gguf = new LocalModel("GGUF · Qwen3.5-4B-Q4_K_M", ["completion", "tools"], Parameters: LocalServers.Size("Qwen3.5-4B-Q4_K_M"), ContextTokens: LocalInference.ManagedContext) { GgufPath = @"C:\Models\x.gguf" };
        Check(gguf.Parameters == 4 && !gguf.Vision && !gguf.ViaOllama, "A GGUF model's size is read from its name and it does not claim vision");
        Check(LocalWorker.Supports(gguf) && CapabilityRouter.Exclusion(gguf, new Settings(), TaskNeeds.Analyze("download the latest 7zip installer", null, false)) is null, "A GGUF model can take a tool task");
        Check(LocalInference.ChatFor(gguf).Method.Name == nameof(LocalInference.ToolChatAsync), "GGUF tool steps go to llama.cpp, not Ollama");

        using var cutOff = new System.Net.Http.HttpResponseMessage { Content = new System.Net.Http.StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"Half\"},\"finish_reason\":\"length\"}]}\ndata: [DONE]\n") };
        Check(LocalInference.ReadCompletionAsync(cutOff, _ => { }, CancellationToken.None).GetAwaiter().GetResult().Text.Contains("length limit"), "A streamed reply stopped by the token limit says so");

        using var thought = new System.Net.Http.HttpResponseMessage { Content = new System.Net.Http.StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"<think>\\nmaybe elppa</think>\\n\\nelppa\"},\"finish_reason\":\"stop\"}]}\ndata: [DONE]\n") };
        Check(LocalInference.ReadCompletionAsync(thought, _ => { }, CancellationToken.None).GetAwaiter().GetResult().Text == "elppa", "A GGUF or local server reply keeps only the answer, not the reasoning");
    }
}
