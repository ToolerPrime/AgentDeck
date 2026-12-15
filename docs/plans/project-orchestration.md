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
