using System.IO;
using AgentDeck;

internal static class VaultChecks
{
    public static void Run()
    {
        var db = Path.Combine(Path.GetTempPath(), "AgentDeck-vault", Guid.NewGuid().ToString("N") + ".db");
        Directory.CreateDirectory(Path.GetDirectoryName(db)!);
        using var store = new DeckStore(db);
        const string secret = "Hunter2-correct-horse";
        Vault.Add(store, "github", "https://www.GitHub.com/login", "trevor", secret);
        var entries = Vault.Load(store);
        Require(entries.Count == 1 && entries[0].Site == "github.com", "Site is normalized to its host");
        Require(!entries[0].Secret.Contains(secret) && Vault.Unprotect(entries[0].Secret) == secret, "Password is stored encrypted and decrypts for this user");
        var raw = string.Concat(new[] { db, db + "-wal" }.Where(File.Exists).Select(f =>
        {
            using var stream = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, System.Text.Encoding.Latin1);
            return reader.ReadToEnd();
        }));
        Require(raw.Contains("github.com") && !raw.Contains(secret), "Database files never hold the plain password");

        var log = new List<VaultAudit>();
        Require(Vault.Resolve("{{vault:github.password}}", entries, "gist.github.com", log.Add) == secret, "Placeholder fills on the saved site and its subdomains");
        Require(Vault.Resolve("user={{vault:github.username}}", entries, "github.com", log.Add) == "user=trevor", "Username placeholder fills inside text");
        Throws(() => Vault.Resolve("{{vault:github.password}}", entries, "github.com.evil.io", log.Add), "Look-alike host is refused");
        Throws(() => Vault.Resolve("{{vault:github.password}}", entries, null, log.Add), "Unknown page is refused");
        Throws(() => Vault.Resolve("{{vault:nope.password}}", entries, "github.com", log.Add), "Unknown label is refused");
        Require(log.Count(a => a.Allowed) == 2 && log.Count(a => !a.Allowed) == 3, "Every fill and refusal is audited");
        Require(!Vault.Prompt(entries).Contains(secret) && Vault.Prompt(entries).Contains("{{vault:github.password}}"), "Model prompt lists placeholders, not passwords");
        Require(Vault.Scrub($"value is {secret}!", [secret]) == "value is [vault secret]!", "Replies are scrubbed of saved passwords");
        Require(Vault.Scrub("{\"v\":\"pa\\\"ss\\\\word\"}", ["pa\"ss\\word"]) == "{\"v\":\"[vault secret]\"}", "A password with a quote or backslash is scrubbed from JSON script results too");
        var relaxed = new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var twice = System.Text.Json.JsonSerializer.Serialize(System.Text.Json.JsonSerializer.Serialize(new { v = "pa\"ss\\word" }, relaxed), relaxed); // what ExecuteScriptAsync returns for JSON.stringify
        Require(!Vault.Scrub(twice, ["pa\"ss\\word"]).Contains("ss") , "A script that returns JSON.stringify(...) is scrubbed through both encodings");
        Vault.Remove(store, "GitHub");
        Require(Vault.Load(store).Count == 0, "Entry can be removed");
        TwoFactor(store, db);
    }

    // 2FA: RFC 6238 test vectors, site binding for codes, and the in-app browser fill script.
    static void TwoFactor(DeckStore store, string db)
    {
        const string sha1 = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ"; // RFC 6238 key "12345678901234567890"
        Require(Vault.Totp(sha1, DateTimeOffset.FromUnixTimeSeconds(59)) == "287082" && Vault.Totp(sha1, DateTimeOffset.FromUnixTimeSeconds(1111111109)) == "081804",
            "2FA codes match the RFC 6238 SHA1 test vectors, leading zero kept");
        Require(Vault.Totp("otpauth://totp/Test:me?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQGEZA&algorithm=SHA256&digits=8", DateTimeOffset.FromUnixTimeSeconds(59)) == "46119246",
            "otpauth:// links set algorithm and digits (RFC 6238 SHA256 vector)");
        Require(Vault.Totp("gezd gnbv-gy3t qojq gezd gnbv gy3t qojq", DateTimeOffset.FromUnixTimeSeconds(59)) == "287082", "Setup keys pasted with spaces, dashes or lower case work");
        Throws(() => Vault.Totp("123456", DateTimeOffset.UtcNow), "A 6-digit code pasted instead of the setup key is refused");
        Throws(() => Vault.Add(store, "bank", "bank.com", "me", "pw-123456", "not a key"), "A login with a bad 2FA key is not saved");

        const string password = "Bank-pass-778899";
        Vault.Add(store, "bank", "bank.com", "me@x.com", password, sha1);
        Vault.Add(store, "mail", "mail.com", "me", "Mail-pass-112233");
        var entries = Vault.Load(store);
        var raw = string.Concat(new[] { db, db + "-wal" }.Where(File.Exists).Select(f =>
        {
            using var stream = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return new StreamReader(stream, System.Text.Encoding.Latin1).ReadToEnd();
        }));
        Require(entries.Single(e => e.Label == "bank").Totp is { } stored && Vault.Unprotect(stored) == sha1 && !raw.Contains(sha1), "2FA key is stored encrypted, never in plain text");
        var log = new List<VaultAudit>();
        var before = DateTimeOffset.UtcNow;
        var code = Vault.Resolve("{{vault:bank.code}}", entries, "login.bank.com", log.Add);
        Require(code == Vault.Totp(sha1, before) || code == Vault.Totp(sha1, DateTimeOffset.UtcNow), "{{vault:label.code}} fills the current 2FA code on the saved site");
        Throws(() => Vault.Resolve("{{vault:bank.code}}", entries, "bank.com.evil.io", log.Add), "A 2FA code is refused on a look-alike site");
        Throws(() => Vault.Resolve("{{vault:mail.code}}", entries, "mail.com", log.Add), "A code is refused for a login with no 2FA key");
        Require(log.Count(a => !a.Allowed) == 2 && log.Any(a => a.Reason == "no 2FA key saved"), "2FA fills and refusals are audited");
        var prompt = Vault.Prompt(entries);
        Require(prompt.Contains("{{vault:bank.code}}") && !prompt.Contains("{{vault:mail.code}}") && !prompt.Contains(sha1) && !prompt.Contains(password) && prompt.Contains("browser_sign_in"),
            "Model is told which logins have 2FA and how to sign in, never a key or password");
        var secrets = Vault.Secrets(store);
        Require(secrets.Contains(password) && secrets.Contains(sha1) && Vault.Scrub("key " + sha1, secrets) == "key [vault secret]", "Scrubbing covers 2FA keys as well as passwords");

        var script = Vault.FillScript(null, "password", "a\"b</script>'c", "bank.com");
        Require(script.Contains("location.hostname !== \"bank.com\"") && script.Contains("\"a\\u0022b\\u003C/script\\u003E\\u0027c\"") && script.Contains("el.type !== 'password'"),
            "Fill script re-checks the host, escapes the value, and only puts a password in a password box");
        Require(WorkspaceSession.Names(new TaskNeeds(true, false, false, false, false, false, false, Tier.Standard, ToolTarget.Embedded), null).Contains("browser_sign_in") && DeckTools.Definitions(["browser_sign_in"]).Count == 1,
            "browser_sign_in is offered to every model that gets AgentDeck's Browser tab");
        Require(!File.ReadAllText(RoutingIntentChecks.SourceFile("ComputeHost.cs")).Contains("browser_sign_in") && File.ReadAllText(RoutingIntentChecks.SourceFile("MainWindow.Tools.cs")).Contains("name is \"browser_sign_in\" or \"browser_ask_login\") return \"Error: saved logins only fill in this PC"),
            "Saved logins never fill on a paired remote computer");
        Vault.Remove(store, "bank"); Vault.Remove(store, "mail");
        AskLogin();
    }

    // browser_ask_login: every browser task is told about it, the tool reaches every target that has a local browser, and labels are safe.
    static void AskLogin()
    {
        Require(Vault.Prompt([]).Contains("browser_ask_login") && !Vault.Prompt([]).Contains("Saved logins:"), "Even with an empty vault, browser tasks are told to open the secure sign-in form");
        Require(Vault.LabelFor("https://www.portal.acme.com/login", []) == "portal-acme-com" &&
            Vault.LabelFor("portal.acme.com", [new("portal-acme-com", "other.com", "", "")]) == "portal-acme-com-2", "Secure-form logins get a readable label that never overwrites another site's");
        TaskNeeds Needs(ToolTarget target) => new(true, false, false, false, false, false, false, Tier.Standard, target);
        Require(WorkspaceSession.Names(Needs(ToolTarget.Embedded), null).Contains("browser_ask_login") && WorkspaceSession.Names(Needs(ToolTarget.PersonalBrowser), null) is var chrome &&
            chrome.Contains("browser_ask_login") && !chrome.Contains("browser_sign_in") && !WorkspaceSession.Names(Needs(ToolTarget.RemoteComputer), null).Contains("browser_ask_login"),
            "browser_ask_login reaches the Browser tab and the person's Chrome, never a remote computer");
        Require(DeckTools.Definitions(["browser_ask_login"]).Count == 1 && File.ReadAllText(RoutingIntentChecks.SourceFile("MainWindow.Vault.cs")).Contains("BrowserTool.VaultEntries = Vault.Load(store).Count"),
            "A login saved from the secure form turns on the Chrome vault proxy for the next task");

        var mail = TaskNeeds.Analyze("go into my email and find the invoice from Acme", null, false);
        Require(mail is { App: "Gmail", Connector: true, Communications: false } && TaskNeeds.Analyze("Read my agent email inbox", null, false) is { App: null, Communications: true },
            "\"My email\" means the person's own mailbox, not the agent's AgentMail inbox");
        try
        {
            Connectors.Apply([]);
            string? message = null;
            try { CapabilityRouter.CheckAccess(mail, new WorkspaceAccess(Browser: true, Connectors: true)); } catch (InvalidOperationException ex) { message = ex.Message; }
            Connectors.Apply([new("composio", true, null, SignedIn: true)]);
            CapabilityRouter.CheckAccess(mail, new WorkspaceAccess(Browser: true, Connectors: true));
            Require(message is not null && message.Contains("Gmail needs its connector") && message.Contains("Composio"), "Asking for your email without a Gmail connector says to connect Gmail (Composio covers it)");
        }
        finally { Connectors.Apply([]); }
    }

    static void Throws(Action action, string message)
    {
        try { action(); }
        catch (InvalidOperationException) { Console.WriteLine("PASS: " + message); return; }
        throw new InvalidOperationException(message);
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }
}

