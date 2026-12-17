using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDeck;

/// <summary>
/// Runs Ultron's model turns on the user's subscriptions: GPT through the signed-in Codex app-server (ChatGPT plan) and Claude through
/// the signed-in Claude Code CLI (Claude plan). Neither is a tool-calling chat API, so each turn is written out as one prompt that lists
/// Ultron's tools and the conversation so far, and the model answers with one JSON object of text and/or tool calls. Ultron still runs
/// every tool, behind AgentDeck's approvals; the provider runs with its own tools off.
/// </summary>
/// <summary>One way Ultron can think: Codex or Claude, the models to use in order of preference (the first one offered wins; none means the provider's default), and Codex's effort.</summary>
internal sealed record UltronPick(Agent Agent, string[] Models, string Effort);

internal sealed class UltronBridge(UltronPick[] picks, string workspace) : IDisposable
{
    private CodexClient? codex; // one app-server for the whole run; each turn is its own ephemeral thread
    private int current;        // the pick in use; a pick that fails moves the run to the next one for good
    private string? codexModel; // the GPT model chosen for this run, once Codex has listed what it offers
    private bool reported;

    /// <summary>The model this run is thinking with, for the activity line, e.g. "GPT gpt-5.6-terra (medium)".</summary>
    internal string? Using { get; private set; }

    internal static readonly object Schema = new
    {
        type = "object",
        properties = new
        {
            content = new { type = "string" },
            tool_calls = new
            {
                type = "array",
                items = new
                {
                    type = "object",
                    properties = new { name = new { type = "string" }, arguments = new { type = "string" } },
                    required = new[] { "name", "arguments" },
                    additionalProperties = false,
                },
            },
        },
        required = new[] { "content", "tool_calls" },
        additionalProperties = false,
    };

    /// <summary>Makes sure the subscription is signed in (and, for Codex, has plan quota) before Ultron is turned on with it.</summary>
    internal static async Task VerifyAsync(Agent agent, string workspace, CancellationToken ct)
    {
        Directory.CreateDirectory(workspace);
        if (agent == Agent.Claude) { await ClaudeClient.VerifyAsync(workspace, ct); return; }
        using var client = new CodexClient(workspace, useTools: false);
        await client.InitializeAsync(ct);
        var limits = await client.GetLimitsAsync(ct);
        if (!limits.CanRun && !CodexClient.PlanHasRoom(limits.Windows)) throw new InvalidOperationException("Codex: " + limits.Display);
    }

