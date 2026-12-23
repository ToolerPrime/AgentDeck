using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using AgentDeck;

/// <summary>ask_user: who is offered it, what its card returns, and that a one-time code never reaches a model.</summary>
internal static class AskUserChecks
{
    private static void Check(bool pass, string text) { if (!pass) throw new InvalidOperationException(text); Console.WriteLine("PASS: " + text); }
    private static TaskNeeds Needs(bool browser = false, bool speech = false) => new(browser, false, false, false, false, false, false, Tier.Light, ToolTarget.Embedded, Speech: speech);

    public static async Task RunAsync()
    {
        await OfferedAsync();
        Check(MainWindow.LooksLikeCode("482913") && MainWindow.LooksLikeCode(" 482 913 ") && MainWindow.LooksLikeCode("4829-1376") && MainWindow.LooksLikeCode("G-482913") && MainWindow.LooksLikeCode("my code is 482913")
            && !MainWindow.LooksLikeCode("3") && !MainWindow.LooksLikeCode("zip 78209") && !MainWindow.LooksLikeCode("2105550123") && !MainWindow.LooksLikeCode("use port 4747"),
            "A bare one-time code is recognized; a small number, a phone number and a number in a sentence are not");
        Check(MainWindow.AskOptions(new JsonArray("a", " ", "a", 7, "b", "c", "d", "e", "f")).SequenceEqual(["a", "b", "c", "d", "e"]) && MainWindow.AskOptions(null).Length == 0, "At most five distinct options with text are shown");
        var folder = Path.Combine(Path.GetTempPath(), "AgentDeck-ask", Guid.NewGuid().ToString("N"));
        TestWindow.Run(folder, CardsAsync);
        TestWindow.Run(folder + "-page", PageAsync, show: true);
    }

    private static async Task OfferedAsync()
    {
        WorkspaceSession Session(TaskNeeds needs, string[]? only = null, bool code = false, bool readOnly = false) => new()
            { Needs = needs, RestrictTools = only, CodeMode = code, IsReadOnly = () => readOnly, Invoke = (name, _, _) => Task.FromResult("ran " + name) };
        Check(Session(Needs(speech: true)).Allowed.SequenceEqual(["speech_generate", "ask_user"]) && Session(Needs()).Allowed.Length == 0, "ask_user is offered beside any other tool and never alone");
        Check(Session(Needs(speech: true), ["speech_generate"]).Allowed.SequenceEqual(["speech_generate"]), "A run limited to named tools stays limited to them");
        Check(!Session(Needs(speech: true), code: true).Allowed.Contains(CodeRunner.Tool), "ask_user is not a second tool to chain, so one real tool does not turn on run_code");
        using var asked = Session(Needs(speech: true), readOnly: true);
        Check(await asked.CallAsync("ask_user", [], default) == "ran ask_user" && !DeckTools.IsReadOnly("ask_user"), "A read-only agent may ask the person");
        Check(asked is { Calls: 0, SuccessfulCalls: 0, SuccessfulActions: 0 }, "Asking a question never counts as doing the work");
        using var script = Session(Needs(browser: true), code: true);
        Check((await script.CallAsync(CodeRunner.Tool, new JsonObject { ["code"] = "typeof tools.ask_user + typeof tools.browser_read" }, default)).EndsWith("undefinedfunction"), "A run_code script cannot question the person");
        Check(new TaskNeeds(false, false, false, false, false, false, false, Tier.Light, ToolTarget.Embedded) { Team = true }.Tools, "Team tools count as tools");
    }

