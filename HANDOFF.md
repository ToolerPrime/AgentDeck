# AgentDeck development handoff

## Tyler's Way (branch tylers-way)

### Watts, safer desktop control and team fixes (Dec 23, 2026)

Starts at `301bb99`. Details: `docs/watts.md`, `docs/project-memory.md`, `docs/project-teams.md`, and sections 6 and 7 of `docs/integration/tooling-scope-desktop.md`.

- **Desktop**: a press at a place only the finder pointed to needs one yes from the person, with a cropped picture. Saved approvals and automatic reviewers cannot give it. The finder's server is started for one look, checked to be ours, and stopped on every way out.
- **Graphics memory**: `ModelMemory` measures what each local model really takes (kept in `model-memory.json`) instead of guessing from the file size. When a model does not fit beside the reserve, the context is made smaller first, then some layers move to the processor. A model known by several names counts once in the queue.
- **Screen or browser**: `Surfaces`. Input that changes nothing on screen is not work done, and an action that was refused or failed is reported as not done, whatever the model says.
- **Teams**: an agent of the project can lead, advise or review. Local first with named subscriptions the lead may use, limits that can be extended, the tools that ran for every task, and a view of each agent's real instructions.
- **Watts on the desktop** (`WattsCompanion`): a see-through window with only the character. Click talks, double-click opens the dashboard (the old HUD, `JarvisPanel`), drag moves, wheel resizes. The old WebGL visualizer is deleted. Installs up to 0.7.503 had no character at all: the packer hid his large PNGs inside the exe. Loose files are now marked in the project, and `scripts/Test-Assets.ps1` stops a publish or install without them.
- **Watts** is the one assistant: Jarvis (voice and dashboard) and Ultron (engine and tools) merged behind one button and one settings page. Class names, setting names and saved data keep the old names. `MergeAssistants` carries the old switches over once.
- **Who leads a project**: with "Prefer Codex or Claude plans over local" on (Usage popup, off by default) Codex, then Claude, plans and gets tasks first and local models are the fallback. An agent on Auto whose plan runs out mid-run carries on with a local model.
- **Project memory**: decisions with reason, source and history, a checkpoint any provider can resume from, and recall from the project's own wiki notes.

Checks: `--finder`, `--surfaces`, `--watts` and `node tests/watts/hud_test.cjs` are new. `--first-half` and `--second-half` split the default run so both can go at once. `--watts-live <folder> [--codex-once]` shows the real floating window for a minute with the microphone off, saves a picture of each state and measures the cost.

Not checked: a real microphone with the word "Watts", hiding for a full screen game, more than one monitor, a real voice pack, and a real usage limit in the middle of a task.

### Shared desktop control (Dec 22, 2026)

Off until turned on in Settings, Computer and browser. Opensky's rules in AgentDeck's own computer use: `docs/integration/opensky-integration.md`.

- `--providers` and `--browser-live` failed before this because their scripted models never answered the first-use tool check, and finished window suites could crash at exit. Both are test fixes.
- Local Ollama models that fit the GPU load with `use_mmap` false; see "A real local model" in the desktop document for why.

### Phase II (Dec 17, 2026): project leadership, conversational control, attested runtime

What changed, why, results and what is not done: section 10 of `docs/tylers-way-architecture.md` and `docs/plans/phase-ii-ledger.md`. Built and checked in a Linux container only: the app and smoke project build with no warnings, and the pure-logic groups pass (`--leadership` 78, `--swarm` 29, `--orchestration` 67, `--attest` 60, `--runtime` 31, `--lifecycle` 47, `--arena` 26, `--build-info` 7, all with labelled fake providers). Nothing in Phase II has run on Windows or against a live model yet.

Verify on Windows, in this order (close the installed AgentDeck first; it holds port 47821):

