# Third-party notices and provenance

AgentDeck's own source has no license file yet; the owner has not chosen one. This file lists what AgentDeck ships or builds on from others, and where ideas came from.

## Packages (NuGet)

Licenses read from each package's nuspec in the local NuGet cache on 2026-12-11.

| Package | Version | License |
|---|---|---|
| Microsoft.Web.WebView2 | 1.0.4370.26 | Microsoft BSD-style (LICENSE.txt in the package) |
| NAudio.Wasapi | 2.2.1 | MIT |
| NAudio.WinMM | 2.2.1 | MIT |
| PdfPig | 0.1.16 | Apache-2.0 |
| System.Security.Cryptography.ProtectedData | 8.0.0 | MIT |
| System.Speech | 8.0.0 | MIT |
| Whisper.net | 1.9.1 | MIT |
| Whisper.net.Runtime | 1.9.1 | MIT |

## Bundled files

| File | Origin | License |
|---|---|---|
| `src/AgentDeck/Terminal/xterm.js`, `xterm.css`, `addon-fit.js` | xterm.js | MIT (`src/AgentDeck/Terminal/LICENSE-xterm.txt`) |
| `site/assets/Instrument Serif` font | Instrument Serif Project | SIL OFL 1.1 (`site/assets/Instrument-Serif-LICENSE.txt`) |
| `site/assets/Space Grotesk` font | Space Grotesk Project | SIL OFL 1.1 (`site/assets/Space-Grotesk-LICENSE.txt`) |

## OpenUltron (downloaded at setup, not shipped)

- Source: https://github.com/codeWithNitish01/OpenUltron, commit `f40261a0b023b43c7fd39e9307f86046c9c84319`, Apache-2.0. Copyright 2026 Nitish. A derivative work of OpenJarvis, copyright The OpenJarvis Authors and contributors.
- `src/AgentDeck/Ultron/install.ps1` fetches that commit, with its LICENSE and NOTICE files, when the user sets Ultron up. No OpenUltron source file is in this repository or the installer.
- `src/AgentDeck/Ultron/host.py` is AgentDeck's own. It changes OpenUltron's behavior while it runs (model client, approvals, tool list, startup-app listing) and leaves the downloaded files as they are. OpenUltron is not affiliated with AgentDeck.
- Setup also installs the packages pinned in `src/AgentDeck/Ultron/requirements.txt` from PyPI, each under its own license.

## llama.cpp (downloaded at setup, not shipped)

- Source: https://github.com/ggml-org/llama.cpp, release `b13097` (the tag pinned in `scripts/Install-LocalRuntime.ps1`), MIT. Copyright The ggml authors.
- `scripts/Install-LocalRuntime.ps1` downloads the prebuilt Windows Vulkan x64 release archive, checks its SHA-256 and unpacks it under `%LOCALAPPDATA%\AgentDeck\runtime`. AgentDeck runs `llama-server.exe` as a separate local process (`src/AgentDeck/LocalInference.cs`). No llama.cpp source file or binary is in this repository or the installer.

## OpenJarvis (ideas only, no code)

- Source: https://github.com/open-jarvis/OpenJarvis, commit `5d8352a340a6bf65e0fb3b423d86351ce258a9f3`, Apache-2.0, no NOTICE file at that commit.
- No OpenJarvis source file, code fragment, prompt, model or dependency is included in AgentDeck. The ideas below were re-implemented in C# from reading the design, so the Apache-2.0 redistribution terms (license copy, notices, change statements) do not attach to AgentDeck files. Credit is given here anyway.

| Idea | OpenJarvis location | AgentDeck location |
|---|---|---|
| OpenAI-compatible local server profiles and their default ports (LM Studio 1234, Lemonade 13305 and 8000, llama.cpp server 8080) | `src/openjarvis/engine/openai_compat_engines.py`, `src/openjarvis/engine/_openai_compat.py` | `src/AgentDeck/LocalServers.cs` |
| A typed context-length error from a local engine | `src/openjarvis/engine/_base.py` | `LocalServers.RunAsync` |
| A local model never falls through to a cloud route when discovery fails | `src/openjarvis/engine/multi.py` | `LocalServers.Parse`, `LocalInference.DiscoverAsync` |
| Promote a candidate only on measured improvement, keep a checkpoint to revert | `src/openjarvis/learning/spec_search/gate/benchmark_gate.py`, `src/openjarvis/learning/spec_search/checkpoint/store.py` | `src/AgentDeck/AdaptiveRouting.cs` (`PolicyGate`, `RoutePolicy`), `/routing policy rollback` |

Parts of OpenJarvis carry code ported from other MIT projects (IPW, hybrid-local-cloud-compute, mini-SWE-agent) without their notices. None of those parts were used.

Full comparison: [docs/integration/openjarvis-comparison.md](docs/integration/openjarvis-comparison.md).
