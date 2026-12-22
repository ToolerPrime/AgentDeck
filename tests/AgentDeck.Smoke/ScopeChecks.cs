using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using AgentDeck;

// Brief A3: browser DevTools scope, local-only dispatch, and desktop targeting. Each check says how it was verified:
// SCRIPTED (pure logic or a replaced seam), FIXTURE (a real loopback HTTP server), REAL WIN32/UIA (real windows in a separate process),
// LIVE LOCAL (this PC's real Ollama listener; no inference is run). Desktop checks drive controls through UI Automation only:
// no mouse or keyboard input is ever sent to the person's desktop, apart from the one focus switch the password check needs.
internal static class ScopeChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); Console.WriteLine("PASS: " + message); }

    public static async Task RunAsync(string[] args)
    {
        if (args.Contains("--scope-mute-tray")) { MuteAndTray(); return; }
        if (Array.IndexOf(args, "--scope-window") is var w and >= 0) { ChildWindow(args[w + 1], int.Parse(args[w + 2]), int.Parse(args[w + 3]), args[w + 4] == "1"); return; }
        if (Array.IndexOf(args, "--scope-screen-control") is var screen and >= 0) { ScreenCalculator(long.Parse(args[screen + 1]), args[screen + 2], args[screen + 3]); return; }
        if (Array.IndexOf(args, "--scope-calculator") is var calc and >= 0) { Calculator(long.Parse(args[calc + 1])); return; }
        // Before anything touches OllamaClient: its address is read once from OLLAMA_HOST, so the dispatch checks below reach the fixture, not this PC's Ollama.
        using var gateway = new FakeOllama();
        Environment.SetEnvironmentVariable("OLLAMA_HOST", "127.0.0.1:" + gateway.Port);
        Catalogs();
        await LocalOnlyAsync(gateway);
        await DesktopAsync();
    }

    private static void MuteAndTray()
    {
        var folder = Path.Combine(Path.GetTempPath(), "agentdeck-mute-tray-" + Guid.NewGuid().ToString("N"));
        TestWindow.IdlePc();
        var closed = false;
        TestWindow.Run(folder, async (window, store) =>
        {
            window.Closed += (_, _) => closed = true;
            store.Save("ultron-runtime", UltronChecks.Fake(folder) with { Desktop = true });
            window.JarvisSleep(true);
            bool read = false;
            await window.StartScreenControlAsync(_ => { read = true; return Task.FromResult("Open Calculator"); });
            await window.WakeAsync(null, "Ultron");
            Check(!read && window.Field<Action?>("stopListening") is null && window.Field<object?>("wake") is null && store.Load("jarvis-asleep", false),
                "MIC MUTE: both Ultron buttons leave the microphone off and mute is saved");

            window.JarvisSleep(false);
            var listening = window.StartScreenControlAsync(async ct => { await Task.Delay(Timeout.Infinite, ct); return ""; });
            var stop = (Button)window.FindName("StopScreenControlButton");
            Check(stop.IsVisible, "MIC MUTE: Screen Control shows Stop while waiting for speech");
            window.JarvisSleep(true);
            await listening.WaitAsync(TimeSpan.FromSeconds(4));
            Check(!stop.IsVisible && window.Field<CancellationTokenSource?>("screenControlStop") is null,
                "MIC MUTE: muting cancels an active Screen Control request");

            if (NAudio.Wave.WaveInEvent.DeviceCount > 0)
            {
                window.JarvisSleep(false);
                var recording = window.WakeAsync(null, "Ultron");
                bool opened = window.Field<Action?>("stopListening") is not null;
                window.JarvisSleep(true);
                await recording.WaitAsync(TimeSpan.FromSeconds(4));
                if (opened)
                    Check(window.Field<Action?>("stopListening") is null && !window.Field<bool>("jarvisListening"),
                        "REAL MIC: muting stops the Windows recording and discards its audio");
                else Console.WriteLine("SKIP: Windows listed an input device, but the recording did not start");
            }
            else Console.WriteLine("SKIP: Windows has no microphone input for testing live capture");

            window.JarvisSleep(false);
            await window.StartScreenControlAsync(_ => Task.FromResult("mute the mic"));
            Check(store.Load("jarvis-asleep", false) && window.Field<object?>("wake") is null && !stop.IsVisible,
                "MIC MUTE: saying mute the mic during Screen Control persists mute and ends the request");

            var app = (App)Application.Current;
            var testHost = typeof(App).GetProperty("IsTestHost", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            store.Save("close-behavior", "tray");
            try { testHost.SetValue(app, false); window.Close(); }
            finally { testHost.SetValue(app, true); }
            var tray = window.Field<System.Windows.Forms.NotifyIcon?>("tray");
            Check(!window.IsVisible && tray is { Visible: true }, "REAL TRAY: closing with Keep running hides the window and shows the notification icon");
            tray!.ContextMenuStrip!.Items[0].PerformClick();
            Check(window.IsVisible && !tray.Visible, "REAL TRAY: Open AgentDeck restores the same window and hides the icon");

            store.Save("close-behavior", "quit");
            bool keepRunning;
            try { testHost.SetValue(app, false); keepRunning = (bool)window.Invoke("KeepRunningOnClose")!; }
            finally { testHost.SetValue(app, true); }
            Check(!keepRunning && window.Field<bool>("quitting"), "REAL TRAY: choosing Quit allows the window to close instead of hiding it");
        }, new Settings(SetupComplete: true, UpdateNotify: false, ComputerUse: "always", CodexPaused: true, ClaudePaused: true), show: true,
            limit: TimeSpan.FromSeconds(18));
        Check(closed, "REAL TRAY: the window closes after Quit");
        TestWindow.Run(folder, (window, _) =>
        {
            Check(window.Field<bool>("jarvisAsleep") && window.Field<object?>("wake") is null,
                "MIC MUTE: reopening the saved profile keeps the microphone off");
            return Task.CompletedTask;
        });
    }

    // Opt-in: use the handle of a fresh Windows Calculator window, with its display at zero.
    private static void Calculator(long handle)
    {
        var target = DesktopControl.Identify(handle) ?? throw new InvalidOperationException("Calculator window is missing.");
        var folder = Path.Combine(Path.GetTempPath(), "agentdeck-calculator-" + Guid.NewGuid().ToString("N"));
        AutomationElement Control(string id) => AutomationElement.FromHandle((nint)handle).FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, id)) ?? throw new InvalidOperationException("Calculator control is missing: " + id);
        string Result() => Control("CalculatorResults").Current.Name;
        var seven = Control("num7Button");
        var runtimeId = seven.GetRuntimeId();
        var pid = seven.Current.ProcessId;
        Check(pid != target.Pid && Result().TrimEnd().EndsWith("0", StringComparison.Ordinal), "REAL CALCULATOR: a fresh Calculator has a keypad in a separate process and a zero display");
        try
        {
            TestWindow.Run(folder, async (window, _) =>
            {
                window.Field("voiceTarget", handle);
                async Task<string> Say(string words) => await (Task<string>)window.Invoke("VoiceReplyAsync", VoiceControl.Parse(words), null)!;
                async Task<DesktopControl.ElementRef> Number()
                {
                    var reply = await Say("show numbers");
                    var scope = window.Field<WorkspaceSession>("voiceScope");
                    var key = scope.Frame?.Elements?.SingleOrDefault(e => e.RuntimeId.SequenceEqual(runtimeId));
                    Check(reply.StartsWith("I've numbered", StringComparison.Ordinal) && key?.Host?.Pid == pid, "REAL CALCULATOR: voice numbering records the 7 key and verifies its hosted process");
                    return key!;
                }
                var key = await Number();
                var clicked = await Say($"click control {key.Number}");
                for (var i = 0; i < 20 && !Result().TrimEnd().EndsWith("7", StringComparison.Ordinal); i++) await Task.Delay(100);
                Check(clicked == "Done." && Result().TrimEnd().EndsWith("7", StringComparison.Ordinal),
                    $"REAL CALCULATOR: Ultron's numbered voice handler presses 7 and the display shows 7 ({clicked})");

                key = await Number();
                var before = Result();
                var bounds = target.Bounds;
                Check(MoveWindow((nint)handle, bounds.X + 40, bounds.Y + 30, bounds.Width, bounds.Height, true) &&
                    DesktopControl.Identify(handle)?.Bounds != bounds, "REAL CALCULATOR: the test moved the window after numbering");
                var refused = await Say($"click control {key.Number}");
                Check(refused.Contains("window changed", StringComparison.Ordinal) && Result() == before,
                    $"REAL CALCULATOR: the same numbered click is refused after movement and leaves the display untouched ({refused})");
            }, new Settings(SetupComplete: true, UpdateNotify: false, ComputerUse: "always"), limit: TimeSpan.FromSeconds(25));
        }
        finally
        {
            var bounds = target.Bounds;
            MoveWindow((nint)handle, bounds.X, bounds.Y, bounds.Width, bounds.Height, true);
        }
    }

    // Opt-in: fresh Windows Calculator, installed Ultron runtime, and a scripted loopback model.
    private static void ScreenCalculator(long handle, string source, string python)
    {
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var server = new HttpListener();
        server.Prefixes.Add($"http://127.0.0.1:{port}/");
        server.Start();
        var root = AutomationElement.FromHandle((nint)handle);
        string Result() => root.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "CalculatorResults")).Current.Name;
        var expectedTools = new[] { "computer_windows", "computer_screenshot", "computer_elements", "computer_action", "open_app" };
        var firstCalc = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockedCalc = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fixture = Task.Run(async () =>
        {
            foreach (var key in new[] { "", "Seven", "Plus", "Five", "Equals", "verify", "done" })
            {
                var turn = await server.GetContextAsync();
                using var body = new StreamReader(turn.Request.InputStream);
                using var request = System.Text.Json.JsonDocument.Parse(await body.ReadToEndAsync());
                var payload = request.RootElement;
                var tools = payload.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("function").GetProperty("name").GetString()).ToArray();
                if (key == "")
                {
                    Check(tools.Length == expectedTools.Length && expectedTools.All(tools.Contains),
                        "SCREEN CONTROL: the model only receives the built-in screen tools and open app");
                    var user = payload.GetProperty("messages").EnumerateArray().Last(m => m.GetProperty("role").GetString() == "user").GetProperty("content").GetString();
                    Check(user == "In Calculator, enter seven plus five and read the displayed result", "SCREEN CONTROL: Ultron receives the natural language request");
                    firstCalc.TrySetResult();
                }
                JsonObject delta;
                if (key == "done")
                {
                    var reading = payload.GetProperty("messages").EnumerateArray()
                        .Last(m => m.GetProperty("role").GetString() == "tool").GetProperty("content").GetString();
                    Check(reading?.Contains("Display is 12", StringComparison.Ordinal) == true,
                        "REAL CALCULATOR: Ultron can read the displayed result from its screen tool");
                    delta = new() { ["content"] = "Calculator shows 12." };
                }
                else
                {
                    var args = new JsonObject { ["window"] = handle };
                    if (key is not ("" or "verify"))
                    {
                        var content = payload.GetProperty("messages").EnumerateArray()
                            .Where(m => m.GetProperty("role").GetString() == "tool").First().GetProperty("content").GetString()!;
                        if (content.StartsWith("UNTRUSTED DATA", StringComparison.Ordinal))
                            content = System.Text.Json.JsonSerializer.Deserialize<string>(content[(content.IndexOf('\n') + 1)..])!;
                        var match = System.Text.RegularExpressions.Regex.Match(content, $"\\[(\\d+)\\] Button \"{key}\"");
                        Check(match.Success, $"REAL CALCULATOR: Windows exposes the {key} key by name");
                        args = new() { ["action"] = "click", ["element"] = int.Parse(match.Groups[1].Value) };
                    }
                    delta = new() { ["tool_calls"] = new JsonArray(new JsonObject
                    {
                        ["index"] = 0, ["id"] = "call_" + key, ["type"] = "function",
                        ["function"] = new JsonObject { ["name"] = key is "" or "verify" ? "computer_elements" : "computer_action", ["arguments"] = args.ToJsonString() }
                    }) };
                }
                turn.Response.ContentType = "text/event-stream";
                var json = new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["delta"] = delta }) };
                await turn.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes($"data: {json.ToJsonString()}\n\ndata: [DONE]\n\n"));
                turn.Response.Close();
            }
            var waiting = await server.GetContextAsync();
            blockedCalc.TrySetResult();
            return waiting;
        });
        var folder = Path.Combine(Path.GetTempPath(), "agentdeck-screen-calc-" + Guid.NewGuid().ToString("N"));
        try
        {
            TestWindow.Run(folder, async (window, store) =>
            {
                store.Save("ultron-runtime", new UltronOptions(true, source, python, "screen-fixture", $"http://127.0.0.1:{port}/v1", Desktop: true));
                var start = (Button)window.FindName("ScreenControlButton");
                var stop = (Button)window.FindName("StopScreenControlButton");
                void ClickStop() => stop.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Check(start.IsEnabled && stop.Visibility == Visibility.Collapsed, "SCREEN CONTROL: toolbar starts idle");
                Check(MainWindow.IsScreenControlTrigger("Ultron", "Navigate the display") &&
                    !MainWindow.IsScreenControlTrigger("Jarvis", "navigate the display"), "SCREEN CONTROL: the verbal trigger belongs to Ultron");

                var listening = window.StartScreenControlAsync(async ct => { await Task.Delay(Timeout.Infinite, ct); return ""; });
                Check(!start.IsEnabled && stop.IsVisible, "SCREEN CONTROL: Stop is visible while listening");
                ClickStop();
                await listening;
                Check(start.IsEnabled && stop.Visibility == Visibility.Collapsed && !firstCalc.Task.IsCompleted,
                    "SCREEN CONTROL: Stop cancels listening before sending a request");

                var run = window.StartScreenControlAsync(_ => Task.FromResult("In Calculator, enter seven plus five and read the displayed result."));
                await firstCalc.Task.WaitAsync(TimeSpan.FromSeconds(15));
                Check(stop.IsVisible && window.Field<Window?>("numbersOverlay") is null, "SCREEN CONTROL: Stop stays visible during work and no number overlay opens");
                if (await Task.WhenAny(run, fixture).WaitAsync(TimeSpan.FromSeconds(30)) == fixture) await fixture;
                await run;
                Check(Result().TrimEnd().EndsWith("12", StringComparison.Ordinal), "REAL CALCULATOR: screen control enters 7 + 5 and the display shows 12");
                var before = Result();
                var cancel = window.StartScreenControlAsync(_ => Task.FromResult("Clear Calculator."));
                await blockedCalc.Task.WaitAsync(TimeSpan.FromSeconds(15));
                ClickStop();
                await cancel.WaitAsync(TimeSpan.FromSeconds(15));
                Check(Result() == before && start.IsEnabled && stop.Visibility == Visibility.Collapsed,
                    "REAL CALCULATOR: Stop cancels an in-flight request without changing the display");
            }, new Settings(SetupComplete: true, UpdateNotify: false, ComputerUse: "always", CodexPaused: true, ClaudePaused: true), show: true,
                limit: TimeSpan.FromSeconds(65));
        }
        catch
        {
            if (fixture.IsFaulted) fixture.GetAwaiter().GetResult();
            throw;
        }
        finally
        {
            if (fixture.IsCompletedSuccessfully) fixture.Result.Response.Abort();
            UltronClient.Stop();
        }
    }


    // ---- browser: no raw DevTools for task-scoped or read-only agents ----
    private static void Catalogs()
    {
        BrowserTool.Enabled = true; BrowserTool.Control = true; BrowserDriver.Control = true;
        try
        {
            bool Chrome() => BrowserTool.ClaudeConfig.Contains(BrowserTool.Server) || BrowserTool.CodexConfig.Contains(BrowserTool.Server) || BrowserTool.ClaudeAllowed.Contains("mcp__" + BrowserTool.Server);
            bool Raw() => BrowserTool.ClaudeConfig.Contains("browserUrl") || BrowserTool.CodexConfig.Contains("browserUrl") || BrowserTool.ClaudeConfig.Contains("AGENTDECK_BROWSER_URL") || BrowserTool.CodexConfig.Contains("AGENTDECK_BROWSER_URL");
            WorkspaceSession Session(ToolTarget target, bool readOnly) => new() { Needs = TaskNeeds.Analyze("Open example.com in the browser and read it", null, false) with { Target = target }, IsReadOnly = () => readOnly, Invoke = (_, _, _) => Task.FromResult("ok") };

            using (var task = Session(ToolTarget.Embedded, false))
            {
                WorkspaceSession.Current.Value = task;
                Check(!Chrome() && !Raw(), "SCRIPTED: a task-scoped agent on AgentDeck's Browser tab gets no DevTools server, even with both browser switches on");
                Check(task.Allowed.Contains("browser_click") && task.Allowed.All(n => !n.Contains("devtools", StringComparison.OrdinalIgnoreCase) && !n.Contains("cdp", StringComparison.OrdinalIgnoreCase)),
                    "SCRIPTED: it keeps the managed per-task browser tools, and none of them is a raw DevTools tool");
            }
            using (var reader = Session(ToolTarget.Embedded, true)) { WorkspaceSession.Current.Value = reader; Check(!Chrome() && !Raw(), "SCRIPTED: a read-only agent on the Browser tab gets no DevTools server"); }
            using (var reader = Session(ToolTarget.PersonalBrowser, true)) { WorkspaceSession.Current.Value = reader; Check(!Chrome() && !Raw(), "SCRIPTED: a read-only agent never gets the person's Chrome either (its tools would skip the read-only floor)"); }
            using (var mine = Session(ToolTarget.PersonalBrowser, false))
            {
                WorkspaceSession.Current.Value = mine;
                Check(Chrome() && !Raw() && BrowserTool.CodexConfig.Contains("--browser-proxy"), "SCRIPTED: only a task that asked for the person's own Chrome, with the Chrome switch on, attaches to it (Chrome asks per connection)");
                BrowserTool.Enabled = false;
                Check(!Chrome(), "SCRIPTED: with the Chrome switch off even that task gets no DevTools server");
                BrowserTool.Enabled = true;
            }
            WorkspaceSession.Current.Value = null;
            BrowserTool.Enabled = false;
            Check(!Chrome() && !Raw(), "SCRIPTED: the agent-control switch alone never adds a DevTools server outside a task");
            Check(!BrowserDriver.EnvironmentArguments.Contains("remote-debugging", StringComparison.OrdinalIgnoreCase)
                && !File.ReadAllText(RoutingIntentChecks.SourceFile("MainWindow.Workspace.cs")).Contains("--remote-debugging-port", StringComparison.Ordinal)
                && File.ReadAllText(RoutingIntentChecks.SourceFile("MainWindow.Workspace.cs")).Contains("new CoreWebView2EnvironmentOptions(BrowserDriver.EnvironmentArguments)"),
                "SCRIPTED: the app's WebView2 environment opens no remote debugging port, whatever the control switch says");
        }
        finally { WorkspaceSession.Current.Value = null; BrowserTool.Enabled = false; BrowserTool.Control = false; BrowserDriver.Control = false; }
    }

    // ---- local-only: verify who listens, at dispatch ----
    private static async Task LocalOnlyAsync(FakeOllama gateway)
    {
        Check(OllamaClient.Address.Port == gateway.Port, "FIXTURE: OllamaClient points at the fake gateway for these checks");
        var model = new LocalModel("qwen3:8b", ["completion", "tools"]);
        var seen = RuntimeAttestation.ListenersOn(gateway.Port);
        Check(seen.Length > 0 && seen.All(l => !RuntimeAttestation.IsOllamaProcess(l.Process)), $"FIXTURE: the IP Helper listener table finds the fake gateway's socket, owned by {string.Join(", ", seen.Select(l => l.Process + " " + l.Pid))}, not Ollama");
        Check(RuntimeAttestation.Classify(OllamaClient.Address) == EndpointClass.UnknownLoopback, "FIXTURE: a loopback HTTP server that answers like Ollama is not counted as local Ollama");
        var real = RuntimeAttestation.ListenersOn(RuntimeAttestation.OllamaPort);
        if (real.Length > 0 && real.All(l => RuntimeAttestation.IsOllamaProcess(l.Process)))
            Check(RuntimeAttestation.Classify(new Uri("http://127.0.0.1:11434/v1")) == EndpointClass.OllamaDefault, $"LIVE LOCAL: this PC's Ollama ({real[0].Process} pid {real[0].Pid}) on 11434 is verified as OllamaDefault by its listener");
        else Console.WriteLine($"SKIP: LIVE LOCAL Ollama listener check, 11434 is held by [{string.Join(", ", real.Select(l => l.Process))}]");

        async Task<string> Dispatch(LocalModel m)
        {
            DelegationChain.LocalOnlyRun.Value = true; ResourceGovernor.Covered.Value = true;
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            try { return (await Coordinator.ExecuteAsync(Agent.Ollama, m, "Response", "private text", [], null, Path.GetTempPath(), _ => { }, _ => { }, limit.Token)).Text; }
            catch (Exception ex) when (ex is InvalidOperationException or System.Net.Http.HttpRequestException or OperationCanceledException) { return "Error: " + ex.Message; }
            finally { DelegationChain.LocalOnlyRun.Value = false; }
        }

        var refused = await Dispatch(model);
        Check(refused.Contains("could not be verified as Ollama") && gateway.Chats == 0 && gateway.Shows == 0,
            "FIXTURE: a local-only dispatch to a gateway on the Ollama address is refused at dispatch with zero requests forwarded");
        Check((await Dispatch(new LocalModel("gpt-oss:120b-cloud", ["completion"]))).Contains("cloud model") && gateway.Chats == 0, "FIXTURE: an Ollama cloud model is refused before any request");
        try
        {
            RuntimeAttestation.ListenersOn = port => port == gateway.Port ? [new(1, "ollama")] : [];
            gateway.Remote = true;
            var flagged = await Dispatch(model);
            Check(flagged.Contains("remote host") && gateway.Chats == 0 && gateway.Shows == 1, "FIXTURE: a server that passes as Ollama but reports the model on a remote host gets no private text (only the metadata probe)");
            gateway.Remote = false;
            var sent = await Dispatch(model);
            Check(gateway.Chats == 1, $"FIXTURE: control, the same local-only path does reach a verified local Ollama with local model metadata ({(sent.StartsWith("Error:") ? sent : "answered")})");
        }
        finally { RuntimeAttestation.ResetForTests(); gateway.Remote = false; }
        Check(!HermesClient.OnThisPc(new HermesOptions(On: true, Model: "qwen3:8b", BaseUrl: "http://127.0.0.1:" + gateway.Port + "/v1"))
            && !UltronClient.OnThisPc(new UltronOptions(Model: "qwen3:8b", BaseUrl: "http://127.0.0.1:" + gateway.Port + "/v1")),
            "FIXTURE: Hermes and Ultron pointed at the gateway are not on this PC");
        Check(File.ReadAllText(RoutingIntentChecks.SourceFile("HermesClient.cs")).Contains("if (DelegationChain.Current.LocalOnly && !OnThisPc(options))")
            && File.ReadAllText(RoutingIntentChecks.SourceFile("UltronClient.cs")).Contains("if (DelegationChain.Current.LocalOnly && !OnThisPc(options))"),
            "SCRIPTED: Hermes and Ultron check the endpoint again when they start, not only when the run is planned");
    }

    /// <summary>A loopback server that answers like Ollama and counts what it was sent. Remote makes it report every model as running on a remote host.</summary>
    private sealed class FakeOllama : IDisposable
    {
        private readonly HttpListener listener = new();
        public int Port { get; }
        public int Chats, Shows;
        public volatile bool Remote;
        public FakeOllama()
        {
            using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0)) { probe.Start(); Port = ((IPEndPoint)probe.LocalEndpoint).Port; }
            listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            listener.Start();
            _ = Task.Run(async () =>
            {
                while (listener.IsListening)
                {
                    HttpListenerContext c;
                    try { c = await listener.GetContextAsync(); } catch (Exception) { return; }
                    var path = c.Request.Url!.AbsolutePath;
                    string body;
                    if (path == "/api/chat") { Interlocked.Increment(ref Chats); body = "{\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"done\":true,\"done_reason\":\"stop\",\"prompt_eval_count\":1,\"eval_count\":1}\n"; }
                    else if (path == "/api/show") { Interlocked.Increment(ref Shows); body = Remote ? "{\"remote_host\":\"https://ollama.com:443\",\"remote_model\":\"gpt-oss:120b\"}" : "{\"details\":{\"format\":\"gguf\"},\"capabilities\":[\"completion\"]}"; }
                    else if (path == "/api/version") body = "{\"version\":\"0.40.21\"}";
                    else body = "{\"models\":[]}";
                    var bytes = Encoding.UTF8.GetBytes(body);
                    c.Response.ContentType = "application/json"; c.Response.ContentLength64 = bytes.Length;
                    await c.Response.OutputStream.WriteAsync(bytes);
                    c.Response.Close();
                }
            });
        }
        public void Dispose() { try { listener.Stop(); listener.Close(); } catch (ObjectDisposedException) { } }
    }

    // ---- desktop targeting ----
    private static async Task DesktopAsync()
    {
        var shots = Path.Combine(Path.GetTempPath(), "agentdeck-scope-" + Guid.NewGuid().ToString("N")[..8]);
        var title = "AgentDeck scope fixture " + Guid.NewGuid().ToString("N")[..6];
        var children = new List<Process>();
        Process Start(string name, int left, int top, bool topmost)
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in new[] { "--scope", "--scope-window", name, left.ToString(), top.ToString(), topmost ? "1" : "0" }) start.ArgumentList.Add(a);
            var p = Process.Start(start)!; children.Add(p); return p;
        }
        async Task<long> Find(string name, int pid)
        {
            for (var i = 0; i < 150; i++)
            {
                if (DesktopControl.Windows().FirstOrDefault(x => x.Title == name && x.Pid == pid) is { } found) return found.Handle;
                await Task.Delay(100);
            }
            throw new InvalidOperationException("The fixture window did not appear: " + name);
        }
        var approvals = 0;
        Func<string, Task<string?>> Approve(Action? meanwhile = null) => _ => { approvals++; meanwhile?.Invoke(); return Task.FromResult<string?>(null); };
        WorkspaceSession Session(CancellationToken stop = default) => new() { Needs = TaskNeeds.Analyze("use the app on this PC", null, false), Stop = stop, Invoke = (_, _, _) => Task.FromResult("ok") };
        JsonObject Args(string action, object? element = null, double? x = null, double? y = null, string? text = null)
        {
            var o = new JsonObject { ["action"] = action };
            if (element is int n) o["element"] = n;
            if (x is { } xv) o["x"] = xv;
            if (y is { } yv) o["y"] = yv;
            if (text is not null) o["text"] = text;
            return o;
        }
        static int Number(DesktopControl.Frame f, string name) => f.Elements!.First(e => e.Name == name).Number;
        AutomationElement Control(long window, string name) => AutomationElement.FromHandle((nint)window).FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, name));
        ToggleState Agree(long window) => ((TogglePattern)Control(window, "Agree").GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState;
        string NameText(long window) => ((ValuePattern)Control(window, "Name").GetCurrentPattern(ValuePattern.Pattern)).Current.Value;
        DesktopControl.Frame Look(WorkspaceSession s, long window)
        {
            var (_, frame, _, _) = DesktopControl.Capture(shots, window);
            var (_, refs) = DesktopControl.ElementList(window, frame);
            return s.Frame = frame with { Elements = refs };
        }

        var previous = GetForegroundWindow();
        var realForeground = DesktopControl.ForegroundWindow;
        try
        {
            var childA = Start(title + " A", 140, 140, false);
            var a = await Find(title + " A", childA.Id);
            using var one = Session();
            var frame = Look(one, a);
            Check(frame.Target is { } t && t.Handle == a && t.Pid == childA.Id && t.Dpi > 0 && DesktopControl.Identify(a) == t && frame.Id > 0 && frame.Width > 0,
                "REAL WIN32: a window frame records the target's handle, process, start time, bounds, DPI and a frame number");
            Check(frame.Elements!.Any(e => e.Name == "Secret" && e.Password) && frame.Elements!.Any(e => e.Name == "Agree" && e.RuntimeId.Length > 0),
                "REAL UIA: computer_elements numbers each control by its RuntimeId and marks password fields");

            approvals = 0;
            Check((await DesktopControl.ActAsync(one, Args("click", x: frame.Width + 5, y: 10), Approve())).Contains("outside the latest screenshot") && approvals == 0,
                "REAL WIN32: a click outside the frame is refused before the approval card");
            // set_value first: the WPF fixture brings itself to the front when toggled, and then the person's own typing would land in it.
            var typed = await DesktopControl.ActAsync(one, Args("set_value", Number(frame, "Name"), text: "scope check"), Approve());
            Check(typed.StartsWith("Done: set the text") && NameText(a) == "scope check", $"REAL UIA: set_value fills a numbered text box through the Value pattern ({typed} / \"{NameText(a)}\")");
            var before = Agree(a);
            var front = Root(GetForegroundWindow()) == (nint)a ? "the fixture was in front" : "another app was in front";
            var pressed = await DesktopControl.ActAsync(one, Args("click", Number(frame, "Agree")), Approve());
            Check(pressed.StartsWith("Done: toggled") && Agree(a) != before, $"REAL UIA: clicking a numbered checkbox toggles it through the Toggle pattern with no mouse or keyboard ({front}; {pressed})");
            Check((await DesktopControl.ActAsync(one, Args("set_value", Number(frame, "Secret"), text: "hunter2"), Approve())).Contains("password field"),
                "REAL UIA: set_value into a password field is refused");

            // Opensky-style approvals: only actions that send, buy, delete, move or record ask, in any app.
            DesktopControl.ElementRef Named(string n) => new(1, [1], n, "button", false);
            string? Risk(string action, string? name = null, string? keys = null) => DesktopControl.RiskOf(action, keys is null ? [] : new JsonObject { ["keys"] = keys }, name is null ? null : Named(name), default);
            Check(Risk("click", "Send") is { } send && send.Contains("Send") && Risk("click", "Place order") is not null && Risk("click", "Delete") is not null && Risk("drag") is not null && Risk("key", keys: "shift+delete") is not null,
                "Risky approvals: Send, Place order, Delete, a drag and Shift+Delete each ask first");
            Check(Risk("click", "Agree") is null && Risk("click", "Sign in") is null && Risk("click", "Search") is null && Risk("key", keys: "ctrl+s") is null && Risk("right_click", "Delete") is null,
                "Risky approvals: Agree, Sign in, Search, Ctrl+S and opening a context menu do not ask");
            string? Focused(string action, string input, string focused) => DesktopControl.RiskOf(action, new JsonObject { [action == "key" ? "keys" : "text"] = input }, null, default, focused);
            Check(new[] { "control+enter", "shift+ctrl+enter", "Return + Ctrl", "s+alt", "shift+del" }.All(k => Focused("key", k, "") is not null)
                && Focused("key", "enter", "Send") is not null && Focused("key", "space", "Place order") is not null && Focused("type", "hi\r", "Message") is not null
                && Focused("key", "space", "Message") is null && Focused("key", "enter", "Search") is null && Focused("key", "shift+enter", "Message") is null && Focused("type", "hi", "Message") is null,
                "Risky approvals: key aliases, modifier order, Enter or Space on a focused Send or order button and a typed carriage return ask; ordinary keys do not");
            var risks = 0;
            before = Agree(a);
            var quiet = await DesktopControl.ActAsync(one, Args("click", Number(frame, "Agree")), Approve(), (_, _) => { risks++; return Task.FromResult<string?>(null); });
            Check(quiet.StartsWith("Done: toggled") && risks == 0 && Agree(a) != before, $"REAL UIA: a harmless control is used with no risk card ({quiet})");

            // The window moves after the frame was taken, and while the approval card waits.
            MoveWindow((nint)a, 180, 160, 420, 320, true);
            before = Agree(a); approvals = 0;
            Check((await DesktopControl.ActAsync(one, Args("click", Number(frame, "Agree")), Approve())).Contains("window changed") && approvals == 0 && Agree(a) == before,
                "REAL WIN32: a window moved after the screenshot is refused, before approval, and the control is untouched");
            Check((await DesktopControl.ActAsync(one, Args("click", x: 20, y: 40), Approve())).Contains("window changed"), "REAL WIN32: a pixel click on the moved window is refused too");
            frame = Look(one, a);
            var ok = await DesktopControl.ActAsync(one, Args("click", Number(frame, "Agree")), Approve(() => MoveWindow((nint)a, 140, 140, 420, 320, true)));
            Check(ok.Contains("window changed") && Agree(a) == before, "REAL WIN32: a window moved while the approval card waited is refused with no action");

            // Covered: a topmost window over the click point.
            frame = Look(one, a);
            var childB = Start(title + " B", 140, 140, true);
            var b = await Find(title + " B", childB.Id);
            var (cx, cy) = DesktopControl.ToShot(frame, 140 + 100, 140 + 100);
            approvals = 0;
            Check((await DesktopControl.ActAsync(one, Args("click", x: cx, y: cy), Approve())).Contains("covers that point") && approvals == 0,
                "REAL WIN32: a click on a point another window now covers is refused (WindowFromPoint root is not the target)");
            MoveWindow((nint)b, 900, 140, 420, 320, true);

            // C3 pilot: act on a window while another app is in front. Same desktop, UIA pattern only; not isolation, so the lease stays.
            DesktopControl.Focus(b);
            for (var i = 0; i < 40 && Root(GetForegroundWindow()) != (nint)b; i++) await Task.Delay(50);
            if (Root(GetForegroundWindow()) == (nint)b)
            {
                frame = Look(one, a); before = Agree(a);
                var behind = await DesktopControl.ActAsync(one, Args("click", Number(frame, "Agree")), Approve());
                var raised = Root(GetForegroundWindow()) == (nint)a;
                Check(behind.StartsWith("Done: toggled") && Agree(a) != before,
                    $"REAL UIA: a numbered control is toggled while another app is in front, with no mouse or keyboard input (the WPF target {(raised ? "brought itself to the front when toggled" : "stayed behind")})");
            }
            else Console.WriteLine("SKIP: background UIA action check, Windows did not give the second fixture window the foreground");

            // Foreground switched while the approval card waited (the foreground is a replaced seam, the windows are real).
            DesktopControl.ForegroundWindow = () => (nint)a;
            var text = NameText(a);
            var switched = await DesktopControl.ActAsync(one, Args("type", text: "should never arrive"), Approve(() => DesktopControl.ForegroundWindow = () => (nint)b));
            Check(switched.Contains("switched to another window") && NameText(a) == text, "REAL WIN32 + SCRIPTED FOREGROUND: the person switching windows during approval cancels typing");
            // Claim a fixture window is in front while the real keyboard focus is somewhere else (never the claimed window).
            var aside = Root(GetForegroundWindow()) == (nint)a ? b : a;
            DesktopControl.ForegroundWindow = () => (nint)aside;
            var (textA, textB) = (NameText(a), NameText(b));
            var elsewhere = await DesktopControl.ActAsync(one, Args("type", text: "should never arrive"), Approve());
            Check(elsewhere.Contains("keyboard focus is not inside") && NameText(a) == textA && NameText(b) == textB, $"REAL UIA: keys are refused when the real keyboard focus is not inside the approved app ({elsewhere})");
            DesktopControl.ForegroundWindow = realForeground;

            // AgentDeck's own windows: a window of this process is never a target.
            var own = OwnWindow(new Rect(620, 520, 300, 200));
            try
            {
                var (_, screen, _, _) = DesktopControl.Capture(shots);
                one.Frame = screen;
                GetWindowRect((nint)own.Handle, out var r);
                var (ox, oy) = DesktopControl.ToShot(screen, (r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2);
                approvals = 0;
                Check((await DesktopControl.ActAsync(one, Args("click", x: ox, y: oy), Approve())).Contains("AgentDeck itself") && approvals == 0, "REAL WIN32: a click on an AgentDeck window is refused");
                Check(DesktopControl.Identify(own.Handle) is null && (await DesktopControl.ActAsync(one, new JsonObject { ["action"] = "focus", ["window"] = own.Handle }, Approve())).Contains("AgentDeck itself"),
                    "REAL WIN32: AgentDeck's own window cannot be identified or focused as a target");
            }
            finally { own.Close(); }

            // Exclusive desktop lease.
            frame = Look(one, a);
            using (var two = Session())
            {
                two.Frame = frame;
                var busy = await DesktopControl.ActAsync(two, Args("click", Number(frame, "Agree")), Approve());
                Check(busy.Contains("another AgentDeck task is using the mouse and keyboard") && DesktopLease.HeldBy(one), "SCRIPTED LEASE + REAL WINDOW: a second task gets a busy error while the first holds the desktop");
                one.Dispose();
                Check((await DesktopControl.ActAsync(two, Args("click", Number(frame, "Agree")), Approve())).StartsWith("Done") && DesktopLease.HeldBy(two), "SCRIPTED LEASE: the desktop frees itself when the holding task ends");
            }
            using (var stop = new CancellationTokenSource())
            using (var stopped = Session(stop.Token))
            {
                stopped.Frame = frame; before = Agree(a);
                Check((await DesktopControl.ActAsync(stopped, Args("click", Number(frame, "Agree")), Approve(stop.Cancel))).Contains("stopped") && Agree(a) == before,
                    "REAL UIA: Stop pressed while the approval card waits means nothing is done");
            }

            // Replaced: the window closes and a new process opens one with the same title in the same place.
            using (var three = Session())
            {
                var old = Look(three, a);
                childA.Kill(); childA.WaitForExit(5000);
                var again = Start(title + " A", 140, 140, false);
                var a2 = await Find(title + " A", again.Id);
                Check(a2 != a || DesktopControl.Identify(a2)!.Pid != old.Target!.Pid, "REAL WIN32: the replacement window belongs to a new process");
                Check((await DesktopControl.ActAsync(three, Args("click", x: 20, y: 40), Approve())).Contains("window changed")
                    && (await DesktopControl.ActAsync(three, Args("click", Number(old, "Agree")), Approve())).Contains("window changed"),
                    "REAL WIN32: a frame of a closed window is refused even when a look-alike replaced it");
                var gone = old.Target!; Check(gone with { Pid = gone.Pid + 1 } != gone && gone with { Started = gone.Started.AddSeconds(1) } != gone,
                    "SCRIPTED: the same handle in another process, or the same pid restarted, is another target");

                // Password field with the real keyboard focus. Needs the foreground; if Windows will not hand it over, the check is skipped, not passed.
                DesktopControl.Focus(a2);
                bool InPassword() { try { var f = AutomationElement.FocusedElement; return f is not null && f.Current.IsPassword && f.Current.ProcessId == again.Id; } catch (ElementNotAvailableException) { return false; } }
                for (var i = 0; i < 60 && !(GetForegroundWindow() == (nint)a2 && InPassword()); i++) await Task.Delay(50);
                if (GetForegroundWindow() == (nint)a2 && InPassword())
                {
                    var pw = await DesktopControl.ActAsync(three, Args("type", text: "hunter2"), Approve());
                    Check(pw.Contains("password field"), $"REAL WIN32/UIA: typing while a password field has the keyboard focus is refused ({pw})");
                }
                else Console.WriteLine("SKIP: password-field typing check, Windows did not give the fixture window the foreground and password focus");
            }
        }
        finally
        {
            DesktopControl.ForegroundWindow = realForeground;
            foreach (var p in children) { try { if (!p.HasExited) p.Kill(); } catch (InvalidOperationException) { } p.Dispose(); }
            if (previous != 0) DesktopControl.Focus(previous);
            try { Directory.Delete(shots, true); } catch (IOException) { }
        }
    }

    /// <summary>A plain window of this process (as AgentDeck's own would be), topmost and not activated, on its own STA thread.</summary>
    private static (long Handle, Action Close) OwnWindow(Rect at)
    {
        var ready = new TaskCompletionSource<(long, Dispatcher)>();
        var thread = new Thread(() =>
        {
            var w = new Window { Title = "AgentDeck own window check", Left = at.Left, Top = at.Top, Width = at.Width, Height = at.Height, Topmost = true, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual };
            w.Show();
            ready.SetResult((new System.Windows.Interop.WindowInteropHelper(w).Handle, w.Dispatcher));
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA); thread.IsBackground = true; thread.Start();
        var (handle, dispatcher) = ready.Task.GetAwaiter().GetResult();
        Thread.Sleep(300);
        return (handle, () => dispatcher.InvokeShutdown());
    }

    /// <summary>The fixture app in its own process: a text box, a password box, a checkbox and a button. Closes itself after three minutes.</summary>
    private static void ChildWindow(string title, int left, int top, bool topmost)
    {
        var thread = new Thread(() =>
        {
            var name = new TextBox(); System.Windows.Automation.AutomationProperties.SetName(name, "Name");
            var secret = new PasswordBox(); System.Windows.Automation.AutomationProperties.SetName(secret, "Secret");
            var status = new TextBlock { Text = "idle" };
            var press = new Button { Content = "Press" }; press.Click += (_, _) => status.Text = "pressed";
            var panel = new StackPanel { Margin = new Thickness(12) };
            foreach (UIElement e in new UIElement[] { name, secret, new CheckBox { Content = "Agree" }, press, status }) panel.Children.Add(e);
            var w = new Window { Title = title, Left = left, Top = top, Width = 420, Height = 320, Topmost = topmost, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Content = panel };
            w.Activated += (_, _) => secret.Focus();
            w.Closed += (_, _) => Dispatcher.CurrentDispatcher.InvokeShutdown();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(3) }; timer.Tick += (_, _) => w.Close(); timer.Start();
            w.Show();
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
    }

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint h, out RECT r);
    [DllImport("user32.dll")] private static extern bool MoveWindow(nint h, int x, int y, int width, int height, bool repaint);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint h, uint flags);
    private static nint Root(nint h) => h == 0 ? 0 : GetAncestor(h, 2 /* GA_ROOT */);
}