    /// <summary>Passes when at least one of these subscriptions is signed in and has room; otherwise says why each one cannot.</summary>
    internal static async Task VerifyAnyAsync(Agent[] agents, string workspace, CancellationToken ct)
    {
        var why = new List<string>();
        foreach (var agent in agents)
        {
            try { await VerifyAsync(agent, workspace, ct); return; }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception) { why.Add((agent == Agent.Codex ? "GPT: " : "Claude: ") + TextSafety.Clean(ex.Message)); }
        }
        throw new InvalidOperationException(string.Join(" ", why));
    }

    /// <summary>
    /// One model turn: the assistant message (content and OpenAI-style tool_calls) plus token counts. Tries the picks in order; one that
    /// fails (signed out, out of plan, model refused) is dropped for the rest of the run and the next one answers.
    /// </summary>
    internal async Task<(JsonObject Message, int? Input, int? Output)> CompleteAsync(JsonElement messages, JsonElement tools, CancellationToken ct)
    {
        if (picks.Length == 0) throw new InvalidOperationException("Codex and Claude are both paused in Settings, so Ultron has no subscription model to think with.");
        Directory.CreateDirectory(workspace);
        var prompt = TextSafety.Clean(Prompt(messages, tools));
        var failures = new List<string>();
        for (; current < picks.Length; current++)
        {
            var pick = picks[current];
            try
            {
                var result = pick.Agent == Agent.Codex ? await CodexAsync(pick, prompt, ct) : await ClaudeAsync(pick, prompt, ct);
                if (!reported) { reported = true; AgentActivity.Report(ActivityKind.Connector, "Ultron is thinking with " + Using); }
                return (Parse(result.Text), result.InputTokens, result.OutputTokens);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception && current + 1 < picks.Length)
            {
                failures.Add((pick.Agent == Agent.Codex ? "GPT: " : "Claude: ") + TextSafety.Clean(ex.Message));
                Dispose(); // a Codex that failed is not reused; the next pick starts clean
                reported = false;
            }
        }
        throw new InvalidOperationException(string.Join(" ", failures));
    }

    private async Task<AgentResult> CodexAsync(UltronPick pick, string prompt, CancellationToken ct)
    {
        if (codex is null)
        {
            var started = new CodexClient(workspace, useTools: false) { PlanFirst = true };
            try
            {
                await started.InitializeAsync(ct);
                if (pick.Models.Length > 0)
                {
                    string[] offered;
                    try { offered = (await started.ListModelsAsync(ct)).Select(m => m.Id).ToArray(); }
                    catch (InvalidOperationException) { offered = []; } // an older Codex without model/list: its default
                    codexModel = ChooseModel(pick.Models, offered);
                }
            }
            catch { started.Dispose(); throw; }
            codex = started;
        }
        CodexClient.Model.Value = codexModel; // null keeps Codex's own default
        CodexClient.Effort.Value = pick.Effort;
        Using = $"GPT {codexModel ?? "default model"} ({pick.Effort} effort)";
        return await codex.RunAsync(prompt, [], Schema, _ => { }, ct);
    }

    private async Task<AgentResult> ClaudeAsync(UltronPick pick, string prompt, CancellationToken ct)
    {
        ClaudeClient.Model.Value = pick.Models.FirstOrDefault(); // an alias Claude Code knows (haiku, sonnet, opus); null is its default
        Using = "Claude " + (ClaudeClient.Model.Value ?? "default model");
        var result = await ClaudeClient.RunAsync(workspace,
            prompt + "\n\nRespond with only one JSON object, no prose or code fences, matching this JSON schema:\n" + JsonSerializer.Serialize(Schema), _ => { }, ct, useTools: false);
        return result;
    }

    /// <summary>The first preferred model the sign-in offers, or null for the provider's default.</summary>
    internal static string? ChooseModel(string[] preferred, string[] offered) => preferred.FirstOrDefault(p => offered.Contains(p, StringComparer.OrdinalIgnoreCase));

    /// <summary>Reads the model's JSON reply. Anything that is not the expected object is taken as a plain answer, never as a tool call.</summary>
    internal static JsonObject Parse(string text)
    {
        JsonObject? reply = null;
        try { reply = JsonNode.Parse(Coordinator.UnwrapJson(text)) as JsonObject; } catch (JsonException) { }
        if (reply is null || !reply.ContainsKey("content") && !reply.ContainsKey("tool_calls"))
            return new JsonObject { ["role"] = "assistant", ["content"] = text.Trim() };
        var calls = new JsonArray();
        foreach (var call in reply["tool_calls"] as JsonArray ?? [])
        {
            if (call is not JsonObject c || c["name"]?.GetValue<string>() is not { Length: > 0 } name) continue;
            var arguments = c["arguments"] switch
            {
                JsonValue v when v.TryGetValue<string>(out var s) => string.IsNullOrWhiteSpace(s) ? "{}" : s,
                JsonObject o => o.ToJsonString(),
                _ => "{}",
            };
            calls.Add(new JsonObject { ["id"] = $"call_{calls.Count}", ["type"] = "function", ["function"] = new JsonObject { ["name"] = name, ["arguments"] = arguments } });
        }
        var message = new JsonObject { ["role"] = "assistant", ["content"] = reply["content"]?.ToString() ?? "" };
        if (calls.Count > 0) message["tool_calls"] = calls;
        return message;
    }

    /// <summary>The whole turn as text: what the model is, the reply format, Ultron's tools, then the conversation with every tool call and result.</summary>
    internal static string Prompt(JsonElement messages, JsonElement tools)
    {
        var text = new StringBuilder();
        text.AppendLine("You are the language model behind Ultron, the user's assistant agent inside AgentDeck on their Windows PC. You cannot act yourself here: "
            + "AgentDeck runs the tools listed below when you ask for them, and sends you their results in the next turn.");
        text.AppendLine();
        text.AppendLine("Reply with exactly one JSON object: {\"content\": string, \"tool_calls\": [{\"name\": string, \"arguments\": string}]}.");
        text.AppendLine("- To act, put one or more calls in tool_calls. \"arguments\" is the tool's arguments as a JSON object encoded in a string, for example \"{\\\"query\\\": \\\"weather in Denver\\\"}\". Leave content empty or write one short line.");
        text.AppendLine("- To answer the user, write the answer in content and leave tool_calls empty.");
        text.AppendLine("- Only call tools from the list. Never say something was done unless a tool result in the conversation says so.");
        text.AppendLine();
        text.AppendLine("## Tools");
        foreach (var tool in tools.ValueKind == JsonValueKind.Array ? tools.EnumerateArray() : Enumerable.Empty<JsonElement>())
        {
            var fn = tool.Get("function");
            text.AppendLine($"- {fn.Str("name")}: {fn.Str("description")}");
            if (fn.Get("parameters") is { ValueKind: JsonValueKind.Object } parameters) text.AppendLine("  parameters: " + parameters.GetRawText());
        }
        text.AppendLine();
        text.AppendLine("## Conversation so far");
        var names = new Dictionary<string, string>();
        foreach (var m in messages.ValueKind == JsonValueKind.Array ? messages.EnumerateArray() : Enumerable.Empty<JsonElement>())
        {
            var role = m.Str("role") ?? "user";
            var content = m.Get("content") switch
            {
                { ValueKind: JsonValueKind.String } s => s.GetString() ?? "",
                { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => "",
                var other => other.GetRawText(),
            };
            switch (role)
            {
                case "assistant":
                    text.AppendLine("[assistant]");
                    if (content.Length > 0) text.AppendLine(content);
                    foreach (var call in m.Get("tool_calls") is { ValueKind: JsonValueKind.Array } calls ? calls.EnumerateArray() : Enumerable.Empty<JsonElement>())
                    {
                        var fn = call.Get("function");
                        if (call.Str("id") is { } id) names[id] = fn.Str("name") ?? "";
                        text.AppendLine($"(called {fn.Str("name")} with {fn.Str("arguments") ?? "{}"})");
                    }
                    break;
                case "tool":
                    var tool = m.Str("tool_call_id") is { } callId && names.TryGetValue(callId, out var n) ? n : m.Str("name") ?? "a tool";
                    text.AppendLine($"[result of {tool}]");
                    text.AppendLine(content);
                    break;
                default:
                    text.AppendLine($"[{role}]");
                    text.AppendLine(content);
                    break;
            }
            text.AppendLine();
        }
        text.AppendLine("Now give your next reply as the JSON object.");
        return text.ToString();
    }

    public void Dispose() { var old = codex; codex = null; old?.Dispose(); }
}