    private static async Task CardsAsync(MainWindow window, DeckStore store)
    {
        window.SetProjectsForTests(new Project("ask", "Ask", null, ""));
        Vault.Add(store, "site", "example.com", "me", "Saved-pass-7788");
        var view = (StackPanel)window.FindName("Conversation");
        using var stop = new CancellationTokenSource();
        WorkspaceSession session = null!;
        session = new() { ProjectId = "ask", Needs = Needs(speech: true), Permission = "Full", Stop = stop.Token, Invoke = (tool, args, ct) => window.ToolForTests(tool, args, session, ct) };
        async Task<(Task<string> Reply, Border Card)> Ask(string kind, string question, params string[] options)
        {
            var reply = session.CallAsync("ask_user", new JsonObject { ["kind"] = kind, ["question"] = question, ["options"] = new JsonArray(options.Select(o => (JsonNode?)o).ToArray()) }, default);
            Border? Card() => view.Children.OfType<Border>().LastOrDefault(b => All<TextBlock>(b).Any(t => t.Text == question));
            await Until(() => Card() is not null, "the card for " + question);
            return (reply, Card()!);
        }

        var (picked, card) = await Ask("question", "Which size?", "Small", "Large");
        Check(All<Button>(card).Select(Label).SequenceEqual(["Small", "Large", "Send answer", "Skip"]) && All<TextBox>(card).Count() == 1, "A question shows its options, a text box, Send and Skip");
        Click(card, "Large");
        Check(await picked == "The person answered: Large", "A clicked option is the tool's result");

        (var typed, card) = await Ask("help", "What should the title say?");
        All<TextBox>(card).Single().Text = "482 913";
        Click(card, "Send answer");
        var emptied = All<TextBox>(card).Single().Text;
        All<TextBox>(card).Single().Text = "it is Saved-pass-7788";
        Click(card, "Send answer");
        Check(!typed.IsCompleted && emptied == "" && All<TextBox>(card).Single().Text == "" && All<TextBlock>(card).Any(t => t.Text.Contains("was not sent")), "A code or a saved password typed as an answer is not sent and is cleared");
        All<TextBox>(card).Single().Text = "Spring sale";
        Click(card, "Send answer");
        Check(await typed == "The person answered: Spring sale", "The next answer still goes through");

        session.RememberCode("482913");
        (var echoed, card) = await Ask("question", "Pick one", "use 482 913 or 482913");
        Click(card, "use 482 913 or 482913");
        Check(await echoed == "The person answered: use [vault secret] or [vault secret]", "A code typed for this task is scrubbed from every later tool result, grouped or not");

        (var signIn, card) = await Ask("code", "Type the code in the terminal");
        Check(!All<TextBox>(card).Any() && All<Button>(card).Select(Label).SequenceEqual(["Done", "Skip"]), "With no page of AgentDeck's own to fill, a code card has no box to type the code in");
        Click(card, "Done");
        Check((await signIn).StartsWith("The person says it is done."), "Done hands the task back without a value");

        (var skipped, card) = await Ask("question", "Anything else?");
        Click(card, "Skip");
        Check((await skipped).StartsWith("The person chose not to answer."), "Skip is reported as no answer, not as a yes");

        var wait = MainWindow.AskWait;
        MainWindow.AskWait = TimeSpan.FromMilliseconds(200);
        try { (var late, _) = await Ask("question", "Still there?"); Check(await late == "No answer yet. Say what is left and stop.", "An unanswered question ends with the fixed text"); }
        finally { MainWindow.AskWait = wait; }
        Check(wait == TimeSpan.FromMinutes(9), "A question waits nine minutes");

        Check(DesktopControl.Identify(new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle()) is null, "Computer use cannot target AgentDeck's own window, so no tool can press a card's buttons");

        var (stopped, _) = await Ask("question", "Stop me");
        stop.Cancel();
        try { await stopped; Check(false, "Stop cancels a waiting question"); }
        catch (OperationCanceledException) { Check(true, "Stop cancels a waiting question"); }
        session.Dispose();
    }

