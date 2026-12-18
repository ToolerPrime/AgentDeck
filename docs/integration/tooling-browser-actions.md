# Browser actions: at-most-once submits, backend seam, Playwright evaluation

Decision note for brief items A4 (at-most-once actions on single-page apps), C2 (browser provider design) and the Playwright .NET / Playwright MCP row of C1. December 18, 2026, branch `claude/tooling-browser`.

## What changed

### A4: action ledger for consequential page actions

- `browser_click` and `browser_type` with `submit` now record each action in a per-task `ActionLedger` (`src/AgentDeck/BrowserBackend.cs`) with an operation id (`op-xxxxxxxx`). The ledger is keyed by the task (its `WorkspaceSession`, or the `BrowserOwner` of a browser-only run; the tab itself when no task asks).
- The task's own tab is observed through its own WebView2 DevTools session (`CallDevToolsProtocolMethodAsync("Network.enable")` plus `Network.requestWillBeSent`, `responseReceived` and `loadingFailed` receivers). No debugging port and no other tab is involved. Every request other than GET, HEAD and OPTIONS (beacons and CSP reports excluded) is attributed to the last action given in that tab, so a fetch or XHR submit that never navigates is seen the same as a classic form post.
- Outcome per action: `acknowledged` (every request answered, status recorded), `pending-unknown` (a request is unanswered or broke off: the site may still have received it), `no request seen`, or `in progress` while input is being given.
- A consequential action is a click on a form's own submit button, a button whose name is an action word (`ActionLedger.SubmitWords`: send, pay, order, confirm, delete, sign up and similar; links excluded), or Enter in a field. A second identical consequential action (same page without its query, same control fingerprint, and for typing the same text, hashed) is refused while the first is in progress or once it sent any non-GET request, answered or not. The refusal tells the model to inspect the page with `browser_read` or `browser_elements` instead of retrying, and to ask the person if it truly must be sent again. The check and the record happen with no await between them, so two simultaneous clicks cannot both pass.
- Clicks that are not submits (for example "Show more") are never refused; if they send a non-GET request it is reported. GET navigations (search forms, links) and all reads stay freely repeatable.
- A control that is `disabled` or `aria-disabled="true"` is no longer clicked through: the reply says it is disabled and to look at the page. `TrustedClickAsync`, used by `browser_download`, is unchanged.
- Replies no longer imply success. Examples from the real WebView2 run:
  - `Clicked button "Send message"; 1 request observed (POST http://127.0.0.1:.../api/send), no answer yet: outcome unknown (operation op-b97acb38). It may still go through, so do not click it again.`
  - `...; 1 request observed (POST .../api/pay), it broke off (cancelled by the page): outcome unknown, the site may still have received it`
  - `...; 1 request observed (POST .../api/order), response status 200 (operation ...)`, which is the site's answer, not proof the business action happened.
- The existing settle behavior for a click whose page load is still pending (`BrowserTab.Unsettled`) is kept; its replies now include the observed requests. A pending XHR does not block other actions in the tab; only the identical submit is refused.
- Request addresses are kept without their query (signed keys), typed text only as a 16-hex SHA-256 prefix. The activity log records `Browser action op-...: <status>` only, never the page or what was sent.

Not claimed: exactly-once effects on arbitrary sites. The ledger gives at most once for what this browser sent. A site may act on a request whose answer never arrived, and a site can send through WebSockets, service workers, cross-origin iframes (out-of-process frames) or a popup tab, which this tab's session does not see. Those cases report "no request to the site was seen" for a submit, which the reply words as "nothing appears to have been sent", not as success. No idempotency keys are sent: none of the target services in scope expose one through a page.

### C2: browser backend seam

- `IBrowserBackend` (`src/AgentDeck/BrowserBackend.cs`): `Name` and `CallAsync(tool, args, ct)` with AgentDeck's existing browser tool names (`browser_open`, `browser_read`, `browser_elements`, `browser_click`, `browser_type`, `browser_download`) and the same reply shapes. One instance belongs to one task (tab or isolated context), which is the tab/session ownership rule. Observation, action and waits are the tools themselves; the download receipt hook is the receipt JSON `{saved, bytes, sha256, mime, source}` that `WorkspaceSession.RecordDownload(string)` already parses.
- `EmbeddedBrowserBackend` wraps a task's `WorkspaceSession`, so the production WebView2 path keeps its approvals, read-only floor and audit. Production tool routing is unchanged: `MainWindow.Workspace.cs` still calls the WebView2 code directly, and no second tool catalog exists.
- `ActionLedger`, `BrowserAction` and `SentRequest` are shared by both backends, so the refusal rules and wording are identical.
- Not done here: routing a task to the Playwright backend from `WorkspaceTool`. That is one branch in the `browser_*` cases of `MainWindow.Workspace.cs` (owned by another work stream in this pass) and only makes sense once the optional assembly ships with the app, which this note does not recommend yet. A backend reached that way must still be called after `WorkspaceSession.CallAsync` and its approvals.

### C1: Playwright .NET optional executor

