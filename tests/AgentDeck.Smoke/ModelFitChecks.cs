using System.IO;
using System.Text.Json;
using AgentDeck;

/// <summary>The fit check before a local run: idle Ollama models make room, models in use and models too big for the card do not.</summary>
internal static class ModelFitChecks
{
    private const long Gb = 1073741824;
    private static void Check(bool pass, string text) { if (!pass) throw new InvalidOperationException(text); Console.WriteLine("PASS: " + text); }

    public static void Run()
    {
        var pc = new Hardware(32, 16, "GPU", 20, 2);
        var next = new LocalModel("next:12b", ["completion"], Bytes: 9 * Gb);
        JsonElement Loaded(params (string Name, long Bytes)[] models) => JsonSerializer.SerializeToElement(new { models = models.Select(m => new { name = m.Name, size_vram = m.Bytes }) });
        Hardware Room(Hardware now, LocalModel model, JsonElement loaded, string? used = null, params string[] owned) => MainWindow.CreditIdleModels(now, model, loaded, n => n == used, owned);
        var idle = Loaded(("idle:12b", 10 * Gb));

        Check(MainWindow.Fit(next.Bytes, pc) != "Runs on your GPU" && MainWindow.Fit(next.Bytes, Room(pc, next, idle)) == "Runs on your GPU",
            "A model that fits once Ollama evicts an idle one runs without the not enough memory question");
        Check(Room(pc, next, idle, used: "idle:12b") == pc, "A model another run is using is not counted as room");
        Check(Room(pc, next, Loaded(("idle:12b", 10 * Gb), ("busy:4b", 3 * Gb)), used: "busy:4b").AvailableVram == 12, "Only the idle one of two loaded models is counted");
        Check(Room(pc, next, Loaded(("NEXT:12b", 5 * Gb)), used: "NEXT:12b").AvailableVram == 7, "The model's own loaded weights are not charged twice, even while another chat uses it");
        var full = Room(pc, next, Loaded(("a", 12 * Gb), ("b", 12 * Gb)));
        Check(full.AvailableVram == pc.VramGb && MainWindow.Fit(20 * Gb, full) != "Runs on your GPU", "Room is capped at the card's total, so a model too big for the card still asks");
        Check(MainWindow.Fit(next.Bytes, Room(pc, next, Loaded(("small:1b", Gb)))) != "Runs on your GPU", "Too little idle memory still asks");
        Check(Room(pc, next, Loaded()) == pc && Room(pc, next, JsonSerializer.SerializeToElement(new { error = "x" })) == pc
            && Room(pc, next, JsonSerializer.SerializeToElement(new { models = new object[] { new { name = "cpu", size_vram = 0 }, new { name = "odd", size_vram = "9" } } })) == pc,
            "Nothing loaded, a model on the CPU or an unreadable reply adds no room");
        var unknown = pc with { AvailableVram = -1 };
        Check(Room(unknown, next, idle) == unknown, "An unknown free reading stays unknown");
        var gguf = next with { GgufPath = @"C:\models\next.gguf" };
        Check(Room(pc, gguf, idle) == pc && Room(pc, gguf, idle, null, "idle:12b").AvailableVram == 12, "A GGUF run counts only the Ollama models AgentDeck loaded and will unload itself");

        TestWindow.Run(Path.Combine(Path.GetTempPath(), "AgentDeck-fit", Guid.NewGuid().ToString("N")), (window, _) =>
        {
            Project first = new("fit-a", "A", null, ""), second = new("fit-b", "B", null, "");
            window.SetProjectsForTests(first, second);
            bool Used(string name) => (bool)window.Invoke("ModelInUse", name)!;
            var model = new LocalModel("chat:8b", ["completion"]); // no size: placed at once, no hardware reading
            Check(ReferenceEquals(window.Invoke("PlaceModel", model, "hello", null, null), model) && !Used("chat:8b"), "A model is not in use before its chat runs");
            using var stop = new CancellationTokenSource();
            window.Invoke("BeginRun", first, new List<Entry>(), stop, false);
            try
            {
                window.Field("project", second);
                Check(Used("CHAT:8b") && Used("agentdeck-hermes-0123456789abcdef:64k") && !Used("other:8b"), "While a chat runs, its model and the Hermes and Ultron copies are in use, seen from another chat");
            }
            finally { window.Field("project", first); window.Invoke("EndRun", first.Id); }
            Check(!Used("chat:8b") && !Used("agentdeck-hermes-0123456789abcdef:64k"), "When the run ends its model is idle again");
            return Task.CompletedTask;
        });
    }
}
