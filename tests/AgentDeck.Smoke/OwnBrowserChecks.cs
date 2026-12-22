using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDeck;

// The person's own browser: Chrome, Brave or Edge. No real browser is attached and no package is fetched: npx is a stand-in batch file.
internal static class OwnBrowserChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }

    public static void Run()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        OwnBrowser chrome = OwnBrowser.Find("chrome")!, brave = OwnBrowser.Find("brave")!, edge = OwnBrowser.Find("edge")!;
        var testUrl = Environment.GetEnvironmentVariable("AGENTDECK_BROWSER_URL");
        var (enabled, own, logins, session) = (BrowserTool.Enabled, BrowserTool.Own, BrowserTool.VaultEntries, WorkspaceSession.Current.Value);
        var temp = Directory.CreateTempSubdirectory("agentdeck own browser ").FullName;
        try
        {
            Environment.SetEnvironmentVariable("AGENTDECK_BROWSER_URL", null);

            // Arguments
            string[] npx = ["/c", "npx", "-y", "chrome-devtools-mcp@1.15.0"];
            Require(BrowserProxy.Command(chrome).ArgumentList.SequenceEqual([.. npx, "--autoConnect"]), "Chrome keeps exactly --autoConnect in the proxy");
            Require(brave.Folder == Path.Combine(local, @"BraveSoftware\Brave-Browser\User Data") && edge.Folder == Path.Combine(local, @"Microsoft\Edge\User Data")
                && BrowserProxy.Command(brave).ArgumentList.SequenceEqual([.. npx, "--autoConnect", "--userDataDir=" + brave.Folder])
                && BrowserProxy.Command(edge).ArgumentList.SequenceEqual([.. npx, "--autoConnect", "--userDataDir=" + edge.Folder]), "Brave and Edge attach through their own fixed profile folders");

            // Only a known id
            Require(BrowserProxy.Pick([]) == chrome && BrowserProxy.Pick(["brave"]) == brave && BrowserProxy.Pick(["edge"]) == edge
                && BrowserProxy.Pick(["firefox"]) is null && BrowserProxy.Pick([brave.Folder!]) is null && BrowserProxy.Pick(["brave", "--userDataDir=C:\\x"]) is null, "The proxy takes one known browser id and refuses a folder or anything extra");
            Require(Task.Run(() => BrowserProxy.RunAsync([@"C:\somewhere"])).GetAwaiter().GetResult() == 2, "An unknown browser stops the proxy before it starts anything");

            // A test address must be on this PC
            Environment.SetEnvironmentVariable("AGENTDECK_BROWSER_URL", "http://192.0.2.10:9222");
            Require(BrowserProxy.Command(brave).ArgumentList.SequenceEqual([.. npx, .. brave.Args]), "A browser address on another PC is ignored");
            Environment.SetEnvironmentVariable("AGENTDECK_BROWSER_URL", "http://127.0.0.1:9222/x");
            Require(BrowserProxy.Command(chrome).ArgumentList.SequenceEqual([.. npx, "--browserUrl", "http://127.0.0.1:9222"]), "A loopback test address still works as before");
            Environment.SetEnvironmentVariable("AGENTDECK_BROWSER_URL", null);

            // The folder has a space in it: it must reach npx in one piece through cmd.
            File.WriteAllText(Path.Combine(temp, "npx.cmd"), "@echo off\r\necho [%~3] [%~4] [%~5]\r\n");
            var start = BrowserProxy.Command(brave);
            start.WorkingDirectory = temp;
            start.Environment["PATH"] = temp + ";" + Environment.GetEnvironmentVariable("PATH");
            using (var process = Process.Start(start)!)
            {
                process.StandardInput.Close();
                var line = process.StandardOutput.ReadToEnd().Trim();
                process.WaitForExit();
                Require(line == $"[--autoConnect] [--userDataDir={brave.Folder}] []", "The profile folder reaches npx whole, space included");
            }

            // Remote debugging off
            var off = new OwnBrowser("brave", "Brave", temp);
            Require(off.NotReady is { } why && why.Contains("Brave") && why.Contains("brave://inspect/#remote-debugging") && chrome.NotReady is null, "With no port file the message names the browser and the page to open");
            File.WriteAllText(Path.Combine(temp, "DevToolsActivePort"), "9222\n/devtools/browser/x");
            Require(off.NotReady is null, "Once the port file is there the browser counts as ready");
            var refusal = JsonNode.Parse(BrowserProxy.Refusal(JsonValue.Create(7), "why \"not\""))!;
            Require(refusal["id"]!.GetValue<int>() == 7 && refusal["result"]!["isError"]!.GetValue<bool>() && refusal["result"]!["content"]![0]!["text"]!.GetValue<string>() == "why \"not\"", "A refused call is answered as a tool error for the same request");

            // What Claude and Codex are given
            WorkspaceSession.Current.Value = null;
            BrowserTool.Enabled = true; BrowserTool.VaultEntries = 0; BrowserTool.Own = chrome;
            string[] Claude()
            {
                using var config = JsonDocument.Parse(BrowserTool.ClaudeConfig);
                return config.RootElement.GetProperty("mcpServers").GetProperty(BrowserTool.Server).GetProperty("args").EnumerateArray().Select(a => a.GetString()!).ToArray();
            }
            Require(Claude().SequenceEqual([.. npx, "--autoConnect"])
                && BrowserTool.CodexConfig.Contains("args = [\"/c\", \"npx\", \"-y\", \"chrome-devtools-mcp@1.15.0\", \"--autoConnect\"], startup_timeout_sec = 60"), "Chrome's configuration for Claude and Codex is unchanged");
            foreach (var pick in new[] { brave, edge })
            {
                BrowserTool.Own = pick;
                // Through the proxy when it is built here, straight to npx otherwise.
                var args = Claude();
                Require((args.SequenceEqual(["--browser-proxy", pick.Id]) || args.SequenceEqual([.. npx, .. pick.Args]))
                    && BrowserTool.CodexConfig.Contains("args = [" + string.Join(", ", args.Select(a => JsonSerializer.Serialize(a))) + "], startup"), $"Claude and Codex are both pointed at {pick.Name}");
            }

            // The choice is the person's
            var saved = new Settings(OwnBrowser: "edge");
            var changed = MainWindow.ChangeSetting(saved, "OwnBrowser", "brave", null);
            Require(changed.Next is null && changed.Error is not null && !MainWindow.SettingsList(saved).Contains("OwnBrowser"), "An agent can neither see nor change which browser is attached");
            Require(MainWindow.ChangeSetting(saved, "BrowserAccess", "true", null).Next is { BrowserAccess: true, OwnBrowser: "edge" }, "Changing another setting keeps the person's browser");
            Require(OwnBrowser.Saved(JsonSerializer.Deserialize<Settings>("{}")!.OwnBrowser) == chrome && OwnBrowser.Saved("other") == chrome, "Older or unknown saved settings mean Chrome");
        }
        finally
        {
            Environment.SetEnvironmentVariable("AGENTDECK_BROWSER_URL", testUrl);
            (BrowserTool.Enabled, BrowserTool.Own, BrowserTool.VaultEntries, WorkspaceSession.Current.Value) = (enabled, own, logins, session);
            Directory.Delete(temp, true);
        }
    }
}
