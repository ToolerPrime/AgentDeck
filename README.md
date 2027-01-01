# AgentDeck

<p>
  <a href="https://github.com/nealcaffery2/AgentDeck/releases/latest/download/AgentDeck-Setup.exe"><img alt="Download for Windows" src="https://img.shields.io/badge/Download%20for%20Windows-Installer-0078D4?style=for-the-badge&logo=windows&logoColor=white"></a>
  <a href="https://agentdeck-preview.pages.dev"><img alt="Website" src="https://img.shields.io/badge/Website-agentdeck--preview.pages.dev-F38020?style=for-the-badge&logo=cloudflare&logoColor=white"></a>
</p>

**Website:** https://agentdeck-preview.pages.dev

**Easy install:** click **Download for Windows** and run `AgentDeck-Setup.exe`. It installs for your Windows account (no admin), adds Start menu and desktop shortcuts, and opens AgentDeck when it finishes. Right-click either shortcut to pin it to the taskbar. If Windows SmartScreen says it protected your PC, click **More info**, then **Run anyway**. Run the installer again to update. Source installs (`scripts/install.ps1`) add only the pinned llama.cpp runtime; pass `-WithOllama` or `-WithHermes` (runs Hermes's unpinned remote installer) to add those. Install Codex, Claude Code, Ollama, and Git separately for the providers you want.

To build the installer from a checkout (needs the .NET 8 SDK and Inno Setup 6), run `./scripts/Build-Installer.ps1`.

## Smart routing, devices and routines

Preview 0.7 combines Tyler's browser tabs, folder sync and mesh handoff with [isolated Hermes execution and native agent email/phone connections](docs/HERMES_AND_COMMUNICATIONS.md). Connectors includes managed Hermes installation, a real read-only model/tool check, and account verification, identity selection and approved communication tests.

Preview 0.6 adds [GitHub accounts and repository sync](docs/GITHUB_SYNC.md), Auto choices for agent thinkers/workers, conversational agent setup, Markdown import/drop, baseline skills, and cancellable Hugging Face downloads that select the installed model after checking Ollama's capabilities. [Model and agent setup notes](docs/MODELS_AND_AGENTS.md) describe fit estimates, researched model families and remaining runtime limitations.

The router works from the task's required capabilities, not a particular business niche. Research, writing, coding, file analysis, connected-app actions, generated images and routines share the same workspace. Mixed research/code requests retain both requirements. Full mode uses ordinary chat for requests that do not edit code, even when the chat has a project folder.

Eligible models must support the requested images, tools and context. Selection uses model size, loaded state and measured device latency as cost estimates; this is a heuristic, not a quality benchmark. Provider pauses, subscription limits, credits restrictions, manual assignments and Quality-first remain binding. Custom Ollama templates containing only `{{ .Prompt }}` are excluded from tool work even if their metadata advertises tools. An unexecuted local-model action claim is corrected once, then rejected. Automatic fallback is limited to attempts that have not executed any tool.

Email campaigns: `email_campaign` mails a CSV list from your connected Gmail or AgentMail inbox after one approval, `email_campaign_status` reports, stops or resumes it, and `email_suppress` adds an address to the do-not-email list.

**Overview → Routines** shows saved schedules across projects. Ask for a reminder or a later check in any chat ("remind me in two hours") and it runs one time, in that chat. Create a routine in chat or with **Add a routine**, choose Smart routing or a saved agent, and set an interval or local time, time zone and weekdays. Open a routine to edit it, pause/resume, run it now, stop it, open its chat or review its history. Each routine belongs to its original project and runs in a chat of its own there, in the background, so the open chat and its draft stay as they are. A background run cannot use the Browser tab, the mouse or the keyboard. It shows commands, downloads and messages as cards in its chat first, also when Bypass permissions is on, unless you chose Always allow for that action. No answer within 30 minutes means No (2 minutes for Watts or a local Hermes model, which holds the only model). AgentDeck must remain open; overdue schedules execute once, without replaying every missed interval. Native desktop control and a scheduler that runs after AgentDeck exits are not included in this preview.

Older routines without a stored project pause during upgrade. Edit the routine, choose its project, save, then enable it. AgentDeck does not infer ownership from the chat that happens to be open.

**Connectors → Phone access** opens AgentDeck on your phone over Tailscale: chats, messages, approvals, questions and Stop. The PC must be on with AgentDeck open. Only the Tailscale account that turned it on can open the page, and only the one phone you pair with the code on the PC can use it. On an iPhone, use Share → Add to Home Screen first. Alerts are off until you turn them on from the phone, and never say what waits. Hidden chats never show there. "Always allow", codes, sign-ins, outgoing messages and spending stay on the PC, and from the phone agents can only be held back more, not less.

**Settings → Devices and tools → Manage devices and image generation** pairs consenting computers with HTTPS URLs and encrypted pairing keys. The owner explicitly enables sharing, chooses models and can revoke the key. The loopback host uses port 47822; configure private Tailscale Serve on port 8443 to expose it to your tailnet. Phone access on port 443 remains separate. Remote inventory reports model capabilities, context, available RAM, loaded state and availability. Remote memory checks are conservative estimates. Inference runs a complete model on one selected computer; RAM is not pooled across devices.

Inference sharing and browser sharing are separate grants. Tools stay on this computer unless the task explicitly requests the paired remote browser. The remote owner reviews each browser action. **My Chrome** uses the existing browser access setting and Chrome's own connection approval. Every agent that can use AgentDeck's tools can work in your own Chrome, Brave or Edge, in a tab it opens itself. Settings, Computer and browser picks which one, and whether browser tasks go there without being told. The embedded browser, files and terminal are tied to an expiring task/project session, with activity visible in the right panel. Codex can surface approval questions in AgentDeck; headless checks keep approvals disabled. A live Codex routine-creation check was rejected by automatic approval review under that noninteractive policy, so the interactive approval path still needs a manual check.

Image generation is off until you configure and enable an OpenAI-compatible image provider. It must return PNG base64 output from `images/generations`. Generated images are saved and previewed as real attachments. Provider charges may apply. Verification uses a local fixture and makes no paid image request.

The device protocol has been verified over loopback, including authentication, revocation, model allowlists and limits. Actual home/work pairing still requires setup and a live check on both computers. See [the implementation ledger](docs/plans/capability-compute-routing.md).

Open [the preview release site](site/index.html) locally for the illustrated workflow and version-specific downloads. The static site includes its font, 3D film, and poster and needs no build step.

## Open the app

Download the Windows x64 desktop ZIP from [GitHub Releases](https://github.com/ToolerPrime/AgentDeck/releases), extract it, and open `AgentDeck.exe`. Keep the extracted folder together. If you installed from source, use the **AgentDeck** desktop shortcut. AgentDeck uses the Windows SQLite library and stores its database, attachment copies, and activity logs under the current user's local application data directory. Codex, Claude Code, Ollama, and Git are separate installations.

To republish from a checkout with the .NET 8 SDK, run:

```powershell
./scripts/Install-Desktop.ps1 -Launch
```

## Run a GGUF model without Ollama

The Windows source installer provisions a pinned, SHA-256-verified portable llama.cpp runtime (`scripts/Install-LocalRuntime.ps1`). Add a standalone text or instruct GGUF file to the model folder (or install one through the model suggester), then refresh provider health. Models marked **GGUF** appear next to Ollama and local-server models and work with Local-first routing, delegation and the MCP `delegate_local` tool. AgentDeck keeps one loopback-only llama.cpp server warm with a per-start key and stops it after 10 idle minutes; nothing needs the internet after setup. GGUF models support text, delegation, structured responses and tool tasks (llama.cpp tool calling); vision still needs a compatible Ollama or local-server model. Details: [Tyler's Way architecture](docs/tylers-way-architecture.md).

## Run a task

Dropped images and pasted screenshots show thumbnails before sending and in saved messages. Click a thumbnail for a larger preview. Video attachments show a frame and open a local player on click; they are labeled preview only because video content is not sent to the model. Video frame extraction uses an installed FFmpeg; native playback uses Windows codecs.

Open **Changes** to filter modified files and review a colored, line-numbered diff. **Expand** opens the full review workspace. Choose working changes or compare the branch and working changes with its configured upstream. The Overview Changes card opens the same expanded review.

1. Choose a project, or add one with **+ Add project**. Set or change its directory in **Project tools**.
2. Open **Settings** to choose a routing mode or Ollama model. **Automatic balanced** uses a rolling seven-day frontier workload estimate and a 50/50 target. **Favor GPT** and **Favor Claude** shift that target to 75/25. Pause switches remove providers from routing. The monitor shows assignments and reported token counts separately.
3. Attach a PNG or JPEG for model input. Other supported image types can be previewed. Paste screenshots from Windows Snipping Tool with Ctrl+V. A text attachment can add bounded context. **Attach project file** checks the chosen path against the project root and screens common credential files.
4. Open **Skills** to search installed capabilities and select up to three portable instruction-only skills. Project and provider-specific capabilities are listed with their compatibility. Plugin and MCP entries are inventory only.
5. Enter a prompt and select **Run task**. Enable **Ask a senior agent to delegate to Ollama** to ask the selected senior agent for a structured handoff. The worker reports in the same conversation. Exact-response validation is available for literal-answer tasks. General handoffs carry criteria for human review.

For a multi-step text objective, choose **Orchestrate**. AgentDeck plans a dependency graph, routes independent work to eligible providers, and requests independent review of the result when another provider is available. Follow task and provider status in **Execution**. Use **Cancel** to stop and **Resume objective** to continue a saved run. See [Getting started](audit/GETTING_STARTED.md) for setup and verification.

**Project tools** shows Git status and diffs and lets you configure a validation command. **Build** and **Full** run Claude Code or Codex as themselves in an isolated copy (Git worktree) of the project: their own file, shell and search tools, your skills, your connectors and a conversation that later messages continue. **Build** asks before the copy is made and before commands, and presents the diff for review. **Full** lets commands run and can keep changes on the worktree branch after the configured validation passes. Both always ask before a file outside the copy or one of the program's own connectors is used. When neither program is signed in or has room on its plan, or you route to local models first, an eligible tool-capable Ollama model plans and makes the edit instead. Use an approved validation command for trusted projects because it can execute project code.

## Browser tabs and shared project jobs

Use **+** and the close buttons in the Browser tool to manage separate tabs. Your browser permission and task settings also apply to these tabs.

**Project file sync** lets you select a working folder provided by Drive for desktop, Dropbox, another sync client, or an existing Windows share. You can use it as the team folder too. For repository accounts and commits, use the existing **GitHub** panel.

The **Mesh job queue** in Overview (or `/workers`) exchanges asynchronous jobs through the team folder. It works alongside the Compute settings for direct paired inference. To participate, both people open their team projects using the same synced folder, and the worker chooses **Offer this PC**. Leave the worker ID blank for automatic assignment to an available peer.

- **Text answer** uses the chosen on-device Ollama model. Incoming prompts require approval.
- **Git coding job** requires separate local Git checkouts on the same commit and a tool-capable local model. The worker proposes changes in an isolated worktree and may run their locally configured validation. The requester can open the result in a review worktree, commit it, and explicitly fast-forward a clean checkout at the original base.
- **Cloud review** is optional. A worker with Codex or Claude enabled can offer review capacity and approves the exact review prompt before it is sent. Browser, terminal, and connector tools are disabled for that review.

## Use AgentDeck from Claude Code or Codex

Local runs automatically retrieve up to three relevant compact skills from `%USERPROFILE%/LocalAI/skills`. The 25-skill library is shared with the isolated local Claude and Codex homes. The loader checks approved file hashes, bounds the added context, ignores attached source when choosing skills, and leaves ordinary runs available if the catalog is missing or invalid. The execution monitor and MCP result footer report the selected skill names. This adds instructions at inference time; it does not train model weights or grant tools and permissions.

The local Qwen 9B model remains the everyday default. Additional installed quantizations are available as `qwen36-coding-q3`, `qwen38-reasoning-iq3`, and `gemma4-creative-q6`. Their 4K default contexts are conservative; AgentDeck uses its own bounded context settings for worker calls. Model weights, runtime overhead and context cache all consume memory. The isolated Local AI Agents launcher uses the tested `qwen9b-agent` 64K profile.

`src/AgentDeck.Mcp` is a stdio MCP server that lets either CLI hand a bounded job to a local Ollama model from any project. It exposes `delegate_local` (task text plus up to six screened text files under a project root) and `list_local_models`, plus `list_agents`, `delegate_task` (hand a job to another agent) and `ask_agent` (ask another agent one question and keep the task). One job runs at a time, and results are marked unverified.

```powershell
./scripts/Publish-Mcp.ps1
claude mcp add -s user agentdeck -- "$PWD\artifacts\mcp\AgentDeck.Mcp.exe"
codex mcp add agentdeck -- "$PWD\artifacts\mcp\AgentDeck.Mcp.exe"
```

## Provider configuration

- **Codex** uses the installed app-server over stdio. Sign in with `codex login` using ChatGPT. The app checks reported subscription windows before a turn and keeps work read-only. Official percentages are shown when available.
- **Ollama** uses the loopback HTTP service and discovers completion, vision, and other metadata through the installed model inventory. Start Ollama if the service is unavailable. Cloud model entries are excluded.
- **Claude Code** uses the unmodified installed CLI. When ready, sign in via `claude auth login`, verify in Claude Code that usage credits are off, then unpause Claude in AgentDeck and confirm the corresponding Settings checkbox. Built-in CLI tools are disabled; the adapter allows AgentDeck's own MCP tools, and asks you before each connector, personal browser or globe call that can change something. Live Claude execution still needs verification with an active login.

Provider references are [Codex app-server](https://learn.chatgpt.com/docs/app-server), [Claude Code CLI automation](https://code.claude.com/docs/en/headless), [Anthropic authentication and usage policy](https://code.claude.com/docs/en/legal-and-compliance), [Ollama chat API](https://docs.ollama.com/api/chat), and the [Agent Skills specification](https://agentskills.io/specification).

## Verification commands

```powershell
dotnet build tests/AgentDeck.Smoke
dotnet run --project tests/AgentDeck.Smoke
# Optional live checks. These use the installed tools and active ChatGPT subscription.
dotnet run --project tests/AgentDeck.Smoke -- --local --codex
dotnet run --project tests/AgentDeck.Smoke -- --workflow
dotnet run --project tests/AgentDeck.Smoke -- --execute --claude --plan-codex --plan-claude
```

The smoke harness uses disposable local directories and exercises the installed skill inventory. See [HANDOFF.md](HANDOFF.md) for the verified machine state and remaining milestones.
