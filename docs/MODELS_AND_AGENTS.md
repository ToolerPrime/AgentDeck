# Models and agent setup

Research checked 2026-12-09 against primary documentation. Model names, licenses and runtime support can change. These are role candidates, not a benchmark ranking or a claim that every quant supports tools in every runtime.

| Role | Candidate family | Selection rule |
| --- | --- | --- |
| Small local general worker | [Qwen3.5 4B](https://huggingface.co/Qwen/Qwen3.5-4B) | Prefer a compatible GGUF that fits available memory; check actual Ollama completion/tool metadata. |
| Larger local general or vision worker | [Qwen3.5 9B](https://huggingface.co/Qwen/Qwen3.5-9B) | Check image support after import; a vision model card alone does not establish working vision in Ollama. |
| Coding specialist | [Qwen3-Coder 30B-A3B Instruct](https://huggingface.co/Qwen/Qwen3-Coder-30B-A3B-Instruct) | Size memory against the complete downloaded weights, not just the activated MoE parameter count. |
| Larger reasoning/orchestration candidate | [Qwen3.8 27B](https://huggingface.co/Qwen/Qwen3.8-27B) | Use only with enough memory and a supported runtime; compare measured task results before preferring it to a smaller model. |
| Additional large general candidates | [Qwen4 35B-A3B](https://huggingface.co/Qwen/Qwen4-35B-A3B), [Gemma 4 31B IT](https://huggingface.co/google/gemma-4-31B-it) | Availability on the Hub does not establish local Ollama compatibility. Licensing and gated access must be checked on the model card. |

The Hugging Face search uses real GGUF file sizes, skips unknown sizes and incomplete split-file sets, and chooses a complete file when available. The estimate reserves 1.5 GiB for context/runtime and uses currently available RAM/VRAM when detected. Long contexts, KV cache layout, offloading and other running applications can change the result. Unknown GPU capacity is shown honestly; lack of NVIDIA telemetry does not prove the PC lacks an AMD or integrated GPU.

**Download and use** pulls through the local Ollama API with progress and cancellation. An explicit success response and subsequent model discovery are required before the model is selected. Actual discovered completion, vision and tool capabilities govern routing. Downloads may resume cached layers after cancellation. Gated/private repositories require HF authorization and [Ollama's HF SSH setup](https://huggingface.co/docs/hub/en/ollama); AgentDeck does not bypass access restrictions or equate a Hub token with an authenticated Ollama download.

Agent thinkers and workers offer **Auto**. Thinker Auto uses the existing router and provider restrictions; worker Auto selects an eligible local worker. Eligibility remains capability-based and the cost estimate is heuristic. No proprietary Cursor Auto implementation or universal quality ranking is claimed.

## Claude Code and Codex as themselves

In **Build** and **Full** mode, and for a team's code tasks, an agent on Claude or Codex runs the real program (`NativeAgent.cs`), not a text-only call. It needs a project folder that is a Git repository.

- It works in its own copy of the project (a Git worktree). The project's own files change only when you merge. Everything it changed is collected from Git, including commits it made itself, and shown for review.
- The next message in the chat continues the same conversation in the same copy. A new copy starts when the project itself has newer commits, or when another agent takes over. A copy with unkept work is never removed.
- What the program would ask in a terminal is a card in the chat. In Build mode that includes commands. In Full mode commands run. In both, a file outside the copy, an unknown tool and the program's own connectors always ask. Codex runs ordinary commands inside its own sandbox without asking and asks only to go beyond it.
- A project's own Claude Code or Codex settings and hooks are not loaded, because they can hold commands nobody approved. Its `CLAUDE.md` or `AGENTS.md` still goes along.
- Only the subscription is used. Claude Code is asked which account it would bill before it is sent any work, and the run stops if that is an API key.
- An agent with a worker model chosen by name keeps the older split: the agent plans and the local worker edits. Local models also take over when neither program is signed in or has room on its plan.
- If the agent changed a file that the project's check executes (a build file, for example), Build mode does not run the check by itself.

## When a model fails a task

Another model takes over and leaves the first one a lesson. **Settings** has the switch (on by default) and the attempt limits.

- **Build and Full mode:** if Claude Code or Codex stops with an error, or its work fails the project's check, the other one goes on in the same copy. It is told what failed and what was changed so far. This happens once per message, and only when the other program is signed in and has room on its plan.
- **Chat:** a local model that answers without acting, lacks a tool or goes in circles hands over to another model. So do Codex and Claude Code when automatic routing picked them and they fail before answering.
- **Team tasks:** a failed task goes to another worker, as before.
- **The lesson:** the model that finishes the task ends with one line for the model that failed it: what went wrong and what to do instead. It is saved in `MODEL_LESSONS.md` in the library, and that model reads its ten newest lines before every later task. You can change or delete any line.
- No lesson is saved when the takeover did not finish the task, or when the cause was a plan limit, a lost connection or a refused permission.
- A lesson from a local-only chat or a project team stays in that project's own notes. With lesson tests on, a lesson waits for its test first.
- A model you name with `/delegate` is never swapped, and a refused permission is never worked around by another model.

New agents can start with a name and role left for conversation. “Call you Searchlight” asks for the role next; “Be Searchlight, my SEO and AEO agent” supplies both. Baseline goal/tool-use, research, routines and self-management Markdown skills are provisioned without overwriting owner edits. Role skill matching uses catalog descriptions and lexical relevance, so review matches for specialized roles. Owners can add skills and connections later in the editor or through scoped agent tools.

Drop Markdown into the open agent editor or choose files. SOUL.md and MEMORY.md populate their fields; other Markdown becomes notes or portable skills. Credential-like or oversized input is rejected. Executable/provider-specific skill dependencies are not silently installed. The editor saves before opening account sign-in settings.

Connection selection is distinct from authentication. Composio, agent email and agent phone have baseline selections, but need real owner sign-in/API access and a compatible runtime adapter. Phone harness additionally requires its CLI and device setup. Outbound email, messages, calls and purchases are not performed by creating an agent. Missing connections are reported as needing setup.

[Grok Bot](https://grok.com/guides/bot/grok-bot-101) provides a useful conversational role-setting reference. [Hermes profiles](https://hermesagent.com/docs/user-guide/profiles) isolate skills, memory and state; its [API server](https://hermesagent.com/docs/user-guide/features/api-server) and [CLI](https://hermesagent.com/docs/reference/cli-commands) require actual installation and provider configuration. Preview 0.7 replaces the earlier gateway adapter with isolated upstream Hermes processes and AgentDeck's scoped tool bridge. Native email/phone account setup now works across adapters. See [Hermes and communications](HERMES_AND_COMMUNICATIONS.md) for installation, live Hermes evidence, supported actions and the owner account setup still needed for live email/phone delivery tests.
