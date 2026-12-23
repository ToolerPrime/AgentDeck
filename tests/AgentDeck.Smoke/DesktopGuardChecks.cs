using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentDeck;

// Replays tests/opensky/guard-golden.json, recorded from the real Opensky modules by guard-parity.mjs.
internal static class DesktopGuardChecks
{
    private static void Check(bool ok, string sentence)
    {
        if (!ok) throw new InvalidOperationException("FAIL " + sentence);
        Console.WriteLine("PASS " + sentence);
    }

    public static void Run([CallerFilePath] string here = "")
    {
        using var golden = JsonDocument.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(here)!, "..", "opensky", "guard-golden.json")));
        var g = golden.RootElement;
        Cost(g);
        Names(g);
        Takeover(g);
        Progress();
    }

    // Every way we are allowed to ask where Opensky does not, judged from the input alone.
    private static string? Rule(DesktopStep s)
    {
        var chord = DesktopRisk.Chord(s.Keys);
        if (s.Action is "click" or "double_click" && s.Name is { } n && DesktopControl.Risky.IsMatch(n) && DesktopRisk.Named(n) is null) return "legacy DesktopControl.Risky name";
        if (s.Action == "press" && (chord.Split('+').Contains("delete") || chord == "alt+s")) return "legacy DesktopControl.Risky key";
        if (s.App is "WindowsTerminal.exe" or "powershell.exe" or "cmd.exe" or "Code.exe" or "cursor.exe" && s.Action is "click" or "double_click" or "right_click" or "type" or "press")
            return "terminal is always asked";
        if (s.Action == "press" && chord is "meta+r" or "meta+x") return "Windows key run combo";
        return null;
    }

    private static void Cost(JsonElement g)
    {
        int agreed = 0, quiet = 0;
        var deviations = new SortedDictionary<string, int>();
        var failures = new List<string>();
        foreach (var c in g.Get("cost").Items())
        {
            var action = c.Str("action")!;
            var step = new DesktopStep(action, action == "press" ? c.Str("text") : null, action == "type" ? c.Str("text") : null,
                c.Str("name"), c.Str("name") is null ? null : "button", false, c.Str("app"), null, c.Str("effect"));
            var verdict = DesktopRisk.Assess(step);
            var theirs = c.Str("kind");
            if (theirs == verdict.Kind && verdict.Always == (theirs is not null) && (!c.True("hand") || verdict.Hand)) { agreed++; if (theirs is null) quiet++; continue; }
            // We may only be stricter: same or added question, never a missing one or a lost hand approval. "Cannot tell" may only be named more sharply.
            if ((theirs is null && verdict is { Kind: not null, Always: true } || theirs == "unknown" && verdict is { Kind: "run" or "system", Always: true, Hand: true }) && Rule(step) is { } rule) deviations[rule] = deviations.GetValueOrDefault(rule) + 1;
            else failures.Add($"{c.GetRawText()} -> {verdict.Kind ?? "null"} hand={verdict.Hand}");
        }
        foreach (var line in failures) Console.WriteLine("MISMATCH " + line);
        foreach (var (rule, count) in deviations) Console.WriteLine($"  deviation ({rule}): {count}");
        Console.WriteLine($"  cost: {agreed} agreed ({quiet} quiet on both sides), {deviations.Values.Sum()} deviating, {failures.Count} failures");
        Check(failures.Count == 0 && agreed + deviations.Values.Sum() >= 200, "every Opensky cost question is asked here too, and every extra question has a listed rule");

        var named = g.Get("named").Items().Where(c => DesktopRisk.Named(c.Str("name")) != c.Str("kind")).Select(c => c.Str("name")).ToList();
        Check(named.Count == 0, $"{g.Get("named").GetArrayLength()} control names classify exactly as Opensky does ({string.Join(", ", named)})");
        Check(g.Get("named").Items().Select(c => c.Str("name")!).All(n => !DesktopControl.Risky.IsMatch(n) || DesktopRisk.Assess(new("click", Name: n)).Always),
            "every name DesktopControl.Risky flags today still asks");

        DesktopVerdict A(string action, string? keys = null, string? name = null, string? app = null, string? text = null, string? title = null, bool password = false, string? type = null) =>
            DesktopRisk.Assess(new(action, keys, text, name, type, password, app, title));
        Check(new[] { A("key", "delete", app: "chrome.exe"), A("key", "Ctrl+Return"), A("drag"), A("key", "enter", "Type a message", "chrome.exe"), A("type", name: "Reply", text: "hi\n") }.All(v => v.Always),
            "today's delete, send, drag and Enter-in-a-message-field cases still ask");
        Check(A("key", "esc", app: "chrome.exe").Kind is null && A("key", "escape", app: "chrome.exe").Kind is null, "AgentDeck key aliases read like Opensky's");
        Check(new[] { A("type", text: "dir", app: "cmd.exe"), A("click", name: "OK", app: "regedit.exe"), A("click", name: "Yes", app: "consent.exe"), A("click", name: "Next", app: "vlc-setup.exe"),
                A("click", name: "Next", app: "x.tmp", title: "Setup - Thing"), A("key", "win+r", app: "chrome.exe"), A("key", "win", app: "chrome.exe"), A("key", "win+x"), A("type", text: "x", app: "wt.exe") }.All(v => v is { Always: true, Hand: true }),
            "terminals, the registry editor, installers, UAC and run-like Windows key combos are always asked");
        Check(new[] { A("type", text: "x", password: true), A("set_value", name: "Password", type: "edit"), A("key", "a", password: true), A("type", name: "Verification code"), A("type", app: "CredentialUIBroker.exe"), A("type", type: "password") }
                .All(v => v is { Refused: true, Always: false }) && !A("key", "tab", password: true).Refused && !A("click", name: "Forgot password", type: "hyperlink").Refused,
            "typing into password and credential fields is refused, never asked; leaving them and clicking are not");
        var card = A("click", name: "Send sk-abcdefghijklmnopqrstuvwxyz123456", app: "slack.exe").Sentence;
        Check(card == "Click a control with a private name in slack.exe: this can send or publish something." && !A("type", text: "my-password\n", app: "slack.exe").Sentence.Contains("my-password"),
            "approval sentences carry no secret names or typed text");
    }

    private static void Names(JsonElement g)
    {
        int agreed = 0, extra = 0;
        var failures = new List<string>();
        foreach (var c in g.Get("clean").Items())
        {
            string name = c.Str("name")!, theirs = c.Str("out")!, ours = DesktopNames.Clean(name);
            if (ours == theirs) agreed++;
            else if (ours == "" && TextSafety.Clean(name) != name) extra++; // rule: TextSafety also redacts it
            else failures.Add(name);
        }
        Console.WriteLine($"  names: {agreed} agreed, {extra} deviating (TextSafety redacts), {failures.Count} failures");
        Check(failures.Count == 0, "secret and private names are dropped as Opensky drops them " + string.Join(" | ", failures));
        Check(new[] { "AKIAABCDEFGHIJKLMNOP", "card 4111 1111 1111 1111", "ghp_0123456789abcdefghij", "me@example.com", "a\U000E0001b" }.All(s => DesktopNames.Clean(s) == "") && DesktopNames.Clean(" Save   as ") == "Save as",
            "keys, card numbers, addresses and hidden characters never reach a model");
    }

    private static void Takeover(JsonElement g)
    {
        DesktopPointerMode Mode(JsonElement c) => Enum.Parse<DesktopPointerMode>(c.Str("mode")!, true);
        var drift = g.Get("drift").Items().ToList();
        var agreed = drift.Count(c => DesktopTakeover.MovedDuringAction(Mode(c), -20, 80, -20 + c.Int("dx")!.Value, 80 + c.Int("dy")!.Value) == c.True("moved"));
        var watch = g.Get("watch").Items().ToList();
        var watched = watch.Count(c =>
        {
            var takeover = new DesktopTakeover(Mode(c));
            var samples = c.Get("samples").Items().Select(s => s.Items().Select(v => v.GetDouble()).ToArray()).ToList();
            return samples.FindIndex(s => takeover.Sample(new(s[0], s[1], s[2])) == "pointer") == c.Int("first");
        });
        short[] state = new short[256];
        var counter = new DesktopInputCounter(key => { var v = state[key]; state[key] &= ~1; return v; });
        var looks = g.Get("counts").Items().ToList();
        var counted = looks.Count(c =>
        {
            Array.Clear(state);
            foreach (var pair in c.Get("look").Items()) state[pair[0].GetInt32()] = (short)pair[1].GetInt32();
            var strokes = counter.Strokes();
            return strokes == c.Int("strokes") && counter.Clicks() == c.Int("clicks");
        });
        Console.WriteLine($"  takeover: {agreed + watched + counted} agreed, {drift.Count + watch.Count + looks.Count - agreed - watched - counted} deviating");
        Check(agreed == drift.Count && watched == watch.Count && counted == looks.Count, "pointer tolerance, movement watching and click and key counts match Opensky");

        var t = new DesktopTakeover();
        Check(t.Sample(new(0, 0, 0, 3, 7)) is null && t.Sample(new(10, 0, 45, 3, 7)) is null && t.Sample(new(11, 0, 90, 3, 7)) == "pointer" && t.Sample(new(0, 0, 135, 3, 7)) == "pointer",
            "takeover: standard tolerates 10 pixels, not 11, and stays latched");
        t = new();
        t.Sample(new(0, 0, 0, 3, 7));
        t.Expect(clicks: 1, strokes: 2);
        Check(t.Sample(new(0, 0, 45, 4, 9)) is null && t.Sample(new(0, 0, 90, 5, 9)) == "click", "takeover: our own click and keys are allowed, one more click is the person");
        t = new();
        t.Sample(new(0, 0, 0));
        Check(t.Sample(new(0, 0, 45, 0, 1)) == "keyboard", "takeover: one key stroke is the person");
    }

    private static void Progress()
    {
        var p = new DesktopProgress();
        var ok = new DesktopMark("click", "ok");
        p.Note(ok, "a", "a");
        Check(p.Blocked(ok) && !p.Blocked(ok with { Action = "right_click" }) && !p.Blocked(new("click", "cancel")), "progress: an input with no visible effect is not repeated");
        p.Note(new("click", "cancel"), "a", "b");
        Check(!p.Blocked(ok) && p.Stalled == 0, "progress: a visible change clears the block");
        p.Note(new("click", X: 502, Y: 502), "a", "a");
        Check(p.Blocked(new("click", X: 498, Y: 498)) && !p.Blocked(new("click", X: 507, Y: 502)), "progress: a point within 5 units is the same click");
        p.Reset();
        p.Note(new("type", "hi"), "a", "a");
        p.Note(new("scroll", Direction: 1), "a", "b", confirmed: false);
        Check(p.Blocked(new("type", "other")) && p.Blocked(new("scroll", "260", Direction: 1)) && !p.Blocked(new("scroll", Direction: -1)) && !p.Blocked(ok),
            "progress: no more typing, and no more scrolling that way, after either did nothing");
        p.Note(new("press", "tab"), "a", "a");
        Check(p.Stalled == 3 && p.Blocked(ok) && p.Blocked(new("scroll", Direction: -1)), "progress: three unconfirmed inputs stall everything");
        p.Reset();
        p.Note(ok, "a", "b", confirmed: false);
        Check(p.Blocked(ok), "progress: an unconfirmed state overrides a changed screen");
    }
}
