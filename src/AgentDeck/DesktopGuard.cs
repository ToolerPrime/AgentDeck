using System.Text;
using System.Text.RegularExpressions;

namespace AgentDeck;

// Pure desktop safety decisions: no Win32, no UI Automation, no clocks. The live executor feeds them plain data.

// Logic ported from Opensky v0.9.9 (5002669de200, MIT) app/controls/cost.js

/// <summary>One step as plain data. App is the process exe name, Name and Type describe the control under the click or holding the keyboard, Effect is what the model says it does (it can only add a question).</summary>
internal sealed record DesktopStep(string Action, string? Keys = null, string? Text = null, string? Name = null, string? Type = null, bool Password = false, string? App = null, string? Title = null, string? Effect = null);

/// <summary>Always: ask even when the app is always allowed. Hand: a voice approval is not enough. Refused: do not ask and do not do it.</summary>
internal sealed record DesktopVerdict(string? Kind, string Sentence, bool Always, bool Hand = false, bool Refused = false);

internal static class DesktopRisk
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static Regex Re(string pattern) => new(pattern, Options);

    private static readonly string[] Order = ["pay", "delete", "run", "send", "record", "move", "agree"];

    // Latin words need a boundary so "Bookmarks" is not "Book"; scripts without spaces match anywhere.
    private static Regex Words(string words) => Re(@"(?<![\p{L}\p{N}])(?:" + words + @")(?![\p{L}\p{N}])");
    private static readonly (string Kind, Regex Latin, Regex? Unspaced)[] Named_ =
    [
        ("pay", Words(@"pay(?:ment)?|buy|purchase|check ?out|subscribe|donate|transfer|withdraw|bid|book(?: (?:now|it|this|room|flight|ticket|table).*)?|reserve|order(?: now)?\z|(?:place|complete|submit|confirm) (?:your |my |the )?(?:order|booking|payment|purchase)|pagar|comprar|payer|acheter|commander|bezahlen|kaufen|kostenpflichtig|paga|acquista|betalen|kopen|оплатить|купить|zapłać|kup"),
            Re("支付|付款|购买|購買|下单|下單|订购|訂購|結帳|结账|結賬|購入|注文|支払|予約する|결제|구매|주문|지불|ادفع|شراء|دفع|भुगतान|खरीद")),
        ("delete", Words(@"delete|remove|erase|trash|discard|uninstall|wipe|destroy|don[’']?t save|clear (?:all|history|data)|empty (?:trash|bin|recycle bin)|(?:close|deactivate) account|reset (?:all|everything|settings|device|this pc)|format (?:disk|drive|card)|eliminar|borrar|supprimer|effacer|löschen|entfernen|excluir|apagar|elimina|verwijderen|удалить|usuń"),
            Re("删除|刪除|移除|清空|卸载|解除安裝|削除|消去|ゴミ箱|삭제|제거|비우기|حذف|हटाएं|मिटाएं")),
        ("send", Words("send|post|publish|share|submit|tweet|invite|enviar|publicar|compartir|compartilhar|envoyer|publier|partager|senden|veröffentlichen|teilen|invia|pubblica|condividi|verzenden|delen|отправить|опубликовать|wyślij"),
            Re("发送|發送|傳送|发布|發佈|發布|分享|提交|送信|投稿|共有|公開|보내기|전송|게시|공유|제출|إرسال|نشر|مشاركة|भेजें|साझा")),
        ("move", Words("move|rename|new folder with selection|replace"), Re("移动|移動|重命名|重新命名|名前を変更|이동|이름 변경")),
        ("agree", Words(@"allow|authori[sz]e|approve|grant|install|sign(?: (?:now|here|document))?\z|deploy|merge|i agree"),
            Re("授权|授權|允许|允許|批准|安装|安裝|許可|承認|インストール|허용|승인|설치")),
    ];
    // These look expensive but only open a page or sort a list.
    private static readonly Regex Harmless = Re(@"^(?:orders|order (?:by|history)|posts\z|bookings\z|payments?\z|shared|move (?:up|down))");

    private static readonly Regex Terminals = Re(@"terminal|iterm|warp|ghostty|kitty|alacritty|wezterm|hyper|tabby|rio\b|^(?:cmd|powershell|pwsh|conhost|wsl|bash|putty|mintty|openconsole)(?:\.exe)?\z|vscode|^code(?: - insiders)?(?:\.exe)?\z|cursor|todesktop|windsurf|vscodium|zed|jetbrains|idea64|pycharm|webstorm");
    private static readonly Regex Messengers = Re(@"mobilesms|whatsapp|telegram|signal|slack|discord|teams|messenger|wechat|xinwechat|line\b|kakao|viber|skype|zoom|lark|feishu|dingtalk");
    private static readonly Regex Mail = Re(@"apple\.mail|outlook|thunderbird|spark|airmail|olk(?:\.exe)?\z");
    private static readonly Regex Files = Re(@"apple\.finder|^explorer(?:\.exe)?\z");
    private static readonly Regex Editing = Re(@"^(?:shift\+)?(?:tab|escape|left|right|up|down|home|end|pageup|pagedown|backspace|[a-z0-9,./=\[\]-])\z");
    private static readonly Regex Commands = Re(@"^(?:primary|ctrl|alt|shift)(?:\+(?:primary|ctrl|alt|shift))?\+(?:tab|left|right|up|down|home|end|pageup|pagedown|[a-z0-9,./=\[\]-])\z");

    // AgentDeck additions on top of Opensky.
    private static readonly Regex MoreTerminals = Re(@"^(?:wt|git-bash|git-cmd|powershell_ise|nu|ubuntu|debian|kali)(?:\.exe)?\z");
    private static readonly Regex SystemApps = Re(@"^(?:regedit|regedt32|msiexec|consent|mmc)(?:\.exe)?\z|(?:setup|install|installer|uninstall|uninst|unins\d+)(?:\.tmp)?(?:\.exe)?\z");
    private static readonly Regex SystemTitles = Re(@"^(?:User Account Control|Registry Editor)\z|^Setup(?: -|\z)|Setup Wizard|Windows Installer|InstallShield");
    private static readonly Regex CredentialApps = Re(@"^(?:CredentialUIBroker|LogonUI)(?:\.exe)?\z");
    private static readonly Regex CredentialNames = Re(@"(?<![\p{L}\p{N}])(?:password|passcode|passphrase|passwort|contraseña|mot de passe|one[- ]time code|verification code|security code|recovery (?:key|phrase)|seed phrase|otp|pin|cvv|cvc)(?![\p{L}\p{N}])|密码|密碼|パスワード|비밀번호|пароль");
    // Enter in one of these sends.
    internal static readonly Regex MessageField = Re(@"\b(message|reply|chat|comment|compose|post|tweet|email|mail|body|write)\b");

    // Apps that can run or change things but that agents have always been able to use: asked about even when ComputerUse is "always".
    private static readonly Regex AlwaysAsk = Re(@"^(?:explorer|code|cursor|devenv|python|pythonw|node)(?:\.exe)?\z");
    internal static bool MustAsk(string app) => AlwaysAsk.IsMatch(app) || Terminals.IsMatch(app) || MoreTerminals.IsMatch(app);

    // Focused controls where Enter or Space cannot be mistaken for pressing an unnamed button (deliberately quieter than Opensky).
    private static readonly HashSet<string> Plain = new(StringComparer.OrdinalIgnoreCase) { "edit", "document", "combobox", "list", "listitem", "tab", "tabitem", "tree", "treeitem", "datagrid", "dataitem" };
    private static readonly HashSet<string> Pressable = new(StringComparer.OrdinalIgnoreCase) { "button", "hyperlink", "menuitem", "splitbutton", "checkbox", "radiobutton" };

    /// <summary>What a control's own name says a click would cost, or null.</summary>
    internal static string? Named(string? name) =>
        string.IsNullOrEmpty(name) || Harmless.IsMatch(name) ? null
        : Named_.FirstOrDefault(p => p.Latin.IsMatch(name) || p.Unspaced?.IsMatch(name) == true).Kind;

    // Anything DesktopControl.Risky already flags stays flagged.
    private static string? Legacy(string? name)
    {
        if (name is null || DesktopControl.Risky.Match(name) is not { Success: true } m) return null;
        return m.Value.ToLowerInvariant() switch
        {
            "send" or "post" or "publish" or "submit" or "reply" or "tweet" => "send",
            "delete" or "remove" or "discard" or "erase" or "trash" or "empty" or "uninstall" => "delete",
            "move" => "move",
            "record" => "record",
            "confirm" => "agree",
            var w => w.StartsWith("sign", StringComparison.Ordinal) ? "agree" : "pay",
        };
    }

    internal static string Chord(string? keys) => string.Join('+', (keys ?? "").ToLowerInvariant().Replace(" ", "").Split('+').Select(k => k switch
    {
        "return" or "cr" => "enter",
        "esc" => "escape",
        "del" => "delete",
        "control" => "ctrl",
        "command" => "primary",
        "win" or "windows" or "super" or "cmd" or "os" or "gui" => "meta",
        _ => k,
    }));

    // Return and Space press whatever is focused, so they need to know where.
    private static string? Submits(string? app, string? effect) =>
        app is null ? "unknown" : Terminals.IsMatch(app) ? "run" : Messengers.IsMatch(app) ? "send" : effect == "none" ? null : "unknown";

    private static string? Press(string chord, string? app, string? effect)
    {
        if (chord is "enter" or "space") return Submits(app, effect);
        if (chord == "shift+enter") return null;
        if (chord.EndsWith("+enter", StringComparison.Ordinal)) return "send";
        var parts = chord.Split('+');
        if (parts[^1] is "delete" or "backspace")
            return chord == "backspace" || (chord == "delete" && app is not null && !Files.IsMatch(app)) ? null : "delete";
        if (!Commands.IsMatch(chord)) return Editing.IsMatch(chord) ? null : "unknown";
        var key = parts[^1];
        var held = parts[..^1];
        bool ctrl = held.Contains("ctrl"), primary = held.Contains("primary") || ctrl;
        if (key == "d" && primary && held.Contains("shift") && app is not null && Mail.IsMatch(app)) return "send";
        if (key == "v" && primary && held.Contains("alt")) return "move";
        // A pasted line break runs the command in front of it.
        if (key == "v" && primary && !held.Contains("alt") && (app is null || Terminals.IsMatch(app))) return app is null ? "unknown" : "run";
        return null;
    }

    // Win alone opens Start, and these open Run, search, the power menu, settings or a taskbar app.
    private static bool RunLike(string chord)
    {
        var parts = chord.Split('+');
        return chord == "meta" || (parts.Contains("meta") && parts[^1] is "r" or "x" or "s" or "q" or "i" or ['0' or '1' or '2' or '3' or '4' or '5' or '6' or '7' or '8' or '9']);
    }

    internal static DesktopVerdict Assess(DesktopStep step)
    {
        var action = step.Action switch { "key" => "press", var a => a };
        var app = string.IsNullOrWhiteSpace(step.App) ? null : step.App;
        var chord = action == "press" ? Chord(step.Keys) : "";
        var click = action is "click" or "double_click";
        var name = string.IsNullOrWhiteSpace(step.Name) ? null : step.Name;
        var where = app is null ? "" : $" in {Say(app)}";
        var control = name is null ? "a control with no readable name" : Say(name) is { Length: > 0 } said ? $"\"{said}\"" : "a control with a private name";

        var writes = action is "type" or "set_value" || (action == "press" && chord is not ("tab" or "shift+tab" or "escape"));
        var edit = step.Type is null || step.Type.ToLowerInvariant() is "edit" or "document" or "combobox" or "password";
        if (writes && (step.Password || string.Equals(step.Type, "password", StringComparison.OrdinalIgnoreCase)
            || (app is not null && CredentialApps.IsMatch(app)) || (edit && name is not null && CredentialNames.IsMatch(name))))
            return new(null, "That is a password or credential field, so the person has to fill it in.", false, false, true);

        List<string?> found = [];
        if (action == "record") found.Add("record");
        if (action == "drag") found.Add("move");
        if (step.Effect is "pay" or "delete" or "run" or "send" or "move" or "agree") found.Add(step.Effect);
        if (click)
        {
            if ((Named(name) ?? Legacy(name)) is { } kind) found.Add(kind);
            // Nothing on this computer or in the request says what this click does.
            else if (name is null && step.Effect != "none") found.Add("unknown");
        }
        if (action == "press")
        {
            found.Add(Press(chord, app, step.Effect));
            var keys = chord.Split('+');
            if (keys.Contains("delete")) found.Add("delete");
            if (chord is "alt+s" or "ctrl+enter" or "ctrl+shift+enter") found.Add("send");
        }
        if (action == "type" && step.Text is { } text && text.AsSpan().IndexOfAny('\r', '\n') >= 0) found.Add(Submits(app, step.Effect));
        var enter = chord == "enter" || (action == "type" && step.Text?.Contains('\n') == true);
        if (enter && name is not null && MessageField.IsMatch(name)) found.Add("send");
        // With the focused control known, "cannot tell" is only for unnamed buttons and control kinds we do not know.
        if ((enter || chord == "space") && step.Type is { } focus)
        {
            if (Plain.Contains(focus) || (Pressable.Contains(focus) && name is not null)) found.RemoveAll(k => k == "unknown");
            if (Pressable.Contains(focus)) found.Add(Named(name) ?? Legacy(name));
        }

        var result = Order.FirstOrDefault(found.Contains) ?? (found.Contains("unknown") ? "unknown" : null);
        if (result is null or "unknown" && action is "click" or "double_click" or "right_click" or "type" or "set_value" or "press" or "drag")
        {
            if (app is not null && (Terminals.IsMatch(app) || MoreTerminals.IsMatch(app))) result = "run";
            else if ((app is not null && SystemApps.IsMatch(app)) || (step.Title is { } title && SystemTitles.IsMatch(title))) result = "system";
            else if (action == "press" && RunLike(chord)) result = "run";
        }
        if (result is null) return new(null, "", false, click && name is null);

        var what = action switch
        {
            "press" => $"Press {Say(chord)}{where}",
            "type" or "set_value" => $"Type text{where}",
            "click" => $"Click {control}{where}",
            "double_click" => $"Double-click {control}{where}",
            "right_click" => $"Right-click {control}{where}",
            "drag" => $"Drag{where}",
            "record" => "Record the screen",
            _ => $"Use {control}{where}",
        };
        var why = result switch
        {
            "pay" => "this can spend money",
            "delete" => "this can delete something",
            "run" => "this can run a command",
            "send" => "this can send or publish something",
            "record" => "this records what is on screen",
            "move" => "this can move, rename or replace things",
            "agree" => "this grants permission or agrees to something",
            "system" => "this can change Windows or install software",
            _ => "AgentDeck cannot tell what this will do",
        };
        return new(result, $"{what}: {why}.", true, result is "pay" or "delete" or "run" or "system" or "unknown" || (click && name is null));
    }

    private static string Say(string value) => DesktopNames.Clean(value);
}

