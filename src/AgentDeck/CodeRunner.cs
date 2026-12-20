using System.Text.Json;
using System.Text.Json.Nodes;
using Jint;
using Jint.Native;
using Jint.Runtime;

namespace AgentDeck;

/// <summary>Code mode: one run_code call runs a short JavaScript program that calls this task's own workspace tools, so a batch of
/// similar steps costs one model turn instead of many. The script runs in Jint inside AgentDeck with no .NET, file, network or process
/// access of its own; every tool it calls goes through WorkspaceSession.CallAsync, so the task's tool list and approvals still apply.</summary>
internal static class CodeRunner
{
#if !JEV_CORE
    private static readonly Lazy<string> Library = new(() =>
    {
        using var reader = new System.IO.StreamReader(typeof(CodeRunner).Assembly.GetManifestResourceStream("AgentDeck.CodeMode.js")!);
        return reader.ReadToEnd();
    });
#endif
    public const string Tool = "run_code";
    public const int MaxCalls = 30, MaxOutput = 14000;
    public static readonly TimeSpan Limit = TimeSpan.FromMinutes(2);

    public static string Describe(IEnumerable<string> tools) =>
        "Run a short JavaScript program (plain JS or Cloudflare Code Mode async () => { ... }) that calls this task's tools as functions and returns one combined result. " +
        "Use it for batches: opening several pages, reading many files, checking a list. Each tool is tools.<name>(args) with the same arguments " +
        "as calling it directly, and returns its result (parsed JSON when the result is JSON, else text). A failed tool returns a string starting " +
        "with \"Error:\". console.log adds a line to the output. The script's last expression, or the value of return in a top-level function " +
        $"you call, is the result. Up to {MaxCalls} tool calls and {Limit.TotalMinutes:0} minutes. No require, fetch or file access. " +
        "Available tools: " + string.Join(", ", tools) + ".";

    /// <summary>Runs code against invoke, which must refuse run_code itself. Never throws for script errors: they come back as text.</summary>
    public static Task<string> RunAsync(string code, IReadOnlyCollection<string> tools, Func<string, JsonObject, CancellationToken, Task<string>> invoke, CancellationToken ct) =>
        // Jint is synchronous and each tool call blocks on its task; the pool thread keeps that wait off the UI dispatcher the tools run on.
        Task.Run(() => Run(code, tools, invoke, ct), ct);

    static string Run(string code, IReadOnlyCollection<string> tools, Func<string, JsonObject, CancellationToken, Task<string>> invoke, CancellationToken ct)
    {
        var log = new List<string>();
        var logged = 0;
        void Note(string line)
        {
            // Capped as it grows: a looping console.log must not hold memory until the final truncation.
            if (logged > MaxOutput) return;
            logged += line.Length + 1;
            log.Add(logged > MaxOutput ? "[log truncated]" : line);
        }
        var calls = 0;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Limit);
        var engine = new Engine(o => o
            .LimitMemory(64_000_000)
            .LimitRecursion(64)
            .MaxStatements(500_000)
            .TimeoutInterval(Limit)
            .CancellationToken(limit.Token)
            .Strict());
        var bag = new JsObject(engine);
        foreach (var name in tools.Where(t => t != Tool))
        {
            var tool = name;
            bag.Set(tool, new Jint.Runtime.Interop.ClrFunction(engine, tool, (_, args) =>
            {
                if (++calls > MaxCalls) throw new JavaScriptException($"run_code allows {MaxCalls} tool calls per script.");
                var input = args.Length > 0 && !args[0].IsUndefined() && !args[0].IsNull()
                    ? JsonNode.Parse(Stringify(engine, args[0])) as JsonObject ?? []
                    : new JsonObject();
                string result;
                // WaitAsync holds the 2-minute and Stop deadline even for a tool that ignores its token.
                try { result = invoke(tool, input, limit.Token).WaitAsync(limit.Token).GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { result = "Error: " + TextSafety.Clean(ex.Message); }
                Note($"[{tool}] {(result.StartsWith("Error:", StringComparison.Ordinal) ? "failed" : "ok")}");
                return Parse(engine, result);
            }));
        }
        engine.SetValue("tools", bag);
        var console = new JsObject(engine);
        console.Set("log", new Jint.Runtime.Interop.ClrFunction(engine, "log", (_, args) =>
        {
            Note(string.Join(' ', args.Select(a => a.IsString() ? a.AsString() : Stringify(engine, a))));
            return JsValue.Undefined;
        }));
        engine.SetValue("console", console);

        string outcome;
        try
        {
            JsValue value;
#if !JEV_CORE
            if (code.TrimStart().StartsWith("async ", StringComparison.Ordinal) || code.TrimStart().StartsWith("async(", StringComparison.Ordinal))
            {
                if (code.Length > 16000) return "Error: Code Mode script exceeds 16000 characters.";
                engine.Execute(Library.Value);
                value = engine.Invoke("deckRun", code).UnwrapIfPromise(TimeSpan.FromSeconds(1));
            }
            else
#endif
                value = engine.Evaluate(code);
            outcome = value.IsUndefined() ? "(no result)" : value.IsString() ? value.AsString() : Stringify(engine, value);
        }
        catch (PromiseRejectedException) { outcome = "Error: Cloudflare Code Mode rejected the script."; }
        catch (JavaScriptException ex) { outcome = "Error: " + ex.Message; }
        catch (Acornima.ParseErrorException ex) { outcome = "Error: the script did not parse: " + ex.Message; }
        catch (Exception ex) when (ex is TimeoutException or JintException or OperationCanceledException)
        { outcome = "Error: the script stopped: " + (ex is OperationCanceledException or ExecutionCanceledException ? "time limit or task stopped" : ex.Message); }
        var text = $"Tool calls: {calls}\n" + (log.Count > 0 ? string.Join('\n', log) + "\n" : "") + "Result:\n" + outcome;
        return text.Length > MaxOutput ? text[..MaxOutput] + "\n[truncated]" : text;
    }

    static string Stringify(Engine engine, JsValue value) =>
        new Jint.Native.Json.JsonSerializer(engine).Serialize(value) is var json && json.IsString() ? json.AsString() : value.ToString();

    static JsValue Parse(Engine engine, string result)
    {
        var trimmed = result.TrimStart();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
            try { return new Jint.Native.Json.JsonParser(engine).Parse(result); }
            catch (JavaScriptException) { }
        return result;
    }
}