internal static class KeyChecks
{
    public static void Run()
    {
        var db = Path.Combine(Path.GetTempPath(), "AgentDeck-vault", Guid.NewGuid().ToString("N") + ".db");
        using var store = new DeckStore(db);
        var parsed = Vault.ParseEnv("# comment\nexport TYPESAFE_API_KEY=\"ts_abc123456789\"\nOPENAI_API_KEY='sk-test'\nPLAIN=value # trailing\nbad line\n1BAD=x");
        Require(parsed.Count == 4 && parsed[0] == ("TYPESAFE_API_KEY", "ts_abc123456789") && parsed[1].Item2 == "sk-test" && parsed[2].Item2 == "value", ".env text parses with export, quotes and comments");
        Require(Vault.ParseEnv("{\"A_KEY\":\"one\",\"N\":5}").Count == 1, "JSON object imports string values only");
        var (saved, skipped) = Vault.ImportEnv(store, "TYPESAFE_API_KEY=ts_abc123456789\nOPENAI_API_KEY=sk-test-1234\n1BAD=x");
        Require(saved == 2 && skipped == 1, "Bulk import saves valid names and skips invalid ones");
        Require(Vault.Key("typesafe_api_key") == "ts_abc123456789", "Saved key is readable by name, case-insensitively");
        var file = string.Concat(new[] { db, db + "-wal" }.Where(File.Exists).Select(f =>
        {
            using var s = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return new StreamReader(s, System.Text.Encoding.Latin1).ReadToEnd();
        }));
        Require(file.Contains("TYPESAFE_API_KEY") && !file.Contains("ts_abc123456789"), "Database holds key names, never key values");
        Require(Vault.Mask("ts_abc123456789") == "••••6789", "Keys are shown masked");
        Vault.RemoveKey(store, "OPENAI_API_KEY");
        Require(Vault.LoadKeys(store).Count == 1 && Vault.Key("OPENAI_API_KEY") is null, "Key can be removed");
        Vault.RemoveKey(store, "TYPESAFE_API_KEY");
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }
}