- New optional project `src/AgentDeck.Playwright` (`PlaywrightBackend.cs`), referenced only by `tests/AgentDeck.Smoke`. `scripts/install.ps1` publishes `src/AgentDeck` only, so the installed app does not contain Playwright (verified: no Playwright file in `src/AgentDeck/bin/Release`).
- Off by default: `PlaywrightBackend.StartAsync` returns null unless `AGENTDECK_PLAYWRIGHT=1`. Feature detection is the launch itself: if Edge or the driver cannot start, the caller gets the `PlaywrightException` and the WebView2 path is unaffected.
- Launches the already-installed Microsoft Edge with `Channel = "msedge"`, headless, through `Chromium.LaunchAsync` (a new temporary profile deleted on close) and a fresh `NewContextAsync` per task. Never the person's profile, never `LaunchPersistentContextAsync`, never `playwright install`; no browser binary is downloaded.
- Implemented: open, read (page text), accessibility snapshot (`AriaSnapshotAsync`) turned into numbered `[ref] role "name"` controls, locators by role and accessible name (`GetByRole(..., Exact)`, then label, placeholder, text), click, type and Enter, event waits on the context's own `Request`/`Response`/`RequestFailed` events (the same settle rule as WebView2), and downloads through `RunAndWaitForDownloadAsync` saved to the task folder, hashed on disk, returned as the common receipt and handed to the `Saved` callback.
- Playwright MCP: reference only. Its README's isolated profiles and separate user-data directories match what the .NET executor does natively; its origin allow lists are documented upstream as not a security boundary. No Node MCP stack was added.

## Evidence

Commands (Release build, `AGENTDECK_REMOTE_PORT=47903`), smoke binary `tests\AgentDeck.Smoke\bin\Release\net8.0-windows\AgentDeck.Smoke.exe`:

| Flag | Result | Level |
| --- | --- | --- |
| `--actions` (new, `ActionLedgerChecks.cs`) | 28 PASS, exit 0 | 9 scripted unit, 9 local fixture + real WebView2, 10 local fixture + real Edge via Playwright |
| `--browser` | 29 PASS, exit 0 | existing suite, unchanged |
| `--browser-live` | 24 PASS then the suite's 4 minute limit hit (exit 1) after the browser_run_js check, on a laptop with about 1 GB free RAM and parallel builds. The slow-form check passes with the new wording. Not yet compared against a baseline run of 28a24b3: open item. | real WebView2, existing suite |

Fixture (`ActionFixture`, 127.0.0.1 HttpListener, identical pages for both backends; each backend gets its own fixture so counts start at zero):

| Case | WebView2 | Playwright msedge |
| --- | --- | --- |
| Delayed XHR form (3 s answer, settle limit 1 s): first click says outcome unknown; clicks before and after the answer refused; server got 1 POST | pass | pass |
| Reopen the page, click the same submit: refused, still 1 POST | pass | pass |
| Two clicks at the same moment: one "Clicked", one refused, 1 POST | pass | pass |
| Same-page control that disables itself: second click refused as disabled, 1 POST, first reply shows status 200 | pass | pass |
| Page times out its fetch after 1 s while the server already took the POST: "broke off ... outcome unknown", page's "Try again" refused, 1 POST | pass | pass |
| Enter in a field: same text refused, other text allowed, 2 POSTs | pass | pass |
| GET search twice, "Show more" twice, element lists twice: all allowed | pass | pass |
| Download receipt keys `bytes,mime,saved,sha256,source`, hash matches, source without signed query | pass (mime `text/csv`) | pass (mime empty, see limits) |

## Playwright package facts

| Item | Value |
| --- | --- |
| Package | `Microsoft.Playwright` 1.66.1 (bundled driver `playwright-core` 1.66.1, Node.js v26.15.1 for win32_x64) |
| License | MIT (nuspec license expression). Bundled Node.js ships its own LICENSE file (MIT plus bundled third-party notices) in `.playwright/node/LICENSE`. Dependencies: Microsoft.Bcl.AsyncInterfaces 6.0.0, System.ComponentModel.Annotations 5.0.0, System.Text.Json 6.0.10 (MIT). |
| Download | `.nupkg` 242,508,140 bytes; 923 MB extracted in the NuGet cache (Node.js for all five platforms) |
| Build output added | 110 MB `.playwright` folder (Windows Node 96 MB + driver package 14 MB) + 2.4 MB `Microsoft.Playwright.dll` + 40 KB `AgentDeck.Playwright.dll`. For comparison the app's own Release output is 411 MB. |
| Browser | Installed Microsoft Edge 159.0.4402.55, Channel `msedge`; no Playwright browser download |
| Launch latency | `PlaywrightBackend.StartAsync` (driver + Edge headless + new context + page) to first local page loaded, 3 sequential runs per suite run. Measured on this laptop under low free RAM: 1632, 1581, 1558 ms; earlier runs 1089, 1182, 955 ms and 2198, 1247, 1253 ms; one run during a parallel build 10393, 1930, 7987 ms. |

## Decision

- WebView2 stays the production backend. The ledger and network observation run there by default; no setting is needed.
- Playwright .NET is kept as an optional, test-referenced executor and is not added to the app: it adds about 112 MB to the output and a Node.js process per task, for capabilities the embedded tab already has. Its value is a second, independent engine for the same fixtures, accessibility-tree locators, and an isolated Edge context for future background or parallel jobs. Ship it only if an owner decides those jobs need it; then reference the project from the app, route `browser_*` from `WorkspaceTool` after approvals, and set `PlaywrightPlatform=win` (the package default on Windows) so only the Windows driver is copied.
- Playwright MCP is not adopted (second Node stack, overlapping tools).

## Limits and follow-ups

- Requests sent through WebSockets, service workers, out-of-process iframes or a popup tab are not observed (WebView2), so a submit there reports no request seen; Playwright's context events do cover popups in its own context.
- Playwright reports no response for a download, so the Playwright receipt's `mime` is empty (unknown) instead of guessed.
- Edge in Playwright headless opened its downloads hub page during a download; harmless here, noted for anyone counting pages.
- The submit classifier is a heuristic. A button with an unusual name that posts is reported but not refused; a button named like an action that only reads (rare) is refused on an identical repeat after it sent a non-GET request.
- The ledger lives in memory for the task's life. It does not survive an app restart; C5's durable task journal should persist pending-unknown operations and reconcile them before resume.
- The refusal has no override for the model by design; a person can start a new task.
