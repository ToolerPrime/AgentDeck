# Tyler's Way: architecture, decisions and migration

Status: **built and smoke-tested on Windows** (Dec 16, 2026, at `e6a5499`): clean build, full smoke suite, `--routing` and a live `--gguf` run on Qwen3.5-4B all passed. The manual checklist in `HANDOFF.md` and any benchmarking are still open; behaviours not covered by those checks are implemented in code but not yet exercised by hand.

## 1. Baseline and why

- Baseline: `origin/merge` at `f61a737` (Dec 15, 2026).
- It contains `origin/main` and `origin/ultron` and is the latest integration branch with Ultron, Hermes, adaptive and capability routing, and ComfyUI image generation. `origin/main` is 25 commits behind it; no other remote branch has commits that `merge` lacks, except `claude/icons-terminal-sync`.
- `claude/icons-terminal-sync` (the no-Ollama GGUF work, `f21cc72` and `5ca5dae`) is 295 commits behind `merge`. Its GGUF core was already ported to `merge` by `f5543d6` (`LocalInference.cs`, `Install-LocalRuntime.ps1`). The remaining pieces (MCP server, installer, `--gguf` smoke flag, README) landed on this branch in `2d953a2`. Browser MCP and GitHub PAT work from that branch were not ported (out of scope).
- Vesper does not exist anywhere in the repository history. Nothing was added, registered or faked for it.
- There is no `CLAUDE.md` or `AGENTS.md` at the repo root. Repo rules come from `docs/HANDOFF-2026-12-10.md` and `HANDOFF.md`: warnings are errors, no em dashes, commits end with a `Co-Authored-By:` line.

## 2. Ownership as implemented, versus the brief

The brief's picture is: AgentDeck core owns policy; adapters execute inside it; providers only do inference; a shared broker guards tools. In the code today:

```text
Desktop UI (MainWindow.*) / MCP ingress (AgentDeck.Mcp) / voice, phone, routines
                              |
        AgentDeck core: Coordinator, CapabilityRouter, RouteStats,
        Approvals (ApproveAsync), ObjectiveWorkflow, ResourceGovernor
                              |
        +---------------------+----------------------+
        |                                            |
  Agent adapters                               Model providers
  Ultron (OpenUltron host.py)                  LocalInference (dispatch)
  Hermes (bridge.py, opt-in)                     GGUF via managed llama-server
  Codex / Claude Code / Gemini / Grok CLIs       LocalServers (OpenAI-compatible)
        |                                          Ollama (OllamaClient)
        +---------------------+----------------------+
                              |
        WorkspaceSession.CallAsync  (the tool broker)
        allow-list | read-only floor | audit event | per-tool approval
                              |
        Files | shell | browser | desktop | image generation | MCP tools
```

| Component | Brief | As implemented |
|---|---|---|
| AgentDeck core | Canonical lifecycle, selection, policy | Policy and approvals are central (`ApproveAsync`, broker). Selection is not yet one path: see section 9. Lifecycle states are still per-feature strings. |
| Routing | One authority | Not done. Three scorers remain (`Coordinator.Route`, `CapabilityRouter.SelectEligible`, `ObjectiveWorkflow.Score`) plus MCP's `McpAgents.Resolve`. Deferred deliberately. |
| Ultron | Preferred local executor | Kept as the preferred local executor. Model, endpoint and key come from AgentDeck settings; its native tools are gated through `host.py` asks that reach `ApproveAsync`. Still counts only Ollama's port 11434 as "on this PC": a loopback change was tried and reverted because it also admitted cloud-forwarding gateways (OmniRoute), and Ultron cannot point at the managed llama-server anyway (its port is random per start). Running Ultron on a GGUF model is remaining work. |
| Hermes | Optional adapter | Already off by default at runtime (`HermesOptions.On = false`). Now also optional at first run and in the installer. Code, settings and stored profiles untouched. |
| Ollama | Optional provider, never required | Unchanged for existing users. Launch, GGUF chat and GGUF tool tasks do not need it. |
| llama.cpp | Managed first backend | Pinned build, hash-verified, one warm `llama-server` managed by `LocalInference`. |
| Codex, Claude Code | Keep as first-class | Unchanged. Exempt from the verified-only scoring rule (section 4). |
| MCP | Shared interface with broker policy | Outbound tools (`DeckTools`) already pass through the broker. Inbound `AgentDeck.Mcp` now discovers and runs models through `LocalInference`, so it sees GGUF and local servers, not only Ollama. |
| Mesh, image generation | Preserve | Not touched. |