// Logic ported from Opensky v0.9.9 (5002669de200, MIT) app/controls/map.js
internal static class DesktopNames
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    // ASCII boundaries, as JavaScript's \b, \w and \d are.
    private static readonly Regex Keys = new(@"(?<![A-Za-z0-9_])(?:sk-|gh[pousr]_|xox[baprs]-|bearer(?![A-Za-z0-9_])|otp(?![A-Za-z0-9_]))", Options);
    private static readonly Regex Private = new(@"@|://|www\.|(?<![A-Za-z0-9_])(?:password|passcode|secret|token|api[ _-]?key|verification code)(?![A-Za-z0-9_])|[A-Za-z0-9_-]{26}|(?:[0-9][ -]?){6}", Options);
    private static readonly Regex Spaces = new(@"\s+");

    /// <summary>The name, tidied, or "" when it is too long, carries control characters or looks like a secret or personal data.</summary>
    internal static string Clean(string? name)
    {
        if (name is null || name.Length > 96) return "";
        foreach (var rune in name.EnumerateRunes())
            if (Rune.GetUnicodeCategory(rune) is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format) return "";
        return Keys.IsMatch(name) || Private.IsMatch(name) || TextSafety.Clean(name) != name ? "" : Spaces.Replace(name.Trim(), " ");
    }
}

