# Tyler's Way Phase II: implementation ledger

Brief: "AgentDeck: Tyler's Way, Phase II" (native hierarchical orchestration, conversational control, verified routing and
deployment). Base: `origin/tylers-way` at `49d7b99`. Work runs with a lead/advisor structure: one lead session plans,
integrates and reviews; bounded worker sessions implement independent milestones in separate worktrees; an independent
reviewer checks the combined diff before push.

## Environment facts that limit verification

- This work was done in a Linux cloud container, not on Tyler's Windows PC. The WPF app and smoke project compile here
  with Microsoft's .NET 8 SDK and `EnableWindowsTargeting=true` (warnings are errors, 0 warnings).
- Smoke groups that touch WPF, DXGI or other Windows-only APIs cannot execute on Linux. Pure-logic groups can, with the
  WindowsDesktop runtime assemblies placed beside the test binary and `winsqlite3` bridged to the system SQLite. New
  Phase II checks are written to be pure logic so they run in both places. Groups not run here are listed as not run.
- No Windows PC was attached to the session, so installing and launching on the PC (brief section 10.3 and 10.4) is a
  blocker unless the PC is connected; the exact commands are recorded in `HANDOFF.md`.

## Milestones (P0 first)

| # | Milestone | Owner | Acceptance |
|---|---|---|---|
| M1 | Leadership layer in Projects and `ObjectiveWorkflow`: lead, workers, advisor, verifier roles; Automatic, Lead-directed and Advisor modes; lead switch at a checkpoint; stop a provider family mid-run; advisor call bound (default 2, max 4); plan versions | lead | `--leadership` checks: pinned lead plans and synthesizes, advisor called at plan and final review only, never the same model, bounded; switch keeps finished tasks; stop reroutes pending tasks; malformed plan and cycles rejected |
| M2 | Conversational orchestration: typed directive from the user's own message, question vs instruction, scope, confirmation text, blockers with alternatives | worker (parser) + lead (wiring) | all eight brief examples and negative cases in `--orchestration` |
| M3 | One routing authority: hard eligibility then ranking, typed decision with rejected candidates and reasons; Ultron recommendation is advisory and validated | lead | `--leadership` and `--authority` checks; adapters for scheduler and MCP |
| M4 | Task lifecycle states with legal transitions; verification evidence (attempted, completed, verified, failed, unknown); Flight Recorder timeline with redaction and retention | worker | `--lifecycle` checks |
| M5 | Attested managed llama.cpp runtime identity for local-only policy and Ultron on GGUF without Ollama | worker | `--attest` checks; local-only rejects unknown loopback gateways |
| M6 | GGUF metadata reader, VRAM-aware context and offload planning, Windows Job Object for `llama-server` | worker | `--runtime` checks on synthesized GGUF fixtures |
| M7 | Build stamp (commit SHA in the binary), install provenance check and settings backup | worker | build stamp check; `install.ps1` prints and compares the installed commit |
| M8 | Arena: versioned deterministic fixtures, repeat trials, results with provenance, calibration gate | worker | `--arena` checks with labelled mock models |
| M9 | Independent code and security review of the combined diff; fixes | reviewer + lead | findings fixed or recorded |
| M10 | Push to `tylers-way`; install and launch on the PC | lead | `git ls-remote` matches; deployment only with the PC attached |

## Status (Dec 17, 2026)

| # | Status | Commits |
|---|---|---|
| M1 | Done in the scheduler and the desktop (chat, project runs, Mission Control) | `cfba0c9`, `3032d9f`, `97f2cba`, `d6b0fbe` |
| M2 | Done: parser plus desktop wiring for all eight examples; English only, fixed phrasing families (see `OrchestrationIntent.cs` remarks) | `39a6b92`, `d6b0fbe` |
| M3 | Partial: one authority for project work (scheduler, planner proposals, leadership); chat, delegation and MCP still use `Coordinator.Route`, `CapabilityRouter.SelectEligible`, `McpAgents.Resolve` | `3032d9f` |
| M4 | Library and checks; Flight Recorder wired for project runs and policy changes; state machine and verifier not wired into live runs | `e628c82`, `d6b0fbe` |
| M5 | Done in code; not run live | `84c4cf5` |
| M6 | Done in code (flags checked against llama.cpp b13097 source); not run on the RX 9070 XT | `161a457` |
| M7 | Done in code; build stamp checked here; PowerShell not executed | `462b9b1`, `47f8c03` |
| M8 | Library, mock checks and a `--arena-live` entry; no live benchmark | `ca81920` |
| M9 | Independent review of the combined diff done; findings fixed (see below) | `3c07c2f`, plus the install, Ultron slot and parser fixes |
| M10 | Push to `tylers-way`; install on the PC blocked (no PC attached) | |

## Commands and results (Linux container, mocks labelled in each check)

```
dotnet build src/AgentDeck/AgentDeck.csproj -p:EnableWindowsTargeting=true    0 warnings, 0 errors
dotnet build tests/AgentDeck.Smoke -p:EnableWindowsTargeting=true             0 warnings, 0 errors
--leadership     78 PASS   routing authority, 8 conversations, MapRun, lead-directed, advisor, switch, stop, reviewer, role conflicts, pivots, deadlock (fake providers)
--swarm          29 PASS   existing scheduler and orchestration checks
--orchestration  67 PASS   directive parser, including the reviewer's false-positive probes
--attest         60 PASS   runtime attestation, Ultron managed endpoint and inference slot
--runtime        31 PASS   GGUF header, planner (synthesized GGUF fixtures)
--lifecycle      47 PASS   task states, verifier, flight recorder
--arena          26 PASS   fixtures and statistics (mock models)
--build-info      7 PASS   build stamp
```

Not run anywhere yet: the default full suite, `--routing`, `--intent`, `--governor`, `--skills`, `--mission` (WPF or Windows APIs), `--gguf`, `--arena-live`, `--swarm-live`, any live provider call, the PowerShell scripts, and the desktop wiring in `MainWindow.Leadership.cs` (compiles; no UI check drives it).

## Independent review (M9)

A separate reviewer read `49d7b99..d6b0fbe`, built it and probed it. Fixed:

- The parser took ordinary task messages as orchestration directives (lost the task, stopped every cloud provider on "don't touch the cloud config", answered general questions with a model recommendation). Clauses now count only when a pattern consumes them; leftovers stay as the task; stops need usage wording; questions must be about choosing a model for this work.
- Chat steering waited in the message queue until a running project finished. It now applies at the next step.
- "Use Codex to review what Claude wrote" never reached Codex. It now reviews the latest answer through `/review`.
- Lead and advisor controls could leave the advisor as the lead, and the run failed at synthesis. Roles no longer collapse into one model; back to automatic keeps the named reviewer; a named reviewer never writes the answer.
- Advisor mode silently replaced a paused named executor; a named Claude Code reviewer was refused beside a named Claude lead; a one-task choice was lost on resume or plan approval.
- Redaction could make a pivot or note slice throw; a lead's pivot instructions reached workers as the user's instructions.
- Ultron on the managed GGUF server took no inference slot, so other local work could restart the server mid-run.
- `install.ps1`: rollback hint unreachable on failure, large regenerable folders backed up every time, no pruning, apostrophes broke `RESTORE.ps1`, git stderr under PowerShell 5.1.
- The Flight Recorder logged eligibility probes as decisions and was never pruned; a vacuous advisor check now asserts real behaviour.

Not changed: Flight Recorder writes are small synchronous appends on the caller's thread.

## Explicit blockers and deferrals

See section 10 of `docs/tylers-way-architecture.md` ("Not done in Phase II") and `HANDOFF.md`.