Contracts that now hold in code:

- Model providers expose inference only. `LocalInference` picks GGUF, local server or Ollama per model; it does not choose which model to use.
- Every tool call from any adapter reaches `WorkspaceSession.CallAsync`. That method enforces the allow-list, the read-only floor and writes an audit event. Per-tool approval prompts are unchanged and sit above it.

## 3. Dependency decisions

| Dependency | Decision |
|---|---|
| Ollama | Optional. Not needed to launch, to run the first-run tour, or to use GGUF. `scripts/install.ps1` installs it only with `-WithOllama`. Existing Ollama settings and discovery are unchanged. |
| llama.cpp | Managed and pinned: release `b13097`, Vulkan x64 Windows build, SHA-256 checked by `scripts/Install-LocalRuntime.ps1`. Upstream binary is used as is, not forked. Notice added to `THIRD_PARTY_NOTICES.md`. `Install-Desktop.ps1` now also calls the runtime installer. |
| Hermes | Optional. Installed only with `-WithHermes`, which prints a warning because upstream's script is fetched and run unpinned. The in-app managed Hermes installer (pinned revision) is unchanged. First-run tour no longer requires it. |
| Ultron | Preferred local executor. No change to its install or host. |
| Codex, Claude Code | Unchanged. Sign in and update separately. |

Not done: the Inno Setup installer (`installer/AgentDeck.iss`) does not provision the llama.cpp runtime. An installer-based install has no GGUF runtime until `Install-LocalRuntime.ps1` is run.

## 4. Routing and verification rationale

The routing code on the baseline already filters by capability (images, tools, context, privacy, GPU fit) and scores with recorded outcomes. The change here is narrow and is about what counts as evidence.

- **Problem.** `RouteStats` counted any completed run as a success. For a task that is supposed to change something, a model can say it finished without calling a tool. That inflated the score of models that bluff.
- **Rule.** `RouteStats.Succeeded` counts a completion only if it was verified, or the task kind cannot be checked (plain text answers), or the executor is a cloud CLI. Unverified completions of checkable kinds (`download`, `apps`, `browser`, `terminal`, `files`, `tools`) are neither a success nor a blamed failure. `RouteStats.Unverified` reports them separately.
- **Cloud CLI exemption.** Codex, Claude, Gemini and Grok often use their own built-in shell, file and browser tools, which AgentDeck cannot observe. A missing AgentDeck tool call is not evidence against them, so the rule applies to local models and adapters that use AgentDeck's tools. This was a second fix (`ed68fca`) after the first commit applied the rule to everyone.
- **Mutating tasks.** `WorkspaceSession.ChangesState` marks task kinds meant to change state. For those, verification needs a successful non-read-only call (`SuccessfulActions`). Reading a file no longer proves an edit happened.
- **Downloads.** The deterministic direct-download route (no model) now calls `ApproveAsync`. Previously it ran with no approval card.
- **Format.** The route-outcome record and its journal storage are unchanged; only how outcomes are interpreted changed. Old history is read the same way.

What this is not: it is not the unified task state machine or the single routing path the brief asks for (section 9).

## 5. Native runtime setup (GGUF without Ollama)

1. Install the runtime: `scripts/install.ps1` (without `-SkipEngines`), `scripts/Install-Desktop.ps1`, or `scripts/Install-LocalRuntime.ps1` directly. It downloads the pinned llama.cpp release and verifies its SHA-256 before use. Runtime path: `%LOCALAPPDATA%\AgentDeck\runtime\llama.cpp-b13097\llama-server.exe`.
2. Put a `.gguf` file in `%LOCALAPPDATA%\AgentDeck\models`, or add another folder (stored as `model-folders`). Files named `mmproj*` are ignored. Models appear as `GGUF · <name>` only when the runtime exists, so a missing runtime shows no GGUF models instead of a broken service.
3. Use the model like any other local model (chat, delegation, MCP `delegate_local`, routing).

