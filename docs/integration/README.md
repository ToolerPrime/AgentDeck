# OpenJarvis integration: final report

Branch `trevor/openjarvis-integration`, merged into `main`. OpenJarvis audited at `5d8352a340a6bf65e0fb3b423d86351ce258a9f3` (Apache-2.0).

| Document | What it holds |
|---|---|
| [openjarvis-comparison.md](openjarvis-comparison.md) | Audit, side-by-side, adoption decisions |
| [requirements-traceability.md](requirements-traceability.md) | Every prior requirement with status and evidence |
| [architecture.md](architecture.md) | Request path, new pieces, state, trust boundaries |
| [test-report.md](test-report.md) | What ran, results, A01 to A20, what was not run |
| [migration-and-rollback.md](migration-and-rollback.md) | Enable, roll back, what migrates |
| [remaining-work.md](remaining-work.md) | Ordered open items |
| [ultron.md](ultron.md) | Ultron as the primary agent: comparison, design, safety, tests (December 14) |
| [adr/](adr/) | 0001 selective port, 0002 policy gate, 0003 local servers, 0004 Ultron |
| [example-settings.json](example-settings.json) | New Settings fields, no secrets |
| [../../THIRD_PARTY_NOTICES.md](../../THIRD_PARTY_NOTICES.md) | Package licenses, bundled files, OpenJarvis provenance |

## Adopted from OpenJarvis (ideas, re-implemented in C#, no code copied)

- OpenAI-compatible local server profiles and default ports (`engine/openai_compat_engines.py`, `engine/_openai_compat.py`) became `LocalServers.cs`.
- Typed context-length error (`engine/_base.py`) became the context-limit error in `LocalServers.RunAsync`.
- No cloud fallthrough for local models (`engine/multi.py`) became loopback-only, no-redirect server addresses.
- Gate with regression limit and checkpoint (`learning/spec_search/gate/benchmark_gate.py`, `checkpoint/store.py`) became `PolicyGate` and `/routing policy rollback`.

## Retained from AgentDeck

Capability router and hard limits, ObjectiveWorkflow DAG scheduler, worktree workers, multi-CLI adapters (Codex, Claude Code, Gemini, Grok, droid), Hermes, MCP server, mesh and paired PCs, own GGUF runtime, DeckStore. OpenJarvis's workflow engine, learned router, learning orchestrator, server and analytics were judged weaker or unsafe and not used.

## New functionality

- "Remember Codex is better at X" saves a soft preference; `/routing prefs`, `/routing forget`.
- MCP `delegate_task` and `list_agents` with depth limit 3, no hand-back loops, local-only inherited.
- Learned routing policy promoted only on held-out improvement; `/routing policy`, `/routing policy rollback`.
- LM Studio, Lemonade and llama-server models on this PC (Settings, Local servers; off until listed).
- Local-only now holds on every path: Orchestrate, escalation, saved agents, Swarm, Hermes, other PCs, rented GPUs, child agents.
- A model named in the message that cannot do the task says why instead of being swapped.
- A fallback model is told which model stopped and why.

## Redundancies

None added. One scheduler, one store, no sidecar. Existing duplication (four execution paths: Orchestrate, worktree plans, mesh queue, Swarm) is recorded in traceability row V2-01 and left as is.

## Tests

Full smoke suite on the merged tree: exit 0, 670 PASS, 0 FAIL (baseline 609). Not run: real LM Studio or Lemonade, the RX 9070 XT, live cloud providers. Details in [test-report.md](test-report.md).

## Commits

| Commit | Change |
|---|---|
| `a651ca8` | Saved routing preferences |
| `1214b0f` | MCP delegate_task and list_agents with guards |
| `16a4845` | Learning gate with held-out promotion and rollback |
| `16063c1` | Local OpenAI-compatible servers |
| `a03db21` | Local-only on every path; no silent swap of a named model |
| `9cd37b5` | Fallback handoff; routing-injection checks |

Changed code: `src/AgentDeck.Mcp/Program.cs`, `src/AgentDeck/` (AdaptiveRouting, Coordinator, DelegationChain, HermesClient, LocalInference, LocalServers, MainWindow.Agents, .Cloud, .Llm, .Objective, .Pickers, .Routing, .RoutingIntent, .Runtime, .Settings, McpAgents, Models, OllamaClient, ProviderProcess, RoutingIntent, RoutingPreferences), `tests/AgentDeck.Smoke/` (AdaptiveRoutingChecks, DelegationChecks, LocalServerChecks, Program, RoutingIntentChecks, csproj). 28 files, 922 insertions, 34 deletions, plus these docs.

## Commands

```powershell
$env:AGENTDECK_REMOTE_PORT='47891'   # only while the installed AgentDeck holds 47821
dotnet build tests/AgentDeck.Smoke
dotnet run --project tests/AgentDeck.Smoke --no-build
scripts/install.ps1 -SkipEngines
```
