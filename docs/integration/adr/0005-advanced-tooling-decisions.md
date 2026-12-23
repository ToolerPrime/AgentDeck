# ADR 0005: Advanced tooling integration, one engine per capability

Date: 2026-12-18. Status: proposed on branch `claude/advanced-tooling-integration` (from `tylers-way` 28a24b3) for Tyler's review. Not pushed, merged or deployed.

## Context

The advanced tooling review asked for correctness fixes (Phase A), the missing validation (Phase B) and a shortlist of third-party integrations (Phase C), with no new mandatory service, vendor, database or subscription, one implementation per capability, and every optional backend off by default. Upstream licenses and commits checked are in [THIRD_PARTY_NOTICES.md](../../../THIRD_PARTY_NOTICES.md).

## Decisions

| Capability | Chosen | Not chosen, and why |
|---|---|---|
| Production browser | WebView2 (unchanged) | |
| Isolated browser executor | Playwright .NET, test-only project behind `IBrowserBackend`, installed Edge channel, own temporary profile per run | Playwright MCP: a second Node stack for the same job. Raw CDP: no per-task scoping |
| Browser DevTools access | Per-task DevTools Network domain inside the WebView2 host (action ledger, at-most-once submits) | The fixed raw DevTools port 9333 and `chrome-devtools-mcp --browserUrl`: any local process could drive the person's signed-in browser. Removed |
| Download identity | One `VerifiedDownload` receipt for every path (browser, `download_file`, Nexus, paired PC) with operation id, device and identity confidence; expected-file ledger decides "done" | Trusting a file name or a hash computed in transit as proof of the right file |
| Local-only dispatch | `RuntimeAttestation` checks which process owns the local listener before a strict-local task runs | Trusting the port number alone |
| Spoken desktop control | Numbered controls from the existing UIA element list, acted on through `computer_action`; replay by control name and type (OpenSky used as a pattern reference) | OpenSky code or a second voice stack; replaying stored pixel positions |
| Windows UI control | Existing UIA code in `DesktopControl`, extended with window-scoped element references and revalidation (FlaUI and UFO used as design references) | FlaUI package: duplicates the UIA COM wrapper already in the app. Background desktop: not shown to work for arbitrary apps; one exclusive input lease instead |
| Visual grounding | Interface only (frame id, window, labelled boxes, confidence, provenance); UIA and OCR first | OmniParser: root LICENSE is CC-BY-4.0 while the README says MIT weights and AGPL older detectors, so nothing is copied until the owner resolves it. UI-TARS, Freefall: need multi-GB weights or an unsigned preview build; benchmark only after a download is approved |
| Structured local output | Existing llama-server `json_schema` (GBNF grammar) and Ollama `format` | LLGuidance: official llama.cpp `b13097` release builds compile it out (`LLAMA_LLGUIDANCE` OFF, not set in `release.yml`); enabling it means building llama.cpp with Rust ourselves |
| Web search without a browser | Optional SearXNG instance the user runs and enters (`Settings.SearxngUrl`), JSON API only | Scraping a search engine; bundling SearXNG (AGPL-3.0) |
| Page text without a browser | AngleSharp 1.11.1 parser in `WebSearch.Extract`, public addresses only, checked at connect time | Crawl4AI (separate Python service); regex stripping (leaks hidden text) |
| Document conversion | PdfPig (unchanged) | MarkItDown: Python, overlaps PdfPig for the formats AgentDeck reads |
| Memory search | qmd (unchanged) | sqlite-vec: second vector store |
| Durable tasks | Existing session store and checkpoints | Temporal: needs a cluster, too heavy for a single-user app |
| Telemetry | FlightRecorder (unchanged) | OpenTelemetry exporter: deferred until someone needs remote export; must stay opt-in and redacted |
| Agent benchmarks | Arena with held-out fixtures | BrowserGym/AgentLab/OSWorld: Python and VM harnesses; a test-only adapter can feed Arena later without shipping them |
| Settings-file edits | `edit_setting` for existing keys in `.cfg`/`.ini`, off until the owner turns it on | Letting `write_file` take config types: no structure check, no backup |

## Safety rules that apply to every new path

- Optional features are off by default: `ProbeLocalModels`, `SearxngUrl`, `ConfigEditing`, Playwright executor. Voice control acts only when computer use is on and asks per app unless set to always.
- Recovery never moves a local-only task to a paid route; local-first recovery tries one other local model that has a verified record.
- Page text, search snippets and probe replies are labelled as content, not instructions. Hidden page text is removed before a model sees it.
- Nothing here downloads a model, browser or runtime. Every live benchmark that needs one waits for the owner.

## Rollback

Each decision is in its own commit on the branch. Revert the commit, or drop the branch; no stored data format changed except new optional settings fields, which older builds ignore.

## Revision 2026-12-21: port Opensky decision logic

This replaces "OpenSky used as a pattern reference" in the spoken desktop control row, and the "Ideas only" entry
for Opensky in the notices. The text above stays as history.

**Decision.** Port the Electron-free decision logic of Opensky v0.9.9 (`5002669de200`, MIT) to C#, behind
AgentDeck's single `WorkspaceSession` and `computer_*` executor.

- No Electron or Node sidecar.
- No second mouse controller.
- No second voice, provider or credential stack.
- Opt-in and off by default.
- Parity is tested by running the real upstream JS modules and the C# port on the same inputs and comparing.

**Why.** A sidecar would be a second input injector outside the approval pipeline and `DesktopLease`, and it needs
native koffi and Electron binaries. AgentDeck already owns capture, UI Automation, voice and providers.

**Status.** Per capability in the [capability matrix](../opensky-capability-matrix.md).
