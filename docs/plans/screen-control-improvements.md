# Screen control: what to improve next

Written 2026-12-20 against `tylers-way` at `31845c2` plus the local commit `ccda8b2` ("disengage safety protocols").
Scope: AgentDeck's own computer use (`DesktopControl.cs`, `MainWindow.Computer.cs`, the `computer_*` tools), the per-agent
"use the mouse and keyboard" switch, and the new per-command safety trigger.

## Where it stands

- **Tools:** `computer_windows`, `computer_screenshot` (whole screen or one window, long side at most 1568 px), `computer_elements` (numbered UI Automation controls), `computer_action` (focus, click, double/right click, move, drag, scroll, type, key, set_value).
- **Already good:** UI Automation patterns are used before pixels. The target window is checked again before every input. One task holds the desktop at a time (`DesktopLease`). Password fields are refused. AgentDeck itself is never driven. A pointer shows where the agent acts. Risky controls (send, buy, delete, move, record) ask first, OpenSky-style.
- **Who gets it:** Ultron through its own switch and its own driver in `Ultron/host.py`. Saved agents get it when their switch is on (new), or when the task text names the desktop.
- **Routing:** screen tasks go to Codex or Claude when they are on, because screenshots fill a local model's context in a few turns (`CapabilityRouting.cs`, `screenToCloud`).

## Highest value, low effort

1. **Return the result with each action.** Today the tool says "take a screenshot after acting", so every click costs a second model turn. `computer_action` could return a small after-state instead: the window title, focused control, and controls that appeared or disappeared. It could also attach a screenshot when the window changed. This roughly halves the turns per task, and it matters most for local models. **Partly done 2026-12-22 (setting on): a `Changed:` line, no after-screenshot.**
2. **Numbered marks on screenshots (set-of-marks).** Draw each `computer_elements` number on the screenshot, as voice control's "show numbers" already does for the person. Vision models then click by number instead of estimating pixels, and the existing element number path drives the control directly. **Done 2026-12-22 (setting on).**
3. **A wait primitive.** Add a `wait` action that holds until a named control appears, the title changes, or a timeout passes. Download dialogs, installers, page loads and MO2 refreshes currently need screenshot polling loops. **Done 2026-12-22 (setting on): `computer_wait`.**
4. **Treat terminals as risky every time.** In "risky" mode an agent can focus PowerShell, Windows Terminal, cmd or regedit and type a command with no card. That skips the `terminal_run` approval completely, and page text can steer it. Add those apps to the always-ask list, the way `Risky` covers send and delete buttons. This is the most important hardening now that agents get screen tools on web tasks. **Done 2026-12-22 (always on): terminals are refused outright, also with safety off.**
5. **Write the fallback order into the Nexus skill.** The skill should say: `nexus_download` first (Premium API: fastest, verified), then `browser_download`, then screen clicks for a native dialog or a manager-only page. Re-register its hash in `~/LocalAI/skills/catalog.json` after the edit.

## Medium effort, big payoff

6. **Saved workflows that replay without a model.** Voice control can already "repeat this workflow" by control name and type. Expose that to agents: save a run's successful actions as a named workflow, then add `computer_workflow_run` to replay it with no model calls. A Facebook Page post or a weekly MO2 refresh becomes nearly free and repeatable, and the model is only needed when a replay step fails. **Done 2026-12-22 (setting on): `computer_workflow`.**
7. **OCR for controls without names.** Games, Electron canvases and custom-drawn apps expose few UI Automation names. Windows has a built-in OCR API (`Windows.Media.Ocr`), so no new dependency is needed. Put the words and their boxes into the `computer_elements` list as text targets. **Done 2026-12-22 (setting on).**
8. **Text-only mode for local models.** When the model has no vision, offer `computer_elements` without screenshots. Keep only the last one or two screenshots in context, and drop the older ones. Then local Qwen can do simple UI Automation-driven tasks without the context blowing up.
9. **Zoom into a region.** One 1568 px picture of a 4K or multi-monitor desktop makes small text unreadable. Add `computer_screenshot` with a region, or default to the monitor that holds the target window, so fine print can be read before clicking. **Done 2026-12-22 (setting on).**
10. **Per-agent app lists.** Allow and deny lists per agent, for example Source Scout: Chrome, Mod Organizer, Explorer; never PowerShell or regedit. This fits next to the existing per-agent approval mode and Always/Never rules.

