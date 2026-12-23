using System.Text.Json.Nodes;
using AgentDeck;

/// <summary>--surfaces: which surface a request means, what counts as done on the screen, and the record of tools that really ran. No window is touched.</summary>
internal static class SurfaceChecks
{
    private static void Check(bool ok, string sentence)
    {
        if (!ok) throw new InvalidOperationException("FAIL " + sentence);
        Console.WriteLine("PASS " + sentence);
    }

    private static TaskNeeds Needs(string text, Surfaces.Scene? scene = null) =>
        TaskNeeds.Analyze(text, null, false) is var needs && scene is null ? needs : Surfaces.Refine(TaskNeeds.Analyze(text, null, false), text, scene!);

    public static async Task RunAsync()
    {
        Surfaces.Scene nothing = new([], null, false), page = new(["Photo Studio"], "Photo Studio", true), app = new(["Photo Studio"], "Photo Studio", false);

        foreach (var text in new[] { "click the gear on my screen", "find the gear in this open application", "press the gear in the current window", "locate the settings icon on the screen" })
            Check(Needs(text) is { Desktop: true, Browser: false }, $"\"{text}\" means the screen");
        foreach (var text in new[] { "go to example.com and click the gear", "open https://example.com/settings and press the gear on the page" })
            Check(Needs(text, page) is { Browser: true, Desktop: false } && Needs(text, app) is { Browser: true, Desktop: false }, $"\"{text}\" stays in the browser, whatever is open");
        Check(Needs("click the gear on this page", page) is { Browser: true, Desktop: false }, "\"on this page\" is AgentDeck's browser when it shows a page");
        Check(Needs("click the gear on this page", app) is { Desktop: true, Browser: false }, "\"on this page\" is the app in front when AgentDeck shows no page");
        Check(Needs("click the gear", page).Browser && Needs("click the gear", app).Desktop && !Needs("click the gear", nothing).Desktop, "a bare \"click the gear\" means whatever is showing, and nothing when nothing is");
        Check(Needs("click export in Photo Studio", page).Desktop, "an open app named in the request wins over the browser page");
        Check(!Needs("how do I click the gear in this open application?").Desktop, "asking how is not asking to do it");
        var edit = TaskNeeds.Analyze("fix the bug where you click the gear on this page in src/app.ts", null, false);
        Check(!Surfaces.Refine(edit, "fix the bug where you click the gear on this page in src/app.ts", app).Desktop, "work on a page's code never becomes screen control");

        Check(Surfaces.Reconsider("browser_find", ["browser_find", "computer_elements"]).Contains("computer_elements") && Surfaces.Reconsider("browser_find", ["browser_find"]) is var blind && !blind.Contains("computer_") && blind.Contains("ask"),
            "after failed looks the other surface is offered only when the task already has it; otherwise the person is asked");

        // What counts as done: input followed by nothing visible is not work.
        var replies = new Queue<string>();
        var events = new List<FlightEvent>();
        using var session = new WorkspaceSession
        {
            Needs = TaskNeeds.Analyze("use the app on this PC", null, false) with { Desktop = true }, Trace = events.Add,
            Invoke = (_, _, _) => Task.FromResult(replies.Dequeue()),
        };
        Task<string> Call(string name, string reply) { replies.Enqueue(reply); return session.CallAsync(name, new JsonObject { ["action"] = "click" }, default); }
        await Call("computer_action", "Clicked.\nChanged: nothing seen in this window.");
        Check(session is { DesktopInputs: 1, DesktopChanges: 0, LastInputUnchanged: true, SuccessfulActions: 0 }, "a click that changed nothing on screen does not count as work done");
        await Call("computer_action", "Clicked.\nChanged: a new window opened.");
        Check(session is { DesktopInputs: 2, DesktopChanges: 1, LastInputUnchanged: false, SuccessfulActions: 1 }, "a click that changed the screen does");
        var hinted = "";
        for (var i = 0; i < 3; i++) hinted = await Call("computer_elements", "Error: nothing there");
        Check(hinted.Contains("Several tries in a row") && !(await Call("computer_elements", "Error: nothing there")).Contains("Several tries"), "three failed looks in a row bring one hint, not one each time");
        Check(ToolUse.Text(session.Ran) == "computer_action x2, computer_elements (4 failed)" && events.Count == 6 && ToolUse.Text([]) == "none", "the record of tools holds what really ran, with failures: " + ToolUse.Text(session.Ran));
        var acts = TaskNeeds.Analyze("use the app on this PC", null, false) with { Desktop = true };
        using var readOnly = new WorkspaceSession { Needs = acts, IsReadOnly = () => true, Invoke = (_, _, _) => Task.FromResult("Clicked.") };
        await readOnly.CallAsync("computer_windows", [], default);
        await readOnly.CallAsync("computer_action", new JsonObject { ["action"] = "click" }, default);
        Check(readOnly.NotDone(acts) == "computer_action" && readOnly.NotDone(acts with { Desktop = false }) is null && session.NotDone(acts) is null,
            "a click AgentDeck refused is reported as not done, whatever the model says; a task where one worked is not");
        Check(MainWindow.EndOf("Completed", true) == "done-verified" && MainWindow.EndOf("Completed", false) == "done-unverified" && MainWindow.EndOf("Needs review: nothing changed on screen", true) == "done-unverified" && MainWindow.EndOf("Failed", false) == "error",
            "Watts celebrates only a result that was verified");
        Console.WriteLine("Surface checks finished.");
    }
}
