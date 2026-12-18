using System.IO;
using System.Text;
using AgentDeck;

// Structured .cfg/.ini editing (edit_setting). Synthetic files only; the live tool stays off unless the owner turns it on.
internal static class ConfigEditChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); Console.WriteLine("PASS: " + message); }

    public static void Run()
    {
        var (t1, r1) = ConfigEdit.Apply("; top\n[net]\ntimeout = 30 ; seconds\nretries=3\n[ui]\ntimeout=5\n", "net", "timeout", "60");
        Check(t1 == "; top\n[net]\ntimeout = 60 ; seconds\nretries=3\n[ui]\ntimeout=5\n" && r1.Contains("+ timeout = 60"),
            "only the named setting changes; spacing, inline comment, other sections and comments stay");
        Check(ConfigEdit.Apply("a=1\r\nb=2\nc=3", null, "b", "9").Text == "a=1\r\nb=9\nc=3", "mixed newlines and a missing final newline come back exactly");
        Check(ConfigEdit.Apply("[x]\nt=1\n[y]\nt=2\n", null, "t", "3") is { Text: null, Result: var amb } && amb.Contains("more than once"),
            "a key in two sections without a section name is refused, not guessed");
        Check(ConfigEdit.Apply("a=1\n", null, "missing", "2").Text is null, "a setting that is not in the file is not added");
        Check(ConfigEdit.Apply("a=1\n", null, "a", "2\nevil=1").Text is null && ConfigEdit.Apply("a=1\n", null, "a=b", "2").Text is null,
            "values with newlines and keys with '=' are refused (no line injection)");
        Check(ConfigEdit.Apply("a=1\n", null, "a", "1") is { Text: "a=1\n", Result: var same } && same.StartsWith("No change"), "an unchanged value writes nothing");
        Check(ConfigEdit.Apply("# url=http://x#y\nurl=http://x#y\n", null, "url", "http://z").Text == "# url=http://x#y\nurl=http://z\n",
            "a '#' inside a value is not a comment; commented-out lines are never edited");

        var storage = Path.Combine(Path.GetTempPath(), "agentdeck-config-" + Guid.NewGuid().ToString("N")[..8]);
        var root = Path.Combine(storage, "tree");
        Directory.CreateDirectory(root);
        try
        {
            var backups = Path.Combine(storage, "backups");
            var off = new WorkerSandbox(root, storage, null);
            File.WriteAllText(Path.Combine(root, "app.cfg"), "timeout=30\n");
            Check(Throws<UnauthorizedAccessException>(() => off.EditSetting("app.cfg", null, "timeout", "60")) && File.ReadAllText(Path.Combine(root, "app.cfg")) == "timeout=30\n",
                "edit_setting is off unless the owner turns it on for the project");
            var box = new WorkerSandbox(root, storage, null) { ConfigEditing = true, BackupFolder = backups };

            var bom = Path.Combine(root, "game.ini");
            var original = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("[Video]\r\nFov=90\r\nName=Ünïcode\r\n")).ToArray();
            File.WriteAllBytes(bom, original);
            var said = box.EditSetting("game.ini", "Video", "Fov", "100");
            var after = File.ReadAllBytes(bom);
            Check(after.Take(3).SequenceEqual(Encoding.UTF8.GetPreamble()) && Encoding.UTF8.GetString(after, 3, after.Length - 3) == "[Video]\r\nFov=100\r\nName=Ünïcode\r\n",
                "the byte-order mark, CRLF and non-ASCII text survive the edit");
            var backup = Directory.GetFiles(backups, "game.ini", SearchOption.AllDirectories).Single();
            Check(File.ReadAllBytes(backup).SequenceEqual(original) && !backup.StartsWith(root, StringComparison.OrdinalIgnoreCase) && said.Contains(backup),
                "the original is backed up byte for byte outside the worktree and the backup path is reported");
            Check(box.Changed.SequenceEqual(["game.ini"]) && Directory.GetFiles(root).Length == 2, "the change is recorded for review and no temp file is left behind");

            var ansi = Path.Combine(root, "legacy.cfg");
            File.WriteAllBytes(ansi, [.. Encoding.ASCII.GetBytes("name=caf"), 0xE9, (byte)'\n', .. Encoding.ASCII.GetBytes("level=1\n")]);
            box.EditSetting("legacy.cfg", null, "level", "2");
            Check(File.ReadAllBytes(ansi) is var a && a[8] == 0xE9 && Encoding.Latin1.GetString(a) == "name=caf\u00e9\nlevel=2\n", "a non-UTF-8 (Windows-1252) file keeps its encoding");

            File.WriteAllText(Path.Combine(root, "notes.txt"), "a=1\n");
            Check(Throws<UnauthorizedAccessException>(() => box.EditSetting("notes.txt", null, "a", "2")), "only .cfg and .ini files can be edited");
            File.WriteAllText(Path.Combine(root, "tox.ini"), "[tox]\nenvlist=py\n");
            Check(Throws<UnauthorizedAccessException>(() => box.EditSetting("tox.ini", "tox", "envlist", "x")), "test-runner configs (tox.ini, pytest.ini, setup.cfg) are refused");
            Check(Throws<UnauthorizedAccessException>(() => box.EditSetting("../outside.cfg", null, "a", "1")) &&
                Throws<UnauthorizedAccessException>(() => box.EditSetting(@"C:\Windows\win.ini", null, "a", "1")), "paths outside the worktree are refused");
            Check(Throws<InvalidOperationException>(() => box.EditSetting("new.cfg", null, "a", "1")) && !File.Exists(Path.Combine(root, "new.cfg")), "a missing file is not created");
            Check(Throws<UnauthorizedAccessException>(() => box.EditSetting("app.cfg", null, "timeout", "sk-ant-api03-" + new string('a', 40))),
                "a credential-like value is refused");
            var creds = Path.Combine(root, "db.cfg");
            File.WriteAllText(creds, "[db]\npassword=old\nurl=sqlite:///x\n");
            Check(Throws<UnauthorizedAccessException>(() => box.EditSetting("db.cfg", "db", "password", "correct horse battery"))
                && Throws<UnauthorizedAccessException>(() => box.EditSetting("db.cfg", "db", "url", "postgresql://u:pass@h/db"))
                && File.ReadAllText(creds) == "[db]\npassword=old\nurl=sqlite:///x\n",
                "a password-named key, whatever its value, and a URL with a password in it are refused and the file is untouched");
            File.WriteAllText(Path.Combine(root, "alembic.ini"), "[alembic]\nscript_location=x\n");
            Check(Throws<UnauthorizedAccessException>(() => box.EditSetting("alembic.ini", "alembic", "script_location", "y")), "alembic.ini (a database migration config) is refused too");
            var mixed = Path.Combine(root, "mixed.cfg");
            byte[] mixedBytes = [0xEF, 0xBB, 0xBF, .. Encoding.ASCII.GetBytes("; caf"), 0xE9, (byte)'\n', .. Encoding.ASCII.GetBytes("level=1\n")];
            File.WriteAllBytes(mixed, mixedBytes);
            Check(Throws<InvalidOperationException>(() => box.EditSetting("mixed.cfg", null, "level", "2")) && File.ReadAllBytes(mixed).SequenceEqual(mixedBytes),
                "a UTF-8 file with a stray Windows-1252 byte is refused rather than rewritten with a replacement character");
            Check(Throws<InvalidOperationException>(() => box.EditSetting("legacy.cfg", null, "level", "\u2192")) && File.ReadAllBytes(ansi)[^2] == (byte)'2',
                "a value the file's Windows-1252 encoding cannot store is refused, not written as ?");
            var target = Path.Combine(storage, "real.cfg");
            File.WriteAllText(target, "a=1\n");
            var link = Path.Combine(root, "link.cfg");
            var linked = false;
            try { File.CreateSymbolicLink(link, target); linked = true; } catch (IOException) { } catch (UnauthorizedAccessException) { }
            if (linked)
                Check(Throws<UnauthorizedAccessException>(() => box.EditSetting("link.cfg", null, "a", "2")) && File.ReadAllText(target) == "a=1\n", "a symbolic link is refused and its target is untouched");
            else Console.WriteLine("SKIP: symbolic links need Developer Mode or admin on this machine");
        }
        finally { try { Directory.Delete(storage, true); } catch (IOException) { } }

        var refused = Arena.Leaderboard([Result(ArenaOutcome.Success), Result(ArenaOutcome.Refused), Result(ArenaOutcome.Failed)]).Single();
        Check(refused is { Successes: 1, Trials: 2, Unknown: 1 }, "Arena scores a policy refusal apart: it is neither a win nor a reasoning failure");
    }

    private static ArenaTrialResult Result(ArenaOutcome o) =>
        new("file-edit-basic", "file-edit", true, Arena.FixtureVersion, "local:test", "test", "h", "r", "hw", o, 1, null, "", DateTimeOffset.UtcNow, 0);

    private static bool Throws<T>(Action act) where T : Exception
    {
        try { act(); return false; } catch (T) { return true; }
    }
}
