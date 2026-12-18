# Advanced tooling handoff (2026-12-18)

Branch `claude/advanced-tooling-integration`, cut from `tylers-way` at `28a24b3`. Local only: not pushed, merged, released or deployed. Every commit is separate so any one can be reverted.

Decisions and rejected options: [ADR 0005](adr/0005-advanced-tooling-decisions.md). Licenses: [THIRD_PARTY_NOTICES.md](../../THIRD_PARTY_NOTICES.md). Detail notes: [artifacts](tooling-artifacts.md), [browser actions](tooling-browser-actions.md), [scope and desktop](tooling-scope-desktop.md).

## How to check it

```
dotnet build src/AgentDeck -c Release
dotnet run --project tests/AgentDeck.Smoke -- --all --report all.json
```

`--all` runs every suite listed in `tests/AgentDeck.Smoke/SuiteRunner.cs` one after another and fails if any `*Checks` class is not listed. `--kind unit` or `--kind windows` and `--only a,b` narrow it.

## Phase A: correctness

| Item | Done | Evidence |
|---|---|---|
| A1 artifact identity, late downloads, popups | One `VerifiedDownload` receipt for every download path (operation id, device, identity confidence). An expected-file ledger decides "done". A late file from a stopped or replaced request is stopped, not credited. Pre-existing bug fixed: a page calling `window.close()` closed AgentDeck | `--artifacts` 28, `--browser-live` 32 (baseline hung at 24) |
| A2 HTTP resume and concurrency | Partials are keyed by task, source and name. Resume needs a 206 with the right start, total and the same ETag or Last-Modified; otherwise it starts over once. 416 is retried once. Final names never overwrite | `--artifacts` (local fixture asserts request counts and leftover files) |
| A3 browser, CDP and desktop scope, strict-local dispatch | Fixed raw DevTools port 9333 removed. Local-only chats verify which process owns the Ollama or listed-server port at dispatch. Desktop targets are pinned by handle, process and start time, revalidated before input; UIA patterns first; one desktop lease | `--scope` 40, `--attest` 64 |
| A4 at-most-once actions | Per-task DevTools Network ledger: an identical submit is refused after a non-GET was sent | `--actions` 28 |
| A5 recovery, capability probe, remote receipts, Ollama unload | Local-first recovery never moves a local-only task to a paid route. Optional capability probe (off by default). Remote receipts keep the device and never count as a file on this PC. Unload touches only models AgentDeck loaded | `--recovery` 20, `--probe-checks` 11, `--artifacts` |

## Phase B: validation

| Item | Done | Evidence |
|---|---|---|
| One test runner | `--all` with JSON report | `--suites` 11 |
| Strict live modes | `--browser-model <model>` and `--probe <model>` write machine-readable results and fail on any skipped step | LiveBench code; live runs need a tool-capable model (see Blocked) |
| Baseline failures | `--browser-live` hang fixed (window.close). `--team` installed-skill leak fixed. `--providers` fixed: each stand-in turn waited out the 30 s resource admission on a busy PC; the suite now stubs the governor like the others. No timeout was raised | all three exit 0 |
| Scoped `.cfg`/`.ini` editing | `edit_setting`, off until the owner turns on `ConfigEditing`. Existing keys only, backup first, atomic replace, encodings kept byte for byte, credentials and build/test configs refused | `--config` 22 |
| Arena | A refusal by policy is recorded as Refused and left out of success rates | `--arena` 29 |

## Phase C: integrations

| Capability | Result | Evidence |
|---|---|---|
| Playwright .NET | Optional executor behind `IBrowserBackend`, test-only project, installed Edge, no browser download | `--actions` with `AGENTDECK_PLAYWRIGHT=1` |
| FlaUI / UFO | Patterns re-implemented on the existing UIA code; no package | `--scope` |
| SearXNG + AngleSharp | `web_search` once the person enters a SearXNG address; `web_read` always with browser tools. Public addresses only, checked at connect time and on every redirect | `--websearch` 17 |
| OpenSky voice patterns | "show numbers", "click control N", "repeat this workflow", "stop" on the window in front when Jarvis is called. Every action goes through `WorkspaceSession.CallAsync` and `computer_action` | `--voicecontrol` 18 on a real window; screenshot checked |
| LLGuidance | Not used: compiled out of official llama.cpp `b13097` builds. Existing `json_schema` grammar stays | ADR 0005 |
| OmniParser, UI-TARS, Freefall, BrowserGym, AgentLab | Interface only or not taken; reasons in ADR 0005 | |

## Independent review

A read-only reviewer tried to falsify eight claims. It found two real holes and several weak spots, all fixed in `8ab0ba2`:

- A listed loopback server (an ssh tunnel or proxy on `127.0.0.1:8080`) could take a local-only chat. Now every listener on the port must be a known inference program, and an unreadable listener table fails closed.
- `web_read` could be redirected to this PC's own global IPv6 address or a LAN device's. Now this PC's addresses and their subnets are refused, plus private IPv4 inside NAT64 and 6to4.
- Also fixed: hidden-text variants, credential-named keys and URLs with passwords in `edit_setting`, mixed-encoding files, resume without a validator, voice control bypassing `CallAsync`, replay of non-unique controls, Playwright save race, Ollama ownership of models another app loaded.

## Measurements (this laptop: Ryzen 7 7445HS, RTX 4050 6 GB, 15 GB RAM, heavily loaded during runs)

- Playwright msedge start to first page, 3 runs each: 1745/1465/1313 ms, 3296/932/937 ms, 4671/1175/1165 ms (first is cold).
- Suite wall times are in the `--all` report (`--routing` about 92 s, `--browser-live` about 108 s).
- No model benchmarks: only `dolphin3` and an alias are installed, neither tool-capable.

## Blocked on the owner

- Live model benchmarks (B2 to B4, held-out Qwen at 20 repeats, picture-only vision, managed GGUF): need model and runtime downloads.
- Outside-world tests (public GitHub release asset, Nexus, subscriptions): need account authorization.
- Root license for AgentDeck itself is not chosen.
- Pushing this branch.

## Known limits

- A superseded browser download request is remembered for 60 s; a much later file from it could be credited to a newer request that named no file.
- Text hidden by a `<style>` class rule is not removed; all page text is labelled as content, not instructions.
- A router's public IPv4 reached through hairpin NAT is not detected by `web_read`.
- Local-only verification runs before the inference slot is taken; a port that changes owner during that wait is not rechecked.
- Ollama ownership uses the last model list, which can be minutes old.
- Cancelling a download while its approval card is open is coded but not tested.
- The `window.close` fix relies on a private WebView2 SDK member and logs a warning if it disappears.
- Voice number badges use the target window's monitor scale; other monitors with a different scale may be offset.

## Rollback

Delete the branch and its worktrees, or revert individual commits. Only new optional settings fields were added; older builds ignore them.