## Larger changes

11. **One desktop driver.** Ultron's `host.py` has its own `desktop_click`, `desktop_type` and `desktop_keys` with their own guard. `UltronClient.DeckNames` hides the `computer_*` tools from Ultron unless screen-control mode is on. Two drivers means two approval paths and two sets of bugs. Move Ultron onto the `computer_*` tools so revalidation, risky-control approvals and the trigger apply the same way everywhere. **Done 2026-12-22 (always on).**
12. **Stop fighting the person for the mouse.** Pattern-based actions (Invoke, SetValue, Toggle) already work without moving the cursor. A "patterns only" mode would let agents work while you keep using the PC. The full version is a second desktop session (for example Windows Sandbox or a separate signed-in user) so swarm agents can each run screen work at once, instead of queuing on `DesktopLease`.
13. **A global stop key.** I found no hotkey that stops agent input. There is the Stop screen control button for Ultron's screen mode. Add a hotkey that cancels every task holding `DesktopLease`, like OpenSky's Esc twice or slamming the mouse into a corner. This matters more once safety can be switched off by voice. **Done 2026-12-22 (setting on): Ctrl+Alt+Backspace.**
14. **Evidence for screen work.** Record each screen action with a small before and after thumbnail in Activity. Count a screen task as verified only when its after-state shows the goal (a control appeared, a file exists). This gives an audit trail for runs done with safety off.

## Ideas from Freefall (ideas only, no code)

- **A separate judge for yes/no.** Done (setting `JevPressCheck`, off): a click the built-in rules do not flag asks you unless Jev is at least 0.9 sure it is safe. It only adds cards, never removes one, and is skipped without a Jev key, in local-only chats, for voice control and when computer use never asks. Checked by the `--desktopexecutor` rule checks, not yet run live.
- **Act as the plan streams.** Not done. AgentDeck's local tool loop (`LocalWorkspace.RunAsync`) takes native tool calls, and all three tool-step clients (Ollama, llama.cpp, local servers) send `stream = false`; the streaming readers pass on text only. It needs a streaming tool-step client that assembles `tool_calls` per backend and hands each finished call to the existing loop.

## The "disengage safety protocols" trigger

- **What it does now:** your own typed or spoken message containing the phrase passes that one command's approvals, as Bypass permissions does. That includes its research session and every team task it starts. The next command starts with safety on again.
- **What still asks or stays blocked:** settings, skill and connector changes still ask, so one command cannot make itself permanent. Routines and question-card answers never trigger it. Read-only agents stay read only. Password fields are refused. Computer use set to "never" stays off.
- **Show it on screen.** Add a visible banner while a safety-off command runs, not only the status line and route trace, plus a spoken confirmation when the command came from voice.
- **Voice risk.** A video or another person saying the phrase near the microphone would trigger it. Options: accept typed only, ask for a spoken confirmation word, or require that Jarvis/Ultron was woken by its own name in the same utterance.
- **Time cap.** Stop treating a long team run as safety-off after, say, 30 minutes. Tasks still running then go back to asking.
- **Combine with the terminal hardening.** With safety off, an agent can type into a terminal through the screen. Decide on purpose whether the trigger should cover that, or whether terminals should always ask (item 4).

## Facebook and similar sites

- **Pages:** the Graph API (`/{page-id}/feed`, or Meta Business Suite scheduling) is the supported way to post on a schedule. Make it a connector or a `terminal_run` script rather than screen clicks.
- **Personal profiles:** Meta's terms ban automated access without permission. A screen bot that posts from a personal account can get it restricted. Keep that to supervised, one-off posts.
