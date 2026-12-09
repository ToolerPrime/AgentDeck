# Handoff to Codex: branch `claude/icons-terminal-sync`

Prepared 2026-12-09 by Claude Code (Opus 5.5).

## Where the work is

- Branch: `claude/icons-terminal-sync`, commit `dff030f`, branched from `codex/independent-ollama` at `5ca5dae`.
- Worktree: `C:\Users\Techn\router\AgentDeck-claude-icons`.
- Your worktree `C:\Users\Techn\.codex\worktrees\independent-ollama\AgentDeck` is clean and untouched at `5ca5dae`. The changes were made there first, then moved out with `git stash -u` and popped into the new worktree.
- Nothing is pushed. Version is still `0.3.1-gguf.2`; no installer or desktop shortcut was updated.

## What changed

1. **Paid model icons** (`ModelBadges.cs`, `artwork/model-icons-cloud.png`)
   - The cloud sheet is now a 448x336 grid of 112px tiles (4 columns, 3 rows), built from the user's redrawn image. Tile centres are `56 + 112 * index`. The old 1344x756 cloud sheet is gone; the local sheet is unchanged.
   - Mapping: `claude`+`opus` → Opus, `claude`+`sonnet` → Sonnet, `claude`+`haiku` → Haiku, other `claude` or `fable` → Claude Code, `gpt*astra` → Astra 6.2 if the name has `6.2`, else Astra 6.1, `gpt*sol` → Sol 6.2 if `6.2`, else Sol 6.1, `router` → Agent Router, `codex` (not review) → Codex CLI, other `codex`/`gpt*` → Codex.
   - The local sheet now also maps OpenClaw, OpenCode, Hermes Agent, Hermes Desktop, Droid, Cline, Copilot, Oh My Pi and Terminal.
   - The Models panel's Codex and Claude Code rows show these icons instead of the "Cx"/"Cl" initials (`MainWindow.xaml`, binding through `ModelBadgeConverter`).
   - Models in the Codex catalog without their own art: `gpt-6.1-terra`, `gpt-6-luna`, `gpt-reserve`, and the `gpt-5.6-*` family (they fall back to the Codex icon); Fable 5.2 uses the Claude Code icon. "Claude Instant" art is unused. "Astra 6.1" art is shown for `gpt-6-astra`; no `gpt-6.1-astra` exists.

2. **Terminal tab is a real console** (`PseudoTerminal.cs`, `MainWindow.Workspace.cs`, `terminal/`)
   - ConPTY via P/Invoke (`CreatePseudoConsole`), running `powershell.exe -NoLogo` in the project root.
   - `STARTF_USESTDHANDLES` with null handles is set on purpose. Without it a parent that owns a console (the smoke host) leaks its std handles to the shell. This is the "console quirk" an earlier session only partly fixed.
   - Drawn by xterm.js 6.0.0 plus addon-fit 0.11.0 from npm, embedded as WPF `Resource`s and inlined into a page loaded with `NavigateToString`. The MIT licence is in `terminal/LICENSE`.
   - Messages from the page are `{t:'in'|'size'|'ready'}`. Output is buffered in `terminalRaw` and replayed on `ready`, so the shell runs even when WebView2 never starts (the smoke host).
   - `RunTerminal(command)` and `TerminalText` keep their old contracts for agents and tests. `TerminalText` is the output with ANSI codes stripped.

3. **Codex/Claude sync** (`CliSync.cs`, `MainWindow.Models.cs`)
   - Every 15 s: whether `codex` and `claude` processes are running, excluding descendants of AgentDeck (parent PID via `NtQueryInformationProcess`); whether `~/.codex/auth.json` and `~/.claude/.credentials.json` exist (existence only, never read); and the newest 40 session logs scanned for the first `cwd` in their top 25 lines (up to 8 folders per tool).
   - "Sync: …" button under Models. Clicking it lists recent folders; choosing one calls the new `OpenProjectFolder(root)`, extracted from `AddProject`.
   - The process name `claude` also matches the Claude desktop app, so "Claude Code open" can mean the desktop app.

4. **WebView2 paint fix** (`MainWindow.Workspace.cs`)
   - `WebView2CompositionControl` (added in `5ca5dae`) loaded pages but never painted them on screen: verified by reading the page through a CDP screenshot while the screen region stayed blank.
   - The browser and the terminal now use the HWND `WebView2`. Because that draws above WPF, `ToolHost` is hidden while `SettingsPanel` is visible.
   - `DropOverlay` (file drag) is not guarded and will appear under the WebView.
   - If composition was chosen to fix airspace or popups elsewhere, recheck those cases.

## Verification done

- `dotnet run --project tests/AgentDeck.Smoke`: exit 0, 138 PASS, in both worktrees. New checks: sync scan against a temp fixture, paid icons resolve, terminal output (now through ConPTY), and the browser page type updated to `WebView2`.
- On screen, in the Debug build, using screen capture with UI Automation to click tabs:
  - The terminal shows a prompt.
  - Text sent through xterm (`term.paste` / `term.input` over CDP) returned `typed-ok`.
  - The browser shows example.com.
  - Settings covers the workspace with no WebView bleeding through.
  - The Models panel icons render.
- Debug trick: set `WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS=--remote-debugging-port=9333` before launching, then use `http://127.0.0.1:9333/json` and CDP.

## Not done or unverified

- The sync line was not seen on screen; it sits below the visible part of the left panel.
- Not redone from the earlier `A:\AgentDeck-jev` session (`claude/jev-routing`, never pushed, not on this PC):
  - File/Edit/View/Help moved to the right-hand cluster, and Alt+F/E/V/H access keys
  - the "Let agents control the browser" setting and the browser tool loop for local models (this branch already has `BrowserTool.cs` and `EmbeddedBrowserMcp.cs`; not reviewed)
  - Jev/TypeSafe routing
- Continuing a Codex or Claude conversation inside AgentDeck is not started.
- Real typing by hand, copy and paste, and resize behaviour in the terminal are not exercised beyond fit-on-resize.

## Merging

`MainWindow.Workspace.cs`, `ModelBadges.cs`, `MainWindow.xaml` and `WorkspaceUiChecks.cs` are the likely conflict points if `codex/independent-ollama` moves on. Rebase this branch onto your tip, or merge it, then rerun the smoke suite.
