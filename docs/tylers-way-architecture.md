# Tyler's Way: architecture, decisions and migration

Status: **written from source reading only.** Nothing on this branch has been compiled (NuGet was blocked in the cloud environment where it was written), no smoke test has been run, and nothing has been benchmarked or tried on real hardware. Treat every behaviour below as "implemented in code, unverified" until the checks in `HANDOFF.md` pass on Windows.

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
