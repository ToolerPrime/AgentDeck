# Ultron as the primary agent

Date: 2026-12-14. Branch `ultron`, from main `14c730d` (0.7.175). OpenUltron audited and pinned at `f40261a0b023b43c7fd39e9307f86046c9c84319` (Apache-2.0). Decision record: [ADR 0004](adr/0004-ultron-primary-agent.md).

## OpenUltron or OpenJarvis?

OpenUltron is a renamed fork of OpenJarvis. After normalizing names, 637 files are identical, 56 changed, 12 are new and 1 is missing: about 5,700 lines of new work on the same framework.

| | OpenJarvis `5d8352a` | OpenUltron `f40261a` |
|---|---|---|
| Framework (engines, learning, workflows) | Original | Same code |
| Everyday PC agent (apps, browser, files, media, power) | No equivalent loop | Yes; this is the new work |
| Asks before risky actions | Partly | Holds them until the user says yes |
| Default brain | Local engines | Hard-wired `ultron-free` through OmniRoute, with a silent fallback that has no tools |
| Coding agent | Weak | Weak |

Verdict: Ultron is the better agent, not the better framework. AgentDeck already has the framework, so only Ultron's agent loop and its PC and browser tools are used.

## How it works

`UltronClient.cs` starts one Python worker, `Ultron/host.py`, and talks to it in JSON lines over stdin and stdout. No port is opened. The worker loads the pinned upstream source and replaces its model client and tool gate:

- **Model:** AgentDeck chooses it. The default is a local Ollama model through a 32K-context copy that shares the weights. The silent fallback is removed: a model failure is an error.
- **Approvals:** upstream's "say yes" drafts become AgentDeck approval cards. An action declined once is not asked again in the same message.
- **AgentDeck tools:** offered beside Ultron's own when the task needs them. `ask_agent` hands work to Claude Code or Codex when one is ready, and is absent on local-only chats.

On Smart routing, Ultron takes everyday requests first. Code edits, images, PDFs, connected apps, research, hard reasoning and any named agent use the capability router as before. If Ultron fails before doing anything, the router takes the task. If it fails after an action, the error is shown and nothing is retried. Jarvis voice commands keep their existing route unless "Let Jarvis use Ultron's brain and tools" is on. Then Ultron's engine takes the same everyday requests for him, under his name and voice and without the Skyrim tools (`speaker` in the run message; `host.py` drops them).

## Safety differences from upstream

| Upstream | Here |
|---|---|
| Typing into any window, terminals included, amounts to running any command | Mouse and keyboard off by default; asks per app; refuses terminals, File Explorer, system windows, editors and AgentDeck; checks the target window again before each click or key press |
| A site counts as "named by the user" on a loose text match | Exact host or parent-domain match; anything else asks |
| Bug-bounty tool | Not loaded |
| Email, calendar, reminders, screen reading, app-usage tracking | Not loaded; AgentDeck has its own or does not want them |
| Cloud by default | An endpoint other than Ollama on this PC counts as cloud, including a gateway on loopback, and local-only chats refuse it |

## Turn on, turn off, roll back

- **On:** Settings, Ultron, "Set up Ultron" (or the tour). It needs Git, uv and internet once. The pinned source and locked packages go to `runtimes/ultron` in AgentDeck's data folder.
- **Not primary:** clear "Primary agent". Ultron then runs only when picked under the chat or named with `/delegate ultron`.
- **Off:** "Turn Ultron off". Routing is exactly as before.
- **Roll back:** install the earlier build; it ignores the `ultron-runtime` setting. To remove it completely, delete `runtimes/ultron` and `ultron` in the data folder and any `agentdeck-ultron-*` model in Ollama.

## Tests

Machine: Ryzen 7 9800X3D, RX 9070 XT 16 GB, 32 GB RAM, Windows 11, Ollama with `qwen3.5:9b`.

| Run | Result |
|---|---|
| Full smoke, before the change | exit 0, 827 PASS, 0 FAIL |
| Full smoke, after | exit 0, 856 PASS, 0 FAIL |
| `tests/ultron/host_test.py` (real upstream source, scripted model) | all checks pass |
| `--ultron-live` (real window, worker and model) | Routing, web search, weather, file search, memory, opening and closing Calculator, reading and clicking through websites, Deny on a restart, cancel, and the switch to another model when the endpoint is down |
| `--ultron-live install` | Real setup in an empty folder, then an answer |
| Release publish | Builds, with the `Ultron` files beside the exe |

```powershell
$env:AGENTDECK_REMOTE_PORT='47891'
dotnet run --project tests/AgentDeck.Smoke
dotnet run --project tests/AgentDeck.Smoke -- --ultron-live <source> <python.exe> qwen3.5:9b "open calculator"
```

In `--ultron-live`, approval cards are denied unless the prompt starts with `+`.

## Not tested, and known limits

- Mouse and keyboard control on a real app. Only its refusals were checked.
- `ask_agent` with a real Claude Code or Codex run: neither was available to the test. The hand-off was checked with a stub in place of the other agent.
- The Inno Setup installer was edited but not built.
- Setup needs uv. A PC without it gets an error, not an install.
- The model matters. `deepseek-r1-abliterated:8b` failed two requests that `qwen3.5:9b` completed, because it describes tools instead of calling them.
- A 9B model sometimes picks an odd tool or words an answer badly. In one run it asked to open a dictionary site to translate "hello".
- One worker serves every chat, so two Ultron tasks run one after the other.