1. `dotnet build src/AgentDeck/AgentDeck.csproj`
2. `dotnet run --project tests/AgentDeck.Smoke` (now includes the Phase II groups)
3. `dotnet run --project tests/AgentDeck.Smoke -- --routing`
4. `dotnet run --project tests/AgentDeck.Smoke -- --gguf "<model name>"`
5. `.\scripts\install.ps1 -CloseRunning` (backs up to `%LOCALAPPDATA%\AgentDeck\backups\<time>\`, run `RESTORE.ps1` there to roll back), then start AgentDeck and check the activity log's first line names the pushed commit.

Manual checks for Phase II:

- [ ] "Have Opus orchestrate this project and use subagents to break up the work." then a request with several parts: Mission Control shows Opus as lead, plan v1, at least two workers, an independent review.
- [ ] "Use Opus only for planning and final review" then a project request: Opus is called twice (plan review, final review).
- [ ] "Don't spend any more Claude usage" during a run: no further Claude calls; pending tasks move to other workers.
- [ ] "What model would be best for this?": a recommendation, nothing starts.
- [ ] Ultron on a GGUF model in a local-only chat with Ollama stopped.
- [ ] llama-server ends when AgentDeck is killed from Task Manager (Job Object).


Architecture, decisions and rollback: `docs/tylers-way-architecture.md`. Baseline is `origin/merge` at `f61a737`. **Verified on Windows (Dec 16, 2026, at `e6a5499`, RX 9070 XT PC):** `dotnet build` succeeded with no warnings; the default smoke suite passed (1,009 PASS, no failures); `--routing` passed, including the 8 new GGUF runtime checks; `--gguf` passed live on `GGUF · Qwen3.5-4B` (schema-constrained answer, streaming, token usage) through the warm llama.cpp server with no Ollama; `scripts/install.ps1` installed the build. Not yet checked by hand: the manual checklist below (GGUF tool task in a project, first-run tour with only the runtime, direct download card, read-only refusal). No benchmark has been run.

What was done (oldest first, on top of `f61a737`):

- `2d953a2` GGUF models in the MCP server, installer and docs; `--gguf` smoke flag (completes the port begun by `f5543d6`).
- `5f17468` Hermes and Ollama optional: first-run tour proceeds with any ready engine; `install.ps1` takes `-WithOllama` and `-WithHermes`.
- `57daf11` llama.cpp third-party notice.
- `1e65f35` Ultron loopback change, reverted later on this branch after review (it admitted cloud gateways).
- `48de44e` One warm managed `llama-server` (reuse, 10 minute idle stop, port-collision retry, `--jinja`).
- `761cf0e`, `7ebf5a2` GGUF models run tool tasks through llama.cpp tool calling.
- `3ecf3f0`, `ed68fca`, `d10e526` Routing scores count only verified outcomes for checkable tasks; cloud CLIs exempt.
- `0b9d4d9` Broker enforces the read-only floor, audit events, direct downloads go through `ApproveAsync`.
- Docs commit: `docs: document Tyler's Way architecture and migration`.

Verify on Windows first, in this order (close the installed AgentDeck before the smoke run; it holds port 47821):

1. `dotnet build src/AgentDeck/AgentDeck.csproj` (warnings are errors; expect to fix compile errors, since nothing was compiled).
2. `dotnet run --project tests/AgentDeck.Smoke`
3. `dotnet run --project tests/AgentDeck.Smoke -- --routing`
4. `dotnet run --project tests/AgentDeck.Smoke -- --gguf "<model name>"` for a live GGUF check (needs the llama.cpp runtime and a `.gguf`; the name is the discovered model name, and with no name it uses the first GGUF found).

Manual smoke checklist:

- [ ] Clean launch with Ollama and Hermes not installed or running.
- [ ] First-run tour proceeds with only the llama.cpp runtime.
- [ ] GGUF chat answers and streams.
- [ ] GGUF tool task inside a project (for example create a file) completes and is marked verified.
- [ ] Ultron in a local-only chat still refuses a non-Ollama loopback gateway (port 20128); Ultron on GGUF is not wired yet.
- [ ] A direct-link download shows an approval card in Ask mode.
- [ ] A read-only agent is refused a download and a non-read-only tool.
- [ ] Existing Ollama models still list and run.

Behaviour changes to expect: direct downloads now ask for approval; local models and adapters lose routing score for unverified completions of checkable tasks (Codex, Claude, Gemini and Grok are exempt); `install.ps1` no longer installs Ollama or Hermes by default.

Remaining work, in value order, with reasons it was deferred: see section 9 of `docs/tylers-way-architecture.md` (single routing authority, task state machine, one local tool loop, benchmark suite, Job Object for `llama-server`, VRAM-aware context and offload with Vulkan validation on the RX 9070 XT, Inno installer runtime, GGUF vision, size estimate for unnamed GGUF files).

## December 15, 2026: project orchestration (swarm, governor, Mission Control)

- Plan and status: `docs/plans/project-orchestration.md`. Ideas from Ruflo (MIT, ruvnet, commit 9c032d2) reimplemented natively; no code copied.
- `ObjectiveWorkflow` is now the swarm scheduler: per-provider slots, governor lease per call, live controls, dedup, budgets, partial results, routing history. Ultron plans when on.
- `ResourceGovernor` + `HardwareSampler`: DXGI/PDH sampling (AMD and NVIDIA), four profiles, FIFO admission; local Ollama calls go through it.
- `ProjectMemory`: per-project instructions, decisions, findings, issues and artifacts in DeckStore; agents add them with ```finding / ```issue blocks.
- Code tasks: each in its own worktree; cloud agents stay read-only and return edits the sandbox writes; commits are cherry-picked one at a time, validated, and offered for review with ff-only merge.
- Mission tab: run state, task graph, per-task controls, hardware, memory, execution mode and limits.
- Verified: 995 smoke checks; live run with Codex + local Qwen models, interrupted and resumed. Limits listed in the plan doc.

## December 15, 2026: sweep fixes on branch `merge`

- Branch `merge` = `ultron` plus main's back-out of Jev routing, code mode, the UAC fix and emoji (Neal moved those to trevor/main). Only conflict: the run session line; kept `Goal = ask` (question-card fix) without `CodeMode`.
- Updater: downloads the exact installer the release lists (github.com, this repo only), checks it against GitHub's SHA-256 asset digest, and runs it from a fresh temp folder; no digest or a mismatch means it is not run. A stolen release account still gets through: sign the installer to close that.
- Phone access: only the Tailscale login that turned it on (`remote-owner`, read from `tailscale status --json`); installs that had it on learn the owner at startup and refuse everyone until then.
- Visual previews load mermaid 11.17.2 and KaTeX 0.16.47 with SRI hashes. The HUD map follows the weather's city instead of a hard-coded San Antonio box.
- Not done: an auth proxy for rented GPU pods (needs a live RunPod/Vast rental to test). Supabase row-level security is not checked from here.

## December 15, 2026: security sweep before going public

- No secrets in any branch's history (all blobs, deleted files included). Saved keys are DPAPI-encrypted; every local server binds 127.0.0.1 and needs a key or the Tailscale check; tool file paths, zip installs and download names are confined.
- Fixed: the Jarvis/Ultron HUD took commands (`run:`, `lock`) from any page on top and let embedded frames navigate it. Messages now count only from `https://agentdeck.jarvis/`, the HUD cannot navigate away or open windows, and the map, World Monitor and Gods Eye frames are sandboxed without top navigation.
- Fixed: agent library files used a bare prefix test (`Library-old\x` passed) and no junction check.
- Open, by design or out of reach: the updater runs the latest release's installer without a signature check; rented GPU pods expose Ollama on RunPod's public proxy with no key; phone access accepts any Tailscale login on the tailnet, not only the owner; the Supabase publishable key relies on row-level security; visual previews load mermaid/KaTeX from jsDelivr by major version without SRI; the HUD map is centred on San Antonio.

## December 14, 2026: ComfyUI from chat, and a voice for Ultron

- `ComfyUi.cs`: "use ComfyUI to make ..." starts ComfyUI when needed (found by folder, or set in Settings, Devices and generation; closed with AgentDeck if AgentDeck started it), has a local model write the positive and negative prompts, and renders. The prompts, shape and seed stay under the picture.
- A short follow-up right after a ComfyUI picture ("make it night", "another one") changes or repeats that picture. `positive: ... negative: ...` in a message is used word for word; `/image` and the pencil under a picture open both prompts in the composer.
- Added graphs for FLUX.2 Klein 4B and Z-Image Turbo. Measured: at guidance 1 both ignore the negative prompt completely, and above 2 (Klein) or 1.5 (Z-Image) quality drops. Guidance is raised only when there is a negative prompt, and the writer also states an exclusion in the positive prompt, which is what these models follow.
- Ultron talks (Settings, Ultron, Voice; off by default): own wake word, red HUD, own voice made from a Kokoro voice (`UltronTone`). He shares Jarvis's mic, Whisper and HUD code. What is said to Ultron is led by Ultron, not Opus. An ElevenLabs voice would go in `SayAsync`'s `Render`, as 24 kHz PCM, for `name == "Ultron"`.
- Run live on the RX 9070 XT: start, write, render, change, repeat, typed prompts, stop mid-render, and a spoken request answered out loud. Not run live: Ultron on the Kokoro voice (the checks used the Windows voice, to avoid the 164 MB download), a real microphone, and SDXL (no checkpoint on this PC). Attached pictures are not sent to ComfyUI.

## December 14, 2026: images from Codex

- `image_generate` can use Codex's built-in image tool on the ChatGPT plan (`CodexClient.GenerateImageAsync`). It is used when no image provider is set up, when the message names Codex or ChatGPT, or when the agent passes model `codex`. Attached pictures go along as edits or references. Every agent with the tool gets it, Ultron included.
- Codex chat runs still pause when the account holds purchased credits. Image runs are allowed then only while every plan window is under 90% used, so credits are not spent. Chats set to local models only refuse images made off this PC.
- Ultron setup no longer picks a DeepSeek R1 or uncensored model by itself: they list tools but do not call them. Default is the user's own, then `qwen3.5:9b`.
- Merged main `9e8eca3`: image-only requests skip the chat model, and go to Codex when it is the image source.
- Question cards: an answer is now judged by the user's own request plus the answer. The model's question used to be analyzed too, so wording like "create ... file" demanded a project folder and no answer could be sent. A rejected answer now says why on the card.
- Run live: new image through Ultron, an edit of an existing picture through the Codex client, and the local-only refusal. Not run live: an attachment sent through the chat box.

## December 14, 2026: Ultron as the primary agent

- Branch `ultron`, not merged into main. OpenUltron at `f40261a` runs as a pinned Python worker (`Ultron/host.py`, `UltronClient.cs`) and takes everyday requests first on Smart routing, on a local model. Everything else routes as before. Off until set up in Settings, Ultron.
- Full smoke suite 856 PASS. Also run live with `qwen3.5:9b` on the RX 9070 XT. Not tested: mouse and keyboard control on a real app, a real Claude or Codex hand-off, the Inno Setup build.
- Comparison, safety changes, rollback and limits are in `docs/integration/ultron.md`.

## December 11, 2026: vault sign-in for every model

- Saved logins take an optional 2FA setup key; AgentDeck makes the codes (RFC 6238). `browser_sign_in` fills username, password or code into the Browser tab, only on the saved site, and only puts a password into a password box.
- `browser_ask_login`: when a page needs a login with nothing saved, or a texted code, the agent opens AgentDeck's secure form (its own window, never chat). The login is saved to the vault for that page's site and typed in; the agent is told only that it is done and continues. `browser_open` and `browser_read` replies flag sign-in pages so weaker models call it.
- Every workspace tool reply is scrubbed of saved passwords, 2FA keys and API keys. "My email" routes to a Gmail connector (Composio) and says so when none is on, instead of the agent's AgentMail inbox.
- Known gaps: in the person's own Chrome, the first login saved mid-task fills from the next task (the vault proxy starts only when logins exist), and a `{{vault:...password}}` placeholder can still be typed into any field on the saved site (the proxy cannot see the field type). The Browser tab path enforces password boxes.

## December 11, 2026: OpenJarvis integration

- Audited OpenJarvis at `5d8352a` (Apache-2.0) and ported four ideas into C#, no code copied: local OpenAI-compatible servers (LM Studio, Lemonade, llama-server; Settings, Local servers, off until listed), typed context errors, no cloud fallthrough, and a held-out gate for the learned routing policy with `/routing policy rollback`. Provenance in `THIRD_PARTY_NOTICES.md`.
- Also new: saved routing preferences ("Remember Codex is better at X"), MCP `delegate_task` and `list_agents` with depth, loop and local-only guards, local-only enforced on every path (Orchestrate, escalation, saved agents, Swarm, Hermes, other PCs, rented GPUs, child agents), a named model that cannot do the task says why instead of being swapped, and fallback models hear what the earlier one hit.
- Full smoke suite 670 PASS on the merged tree. Not tested: a real LM Studio or Lemonade server and the RX 9070 XT. Everything is in `docs/integration/` (start with its README); open items in `docs/integration/remaining-work.md`.
- `claude/icons-terminal-sync` is still not merged on purpose: see item 4 of `docs/HANDOFF-2026-12-10.md` (port pieces, skip CliSync and the lowercase terminal folder).

## December 7, 2026 orchestration maturity

- Scope was a verified baseline, competitor source audit, incremental orchestration and execution improvements, and evidence-backed acceptance testing. Work is on `codex/orchestration-maturity` under `artifacts/orchestration-maturity` from `9d78131`. The original checkout and its untracked handoff were preserved.
- `ObjectiveWorkflow.cs`, the WPF runtime/settings files, and `OllamaClient.cs` implement resumable text objectives, dependency-aware dispatch, provider fallback, and review. `ProjectFiles.cs`, `Execution.cs` and the MCP program protect reviewed paths, abort denied writes, and handle malformed input. Smoke fixtures and the eight deliverables are in `tests/` and `audit/`.
- Verified zero-warning builds, the live-enabled smoke suite, and the genuine stdio MCP check. Qwen planned and executed an isolated worktree edit using the same planning and worker adapters as the desktop. Cloud routing and review were simulated. The installed cloud providers were paused and Claude usage credits were unconfirmed. The configured QMD module was missing.
- Next milestone is a permission-bounded edit scheduler with per-task worktrees, verified artifacts and integration commits. See [Remaining issues](audit/REMAINING_ISSUES.md) and [Getting started](audit/GETTING_STARTED.md).


## December 1, 2026: shared skills for local workers

- Added `LocalSkills.cs`: automatic, bounded selection of up to three compact instruction-only skills from the fixed LocalAI library. Text-only Ollama, MCP delegation and worktree workers use it. The capability inventory includes the local library; execution logs and MCP footers report skill names.
- Installed 25 locally adapted, source-attributed skills in `LocalAI/skills`, `.codex-local/skills`, and `.claude-local/skills`. No provider account settings, plugins or connected tools were copied. The bounded skill-aware Python runner is `LocalAI/qwen-skills/run.py`; the original runner remains intact.
- Hashes cover actual file bytes before newline normalization. A live check caught and corrected a Windows line-ending mismatch; both C# and Python now have a regression fixture. The full smoke suite passed 75 checks, and the Python helper passed 12 checks.
- Qwen 9B with retrieved skills passed 12/12 fresh synthetic checks versus 11/12 without guidance. Both used constrained JSON output. This is a small behavior check, not a general ranking or weight-training result. The user chose to keep 9B and evaluate skills before weight training; no training stack or new 4B weights were installed.
- Added and scanned the requested public HF quantizations: Qwen 3.6 35B-A3B Q3_K_S, Qwen 3.8 27B IQ3_XXS, and Gemma 4 12B Q6_K. Each produced a valid requested tool call; no test filesystem action was executed. Gemma required an explicit thinking-off retry for the short arithmetic check; imported Gemma 4 family metadata now enables that control even without a thinking capability flag.
- Qwen's existing 9B weights also back `qwen9b-agent`, a tested 64K-context profile for isolated local agent launchers. A small preflight reported about 7.7 GB VRAM; that is not a bound for all workloads. Existing larger models and the main account configurations remain intact.

## December 1, 2026: workspace visual refinement

- Preserved all seven original palette resources. Refined project rows, shared controls, typography, composer spacing, execution hierarchy, and the empty conversation state. Existing project selection, routing, permissions and storage remain in their existing owners.
- Scoped the dark noneditable ComboBox template to the permission picker. Shared button and checkbox templates preserve the WPF control types. See `DESIGN.md` for the brief and constraints.
- Added isolated WPF checks to `tests/AgentDeck.Smoke/WorkspaceUiChecks.cs`; the complete smoke run passed 65 assertions. Release build completed without warnings. The mechanical design detector reported no findings on the changed XAML.
- Native inspection verified rendering and permission menu selection. Actual keyboard navigation and screen-reader/High Contrast testing were not fully established by that inspection; the smoke test verifies focusability, not complete assistive-technology behavior.
- Two locally reviewed design skills were installed separately: `dotnet-wpf-modern` and `dotnet-accessibility`. Corrections address WPF trimming, Binding, Dispatcher context, and framework-specific access keys. They do not add application dependencies.
- Local Qwen reviewer profiles were evaluated outside this repository. They use instructions and examples, not trained weights. The first scored 12/12 on a small structured suite but 7/8 on fresh validation; a second scored 8/10 on another set. Both remain experimental and no application model default was changed. Source review rejected unsupported model complaints about standard nonfocusable ComboBox chrome and a supposedly missing binding that was present in the supplied source.

## Delivered milestone

Windows x64 preview 0.1.1. Repository is `%USERPROFILE%\router\AgentDeck`. Desktop shortcut is `%USERPROFILE%\Desktop\AgentDeck.lnk`. The package is self-contained under `artifacts/desktop/0.1.1-self-contained`; provider tools remain separately installed. Source is on local `main`.

- `App.xaml`, `MainWindow*.cs`, and `Media.cs` implement the WPF workspace, setup, settings, attachment history, previews, skills, and project controls.
- `DeckStore.cs` uses Windows SQLite for settings, per-project histories, assignments, and run states. Interrupted runs are marked for review on the next launch.
- `CodexClient.cs`, `OllamaClient.cs`, `ClaudeClient.cs`, and `ProviderProcess.cs` implement restricted provider integrations.
- `Coordinator.cs` owns the rolling balancing and the bounded senior-to-local handoff. It uses recent assignment weights and provider availability rather than estimated subscription allowances.
- `CapabilityRegistry.cs` inventories installed skills, selected plugin and MCP locations, and agent definitions. It can load the text of explicitly selected portable skills. Native plugin, script, hook, and MCP execution remain future work.
- `ProjectFiles.cs` scopes explicit source attachments and creates separate Git worktrees. Worktree creation is opt-in. Checkout may use configured Git filters.
- `scripts/Install-Desktop.ps1` publishes the desktop build and writes the shortcut. `tests/AgentDeck.Smoke` covers storage, routing, project-file permissions, capability classification, Git isolation, and optional provider calls.

## Verified on this machine

- .NET 8 build and self-contained Windows x64 publish succeeded. The shortcut opened the app, and the final build restored first-run settings from SQLite.
- Live smoke runs returned a literal response from Codex 0.162.0 via a ChatGPT subscription and from Ollama `qwen3.5:9b`. Codex exposed real usage-window percentages and token counts.
- A subsequent live workflow completed a structured Codex handoff, followed a selected portable instruction skill on Ollama, and analyzed a generated PNG through Ollama vision. That live handoff preceded the final version's additional pre-turn subscription gate.
- The installed final build ran text and image prompts through Ollama and displayed both results in the unified conversation. The image preview displayed 96 × 96 dimensions. Closing and reopening from the desktop shortcut restored the conversation, attached image, token counts, and Claude pause setting.
- Registry smoke found 92 entries with a fixture project, including 24 provider-specific plugins. The General project UI displayed 90 entries. The tests confirmed a portable project skill loaded and an invalid skill was classified Unsupported.
- The permissions smoke rejected an outside-project path and a private project file. A disposable Git worktree accepted changes and displayed their diff while the main checkout retained its original contents.
- An initial handoff failed when Ollama finished without text. The adapter now disables optional thinking on models that advertise it and includes the provider completion reason in that failure message. The live rerun passed.
- Claude Code 2.1.319 reported an expired login. It remains paused. No Claude inference call was made. Routing to Claude was tested with a ready fixture, and live streaming still needs a new subscription login.

## November 14 increment: worker execution in worktrees

Branch `milestone-2-worker-execution`. Delivers the first complete coding path.

- `Execution.cs` adds `TaskGraph` (validated dependency DAG, max 8 tasks, failure and restart blocking), `WorkerSandbox` (list/read/write confined to an app-managed worktree, one approved validation command), and `LocalWorker` (Ollama tool-calling loop with step, call, validation, and context budgets).
- `Coordinator.PlanAsync` asks either senior for a structured task graph. Codex uses its native output schema; the Claude CLI adapter carries the schema in the prompt and unwraps the JSON. Both were verified live and are interchangeable. `ExecutePlanAsync` runs tasks in order, saves the plan after every transition under the `plans` state key, and blocks remaining tasks after a failure.
- The desktop composer has "Let local workers edit files in a new Git worktree". It requires a project at a Git root, a local model with the `tools` capability, and an approval dialog. Project tools has a per-project validation command that also needs approval. After the run, a review card shows task status, validation output, and the diff, with Keep (commits only the files workers wrote, hooks disabled) or Discard.
- An independent reviewer audited the sandbox. Fixed findings: 8.3 short names (`GIT~1`), trailing dots and spaces, build-definition writes (`*.csproj`, `Directory.Build.*`, `package.json`, `conftest.py`, and similar) that validation would execute, unmanaged roots, ancestor-repo Git operations, `add --all`, validation timeouts, interrupted-task dependents, partial reads followed by whole-file writes, and tool-call floods.

Verified: smoke suite (new sandbox, queue, commit/discard tests), `--execute` live Ollama worker wrote a real file in a worktree and was denied `../escaped.txt`, `--claude` live Claude subscription call, `--plan-codex` and `--plan-claude` task graphs, and the Release build launches with the new option. Not verified: a full desktop click-through of a worktree run (UI automation access was unavailable), and the review card after restart (cards are not restored; use Project tools to open the worktree).

Open risks: validation commands run with the user's token and network access. Workers cannot write build definitions, but source files they write are compiled and test code can execute. A restricted token or job object sandbox is the next hardening step. Validation output is buffered before trimming.

Next milestone (3):

- Started November 14: `src/AgentDeck.Mcp` (stdio JSON-RPC, `delegate_local` and `list_local_models`, read-only annotations so Codex runs it without an approval prompt) is published to `artifacts/mcp` and registered at user scope in both Claude Code and Codex. Verified: `tests/mcp_smoke.py`, plus live `claude -p` and `codex exec` sessions that each called `delegate_local` and got MINT back from qwen3.5:9b. Not yet: worktree runs over MCP, usage records in the AgentDeck database (the desktop app overwrites that key from memory, so concurrent writes need a table first), and an app-level kill switch. Original plan: AgentDeck as an MCP server so Claude Code and Codex can call the router from any project. This is the product's original goal: a senior agent working elsewhere hands a simple job to a local model instead of spending its own usage. Register it identically for both CLIs and expose the same tools to each (idea borrowed from ReevesAgents' opt-in agent-control MCP server; that project itself needs tmux and has no local-model routing, so it is not a dependency).
- Bounded concurrency with file ownership or locks, cancellation, and restart resume for persisted plans.
- Done November 14: a failed worker task retries once with the error, then `Coordinator.ReviseAsync` asks whichever senior the balanced router picks at that moment (`MainWindow.PickSenior`) to rewrite it for one more attempt. Live-verified with both Codex and Claude; the offline smoke covers retry-then-block when no senior is available. Still open: escalating a task to the senior to perform itself, and retry budgets in settings.
- Practical daily interface (owner priority, from the November 14 orchestrator evaluation): AgentDeck should feel like working in the Claude app, not a terminal orchestrator. Next UI steps: per-message streaming that reads like chat, inline plan and diff cards that survive restart, a session list per project, and keyboard-first composing. Agent Orchestrator's native ConPTY runtime is a reference if an embedded terminal pane is added later.
- More models: The owner is open to adding providers beyond Codex, Claude Code, and Ollama. Add each behind the same adapter contract and capability checks, keep paid API providers off unless approved, and keep GPT and Claude as the balanced senior pair; new models join as workers or optional seniors through explicit settings.
- Report-back for MCP delegations (CrewCode idea). Done November 14 for usage: the MCP server appends each successful `delegate_local` to a new append-only `journal` table (safe while the desktop app holds `state` in memory), and the monitor shows "Claude/Codex → Ollama via MCP" jobs and tokens for seven days. Live-verified one journal row. Still open: showing each delegation in the matching project conversation.

