# Opensky capability matrix

Upstream: saadkamal/opensky v0.9.9 (`5002669de200`, MIT), paths under `app/`. AgentDeck paths are under
`src/AgentDeck/`, as of commit `98c232c`. Decision: [ADR 0005, revision 2026-12-21](adr/0005-advanced-tooling-decisions.md).
User guide: [opensky-integration.md](opensky-integration.md).

Approach: **ported** = decision logic rewritten in C# behind `computer_*`; **already present** = AgentDeck has its
own; **not imported**. Status: **done** = always on; **done (setting)** = only with `DesktopEngine` on;
**partly** = some logic ported but not used by the app, or not ported. Parity tests replay recorded answers of the real
upstream JS (`tests/opensky/*-golden.json`). Test names are smoke flags. `--desktopexecutor` has rule checks and
real-window checks; the logged run passed the rule checks only. `--desktopworkflows` now has more checks than its
logged run (31) covered. `--desktopbench` drives real fixture windows.

| Capability | Upstream file and function | AgentDeck now | Difference from upstream | Test | Status |
|---|---|---|---|---|---|
| Screen and window capture | `headless/capture.js` `createScreen`; `share.js` `WorkScreen` | `DesktopControl.cs:90` `Capture` | No chosen work screen | none for capture alone | done (already present) |
| Zoom (close-up) | `zoom.js` `validRegion`, `View` | `DesktopVision.cs` `DesktopZoom.Region`, `Take`, `Crop`; `DesktopSight.CloseUpAsync` | Region is in frame pixels, not 0 to 1000; box and line marks not ported | `--desktopvision`, bench | done (setting) |
| Numbered marks | `controls/numbers.js` `layout`, `numberCommand` | `DesktopMarks.Layout`, `Draw`; `DesktopSight.MarkedAsync` | Up to 150 marks, overlapped controls kept. `numberCommand` not ported: `VoiceControl.Parse` stays, differences listed by the test | `--desktopvision`, bench | done (setting) |
| Label matching | `pointing.js` `matchLabel` | None | Not ported: the agent picks from the listed text and its centers | None | not imported |
| OCR | `label-worker.js` (tesseract-wasm) | `DesktopOcr.ReadAsync` (Windows OCR in Windows PowerShell); `DesktopSight.TextAsync` | Different engine. Only when a window has fewer than 3 named controls; 10 second limit | `--desktopvision`, bench | done (setting) |
| Control map and names | `controls/map.js` `controlMap`, `cleanName` | `DesktopControl.cs:174` `ElementList`; `DesktopNames.Clean` | UIA list stays; only name cleaning ported. `TextSafety` also redacts | `--desktopguard` | partly |
| Action guard | `controls/guard.js` `Guard` | `DesktopProgress` (no blind repeats); title drift check in `ActAsync` (`DesktopControl.cs:361`) | No pixel recheck before input | `--desktopguard`, bench | done (setting) |
| Cost and approval wording | `controls/cost.js` `cost`, `needsHand` | `DesktopRisk.Assess`; `RiskOf` (`DesktopControl.cs:256`) stays | Asks more: terminal-like apps always (115 cases), Windows-key run combos (20). Deliberately quieter for Enter in a known edit field, list, tab or harmless button. Own wording; review window not imported; the voice-or-click flag is unused | `--desktopguard` | done (setting) |
| Hard refusals | none as a fixed list | `DesktopControl.cs:298` `Denied`; Windows-key refusal | AgentDeck addition | `--desktopexecutor`, bench | done |
| Outcome receipts | `controls/outcome.js` `scrollCheck`, `scrollMoved` | `Observe`, `Differences` (`DesktopControl.cs:652`) add a `Changed:` line | Compares window title, focus and controls, and a hash of the picture when a window has fewer than 3 named controls. Upstream's scroll direction check is not used | `--desktopexecutor`, bench | done (setting) |
| Wait | `main.js` `execute` (`wait`) | `computer_wait`, `DesktopControl.cs:660` `WaitAsync` | Waits for text, control, gone or idle; 1 to 30 seconds | `--desktopexecutor`, bench | done (setting) |
| Tool and agent loop | `main.js` `act`, `execute`; `headless/runner.js` | `WorkspaceSession` `CallAsync`; Ultron now uses `computer_*` too | Upstream loop not imported: it would bypass approvals | `--desktopexecutor` | done (already present) |
| Mouse and keyboard | `native.js`; `input-guard.js` `typeWindowsText` | `DesktopControl` `SendInput` and UIA patterns, one `DesktopLease` | Upstream driver not imported. Fixed: scroll waits for the pointer, focus no longer opens a menu; typing and dragging can stop part way | `--desktopexecutor`, bench | done |
| Takeover by the person | `input-guard.js` `movedDuringAction`, `countPresses` | `DesktopTakeover`, `DesktopInputCounter` | No wait for held keys to be released | `--desktopguard` (faked input) | done (setting) |
| Stop | `main.js` `stop`, `watchEscape` | Ctrl+Alt+Backspace, `StopDesktop`; a typed or spoken "stop" | One chord, not Esc twice | `--desktopexecutor` (registration only) | done (setting) |
| Local commands | `commands.js`, `shortcuts.js`, `windows-apps.js` | `DesktopCommands.Parse`; `MainWindow.QuickChat.cs` `DesktopCommandAsync`, `OpenAppAsync` (Quick Chat and voice) | English only; fixed app list; adds stop, wait, switch window, click by name | `--desktopworkflows` | done (setting) |
| Workflows | `workflows.js` `compile`, `replay` | `DesktopWorkflows`; `computer_workflow`, `WorkflowToolAsync`; Quick Chat and voice | No screen labels or recording; password-like fields refused; only the person's answer on the card approves | `--desktopworkflows`, bench | done (setting) |
| Workflow learning | `workflow-learning.js` `WorkflowLesson` | `computer_workflow` `save_last` from the current task's steps | Cannot watch the person work; scrolls cannot be learned; typed text is not stored | `--desktopworkflows` | partly (setting) |
| Voice and text session | `realtime.js`; `gemini.js`; `speech.js`; `whisper.js` | `MainWindow.Voice.cs` `Transcribe`; Jarvis wake word | Not imported: second voice and credential stack | none here | not imported |
| Spoken approval answer | `controls/answer.js` `spokenAnswer` | Approval card only | Not imported | none | not imported |
| Own pointer | `pointer.js` `Pointer` | `MainWindow.Computer.cs` `ShowPointer` | None | none | done (already present) |
| Paste through clipboard | `paste.js` | Typing sends Unicode input | Clipboard left alone | none | not imported |
| Offline and local vision | `local-vision.js`; `on-device.js`; `minicpm.js` | `OllamaClient.cs`, `LocalInference.cs` `RunAsync` with images | Upstream model server and download not imported | none | not imported |
| Browser control | `browser/index.js`; `browser/control.js` | `browser_*` tools on WebView2 | One production browser (ADR 0005) | existing browser checks, not rerun for this | done (already present) |
| Headless mode | `headless/cli.js`; `headless/approve.js` | none | Approvals need the app window | none | not imported |
| Windows quirks | `controls/front.js`; `controls/windows.js` | Per-monitor DPI in `app.manifest`; `Focus` | Upstream PowerShell helper not imported | not tested on a second or high DPI screen | partly |
| Privacy and safety | `controls/guard.js`; `providers.js` `reviewLevel` | Password refusal; own-window block; `ComputerUse`; `DesktopNames` | AgentDeck policy stays | `--desktopguard`, bench | done |
| Updater | `updates.js`; electron-updater | `MainWindow.Update.cs` `CheckOnlineAsync` | Not imported | none | not imported |
| Telemetry and diagnostics | `diagnostics.js` `computerCheck` | Local run recorder can be turned off | Not imported | none | not imported |