// Logic ported from Opensky v0.9.9 (5002669de200, MIT) app/controls/guard.js
/// <summary>An attempted input: Target is the control id, typed text or keys; X/Y are set for clicks with no control; Direction is the scroll sign.</summary>
internal sealed record DesktopMark(string Action, string Target = "", double? X = null, double? Y = null, int Direction = 0)
{
    public bool Repeats(DesktopMark other) => Action == other.Action && Direction == other.Direction &&
        (X is { } x && Y is { } y && other.X is { } ox && other.Y is { } oy ? Math.Abs(x - ox) < 5 && Math.Abs(y - oy) < 5 : Target == other.Target);
}

/// <summary>No repeat after no visible effect, and a full stop after three unconfirmed inputs in a row.</summary>
internal sealed class DesktopProgress
{
    private readonly List<DesktopMark> stalled = [];
    private DesktopMark? retry;

    public int Stalled => stalled.Count;

    public bool Blocked(DesktopMark next) =>
        stalled.Count >= 3 || retry?.Repeats(next) == true || stalled.Any(s =>
            (s.Action == "type" && next.Action == "type") || // never more typing until the person has checked the field
            (s.Action == "scroll" && next.Action == "scroll" && s.Direction == next.Direction) ||
            s.Repeats(next));

    /// <summary>confirmed overrides the hashes: a scroll verdict or a control that did or did not take the expected state.</summary>
    public void Note(DesktopMark done, string before, string after, bool? confirmed = null)
    {
        if (confirmed ?? before != after) { Reset(); return; }
        retry = done;
        if (stalled.Count < 3) stalled.Add(done.Action == "type" ? done with { Target = "" } : done); // keep no typed text
    }

