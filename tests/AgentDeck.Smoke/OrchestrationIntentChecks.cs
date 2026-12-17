using AgentDeck;

// Conversational orchestration directives parsed from the user's own message (pure logic, no WPF).
internal static class OrchestrationIntentChecks
{
    private static int _pass;
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException("FAIL: " + message); _pass++; Console.WriteLine("PASS: " + message); }

    public static void Run()
    {
        ModelCandidate[] catalog =
        [
            new("Claude Opus", Agent.Claude, "opus", "Claude Opus", true, Premium: true),
            new("Claude Sonnet", Agent.Claude, "sonnet", "Claude Sonnet", true),
            new("Claude", Agent.Claude, null, "Claude", true),
            new("Codex", Agent.Codex, null, "Codex", true),
            new("GGUF · Qwen3.5-4B", Agent.Ollama, "Qwen3.5-4B", "Qwen3.5-4B", false, Parameters: 4e9),
            new("Ollama · qwen3.5:9b", Agent.Ollama, "qwen3.5:9b", "qwen3.5:9b", false, Parameters: 9e9),
            new("Ultron", Agent.Ultron, null, "Ultron", false),
        ];
        OrchestrationDirective? P(string text, MessageOrigin origin = MessageOrigin.User) => OrchestrationIntent.Parse(text, catalog, origin);

        var d1 = P("Have Opus orchestrate this project and use subagents to break up the work.");
        Check(d1 is { Question: false, Lead: "Opus", Mode: LeadershipMode.LeadDirected, Decompose: true, Scope: DirectiveScope.Project }, "1: Opus leads, subagents decompose, project scope");

        var d2 = P("I've got plenty of Claude usage left, let Opus lead and have Sonnet and Qwen handle the boring stuff.");
        Check(d2 is { Headroom: true, Lead: "Opus", Mode: LeadershipMode.LeadDirected } && d2.Workers is ["Sonnet", "Qwen"], "2: headroom, Opus leads, Sonnet and Qwen work");
        Check(d2!.Lead != "Claude" && d2.Workers!.All(w => w != "Claude"), "2: Claude mentioned as usage is neither lead nor worker");

        Check(P("Ultron, pick the best AI for each part of this project and keep it local unless you get stuck.") is { Mode: LeadershipMode.Automatic, Local: LocalPolicy.Prefer, Decompose: true, Lead: null }, "3: automatic, local preferred, decomposed, no lead");

        var d4 = P("Use Codex to review what Claude wrote.");
        Check(d4 is { Reviewer: "Codex", ReviewOf: "what Claude wrote", Task: "", Scope: DirectiveScope.Task, Lead: null }, "4: Codex reviews what Claude wrote, task scope, the target is not new work");

        Check(P("Switch the lead to Opus, keep the current work going.") is { Lead: "Opus", Mode: LeadershipMode.LeadDirected, KeepGoing: true }, "5: switch lead, keep going");

        var d6 = P("Don't spend any more Claude usage; finish with local models.");
        Check(d6 is { Local: LocalPolicy.Prefer, KeepGoing: true, Lead: null } && d6.Stop is ["claude"], "6: stop claude, local preferred, keep going");

        Check(P("Use Opus only for planning and final review; let the cheaper agents do the work.") is { Advisor: "Opus", Mode: LeadershipMode.Advisor, Lead: null }, "7: Opus advisor");

        var d8 = P("What model would be best for this?");
        Check(d8 is { Question: true, Lead: null, Workers: null, Advisor: null, Reviewer: null, Mode: null, Local: null, Stop: null, Decompose: false, KeepGoing: false, Revert: false, Headroom: false },
            "8: question changes nothing");
        Check(P("Which model should lead this project?") is { Question: true }, "question: which model should lead");
        Check(P("Should Opus lead this?") is { Question: true, Lead: null }, "question: should Opus lead");
        Check(P("Can you have Opus lead this project?") is { Question: false, Lead: "Opus" }, "polite request is an instruction");
        Check(P("Go back to automatic") is { Revert: true, Mode: LeadershipMode.Automatic } && P("revert to automatic routing") is { Revert: true, Mode: LeadershipMode.Automatic }, "revert to automatic");
        Check(P("From now on, always let Opus lead my projects") is { Lead: "Opus", Scope: DirectiveScope.Standing }, "standing lead");
        Check(P("Keep this project strictly local") is { Local: LocalPolicy.Strict } && P("never use the cloud for this project") is { Local: LocalPolicy.Strict, Stop: null }, "strict local");
        Check(P("Have Gemma9000 orchestrate this") is { Lead: "Gemma9000", Mode: LeadershipMode.LeadDirected }, "unknown model reported raw");
        Check(P("Stop using Codex for this project") is { Stop: ["codex"], Lead: null }, "stop Codex");
        Check(P("Have Opus lead this: build the settings page") is { Lead: "Opus", Task: "build the settings page" }, "directive followed by a task");

        // Precision: a clause counts only when a pattern consumes it fully; anything else goes through the normal pipeline untouched.
        var lw = "Let Opus lead the refactor of the parser and then write tests";
        Check(P(lw) is { Lead: "Opus", Mode: LeadershipMode.LeadDirected, Scope: DirectiveScope.Task } lwd && lwd.Task == lw, "precision: lead naming work keeps the whole message as the task");
        Check(P("Opus should lead this project") is { Lead: "Opus", Task: "" } && P("let Opus lead") is { Lead: "Opus", Task: "" } && P("Have Opus orchestrate this project") is { Lead: "Opus", Task: "" }, "precision: plain lead directives carry no task");
        foreach (var notDirective in new[]
        {
            "Don't touch the cloud config, just fix the YAML", "Don't use Claude's API in this file, switch the client to OpenAI", "Stop the Claude client from retrying",
            "Use Opus for planning the database schema", "Consult Codex about the failing migration", "How do agents handle errors in LangChain?",
            "What is the best AI model for image generation?", "How do I review code with Claude?", "Have Codex review the parser changes and then fix the tests",
            "Have Sonnet write the tests", "Have Codex check why the build fails", "Run the tests locally only",
        })
            Check(P(notDirective) is null, "precision: ordinary message is null: " + notDirective);
        foreach (var stop in new[] { "stop using Claude", "No more Codex for this project", "Don't use Claude for this project", "Don't spend any more Claude usage" })
            Check(P(stop) is { Stop: [_] , Task: "" }, "stop wording is a stop: " + stop);
        Check(P("Use Opus only for planning and final review") is { Advisor: "Opus", Mode: LeadershipMode.Advisor } && P("Opus as advisor") is { Advisor: "Opus" } && P("Have Opus advise") is { Advisor: "Opus" },
            "advisor needs advisor wording or planning plus review");
        Check(P("Who should orchestrate this?") is { Question: true } && P("What AI should I use for this project?") is { Question: true }, "questions about who should do this work");
        var r1 = P("Use Codex as my reviewer");
        Check(r1 is { Reviewer: "Codex", ReviewOf: "", Task: "", Scope: DirectiveScope.Task }, "reviewer without a target: ReviewOf and Task stay empty");
        Check(P("Use Codex to review the parser changes") is { Reviewer: "Codex", ReviewOf: "the parser changes", Task: "" }, "reviewer target goes to ReviewOf, never Task");

        foreach (var routing in new[] { "have Codex handle this", "switch to Claude", "use only local models", "/delegate codex fix it" })
            Check(P(routing) is null, "RoutingIntent keeps: " + routing);
        foreach (var ordinary in new[] { "Write a report about how Opus orchestrates large projects", "Fix the bug in the lead parser", "Explain what an advisor is in finance", "What is the capital of France?", "" })
            Check(P(ordinary) is null, "ordinary task is null: " + (ordinary.Length == 0 ? "(empty)" : ordinary));
        foreach (var quoted in new[] { "\"Have Opus orchestrate this\"", "'Have Opus orchestrate this'", "> Have Opus orchestrate this", "`Have Opus orchestrate this`" })
            Check(P(quoted) is null, "quoted text is data: " + quoted);
        foreach (var origin in new[] { MessageOrigin.Tool, MessageOrigin.Web, MessageOrigin.File, MessageOrigin.Worker })
            Check(P("Have Opus orchestrate this project and use subagents to break up the work.", origin) is null, "untrusted origin cannot direct: " + origin);
        Check(P("Have Opus orchestrate this project.", MessageOrigin.Voice) is { Lead: "Opus" } && P("Have Opus orchestrate this project.", MessageOrigin.Remote) is { Lead: "Opus" }, "voice and remote owner can direct");

        const string text1 = "Have Opus orchestrate this project and use subagents to break up the work.";
        var good = """{"question":false,"lead":"Opus","mode":"leadDirected","decompose":true,"scope":"project"}""";
        Check(OrchestrationIntent.FromStructured(good, text1, catalog) is { Lead: "Opus", Mode: LeadershipMode.LeadDirected, Decompose: true }, "structured: valid reply accepted");
        Check(OrchestrationIntent.FromStructured("""{"question":false,"lead":"Opus","workers":["Sonnet"]}""", text1, catalog) is null, "structured: name not in message rejected");
        Check(OrchestrationIntent.FromStructured("""{"question":true,"lead":"Opus"}""", text1, catalog) is null, "structured: question plus change rejected");
        Check(OrchestrationIntent.FromStructured("{not json", text1, catalog) is null, "structured: malformed JSON rejected");
        Check(OrchestrationIntent.FromStructured(good, text1, catalog, MessageOrigin.Web) is null, "structured: web origin rejected");
        Check(OrchestrationIntent.FromStructured("""{"question":false,"stop":["codex"]}""", text1, catalog) is null, "structured: stop family not in message rejected");
        Check(OrchestrationIntent.FromStructured("""{"question":false,"stop":["codex"]}""", "Stop using Codex for this project", catalog) is { Stop: ["codex"] }, "structured: stop family from message accepted");
        Check(OrchestrationIntent.FromStructured("""{"question":false,"lead":"Opus","scope":"standing"}""", text1, catalog) is null, "structured: standing scope needs a standing cue");
        Check(OrchestrationIntent.FromStructured("""{"question":false,"lead":"Opus","bogus":1}""", text1, catalog) is null, "structured: unknown field rejected");

        Console.WriteLine($"Orchestration intent checks: {_pass} PASS");
    }
}
