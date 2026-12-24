# Tooling decision: browser scope, local-only dispatch, desktop targeting

Brief items: A3 (all bullets), C1 FlaUI/UFO row, C3 first paragraph. Branch `claude/tooling-scope`, base `28a24b3`.

## 1. Browser: no raw DevTools for task-scoped or read-only agents

What it was: with "Let agents control the browser" on, the app's single WebView2 environment opened `--remote-debugging-port=9333`,
and Codex and Claude Code got `chrome-devtools-mcp --browserUrl=http://127.0.0.1:9333`. That port reaches every task's tab (and any
local process), and its tools never pass `WorkspaceSession.CallAsync`.

What changed:

- `MainWindow.Workspace.cs`: the WebView2 environment takes `BrowserDriver.EnvironmentArguments`, which is empty. No debugging port is
  opened, whatever the control switch says. AgentDeck's own browser tools never needed it: they call `CoreWebView2` directly
  (`CallDevToolsProtocolMethodAsync`, scripts) on the asking task's own tab.
- `BrowserTool.cs`: the in-app `--browserUrl` path is removed. Codex and Claude Code drive the Browser tab only through AgentDeck's
  managed MCP tools (`browser_open`, `browser_elements`, `browser_click`...), which are per task and go through the broker.
- The person's own Chrome (`--autoConnect`, Chrome asks on each connection) stays as before, but only with the Chrome switch on, only for
  a task that asked for the person's browser, and never for a read-only agent (its tools would skip the read-only floor).
- No advanced CDP backend remains. An isolated automation browser (own profile, own context, broker-enforced) is the optional
  Playwright .NET executor in brief C2, not part of this change.

Evidence: `--scope` SCRIPTED checks over `ClaudeConfig`, `CodexConfig`, `ClaudeAllowed` and `WorkspaceSession.Allowed` for an embedded
task, read-only tasks, a personal-browser task and no task; `--browser` (28 PASS) updated for the new rule; `--browser-live` (real WebView2) run while
polling `netstat` every 3 seconds for listening sockets owned by any `msedgewebview2.exe`: none seen, nothing on 9333. That suite stopped
after 24 PASS on its "window that closes itself" download check (timeout, twice). Its WebView2 environment is created before the suite
turns the control switch on, so its arguments were empty before this change too; the hang is in the download path this change does not
touch, and is reported, not fixed, here.

## 2. Local-only means inference stays local

Decision: strict local = private model inference, delegation and screening stay on this PC. Web actions the user asked for (browsing,
downloads, search) stay allowed. A separate offline mode that forbids all network access is not implemented here; it would need its own
switch and is a follow-up.

What changed:

- `RuntimeAttestation.Classify` no longer treats "something on port 11434" as Ollama. `OllamaDefault` now needs a loopback address whose
  port is held, on every loopback and wildcard socket (IPv4 and IPv6, read with `GetExtendedTcpTable`), by a process named `ollama*`.
  Any port works if Ollama holds it (custom `OLLAMA_HOST`); a gateway on 11434 is `UnknownLoopback`.
- `RuntimeAttestation.LocalDispatchBlockerAsync`, called in `Coordinator.ExecuteAsync` right before a local model is sent anything in a
  local-only run: the listener check, the model name (`-cloud`, `:cloud`), and Ollama's own `api/show` metadata (`remote_host`,
  `remote_model`) for that model. Fails closed when Ollama cannot describe the model. Managed GGUF is AgentDeck's attested runtime;
  a listed local server is loopback-only by construction (`LocalServers`).
- Hermes and Ultron check `OnThisPc` again when they start (they used to check only when the run was planned). Their `OnThisPc` uses the
  same listener check.
- Delegation already refuses cloud agents in a local-only chain (`DelegationChain`); Jev review is skipped in local-only chats
  (`MainWindow.Approvals.cs`). This checkout has no embedding or visual grounding dispatch to gate.

Limits: a hostile program on this PC can name itself `ollama.exe`, or Ollama itself can be configured to forward. This guards against
a mistaken or forwarding setup, not a hostile machine-wide process. Ollama must be running before a local-only dispatch; it is no longer
started on demand for that path (the check would have nothing to verify).

