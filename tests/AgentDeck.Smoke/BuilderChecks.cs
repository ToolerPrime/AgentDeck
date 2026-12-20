using AgentDeck;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;

internal static class BuilderChecks
{
    static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
        Console.WriteLine("PASS: " + label);
    }

    internal static async Task Live()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        var state = new JsonObject();
        await ZephyrBids.Refresh(state, ct);
        Console.WriteLine("Feeds: " + state["coverage"]);
        Check(state["items"]!.AsArray().Count > 0, "live site supplied opportunities");
        Check((await ZephyrSearch.SearchAsync(true, "corrosion", ct)).Contains("search-results-detail"), "Live grant results");
        Check((await ZephyrSearch.SearchAsync(false, "bridge inspection", ct)).Contains("usaspending.gov/award/"), "Live award results");
        using var client = new CodexClient(Directory.CreateTempSubdirectory().FullName, useTools: false);
        await client.InitializeAsync(ct);
        var models = await client.ListModelsAsync(ct);
        var best = AgentDesign.BestCodex(models.Select(m => m.Id));
        Console.WriteLine("Designer: " + best);
        CodexClient.Model.Value = best;
        CodexClient.Effort.Value = "high";
        var prompt = AgentDesign.Brief("Create a city procurement analyst. Triage proposals, price labor, flag missing evidence and prepare a bid decision. Never submit.", ["research"], ["composio"], null);
        var result = await client.RunAsync(prompt, [], AgentDesign.Schema(), _ => { }, ct);
        var d = AgentDesign.Parse(result.Text, ["research"], ["composio"]);
        Check(d.Workflow.Length > 100 && d.Soul.Length > 50, "live reasoning model returned a usable design");
    }

    static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        foreach (var obj in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return obj;
            foreach (var child in Descendants(obj)) yield return child;
        }
    }

    internal static void Run()
    {
        var proposal = AgentDesign.Zephyr with { Skills = ["research", "../../no"], Connections = ["unknown", "composio"] };
        var d = AgentDesign.Parse(JsonSerializer.Serialize(proposal), ["research"], ["composio"]);
        Check(d.Skills is ["research"] && d.Connections is ["composio"], "Only catalog skills and connector IDs survive validation");
        Check(AgentDesign.BestCodex(["gpt-5.9","gpt-6-mini","gpt-5.10"]) == "gpt-5.10", "Builder ranks full models numerically");
        Check(AgentDesign.Parse(JsonSerializer.Serialize(proposal with { Memory = "" }), [], []).Memory == "# Memory", "A new design can start without personal facts");
        var state = ZephyrBids.Parse("""{"items":[{"id":"X","title":"Roads","url":"https://example.org"}],"pins":["X"],"review":{"X":{"price":100}}}""");
        ZephyrBids.Merge(state, ZephyrBids.Parse("""{"items":[{"id":"X","title":"New roads","url":"https://example.org"},{"id":"bad","title":"bad","url":"javascript:test"}]}"""), false);
        Check(state["items"]!.AsArray().Count == 1 && state["review"]!["X"]!["price"]!.GetValue<int>() == 100 &&
            ZephyrBids.Summary(state).Contains("New roads") && ZephyrBids.Summary(state).Contains("\"pinned\":true"), "Merge updates by ID, retains decisions and rejects invalid links");
        Check(ZephyrBids.Summary(state, true).Contains("/bid X") && ZephyrBids.Detail(state, "X").Contains("New roads"), "Readable listings lead to a notice");
        var grants = JsonNode.Parse("""[{"id":"1","oppStatus":"posted","closeDate":"01/02/2020"},{"id":"2","oppStatus":"posted","closeDate":"03/01/2027"},{"id":"3","oppStatus":"closed"}]""")!.AsArray();
        var report = ZephyrSearch.Report(grants, true, new DateTime(2026,12,20));
        Check(report.Contains("detail/2") && !report.Contains("detail/1") && !report.Contains("detail/3"), "Exclude closed and expired grants");
        var folder = Directory.CreateTempSubdirectory().FullName;
        TestWindow.Run(folder, async (window, store) =>
        {
            window.EditAgent(null);
            void Click(string text) => Descendants(window.SettingsBody).OfType<Button>().Single(b => b.Content as string == text)
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Click("Zephyr • Government contracts");
            Check(!store.Load<AgentProfile[]>("agents", []).Any(a => a.Zephyr), "Preview does not create an agent");
            Click("Use this design");
            Click("Create and chat");
            var agent = store.Load<AgentProfile[]>("agents", []).Single(a => a.Zephyr);
            Check(agent.Connections is [] && !agent.Onboarding && agent.Starter != null, "Profile persisted without granting extra accounts");
            var path = Path.Combine(folder, "bid-workspaces", agent.Id + ".json");
            ZephyrBids.Write(path, state);
            var context = window.AgentPrelude(agent);
            Check(context.Contains("New roads") && context.Contains("cash exposure") && context.Contains("DIBBS") && context.Contains("skeptical capture"), "Chat receives snapshot, custom skill, memory and soul");
            Check(Directory.GetDirectories(folder, "agentdeck-zephyr-*", SearchOption.AllDirectories).Length == 5, "All five Zephyr skills installed");
            Check(File.ReadAllText(Directory.GetFiles(folder, "Zephyr-guide.md", SearchOption.AllDirectories).Single()).Contains("46. ["), "Demand skill includes field guide and lesson index");
            window.EditAgent(agent);
            Click("Save agent");
            Check(window.AgentPrelude(store.Load<AgentProfile[]>("agents", []).Single(a => a.Zephyr)) == context, "Reopening and saving preserves the complete profile");
            var original = window.Field<Project>("project");
            var owner = original.Id;
            var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = window.HandleZephyrAsync(agent, owner, "/grants fixture", (_, _, _) => gate.Task);
            Check(!pending.IsCompleted && window.ComposerStatus.Text.Contains("Grants.gov"), "Research progress appears while the lookup is pending");
            window.NewChat();
            window.Prompt.Text = "keep this draft";
            gate.SetResult("fixture funding result");
            await pending;
            Check(window.Field<Project>("project").Id != owner && window.Prompt.Text == "keep this draft" &&
                !window.Field<List<Entry>>("entries").Any(e => e.Author == "Zephyr research"), "Background result leaves the other chat untouched");
            Check(store.Load<List<Entry>>($"entries:{owner}", []).Count(e => e.Text == "fixture funding result") == 1,
                "Switching chats preserves the completed research in the originating chat");
            Check(SidebarState.Unread.Contains(owner), "The originating chat shows an unread result");
            window.ProjectsList.SelectedItem = window.ProjectsList.Items.OfType<Project>().Single(p => p.Id == owner);
            Check(window.Field<List<Entry>>("entries").Last().Text == "fixture funding result", "Returning displays the saved result");
            await window.HandleZephyrAsync(agent, owner, "/demand fixture", (_, _, _) => throw new System.Net.Http.HttpRequestException("fixture offline"));
            Check(window.Field<List<Entry>>("entries").Last().Text.StartsWith("Search failed."), "Failed research reports an error");
            await window.HandleZephyrAsync(agent, owner, "/demand fixture", (_, _, _) => Task.FromResult("fixture buyer"));
            Check(window.Field<List<Entry>>("entries").Count(e => e.Text == "fixture buyer") == 1, "Retry delivers one answer");
            var late = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var discarded = window.HandleZephyrAsync(agent, owner, "/demand fixture", (_, _, _) => late.Task);
            window.NewChat();
            store.Save($"entries:{owner}", new List<Entry>());
            late.SetResult("discarded");
            await discarded;
            Check(store.Load<List<Entry>>($"entries:{owner}", []).Count == 0, "A cleared chat stays cleared after late completion");
        }, new Settings(CodexPaused: true, LocalPaused: true, SetupComplete: true, UpdateNotify: false));
    }
}
