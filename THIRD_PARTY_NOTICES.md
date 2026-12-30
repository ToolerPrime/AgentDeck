# Third-party notices and provenance

AgentDeck's own source has no license file yet; the owner has not chosen one. This file lists what AgentDeck ships or builds on from others, and where ideas came from.

## Packages (NuGet)

Licenses read from each package's nuspec in the local NuGet cache on 2026-12-11; Acornima, AngleSharp, iNKORE, Jint and KokoroSharp rows added 2026-12-18.

| Package | Version | License |
|---|---|---|
| Acornima (transitive, via Jint) | 1.9.1 | BSD-3-Clause |
| AngleSharp | 1.11.3 | MIT (added 2026-12-18 for page reading in `WebSearch.cs`; parses only, runs no scripts) |
| iNKORE.UI.WPF.Emojis | 0.3.6.4 | MIT |
| Jint | 4.18.2 | BSD-2-Clause |
| KokoroSharp.CPU | 0.8.5 | MIT |
| Microsoft.Web.WebView2 | 1.0.4443.33 | Microsoft BSD-style (LICENSE.txt in the package) |
| NAudio.Wasapi | 2.2.1 | MIT |
| NAudio.WinMM | 2.2.1 | MIT |
| PdfPig | 0.1.16 | Apache-2.0 |
| System.Security.Cryptography.ProtectedData | 8.0.0 | MIT |
| System.Speech | 8.0.0 | MIT |
| Whisper.net | 1.9.6 | MIT |
| Whisper.net.Runtime | 1.9.6 | MIT |

Test-only, not shipped with the app: `src/AgentDeck.Playwright` is referenced only by `tests/AgentDeck.Smoke` and runs only with `AGENTDECK_PLAYWRIGHT=1`.

| Package | Version | License |
|---|---|---|
| Microsoft.Playwright | 1.66.1 | MIT (uses the installed Edge channel; `playwright install` is never run, so no browser is downloaded) |
| System.ComponentModel.Annotations (transitive, via Playwright) | 5.0.0 | MIT |
| Microsoft.Bcl.AsyncInterfaces (transitive, via Playwright) | 6.0.0 | MIT |

## Bundled files

| File | Origin | License |
|---|---|---|
| `src/AgentDeck/Terminal/xterm.js`, `xterm.css`, `addon-fit.js` | xterm.js | MIT (`src/AgentDeck/Terminal/LICENSE-xterm.txt`) |
| `src/AgentDeck/Fonts` Inter 4.001, cut to four weights and to Latin, Greek and Cyrillic | The Inter Project | SIL OFL 1.1 (`src/AgentDeck/Fonts/Inter-LICENSE.txt`) |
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

## Advanced tooling review (2026-12-18): upstream projects checked

License files read through the GitHub API on 2026-12-18 at the default-branch commit shown. "Status" says what AgentDeck does with each. Full reasoning: [docs/integration/adr/0005-advanced-tooling-decisions.md](docs/integration/adr/0005-advanced-tooling-decisions.md).