    public void Reset() { retry = null; stalled.Clear(); }
}

// Logic ported from Opensky v0.9.9 (5002669de200, MIT) app/input-guard.js
internal enum DesktopPointerMode { Sensitive, Standard, Controller }

/// <summary>One look at the person's input: pointer position, time in ms, and running counts of mouse presses and key strokes.</summary>
internal readonly record struct DesktopSample(double X, double Y, double Ms, long Clicks = 0, long Strokes = 0);

/// <summary>Detects a person taking over while AgentDeck waits. Make a new one for each wait; a takeover stays latched.</summary>
internal sealed class DesktopTakeover(DesktopPointerMode mode = DesktopPointerMode.Standard)
{
    private DesktopSample? origin;
    private double anchorX, anchorY, previous;
    private long ownClicks, ownStrokes;
    private string? taken;

    /// <summary>Distance in logical pixels the pointer may be off its intended spot.</summary>
    internal static double Limit(DesktopPointerMode mode) => mode switch { DesktopPointerMode.Sensitive => 5, DesktopPointerMode.Controller => 16, _ => 10 };

    /// <summary>While executing, always measured from the intended position, so an accepted offset never adds up.</summary>
    internal static bool MovedDuringAction(DesktopPointerMode mode, double expectedX, double expectedY, double x, double y) =>
        Distance(expectedX - x, expectedY - y) > Limit(mode);