How the server is run (`LocalInference.cs`):

- **One warm server.** It is reused while model file, context size and arguments are unchanged. A change restarts it. It stops after 10 idle minutes (`IdleTimeout`), on app exit, and when another runtime takes the GPU through the shared inference slot (GGUF now registers as its own runtime, not as "ollama").
- **Context.** 16,384 tokens (`ManagedContext`). The value is fixed, not sized from VRAM.
- **Arguments.** `--parallel 1 --no-webui --no-slots --reasoning-budget 0 --jinja`, plus host, port, model and context. `--jinja` lets llama-server apply the model's chat template, which is what makes tool calling work.
- **Binding and auth.** `127.0.0.1` on a free port, with a random per-start bearer key passed in `LLAMA_API_KEY`. Other `LLAMA_*` environment variables are removed from the child.
- **Port collisions.** A start that exits early is retried a bounded number of times (`ShouldRetryStart`) on a new port.
- **Tool tasks.** GGUF models now advertise the `tools` capability (not vision). `LocalInference.ToolChatAsync` offers one tool-calling step in the shape `LocalWorkspace` already reads, and `LocalInference.ChatFor(model)` chooses the chat step per model for the workspace and browser loops. The router's tool-size floor needs a parameter count, which is parsed from an `NB` token in the file name; names without one report no size.

## 6. Security boundaries

- **Broker read-only floor.** `WorkspaceSession.CallAsync` refuses any tool that `DeckTools.AllowedWhenReadOnly` does not list when the agent is in read-only approval mode. It checks on every call, so it holds whichever adapter called (cloud CLI via the tool pipe, Ultron, Hermes, local loop) and a mode change applies at once.
- **Audit events.** Every call that reaches the broker is recorded by `ToolAudit` as tool name, allowed or denied, ok or error, and duration in milliseconds. Arguments and results are never recorded, because they can hold secrets or file contents. An unwritable audit sink cannot fail a tool call.
- **Per-tool approvals unchanged.** `ApproveAsync` still asks, honours "always allow" rules and auto review, and fails closed for read-only agents. It gained an optional agent override so the direct-download route can use it.
- **Loopback and key.** Managed llama-server listens on loopback only and requires a bearer key. Nothing is exposed to the LAN.
- **Pinned hash.** The llama.cpp archive is checked against a SHA-256 in `Install-LocalRuntime.ps1`. Model files carry no hashes (no model download path was added).
- **Hermes script.** The installer path that runs Hermes's unpinned remote script is now opt-in (`-WithHermes`) and warns first.
- **Ultron locality unchanged.** Only Ollama on 127.0.0.1:11434 counts as on this PC for Ultron, so a loopback gateway that forwards to the cloud is still refused in local-only chats.
- **Unchanged and still open.** Ultron's host is not a sandbox and runs with the user's rights (ADR 0004). Web pages, downloads and tool output are still filtered by existing screening, not by a new mechanism here.

## 7. Known behaviour changes

1. Direct-link downloads go through `ApproveAsync`. In Ask mode they show an approval card; read-only agents are refused.
2. Unverified completions of checkable task kinds no longer earn routing score for local models and adapters. Cloud CLIs are exempt.
3. (Reverted) Ultron's on-this-PC rule is unchanged from the baseline.
4. `install.ps1` installs Ollama and Hermes only with `-WithOllama` and `-WithHermes`.
5. The first-run tour can proceed when any engine is ready (built-in llama.cpp runtime, Ollama, Codex, Claude Code, Gemini, Grok or Hermes).
6. The MCP server lists and runs GGUF and local-server models, not only Ollama models.

## 8. Migration and rollback

- Existing Ollama configuration, model discovery and aliases are untouched. Hermes and Ultron settings, stored Hermes profiles and `DeckStore` keys are untouched. No schema or key was added or renamed.
- Route-outcome history keeps its format. After this change, old unverified entries for checkable kinds simply stop counting as successes, so a local model's score may drop on first use until it earns verified outcomes. This is intended.
- Installer: re-running `install.ps1` no longer installs Ollama or Hermes unless asked. It never uninstalls them. Anyone who relied on the old default must pass the flags.
- Rollback: check out `origin/merge` (`f61a737`). No data conversion is needed in either direction. The first-run tour on that baseline requires Hermes again.