| Project | Commit checked | License file | Status |
|---|---|---|---|
| microsoft/playwright-dotnet | `55e00c0c7745` | MIT | Test-only executor (package row above); browsers not downloaded, uses installed Edge |
| microsoft/playwright-mcp | `8725bb0ab679` | Apache-2.0 | Reference only, not used |
| FlaUI/FlaUI | `fd7cc64ab019` | MIT (`LICENSE.txt`) | Patterns only, re-implemented on existing UIA code; no package |
| microsoft/UFO | `eae3c0a8d168` | MIT | Reference only |
| ServiceNow/BrowserGym | `2706238abbbb` | Apache-2.0 (GitHub reports NOASSERTION; file text is Apache-2.0) | Not vendored; Python, test-only adapter design |
| ServiceNow/AgentLab | `8488c564eea0` | Apache-2.0 (same note) | Not used |
| microsoft/OmniParser | `a25511420c07` | Root `LICENSE` is CC-BY-4.0; README says v2 detector and caption weights are MIT and older Ultralytics detectors AGPL | Not used; no code or weights until the owner resolves per-file and per-weight rights |
| walidboulanouar/freefall | `67d375713405` | MIT | Not bundled; optional local trial. Idea only, no code copied: a separate judge for bounded yes/no questions (`DesktopControl.JudgedRisk`, through Jev) |
| bytedance/UI-TARS-desktop | `3ac2cb8d946d` | Apache-2.0 | Not used; benchmark candidate |
| saadkamal/opensky | `5002669de200` (v0.9.9) | MIT | Decision logic ported to C#; full notice under "Opensky" below |
| ggml-org/llama.cpp | `b8cf501a3b19` (runtime pinned at `b13097`) | MIT | Already used; official `b13097` release builds have `LLAMA_LLGUIDANCE` OFF |
| guidance-ai/llguidance | `6eff6ccb329b` | MIT | Not used (needs a custom llama.cpp build with Rust) |
| searxng/searxng | `d370bd309721` | AGPL-3.0 | Optional user-run service reached over HTTP; no code copied or bundled |
| AngleSharp/AngleSharp | `645e95ec48f2` | MIT | NuGet 1.11.3 |
| temporalio/sdk-dotnet | `5234b3fea77f` | MIT | Not used (would need a Temporal cluster) |
| open-telemetry/opentelemetry-dotnet | `48203169f361` | Apache-2.0 (`LICENSE.TXT`) | Not used yet |
| microsoft/markitdown | `3ad018d01cdd` | MIT | Not used (PdfPig covers PDFs) |
| unclecode/crawl4ai | `67b33bd827ca` | Apache-2.0 | Not used |
| asg017/sqlite-vec | `04d28bd21773` | Dual `LICENSE-APACHE` and `LICENSE-MIT` | Not used (qmd covers memory search) |
| xlang-ai/OSWorld | `824274da8935` | Apache-2.0 | Not used (needs VMs) |
| Skyvern-AI/skyvern | `ad97a63219c2` | AGPL-3.0 | Not used |

## Rakazo

AgentDeck contains instructions and rules adapted from [elie222/rakazo](https://github.com/elie222/rakazo),
commit `f994ed6933224263ce37e72d7bb33f14b64596c8`, Apache-2.0. Copyright 2026 Rakazo contributors.
License: [src/AgentDeck/Rakazo-LICENSE.txt](src/AgentDeck/Rakazo-LICENSE.txt).

Changed: the wording was shortened and rewritten for AgentDeck, and the logic was written anew in C# on AgentDeck's own storage, tools and approvals.
No Rakazo source file, model or dependency is included. Its NOTICE file covers only its Grok Bot import, which AgentDeck does not use.

| Taken | Rakazo location | AgentDeck location |
|---|---|---|
| Do the work now, try before asking, check before saying it is done | `packages/adapters/src/runs/assembly/run-instructions.prompt.ts` | `ContextLead`, `QuestionFormat` in `src/AgentDeck/MainWindow.Runtime.cs` |
| What is worth remembering, end dates, taking a fact back | `packages/adapters/src/memory/` | `src/AgentDeck/AgentMemory.cs` |
| Long recent history with times, and older messages searched when needed | `packages/adapters/src/runs/assembly/run-assembly-history.ts`, `packages/adapters/src/memory/recall-query.ts` | `src/AgentDeck/LongHistory.cs`, `src/AgentDeck/MainWindow.Recall.cs` |
| One-time follow-ups for what is left open, and a check that stays quiet when there is nothing to tell | `packages/adapters/src/routines/`, `packages/adapters/src/runs/assembly/silent-reply.ts` | `src/AgentDeck/DeckTools.cs`, `src/AgentDeck/MainWindow.BackgroundRuns.cs` |

## Opensky

AgentDeck contains decision logic ported to C# from [saadkamal/opensky](https://github.com/saadkamal/opensky)
v0.9.9 (`5002669de200dae9b1a6c90ec9d8ddf08aa465a3`). Ported files say so in their header.

Upstream's own third-party assets and dependencies are not included. From its `package.json`:

- Dependencies: `@tesseract.js-data/eng`, `electron-updater`, `koffi`, `tesseract-wasm`, `ws`.
- Development dependencies: `@electron/asar`, `@resvg/resvg-js`, `electron`, `electron-builder`, `marked`, `prettier`.
- Fetched or built by its scripts and packaged: whisper.cpp and its `ggml-base` model, llama.cpp.
- Its icons in `assets/`.

(AgentDeck uses its own separately listed copies of any component it also needs.)

```text
MIT License

Copyright (c) 2026 Saad Kamal and Opensky contributors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```
