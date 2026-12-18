using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using AgentDeck;


/// <summary>--voicecontrol: spoken numbered controls. Parsing and replay matching are pure; the rest drives a real fixture window through MainWindow.</summary>
internal static class VoiceControlChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); Console.WriteLine("PASS: " + message); }

    public static void Run()
    {
        // ---- parsing ----
        Check(VoiceControl.Parse("Show numbers.")?.Kind == VoiceKind.ShowNumbers && VoiceControl.Parse("show the labels")?.Kind == VoiceKind.ShowNumbers && VoiceControl.Parse("hide numbers")?.Kind == VoiceKind.HideNumbers,
            "UNIT: \"show numbers\" and \"hide numbers\" parse, punctuation ignored");
        Check(VoiceControl.Parse("click control 4") == new VoiceCommand(VoiceKind.Click, 4) && VoiceControl.Parse("Click four.") == new VoiceCommand(VoiceKind.Click, 4)
            && VoiceControl.Parse("press number twenty one") == new VoiceCommand(VoiceKind.Click, 21) && VoiceControl.Parse("select item 12") == new VoiceCommand(VoiceKind.Click, 12),
            "UNIT: \"click control 4\", \"click four\", \"press number twenty one\" parse to a control number");
        Check(VoiceControl.Parse("repeat this workflow")?.Kind == VoiceKind.Repeat && VoiceControl.Parse("do that again")?.Kind == VoiceKind.Repeat,
            "UNIT: \"repeat this workflow\" parses");
        Check(new[] { "click the save button", "click zero", "show me the numbers for last quarter", "what numbers do you see", "click on twenty seven hundred", "open notepad" }.All(s => VoiceControl.Parse(s) is null),
            "UNIT: ordinary requests (\"click the save button\", \"show me the numbers for last quarter\") are not taken as numbered commands and go to the agent");

        // ---- replay matching ----
        DesktopControl.ElementRef E(int n, string name, string type = "Button", bool password = false) => new(n, [n], name, type, password);
        var now = new[] { E(1, "Save"), E(2, "Cancel"), E(3, "OK"), E(4, "OK"), E(5, "Secret", "Edit", true) };
        Check(VoiceControl.Find(new("Cancel", "Button"), now).Match?.Number == 2, "UNIT: a replayed step finds its control by name and type, not by its old number");
        Check(VoiceControl.Find(new("OK", "Button"), now) is { Match: null, Why: { } two } && two.Contains("2 controls"), "UNIT: two controls with the step's name stop the replay instead of guessing");
        Check(VoiceControl.Find(new("Delete", "Button"), now) is { Match: null, Why: { } gone } && gone.Contains("no longer"), "UNIT: a control that is gone stops the replay");
        Check(VoiceControl.Find(new("Save", "CheckBox"), now).Match is null && VoiceControl.Find(new("Secret", "Edit"), now).Match is null && VoiceControl.Find(new("", "Button"), [E(1, "")]).Match is null,
            "UNIT: a different control type, a password field or a nameless control is never matched on replay");

        // ---- real window ----
        var title = "AgentDeck voice fixture " + Guid.NewGuid().ToString("N")[..6];
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "--scope", "--scope-window", title, "160", "160", "0" }) start.ArgumentList.Add(a);
        using var child = Process.Start(start)!;
        try
        {
            long target = 0;
            for (var i = 0; i < 150 && target == 0; i++) { target = DesktopControl.Windows().FirstOrDefault(w => w.Title == title && w.Pid == child.Id)?.Handle ?? 0; Thread.Sleep(100); }
            Check(target != 0, "REAL WIN32: the fixture window opened");
            ToggleState Agree() => ((TogglePattern)AutomationElement.FromHandle((nint)target).FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, "Agree"))
                .GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState;
            var folder = Path.Combine(Path.GetTempPath(), "agentdeck-voicecontrol-" + Guid.NewGuid().ToString("N")[..8]);
            TestWindow.Run(folder, async (window, _) =>
            {
                async Task<string> Say(string words) => await (Task<string>)window.Invoke("VoiceReplyAsync", VoiceControl.Parse(words), null)!;
                Check(await Say("show numbers") == "Click the window you want to control, then call me again.", "REAL: with no window chosen, voice control asks for one and acts on nothing");
                window.Field("voiceTarget", target);

                var shown = await Say("show numbers");
                var overlay = window.Field<Window?>("numbersOverlay");
                var scope = window.Field<WorkspaceSession>("voiceScope");
                var agree = scope.Frame!.Elements!.First(e => e.Name == "Agree").Number;
                Check(shown.StartsWith("I've numbered") && overlay is { IsVisible: true } && scope.Frame.Target?.Handle == target,
                    $"REAL UIA: \"show numbers\" lists the chosen window's controls and shows a numbered layer ({shown})");
                var ex = GetWindowLong(new System.Windows.Interop.WindowInteropHelper(overlay!).Handle, -20);
                Check((ex & 0x20) != 0 && (ex & 0x08000000) != 0, "REAL WIN32: the number layer is click-through and never takes focus (WS_EX_TRANSPARENT, WS_EX_NOACTIVATE)");
                var (shot, _, _, _) = DesktopControl.Capture(folder, 0);
                Console.WriteLine("SHOT: " + shot);

                var before = Agree();
                var clicked = await Say($"click control {agree}");
                Check(clicked == "Done." && Agree() != before && window.Field<Window?>("numbersOverlay") is null,
                    $"REAL UIA: \"click control {agree}\" toggles that checkbox through the same computer_action path, and the numbers are taken down first ({clicked})");
                Check((await Say("click control 99")).Contains("no control 99"), "REAL: a number that is not on screen does nothing and says so");

                before = Agree();
                var repeated = await Say("repeat this workflow");
                Check(repeated == "Repeated the step." && Agree() != before, $"REAL UIA: \"repeat this workflow\" finds the control again by name and repeats the click ({repeated})");

                Check((bool)window.Invoke("StopVoiceControl")! && window.Field<WorkspaceSession?>("voiceScope") is null && (await Say("repeat this workflow")).StartsWith("There's nothing to repeat"),
                    "REAL: \"stop\" ends voice control and forgets the recorded steps");
                var stale = await Say($"click control {agree}");
                Check(stale.Contains($"no control {agree}"), "REAL: after stop, an old number is not acted on until numbers are shown again");

                window.Field("settings", window.Field<Settings>("settings") with { ComputerUse = "never" });
                before = Agree();
                Check(await Say("show numbers") == "Computer use is off in Settings." && Agree() == before, "REAL: with computer use off, voice control does nothing");
            }, new Settings(SetupComplete: true, UpdateNotify: false, ComputerUse: "always"));
        }
        finally { try { child.Kill(); } catch (InvalidOperationException) { } }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint hWnd, int index);
}