## 9. Known limitations and remaining work

Everything here was deferred on purpose, because no compiler was available and most of it touches `SubmitPromptAsync` (about 580 lines, in the most-changed file). Ordered by value:

1. **One routing authority.** Merge `Coordinator.Route`, `CapabilityRouter.SelectEligible`, `ObjectiveWorkflow.Score` and `McpAgents.Resolve` into one eligibility-then-rank decision with a single explanation type. This also removes the hard-coded `qwen3.5:9b` defaults.
2. **Unified task state machine.** Add queued, awaiting-approval and verifying states. Today states are per-feature strings and approval waits are UI cards only.
3. **One local tool loop.** `LocalWorkspace`, `LocalWorker` and `LocalBrowser` still duplicate message and tool-call handling.
4. **Benchmark suite.** Only the existing download fixture checks and new logic checks exist. No benchmark has been run, and no performance figure should be quoted.
5. **Windows Job Object** so `llama-server` cannot outlive a crashed AgentDeck (today it is stopped on idle and on normal exit only).
6. **VRAM-aware context and offload (`-ngl`) selection**, and validation of the Vulkan build on the RX 9070 XT. Neither was done; the 16K context is a fixed guess.
7. **Inno installer provisioning** of the llama.cpp runtime.
8. **GGUF vision** (`mmproj`). GGUF models are text and tools only.
9. **Parameter-size estimate** for GGUF files whose names lack an `NB` token (such a model has no size, so the tool-size floor cannot judge it).
10. **Still Ollama-shaped:** compute sharing (`ComputeHost`, rented GPU pods), mesh jobs (`TeamWorkers`), the hardware sampler, and some UI strings ("Pause Ollama", "Delegate to Ollama") are not generalised.
11. **Hermes data migration** (persistent memory export) is untouched; it is only needed if Hermes is ever removed.

## 10. Phase II: project leadership, conversational control, attested runtime (Dec 17, 2026)

Brief: "AgentDeck: Tyler's Way, Phase II". Ledger with milestones and results: `docs/plans/phase-ii-ledger.md`. Built and checked in a Linux container (see the ledger for what could and could not run there); not yet run on Windows.

### Leadership in projects

- **Roles and modes** (`Leadership.cs`): lead, workers, advisor and verifier; Automatic, Lead-directed and Advisor modes; local policy Any, Prefer (local until a local attempt fails) or Strict (local only); scope task, project or standing. A project's policy is saved under `project-lead:{family}`; a standing preference under `leadership-standing`, only after the user confirms it.
- **Scheduler** (`ObjectiveWorkflow.cs`): Lead-directed pins planning and synthesis to the lead and penalizes it on routine work so workers take the bulk. Advisor mode calls the advisor at plan review and final review only (default 2 calls, never more than 4, skipped for trivial plans, never about its own plan, one plan revision on advice). A named reviewer reviews; if it fails the run ends as "Needs independent review" instead of quietly using another model. A named lead that cannot plan fails the run with the reason. A lead or advisor may re-route a task that failed for good, at most twice per run, only to an eligible worker. Plan versions are events (`Plan v1`, `Plan v2`). Leadership controls (`lead`, `advisor`, `reviewer`, `stop`, `allow`, `auto`) apply at the next checkpoint; finished and running tasks are kept, pending pins to a stopped family are released. No lease is held while a lead waits for workers.
- **One routing authority for project work** (`RoutingAuthority.cs`): hard eligibility first (pin, exclusions, stopped families, local policy, cloud budget, history that rules a provider out), then ranking (evidence score, the user's named workers, the planner's proposed worker, the premium-lead penalty), with a typed `RouteDecision` that lists every rejected candidate and why. A planner's proposal or Ultron's recommendation is advisory: `Advise` and the scheduler drop any id the authority did not already find eligible. Every scheduler call records the decision that chose it, naming the provider that actually ran.
- **Desktop wiring** (`MainWindow.Leadership.cs`): the catalog of nameable models is built from what is installed and signed in (Claude models from `ModelCatalog.Claude`, Codex, local models, Ultron, Gemini and Grok when installed), with status from the same checks as `/delegate`. Named Claude models join a run as exactly those models (the step sets the Claude harness model per call). A named lead, advisor or reviewer that cannot take part refuses the run with the reason and alternatives (`Leadership.MapRun`).