Evidence (`--scope`): FIXTURE fake gateway on a random loopback port, answering like Ollama and counting requests. Real IP Helper lookup
finds its socket (owner `System`, http.sys) and refuses it with zero requests; a cloud-suffixed model is refused with zero requests; a
server that passes as Ollama (scripted listener) but reports a remote host gets only the metadata probe and zero chat requests; control:
the same local-only path does reach a verified local server (one chat request). LIVE LOCAL: this PC's Ollama listener on 11434 is
verified as `OllamaDefault` (no inference run). `--attest` (61) and `--intent` (68) updated to script the listener table.

## 3. Desktop targeting

`DesktopControl.ActAsync` now does what `computer_action` did, with these checks:

- A frame records the target identity when it is captured: HWND, PID, process start time, bounds, DPI, a frame number (generation).
  `computer_screenshot` returns `frame`; `computer_elements` numbers each control and keeps its UIA RuntimeId in the frame.
- When the action is prepared (before the approval card) and again immediately before input: same HWND, PID, start time, bounds and DPI;
  the frame is still the latest; the point is inside the frame; the point's root window (`WindowFromPoint` + `GA_ROOT`) is the target;
  for keys, the target is in front and the real keyboard focus (UIA `FocusedElement`) is inside the target process. AgentDeck's own
  windows are never a target. If AgentDeck came to the front because the person clicked the approval card, the approved app is put
  back in front first; if the person switched to another app, the action is refused.
- Password fields: `type` and `set_value` into a UIA `IsPassword` control are refused; only tab and escape keys pass there.
- UIA patterns first: `click` or `set_value` with `element` (a computer_elements number) uses Invoke, Toggle, SelectionItem,
  ExpandCollapse or Value on that control (re-found by RuntimeId inside the same window and frame). This needs no mouse, keyboard or
  focus. Controls without a pattern fall back to a mouse click on their current center under the same checks. Pixel clicks stay mouse
  input.
- `DesktopLease`: one task at a time drives the desktop; another gets a busy error. The lease frees itself when the holding task ends or
  is stopped. Stop pressed while the approval card waits means nothing is sent.

Evidence (`--scope`, REAL WIN32/UIA): fixture windows run in a separate process (the smoke exe with `--scope-window`): off-frame click,
window moved after capture and during approval, covered point, foreground switched during approval (scripted foreground, real windows),
focus not in the target, own window, second task while the lease is held, stop during approval, closed window replaced by a look-alike
in a new process, password field with real focus. All refused with the control left untouched. Positive actions only use UIA patterns,
so the suite sends no mouse or keyboard input to the person's desktop, but its fixture windows can take the foreground for a moment
(one deliberate focus switch for the password check, and the WPF fixture raising itself when toggled).

Limits: a whole-screen frame has no window identity of its own; its target is the window found at the point when the action is prepared,
then revalidated. Window frames (`computer_elements`, `computer_screenshot` with `window`) get the full generation check. Mixed-DPI
multi-monitor was not tested on hardware (one monitor here); DPI is part of the identity, so a DPI change refuses. UIA Invoke on a control
that opens a modal dialog can block; it is given 5 seconds and reported as still busy.

## 4. FlaUI and UFO

`DesktopControl` uses `System.Windows.Automation` (the managed UIA client in WPF, over `UIAutomationCore`) plus Win32. It already
covers Invoke, Value, Toggle, SelectionItem and ExpandCollapse, RuntimeId and `FocusedElement`, which is all this change needed.
FlaUI (MIT, `FlaUI.UIA3`) would add a second UIA engine for the same capability and remove no code here, so it was not added. Revisit
if a real gap appears that the managed client cannot reach (for example UIA3-only properties or patterns such as TextPattern2 or custom
patterns). UFO (MIT, Python) was used only as a design reference for control-first actions and revalidation; nothing was vendored.

## 5. Isolated background desktop: feasibility

- A second desktop (`CreateDesktop`, start the app with `STARTUPINFO.lpDesktop`): `SendInput` only reaches the input desktop, and a
  UIA client or window messages need a thread on the same desktop (`SetThreadDesktop`), so AgentDeck would need a helper process on that
  desktop. DWM composes only the input desktop, so screenshots of a hidden desktop are unreliable, and packaged (UWP) apps do not start
  there. Blocker: no reliable capture or input for arbitrary apps; not implemented.
