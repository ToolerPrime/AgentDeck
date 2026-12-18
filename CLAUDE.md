# AgentDeck

AgentDeck is a Windows desktop app (C# 12, .NET 8, WPF) that puts Codex, Claude Code, Gemini, Grok, local models (managed llama.cpp GGUF, Ollama, local OpenAI-compatible servers) and agent adapters (Ultron, optional Hermes) behind one routing, approval and tool layer.

## Layout

- `src/AgentDeck/`: the app. Partial `MainWindow.*.cs` files split the window by feature (Runtime, Routing, Approvals, Tools, Tour, Ultron, Hermes, Workspace...).
- `src/AgentDeck.Mcp/`: MCP server that Codex and Claude Code use to delegate to local models and other agents.
- `tests/AgentDeck.Smoke/`: the test suite, a console app of `Check`/`Require` assertions. New checks go in the matching `*Checks.cs` file and get registered in `Program.cs`.
- `scripts/`: `install.ps1` (publish and install), `Install-LocalRuntime.ps1` (pinned, SHA-256-checked llama.cpp), installers.
- `docs/`: architecture and plans. Start with `docs/tylers-way-architecture.md` and `HANDOFF.md`.

## Build and test

Close the installed AgentDeck first: it holds port 47821 and the test host fails without a clear message if the port is taken.

```powershell
dotnet build src/AgentDeck/AgentDeck.csproj
dotnet run --project tests/AgentDeck.Smoke                  # full suite, about 1,000 checks
dotnet run --project tests/AgentDeck.Smoke -- --routing     # routing, GGUF runtime, broker policy
dotnet run --project tests/AgentDeck.Smoke -- --gguf        # live run on the first installed GGUF model
dotnet run --project tests/AgentDeck.Smoke -- --discover    # list the local models this PC can see
.\scripts\install.ps1                                       # publish and install; add -WithOllama / -WithHermes only if wanted
```

`Directory.Build.props` sets `TreatWarningsAsErrors`, `Nullable` and `ImplicitUsings`: any warning breaks the build. Run the build and the relevant smoke checks before calling work done, and report the real pass count.

## Rules

- Never force push, and never push to `main` or merge into it without asking Tyler. Work on a branch (current integration branch: `tylers-way`; `merge` is the previous baseline).
- Other sessions and people (Neal, Codex) also work on this repo. Fetch first, keep their work, and do not reset, stash or delete uncommitted changes you did not make. `C:\Users\Techn\router\AgentDeck` holds separate work in progress; `C:\Users\Techn\router\AgentDeck-tylers-way` is the `tylers-way` worktree.
- No em dashes in UI text or docs. Commits end with a `Co-Authored-By:` line for the model that wrote them.
- Keep diffs small and in the existing style. No broad reformatting or unrelated rewrites.
- Policy lives in AgentDeck, not in adapters: model choice, approvals and audit go through AgentDeck. Every tool call passes `WorkspaceSession.CallAsync` (allow-list, read-only floor, audit event); per-tool approvals use `ApproveAsync`. Do not add a tool path that skips them.
- Local servers bind to 127.0.0.1 only. Build process arguments with `ProcessStartInfo.ArgumentList`, never by joining strings into a shell command. Do not run unpinned downloaded scripts or binaries.
- Never log tool arguments, results, prompts, passwords or keys. `Vault.Scrub` and `TextSafety.Clean` exist for output.
- Do not claim something works unless a build, a smoke check or a live run shows it. Mark mocked or unrun checks as such.

## Current state (Dec 16, 2026)

- Ollama and Hermes are optional. The first-run tour unlocks with any one engine, including the built-in llama.cpp runtime.
- GGUF models run through one warm llama-server (`LocalInference.cs`: loopback, random bearer key, `--jinja` tool calling, 16K context, 10 minute idle stop) and can take tool tasks.
- Routing scores count tool tasks only when verified, except for agents that use their own tools (Codex, Claude, Gemini, Grok, Hermes, Droid).
- Vesper does not exist in this repo.
- Open work, in priority order: one routing authority instead of three scorers (`Coordinator.Route`, `CapabilityRouter.SelectEligible`, `ObjectiveWorkflow.Score`; touches the ~580-line `SubmitPromptAsync`), a unified task state machine, one local tool loop, a fixture benchmark suite, a Job Object so llama-server cannot outlive a crash, VRAM-aware context and offload on the RX 9070 XT, Ultron on GGUF, GGUF vision. Details in `docs/tylers-way-architecture.md`.
