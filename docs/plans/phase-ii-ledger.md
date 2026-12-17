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

## Explicit blockers and deferrals

Recorded at the end of the work in `HANDOFF.md`, with reasons.