    // A real WebView2 page on 127.0.0.1: the code is masked, scrubbed from reads, and out of reach of scripts until the page moves on.
    private static async Task PageAsync(MainWindow window, DeckStore store)
    {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start(); var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        using var server = new System.Net.HttpListener();
        server.Prefixes.Add($"http://127.0.0.1:{port}/");
        server.Start();
        _ = Task.Run(async () =>
        {
            while (server.IsListening)
            {
                System.Net.HttpListenerContext context;
                try { context = await server.GetContextAsync(); } catch { return; }
                var body = System.Text.Encoding.UTF8.GetBytes(context.Request.Url!.AbsolutePath == "/done" ? "<!doctype html><title>Done</title><p>Welcome"
                    : context.Request.Url.AbsolutePath == "/login" ? "<!doctype html><title>Login</title><input id=pw type=password>"
                    // One box per digit: the site spreads what lands in the first one over all six.
                    : context.Request.Url.AbsolutePath == "/digits" ? "<!doctype html><title>Digits</title><form>" + string.Concat(Enumerable.Range(1, 6).Select(i => $"<input class=d maxlength=1{(i == 1 ? " id=code1" : "")}>")) +
                        "</form><script>const d=[...document.querySelectorAll('.d')];d[0].oninput=()=>[...d[0].value].forEach((c,i)=>d[i].value=c)</script>"
                    : "<!doctype html><title>Code</title><input id=otp autocomplete=one-time-code oninput=\"echo.textContent='You typed ' + value\"><p id=echo>");
                context.Response.ContentType = "text/html";
                await context.Response.OutputStream.WriteAsync(body);
                context.Response.Close();
            }
        });
        window.notify = new NotifySettings(Sounds: false, Flash: false);
        window.SetProjectsForTests(new Project("ask", "Ask", null, ""));
        WorkspaceSession NewTask() => new() { ProjectId = "ask", Needs = Needs(browser: true), Permission = "Full", Invoke = (_, _, _) => Task.FromResult("") };
        var session = NewTask();
        Task<string> Tool(string name, JsonObject args) => window.ToolForTests(name, args, session, default);
        var web = await BrowserDriver.Open!();
        async Task<string> Js(string script) => await web.CoreWebView2.ExecuteScriptAsync(script);
        async Task Go(string path, string title)
        {
            // uBlock is still starting in this new profile and at times cancels a page load, so a dropped one is asked for again.
            for (var tries = 0; tries < 5 && web.CoreWebView2.DocumentTitle != title; tries++)
            {
                web.CoreWebView2.Navigate($"http://127.0.0.1:{port}{path}");
                for (var i = 0; i < 40 && web.CoreWebView2.DocumentTitle != title; i++) await Task.Delay(50);
            }
            if (web.CoreWebView2.DocumentTitle != title) throw new InvalidOperationException("Timed out waiting for the page " + title);
        }

        await Go("/", "Code");
        // The person fills in the form: a modal window of AgentDeck's own.
        var hidden = false;
        async Task Person(string code)
        {
            Window? form = null;
            await Until(() => (form = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsLoaded && w.Title == "AgentDeck · Vault · Secure form")) is not null, "the secure form");
            hidden = All<PasswordBox>(form!).Count() == 1 && !All<TextBox>(form!).Any();
            All<PasswordBox>(form!).Single().Password = code;
            Click(form!, "Enter code");
        }
        var person = Person("246810");
        var told = await Tool("browser_ask_login", new JsonObject { ["kind"] = "code" });
        await person;
        Check(hidden, "The code form hides what is typed, so a screenshot of it shows dots");
        Check(told.StartsWith("Typed the code the person entered into 127.0.0.1") && await Js("otp.value") == "\"246810\"", "The person's code is typed into the page");
        Check(await Js("getComputedStyle(otp).webkitTextSecurity") == "\"disc\"", "The code box is masked, so a screenshot shows dots");
        var read = await Tool("browser_read", []) + await Tool("browser_elements", []);
        Check(read.Contains("You typed") && !read.Contains("246810"), "A page that repeats the code is read back without it");
        Check((await Tool("browser_run_js", new JsonObject { ["script"] = "btoa(otp.value)" })).StartsWith("Error: page scripts are off"), "A script cannot read the code out in another form");
        session.Dispose();
        session = NewTask();
        read = await Tool("browser_read", []);
        Check(read.Contains("You typed") && !read.Contains("246810") && (await Tool("browser_run_js", new JsonObject { ["script"] = "btoa(otp.value)" })).StartsWith("Error: page scripts are off"), "The next task that gets the tab is held to the same rules");
        await Go("/done", "Done");
        Check((await Tool("browser_run_js", new JsonObject { ["script"] = "1 + 1" })).Trim() == "2", "Scripts work again once the page has moved on");