### Conversational control

`OrchestrationIntent.Parse` (user-typed messages only; tool, web, file, voice, remote and worker origins return nothing) turns a message into an `OrchestrationDirective`, and `Leadership.Apply` turns that into the next policy, with blockers and alternatives and no silent substitution. Supported, with what happens:

| You type | Result |
|---|---|
| Have Opus orchestrate this project and use subagents to break up the work. | Opus 5.5 leads (Lead-directed); the project's execution becomes Swarm. Opus unavailable: the reason and eligible alternatives, the lead stays unset. |
| I've got plenty of Claude usage left, let Opus lead and have Sonnet and Qwen handle the boring stuff. | Opus leads; Sonnet and the Qwen model are preferred workers; "plenty of usage" is saved as a preference, not a measured quota. |
| Ultron, pick the best AI for each part of this project and keep it local unless you get stuck. | Automatic; local preferred, cloud only after a local attempt fails (not strict local only). |
| Use Codex to review what Claude wrote. | Nothing running: Codex reviews the last answer, read-only, through `/review`. A project running: Codex becomes its reviewer. |
| Switch the lead to Opus, keep the current work going. | Lead switch at the next checkpoint; finished tasks kept; a paused or interrupted run resumes. |
| Don't spend any more Claude usage; finish with local models. | Claude stopped for the project (and for a running project at its next step); Claude leads and workers are dropped and you are told which. |
| Use Opus only for planning and final review; let the cheaper agents do the work. | Advisor mode with Opus as advisor (2 calls by default); Opus does not lead. |
| What model would be best for this? | A recommendation from the catalog under the current policy. Nothing starts. |

Typed while a project runs, these apply at the run's next step (they no longer wait in the message queue). A model never holds two of lead, advisor and reviewer at once: the newer role wins and you are told. Revert with "go back to automatic" (keeps spending stops; allow a stopped provider again from Mission Control) or the Mission Control "Back to automatic" button. Mission Control's Leadership section shows the policy and the latest run's lead, advisor calls, reviewer, stops and plan version, with lead switch and stop or allow per provider family.

### Runtime, verification and provenance

