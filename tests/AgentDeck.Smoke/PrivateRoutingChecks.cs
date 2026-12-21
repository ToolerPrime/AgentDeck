using AgentDeck;

internal static class PrivateRoutingChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var node = new ComputeNode("paired", "Test GPU", "https://example.invalid", "test", Kind: "ollama", Pin: new string('a', 64));
        var remote = new LocalModel("qwen4:35b", ["completion", "tools"], Source: node.Id, Device: node.Name);
        var roster = new Roster(true, true, [remote, remote with { Source = "local" }, remote with { Name = "qwen4:cloud" }], true, true);
        var scoped = PrivateRouting.OnDevice(roster, node, [node]);
        check(scoped == new Roster(false, false, scoped.Models) && scoped.Models.SequenceEqual([remote]), "Only approved device models");
        check(PrivateRouting.OnDevice(roster, node, [node with { Pin = "" }]).Models.Length == 0, "Changed GPU blocked");
        check(!PrivateRouting.Trustable(node with { Url = "http://example.invalid" }), "Plain HTTP blocked");
        using (var turn = new GoingDark.Turn("a", true))
        {
            turn.Approve("a", false, node.Id);
            check(PrivateRouting.AllowedDevice(remote) && !PrivateRouting.AllowedDevice(remote with { Source = "other" }), "One turn and one GPU");
        }
        check(!PrivateRouting.AllowedDevice(remote), "No stale access");
        check(MainWindow.PickedModel("Ollama \u00b7 " + remote.Label), "Pinned device label survives refresh");
        using var session = new WorkspaceSession { Needs = TaskNeeds.Analyze("Draw a picture of a blue truck", null, false) with { ImageGeneration = true }, Invoke = (_, _, _) => throw new Exception() };
        bool Rejects(string reply)
        {
            try { session.CheckToolOutput(reply); return false; }
            catch (UnexecutedToolTaskException) { return true; }
        }
        check(Rejects("<tool_use>generate_image</tool_use> Generated truck.png"), "No simulated tool success");
        check(Rejects("Saved truck.png"), "File name alone never verifies an image");
        session.ImageAttached = true;
        check(!Rejects("Here is the picture."), "Attached picture accepted");
    }
}