## November 14 increment: permission modes

The composer's Mode selector replaces the worktree checkbox and is saved in settings (`PermissionMode`, default Ask). Ask answers without edits (the delegate checkbox still works). Plan has the routed senior (Claude or Codex, by the balanced router) plan against `git ls-files` and posts a plan card with "Build this plan in a worktree", which reuses the approved tasks without replanning. Build is the worktree run with its approval prompt and review card. Full skips the prompt and commits to the worktree branch only when every task finished and the project's validation command passed; otherwise it falls back to the review card. No mode touches the main checkout. Idea borrowed from CrewCode's ask/plan/build/full modes. Verified: build, smoke suite, and UI Automation found the Mode control in the Release build. Not verified: a full click-through of each mode.

The MCP `delegate_local` description now states a minimum job size, because one `codex exec` delegation cost about 19k tokens of overhead. Republish with `scripts/Publish-Mcp.ps1`, which moves locked files aside so open Claude Code or Codex sessions do not block the update. Sessions pick up the new copy when they restart.

## Remaining work

The next slice should implement a persisted dependency queue and bounded worker tools, with an explicit review step for file writes into app-managed worktrees. Add approved test commands, checkpoints, artifact review, and escalation policies around that path. Runs currently execute one at a time, the handoff contains one worker assignment, and complex acceptance criteria need review.

Then add provider-verified native capability loading, automatic skill ranking and routing, a portable MCP adapter, and practical model benchmarks and roles. Native plugins and MCP servers are inventory entries in this preview. Per-project dependency staging, build workflows, and asset tools are still open. Sprite grids and image generation or editing integrations are also open.

Verify Claude's live authentication and stream shape after sign-in. Verify modern provider quota behavior before enabling unattended calls. The app uses a portable context assembled from a short recent conversation instead of persistent native provider threads.