- **Attested managed runtime** (`RuntimeAttestation.cs`): a `llama-server` that AgentDeck started is recorded by process id, start time, pinned executable path inside the runtime folder, port, key fingerprint and actual context size. Only that record counts as local inference; an unknown loopback server stays `UnknownLoopback` (the reverted blanket loopback rule is not back). Ultron can run local-only on a GGUF model through the attested server; the endpoint and key reach `Ultron/host.py` through environment variables that it removes on start. An Ultron run on the managed server holds the same local inference slot as a GGUF chat, so Ollama and other GGUF models wait instead of restarting or displacing the server; while Ultron waits for an approval or a tool it gives the slot back but keeps its lease, and a model switch, runtime switch or GPU release then waits up to 30 seconds and refuses (behaviour change). Ultron's context budget is capped to the server's real context.
- **Runtime planning** (`GgufMetadata.cs`, `RuntimePlanner.cs`, `ProcessJob.cs`): context, GPU layers, batch and KV cache type from the GGUF header and free memory (Windows measurement only), one smaller retry after an out-of-memory start, and a Windows Job Object with kill-on-close so `llama-server` cannot outlive AgentDeck. Flags were checked against llama.cpp b13097 source; not yet run on the RX 9070 XT.
- **Lifecycle and Flight Recorder** (`TaskLifecycle.cs`, `FlightRecorder.cs`): 12 task states with legal transitions, postcondition checks (file exists, contains, hash, download matches, command succeeded, changed files) and a per-run JSONL timeline with redaction and retention. The desktop records routing decisions, plan versions, policy and lead changes, cost and outcome (never prompts or results) under `%LOCALAPPDATA%\AgentDeck\flight`. The task state machine and verifier are not yet wired into chat or project runs.
- **Build stamp and install provenance** (`BuildInfo.cs`, `scripts/install.ps1`): the commit, dirty flag and build time are compiled in and logged at startup ("AgentDeck v... · <commit> · built ... started" in the activity log). `install.ps1` refuses a dirty tree unless `-AllowDirty`, closes a running AgentDeck only with `-CloseRunning`, backs up the program and data folders to `%LOCALAPPDATA%\AgentDeck\backups\<time>\` with a `RESTORE.ps1` (models, runtimes, worktrees, caches and files over 200 MB are skipped and listed in `SKIPPED.txt`; the newest 5 backups are kept), checks the installed file's commit, and prints the rollback command if any step after the backup fails. The scripts have not been executed yet.
- **Arena** (`Arena.cs`): 14 versioned deterministic fixtures, repeat trials, Wilson intervals, a calibration gate and results with provenance. Only labelled mock models have run; no benchmark numbers exist.

### Not done in Phase II (reasons)

1. **Routing authority outside projects.** `Coordinator.Route`, `CapabilityRouter.SelectEligible` and `McpAgents.Resolve` still decide chat, delegation and MCP routing. Moving them means rewriting `SubmitPromptAsync` and MCP paths that cannot be exercised without Windows.
2. **Typed orchestration actions over MCP** (inspect catalog, propose plan, delegate, request advice or review). Not started.
3. **Task state machine and verifier in live runs.** Library and checks only.
4. **Live checks**: Opus-led project, two real workers, Ultron GGUF tool task with Ollama stopped, AMD backend metrics, installer scenarios. Need the Windows PC.
5. **P2** (shared memory and skills recovery, provider SDK, background service): not started.

## 11. Agents talking to each other

`ask_agent` (MCP server and AgentDeck's own tools) is a consult: one question, one answer, and the task stays with the caller. It takes the same checks as `delegate_task` (depth, loop, local-only, paused providers, Claude credits gate) and, inside AgentDeck, the same runner and per-run limits as `agent_start`. The asked agent is read only; inside AgentDeck it also has no tools. Question and context are capped at 4,000 characters each, the answer at 4,000, and the answer is marked as data.

`post_message` and `read_messages` are the inbox of one team run, kept in the store under `objective-mail:<run id>` and sealed like the run's other state. Text is capped at 1,000 characters, 5 posts a task, 100 messages a run, 10 returned per read. Members get the tools on tasks where their model can call them (Codex and Claude, or any tool task), in teams of two or more. Code tasks, planning, review and synthesis calls do not. Read-only agents can read and cannot post.

Not done: an AgentDeck chat does not know which CLI is answering it, so there the self check for `ask_agent` relies on the optional `caller` argument.

## 12. Email campaigns

`email_campaign`, `email_campaign_status` and `email_suppress` (`EmailCampaign.cs`, `MainWindow.Campaigns.cs`) send one message per recipient of a CSV list from the person's Gmail (their own Composio key, `GMAIL_SEND_EMAIL`) or the AgentMail inbox. They are offered to email tasks in chats with a connected account, never to background runs or helper agents.

- One approval card per campaign, answered only by the person at this PC. No saved rule, reviewer, bypass or phone can answer it. Subject and body can be edited on it.
- The approved words and recipients are copied into DeckStore. A recipient is passed over before the send call is made, so a crash or stop never sends anyone twice; an email cut off that way is counted as unconfirmed.
- 5 to 10 seconds between emails, 400 a day by default per account (Gmail at most 450), counted over a rolling 24 hours across campaigns. Single emails are not counted.
- A sign-in or quota error, or three failures in a row, pauses the campaign. A paused one goes on only when asked. One waiting on the daily limit, or interrupted by closing AgentDeck, goes on by itself from the routine clock while the app is open.
- Every email ends with an unsubscribe line. AgentMail also gets a `List-Unsubscribe` header; Composio's Gmail send has no custom headers. Replies are not read automatically: the agent reads them with the mail tools and adds senders with `email_suppress`, and the person can edit the list under Settings, Email and phone.
- Not checked against live Gmail or AgentMail accounts.
