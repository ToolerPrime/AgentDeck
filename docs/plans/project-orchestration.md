# Project orchestration (December 15, 2026)

Goal: turn a project into a workspace where Ultron plans the work, a scheduler runs the independent parts at once on the
right agents, a hardware governor keeps local inference from overloading the PC, project memory carries context between
runs, and a Mission Control tab shows and steers the real run.

This extends what AgentDeck already has. It adds no second orchestration system.

## What exists and what changes

| Piece | Today | Change |
|---|---|---|
| `ObjectiveWorkflow` | Parallel text DAG, one slot per `Agent`, 1-3 jobs, checkpointed, cross-provider review | Becomes the scheduler: slots per provider (several local models or paired PCs), a resource lease before each call, live controls (pause, cancel a task, retry, reassign, add instructions), duplicate-task rejection, routing history in the score, a partial result instead of nothing when a task fails |
| `TaskGraph` | Validation, blocking of dependents | Unchanged; the scheduler keeps using it |
| `Coordinator.ExecuteAsync` | The one dispatch for all agents | Unchanged; every subtask goes through it |
| `WorkerSandbox` + `LocalWorker` | The only path that writes files, inside an AgentDeck worktree | Each implementation task gets its own worktree. Cloud agents stay read-only and return whole-file edits that the sandbox applies, so the sandbox rules (no build files, confined paths, write cap) still hold |
| `GitWorkspace` | Worktrees, commits, review | Adds cherry-pick so finished task commits are integrated one at a time in a fresh worktree, then the project's validation command runs before the user reviews |
| `OllamaClient.AcquireInferenceSlotAsync` | One local generation at a time, file lock | Asks the resource governor first; the file lock stays for other processes |
| `ResourceGovernor` (new) | Nothing measured free VRAM on AMD | DXGI VRAM, RAM, CPU and GPU load; profiles Eco, Balanced, Performance, Unrestricted; queues work that does not fit |
| `ProjectMemory` (new) | Only DECISIONS.md (needs a folder) and the last messages of sibling sessions | Per-project decisions, instructions, findings, issues and artifacts in DeckStore, ranked by relevance and recency into every prompt in that project only |
| `RouteStats` / `RecordOutcome` | Per-run outcome history feeds `CapabilityRouter` | Each subtask records an outcome too, so routing learns from swarm work; rested executors are skipped |
| Mission Control (new tab) | `ObjectiveTasks` text block | Task list with state, agent, dependencies, timings, tokens, events, governor state, and the controls above |

## Ultron as planner

Ultron (OpenUltron on a local model) plans when it is on: the planning call goes to it first through the existing ranked
fallback, and `ParsePlan` validates the plan, so a weak plan falls back to the next provider instead of running.

## Execution modes (per project)

Automatic (default), Single agent, Swarm, Local only, Hybrid, Manual. Automatic only starts a swarm for requests with
several independent parts; everything else keeps the normal single-agent path.

## Limits and safety

- Budgets per run: calls, reported tokens, and cloud calls; the run stops at the limit and says so.
- Delegation depth stays bounded by `DelegationChain`; subtasks cannot spawn subtasks.
- Subtasks inherit the project's permission mode and LocalOnly flag; read-only roles get no write path.
- A local-only project never offers cloud providers to the scheduler.
- Remote compute nodes are used only through the existing paired-node grants; no files or secrets are sent to a node that
  is not paired, and node outputs are scrubbed like other tool results.

## Ideas taken from Ruflo (MIT, ruvnet)

Studied at commit 9c032d2. No code was copied. Native C# versions of: dependency-aware ready queue, duplicate-job
rejection, recency-weighted retrieval ranking, per-run budgets, and suspending executors that keep failing. Ruflo's
swarm topologies, consensus, neural routing and HNSW were left out: in its shipped CLI they record state but do not run work.

## Status (verified December 15, 2026)

Built: everything in the table above, plus `Orchestration.cs` (execution modes and the automatic swarm gate) and the
Mission Control tab (`MainWindow.MissionControl.cs`). Smoke suite: 995 PASS, 0 FAIL. Checks run with `--swarm`
(scheduler and orchestration), `--mission` (Mission Control on a real window), `--governor` and `--swarm-live`.

Browser and delegation checks, each in its own process because each opens the app's real window (they are not part of the
run without flags): `--assets` (release workflow, scripted page and mocked Nexus API), `--team` (who gets which task,
scripted models), `--recovery` (stalls, refusals, handing a task on, scripted models), `--providers` (what each model is
offered and what its calls do, stand-in models) and `--browser-live` (real WebView2 against a page on this PC). Real local
model: `--browser-model <name>` and `--arena-live <name>`. Those two print what happened and do not fail the run.

| Acceptance test | How it was shown |
|---|---|
| Simple request stays on one agent; complex one is decomposed | `Orchestration.Starts` checks; live run planned 3 parallel tasks |
| Local and cloud agents collaborate | Live: Codex planned, qwen3.5:4b and qwen9b-agent worked, and a different model reviewed |
| Failed agent is replaced, not retried | Live: a missing model was tried first (biased on purpose) and replaced automatically |
| Hardware saturation is blocked | Live governor on the RX 9070 XT: a 64 GB model refused before loading; a second local model held until the slot freed |
| Recovery after interruption | Live: the run stopped after 1 of 3 tasks, reopened from SQLite, and finished without redoing the finished task |
| Parallel code tasks do not overwrite each other | Temp git repo: two tasks land, the conflicting third is left out and rolled back, the user's checkout untouched |
| Project memory is isolated and recalled | Two projects; recall ranks the matching item; instructions survive trimming |
| Live controls | Cancel, retry, reassign, note, approve, pause and resume in the scheduler checks and from Mission Control |
| Budgets | Calls, tokens and cloud calls stop the run with the counts |
| Local only | A Local only project gets no cloud provider, its sessions included |
| Independent review | The author's own model never reviews its result |
| Mission Control shows real state | Read from the saved checkpoint and the live governor; checked on a real window |

Limits:
- Paired PCs join the swarm only through models that appear in the roster; no new remote scheduling was added.
- GPU temperature is not read (no vendor-neutral API without extra drivers).
- An interactive chat waits at most 30 seconds for the governor, then runs anyway so the user is never stuck.
- Ultron plans one run at a time (its worker is shared).
- Subscriptions and local models have no per-call price, so usage is counted in calls and tokens, not money.
