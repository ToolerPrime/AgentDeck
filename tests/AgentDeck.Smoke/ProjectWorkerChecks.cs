using AgentDeck;

internal static class ProjectWorkerChecks
{
    internal static void Run()
    {
        static void Check(bool ok, string description)
        {
            if (!ok) throw new InvalidOperationException(description);
            Console.WriteLine("PASS: " + description);
        }

        var model = new LocalModel("test-nano", ["completion"], ContextTokens: 8192) { GgufPath = "test.gguf" };
        var local = new ObjectiveProvider(Agent.Ollama, model.Name, model);
        var lead = new ObjectiveProvider(Agent.Codex, "Codex");
        var settings = new Settings(CodexPaused: false);
        Check(MainWindow.AutomaticWorker([lead, local], settings, new(Local: LocalPolicy.Prefer)) == local,
            "Project Auto workers respect local preference");
        Check(MainWindow.AutomaticWorker([lead, local], settings, new(Stopped: ["codex"])) == local,
            "A stopped provider cannot work under an Auto agent's name");
        Check(MainWindow.AutomaticWorker([local], settings with { OffModels = [model.Id] }, new()) == null &&
            MainWindow.AutomaticWorker([local], settings with { Mode = "GPT only" }, new()) == null,
            "No fallback outside a project's permitted provider pool");
        Check(MainWindow.AutomaticWorker([local with { Model = model with { Source = Venice.Source } }], settings, new()) == null,
            "A paid provider remains unavailable to Auto workers without paid API access");
        var metered = new Roster(true, false, [model, model with { Name = "metered", Source = Venice.Source }]);
        Check(MainWindow.SelectObjectiveProviders(settings, metered).Providers.Count(p => p.Model is not null) == 1 &&
            MainWindow.SelectObjectiveProviders(settings with { AllowPaidApiAuto = true }, metered).Providers.Count(p => p.Model is not null && p.Cloud) == 1,
            "A project run leaves metered API models out unless they are allowed, and then counts them as cloud calls");
    }
}