    private static double Distance(double dx, double dy) => Math.Sqrt(dx * dx + dy * dy);

    /// <summary>Input AgentDeck is about to send itself, which must not count as the person's.</summary>
    public void Expect(int clicks = 0, int strokes = 0) { ownClicks += clicks; ownStrokes += strokes; }

    /// <summary>"pointer", "click" or "keyboard" once the person has taken over, otherwise null.</summary>
    public string? Sample(DesktopSample s)
    {
        if (origin is not { } start) { origin = s; (anchorX, anchorY, previous) = (s.X, s.Y, s.Ms); return taken; }
        if (taken is not null) return taken;
        if (s.Clicks - start.Clicks > ownClicks) return taken = "click";
        if (s.Strokes - start.Strokes > ownStrokes) return taken = "keyboard";
        var limit = Math.Max(6, Limit(mode));
        var offset = Distance(anchorX - s.X, anchorY - s.Y);
        if (offset > limit) return taken = "pointer";
        if (mode != DesktopPointerMode.Controller) return null;
        if (Distance(start.X - s.X, start.Y - s.Y) > 64) return taken = "pointer";
        // Follow up to 25 logical pixels per second of slow stick drift, capped per sample.
        var allowance = Math.Min(150, Math.Max(0, s.Ms - previous)) / 40;
        previous = s.Ms;
        var fraction = offset > 0 ? Math.Min(1, allowance / offset) : 0;
        anchorX += (s.X - anchorX) * fraction;
        anchorY += (s.Y - anchorY) * fraction;
        return null;
    }
}

/// <summary>Counts mouse presses and key strokes from GetAsyncKeyState-shaped reads, supplied by the caller.</summary>
internal sealed class DesktopInputCounter(Func<int, short> read)
{
    private static readonly int[] Buttons = [1, 2, 4, 5, 6];
    // Shift, Ctrl, Alt and the Windows key do nothing by themselves.
    private static readonly HashSet<int> Modifiers = [16, 17, 18, 91, 92, 0xa0, 0xa1, 0xa2, 0xa3, 0xa4, 0xa5];
    private readonly HashSet<int> buttonsDown = [];
    private HashSet<int> keysDown = [];
    private long clicks, strokes;

    private short Held(int key)
    {
        var state = read(key);
        if (!Buttons.Contains(key)) return state;
        // Windows reports "pressed since the last look" only once, so every reader counts it.
        if ((state & 1) != 0 || (state < 0 && !buttonsDown.Contains(key))) clicks++;
        if (state < 0) buttonsDown.Add(key); else buttonsDown.Remove(key);
        return state;
    }

    public long Clicks()
    {
        foreach (var button in Buttons) Held(button);
        return clicks;
    }

    public long Strokes()
    {
        HashSet<int> now = [];
        for (var vk = 8; vk < 223; vk++)
            if (vk is < 0xc3 or > 0xda && Held(vk) < 0) now.Add(vk); // 0xC3-0xDA are gamepad states, not typing
        strokes += now.Count(k => !keysDown.Contains(k) && !Modifiers.Contains(k));
        keysDown = now;
        return strokes;
    }
}