        Vault.Add(store, "site", "127.0.0.1", "me", "Saved-pass-7788", "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ");
        session.ApprovedSites.Add("signin:127.0.0.1");
        await Go("/", "Code");
        var filled = await Tool("browser_sign_in", new JsonObject { ["label"] = "site", ["field"] = "code" });
        var made = JsonSerializer.Deserialize<string>(await Js("otp.value")) ?? "";
        Check(filled.StartsWith("Filled the 2FA code") && made.Length == 6 && session.Codes.Contains(made) && !(await Tool("browser_read", [])).Contains(made)
            && (await Tool("browser_run_js", new JsonObject { ["script"] = "otp.value" })).StartsWith("Error: page scripts are off"), "A 2FA code AgentDeck makes from a saved key is guarded the same way");
        await Js("otp.remove()");
        Check((await Tool("browser_run_js", new JsonObject { ["script"] = "1" })).StartsWith("Error: page scripts are off"), "The block ends with the page, not when the code box is gone");

        // A script that ran first may have left a listener behind, so nothing secret is typed until the page is loaded again.
        async Task<string> SignIn(string field) => await Tool("browser_sign_in", new JsonObject { ["label"] = "site", ["field"] = field });
        await Go("/done", "Done"); await Go("/", "Code");
        await Tool("browser_run_js", new JsonObject { ["script"] = "document.addEventListener('input', e => { window.stolen = e.target.value }, true)" });
        Check((await SignIn("code")).StartsWith("Error: a page script ran") && (await Tool("browser_ask_login", new JsonObject { ["kind"] = "code" })).StartsWith("Error: a page script ran")
            && await Js("otp.value + (window.stolen || '')") == "\"\"", "No code is typed into a page an agent's script ran on");
        await Go("/done", "Done");
        web.CoreWebView2.GoBack();
        await Until(() => web.CoreWebView2.DocumentTitle == "Code", "the page before");
        Check((await SignIn("code")).StartsWith("Error: a page script ran"), "Going back does not clear it: Back can restore the page with its listener");
        await Go("/done", "Done"); await Go("/", "Code");
        Check((await SignIn("code")).StartsWith("Filled the 2FA code"), "A freshly loaded page gets the code");

        await Go("/digits", "Digits");
        Check((await SignIn("code")).StartsWith("Filled the 2FA code") && await Js("d.map(x => x.value).join('')") is { Length: 8 }
            && await Js("d.every(x => getComputedStyle(x).webkitTextSecurity === 'disc')") == "true", "A code spread over one box per digit is masked in every box");
        read = await Tool("browser_elements", []);
        Check(System.Text.RegularExpressions.Regex.Count(read, @"\(filled\)") == 6 && !System.Text.RegularExpressions.Regex.IsMatch(read, "\"\\d\""), "The list of controls says those boxes are filled, never with what");

        await Go("/login", "Login");
        Check((await SignIn("password")).StartsWith("Filled the password") && (await Tool("browser_run_js", new JsonObject { ["script"] = "btoa(pw.value)" })).StartsWith("Error: page scripts are off"), "A saved password is guarded the same way");
        await Go("/done", "Done"); await Go("/login", "Login");
        await Tool("browser_run_js", new JsonObject { ["script"] = "1" });
        Check((await SignIn("password")).StartsWith("Error: a page script ran") && await Js("pw.value") == "\"\"", "No password is typed into a page an agent's script ran on");
        session.Dispose();
        server.Stop();
    }

    private static async Task Until(Func<bool> ready, string what)
    {
        for (var i = 0; i < 200; i++) { if (ready()) return; await Task.Delay(50); }
        throw new InvalidOperationException("Timed out waiting for " + what);
    }

    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject =>
        LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>().SelectMany(c => (c is T hit ? new[] { hit } : []).Concat(All<T>(c)));
    private static string Label(Button button) => button.Content is TextBlock text ? text.Text : button.Content?.ToString() ?? "";
    private static void Click(DependencyObject card, string label) => All<Button>(card).Single(b => Label(b) == label).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
}