- A second session or a VM is the real isolation, but heavy (licensing, RDP or Hyper-V setup, RAM). Not implemented.
- What does work today: UIA patterns on a background window of the same desktop. `--scope` proves a numbered control is toggled
  through UIA while another app is in front, with no mouse or keyboard input. It is not isolation: the window is still on the person's
  desktop, and the target app may react by coming to the front (the WPF fixture does when its checkbox is toggled), so the single desktop
  lease stays and agents should still not run desktop work while the person is typing.

## 6. Finding unnamed things: LocateAnything-3B (optional, not shipped)

`computer_elements` takes `find` (one thing, described by how it looks) when the finder is on this PC. `ScreenFinder` sends the window's
picture to NVIDIA LocateAnything-3B and adds the point to the list as text, so a model that gets no pictures (Ultron, small local models)
can press an icon that has no name.

- Licence: the weights are for research and evaluation only (NVIDIA License). AgentDeck does not bundle, download or offer them. The
  feature is on only when `llama-server.exe`, `model.gguf` and `mmproj.gguf` are in `%LOCALAPPDATA%\AgentDeck\runtimes\locate-anything`.
  Remove the folder to turn it off.
- Runtime: llama.cpp has no release with this model yet. It is the official b9691 Windows Vulkan build with `mtmd.dll` rebuilt from b9691
  plus the C++ part of ggml-org/llama.cpp pull request 24749 (Zig 0.17.1, `x86_64-windows-gnu`). The server needs `--special`
  (coordinates are control tokens) and `--fit off` (its one C++ call into that DLL cannot cross compilers). Drop the rebuild once the
  pull request is in a release. Weights: `sabafallah/LocateAnything-3B-GGUF`, Q4_K_M and the bf16 projector.
- Measured on an RX 9070 XT, 1280x800: 16 of 16 targets, about 0.3 s each once loaded, 3 GB. On the processor one look took 49 to
  85 s, so it always uses the graphics card. Left loaded next to a 12 GB model it pushed about 3 GB of that model out of video memory,
  so it is loaded for one look and stopped again (about 4 s).
- It can be sure and wrong: of 5 things that were not on the page, 3 got a point ("the printer icon" gave the trash can). So a press at
  a guess needs one yes from the person, for that press only. Saved approvals and automatic reviewers do not count. The card shows the app,
  the target, the action, the coordinates and a cropped picture with a ring. Only the "always allowed" desktop setting skips it.
- Where a point came from is kept for the whole task, through new screenshots, marks and element lists, and for nearby coordinates. A real
  control at that place clears the question only when its name matches what was looked for and is not risky (delete, pay, send).
- The Browser tab has it too, as a backup. `browser_elements` takes `find` (`find_controls` for local models). When the page's own list has a control
  whose name fits, its ref is given and the picture is not looked at; the same `find` a second time does look. The visible part of the page is
  captured, and the file is deleted right after the look. The place is kept with the tab (`PageGuess`, in page coordinates, so scrolling does not
  lose it), and `browser_click` or `browser_download` there asks the person by the same rules as on the desktop, by x and y or by ref. The card
  shows the site and a picture of the place. Only the approval switches that skip every card skip this one. If the page changed while the card
  waited, nothing is pressed. Not covered: a click made by a page script (`browser_run_js`), and the person's own browser, which has no `find`.
  `--browser-find` checks this with a stand-in, `--browser-find-live` with the finder on this PC (4 of 4 right on its test page, 3 to 4 s a look).
- The server belongs to AgentDeck: one per look, checked to be the listener on its port, and stopped on cancel, the stop key and exit. A
  missing or wrong `mtmd.dll` is reported and the ordinary element list still comes back.

## 7. Screen or browser, and what counts as done

- `Surfaces` settles "on my screen", "in this open application", "on this page" and an open app's name, using what is open now. A web address
  keeps the task in the browser. It picks among tools and never adds permission. After three failed looks in a row the agent is told to check
  the other surface if it has it, or to ask.
- Mouse and keyboard input is not a result. Each one reports whether AgentDeck saw a change; input with no change does not count as work,
  and a task that ends that way is marked "Needs review". Something that always moves, like a game, looks changed whatever you press.
