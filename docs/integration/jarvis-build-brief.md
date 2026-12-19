# AgentDeck build brief for JARVIS

You are Claude Code running on JARVIS (Trevor's workstation: 16 GB+ GPU, Ghidra 12.2 at `A:\DevTools\ghidra_12.2_PUBLIC`, REA 7.1.0, `GHIDRA_INSTALL_DIR` set). Build the four features below into AgentDeck, test them, commit each, and push. This brief is self-contained and grounded in the real code; file-by-file steps come from four planning passes already run against the repo.

## Ground rules (do not break)

- **Repo:** AgentDeck (Trevor's fork). Remote `neal` = `nealcaffery2/AgentDeck`. Work on branch `trevor/local-grok-upgrade`; push to `neal` `trevor/main` only. Never push ToolerPrime `main`, never force-push, never merge without Trevor.
- If the repo is not already on JARVIS: `git clone https://github.com/nealcaffery2/AgentDeck.git`, then `git checkout trevor/main && git checkout -b trevor/local-grok-upgrade` (or pull the existing branch). Confirm tip is at or after commit `5ea412b` (image content routing).
- **CLAUDE.md rules:** every tool call goes through `WorkspaceSession.CallAsync`; local servers bind `127.0.0.1` only; `ArgumentList` for process args (never a command string); no unpinned downloads (use `NativeTools.FetchAsync` with a pinned SHA-256); never log tool args, results, prompts or keys; no em dashes in UI text or docs; keep diffs small; keep others' work.
- **Minors stop stays enforced on every path:** `ModelCatalog.Minor()` checks (`MainWindow.Runtime.cs:284,658`, `MainWindow.Compute.cs:232`) are never relaxed by any feature here, Going Dark included.
- **Commit messages end with:** `Co-Authored-By: Claude Opus 4.8 <noreply@anthropic.com>`
- **One feature per commit.** Build in the order below. Build and run the relevant smoke suite before each commit; run `--all` before the final push.
- Settings live in the `Settings` positional record in `Models.cs` — append new fields at the END with defaults (JSON-backward-compatible). Chats are `Project` records.

## Build + test commands

```
dotnet build src/AgentDeck -c Debug -nodeReuse:false -v q
dotnet build tests/AgentDeck.Smoke -c Debug -nodeReuse:false -v q
dotnet run --project tests/AgentDeck.Smoke -c Debug --no-build -- <flag>
```
Suites: `--comfy` (image/video), `--routing`, `--intent`, `--documents`, `--all`. A new `*Checks` class must be added to the `--all` manifest in `tests/AgentDeck.Smoke/SuiteRunner.cs` or the `--suites` meta-check fails.

Already shipped on this branch (do not redo): local-model context pinning + gate drop, `document_create`, image content-type routing (`ImageGeneration.ContentFamily` / `ComfyPick(wanted, content, have)`), Grok Build leading the picker.

---

## FEATURE 1 — Grok Build as a full tool agent (no hardware decisions; do first)

Make the installed, signed-in `grok` CLI (2.0.15, auth at `~/.grok/auth.json`) run AgentDeck's own tools under AgentDeck's approval cards, like Claude/Codex. **Never** `bypassPermissions`; **never** read or relocate `~/.grok/auth.json` (do not set `GROK_HOME`).

How Claude/Codex get tools today (reuse, do not reinvent): `AgentDeck.exe --mcp` is a stdio MCP proxy to the running window over a named pipe; `DeckTools.ClaudeServers`/`CodexServer` build the launch config from `WorkspaceSession.Current` (env `AGENTDECK_TOOL_PIPE`, `AGENTDECK_TOOL_SESSION`, `AGENTDECK_TOOL_CAPS`); `BrowserTool.ClaudeConfig` composes agentdeck + optional chrome/gods-eye + connectors; `ClaudeClient.cs:35` launches with `--mcp-config` + `--tools ""`. Approvals run in the window via `WorkspaceSession.CallAsync` regardless of the CLI's own permission mode. So if Grok loads the same agentdeck MCP server with the same pipe env, its calls hit the same gate with no new plumbing.

Invocation: launch Grok against a throwaway temp `runDir` holding `runDir/.mcp.json` (= `BrowserTool.ClaudeConfig` verbatim; Grok auto-merges project `.mcp.json`) and `runDir/.grok/config.toml`:
```toml
[permission]
deny = ["Bash(*)", "Edit(**)", "Read(**)", "Grep(**)", "WebFetch(*)"]
allow = ["MCPTool(agentdeck__*)", "MCPTool(agentdeck_chrome__*)", "MCPTool(gods-eye__*)"]
```
Run: `grok -p --output-format stream-json --permission-mode dontAsk --max-turns 40 --cwd <runDir>`, prompt on stdin; delete `runDir` in a `finally` (pattern: `DroidClient` temp cleanup). `dontAsk` only silences Grok's own TTY (headless, no user there); the window cards are the real gate.

Files:
1. `ExtraProviders.cs` (`CliAgent`): keep plan-mode `Grok` + `RunAsync` as the safe default. Add `RunToolsAsync(workspace, prompt, delta, ct)`: build runDir, write the two files (allow-list only includes chrome/gods-eye sections when `BrowserTool` has them), `new ProviderProcess("grok", runDir, [...])`, stream-json parse modeled on `ClaudeClient.cs:40-58` (fall back to `--output-format text` + line streaming if the schema proves unstable), finally-delete runDir.
2. `Coordinator.cs:362`: `Agent.Grok => (settings.GrokTools && WorkspaceSession.Current.Value is { Needs.Tools: true }) ? await CliAgent.Grok.RunToolsAsync(...) : await CliAgent.Grok.RunAsync(...)`.
3. `CapabilityRouting.cs`: add `internal static bool GrokCanTool(Settings s, TaskNeeds n) => s.GrokTools && n.Target == ToolTarget.Embedded && !n.ImageGeneration && !n.Vision && !n.Pdf && !n.Explicit;`. `Consider` (line ~161) and `Lead` (~179): allow Grok when `GrokCanTool || ReadOnlyTask`. Do NOT add Grok to `SelectEligible`'s auto cloud fallback (would burn the subscription on routine tasks) — explicit pick + category leader only.
4. `MainWindow.Runtime.cs:482-490`: relax the Grok branch gate to `ReadOnlyTask(needs) || GrokCanTool(settings, needs)`; set routeLine accordingly.
5. `Models.cs`: append `bool GrokTools = false`.
6. `MainWindow.Settings.cs`: add toggle "Let Grok Build use AgentDeck's tools (browser, files, terminal, documents). Off by default." wired like `BrowserControl`.
7. `MainWindow.Pickers.cs:50-52`: kit `["Web search","Reasoning","Tools"]` when `s.GrokTools`, else drop "Tools"; remove "Read-only, like droid".

Verify against the installed `grok --help` before coding: (a) the stream-json event schema, (b) MCP tool name prefix (`agentdeck__<tool>`). Smoke: a check that `GrokCanTool` is true only with the toggle + a tool task, false for image/vision/pdf.

---

## FEATURE 2 — video_generate (JARVIS has the GPU: build local + cloud)

No native video tool today; `CapabilityRouting.cs:66` throws unless a cloud `Video` connector is active. Mirror the `document_create` pattern (native tool, 5 touchpoints) so any agent, local included, can make video.

1. New `src/AgentDeck/VideoGeneration.cs` (mirror `ImageGeneration.cs`), two backends behind one method:
   - **Local ComfyUI** (viable on JARVIS 16 GB): `ComfyVideoGraph(model, prompt, seconds, size)` for **Wan 2.2 TI2V-5B** (GGUF Q8 ~5.4 GB) and **LTX-2 distilled** (Q4 ~12 GB; has synced audio) using the video `SaveVideo`/VHS node. Refactor the ComfyUI queue+poll loop in `ImageGeneration.cs:78-91` into a shared helper and reuse it; reuse `ComfyUi.EnsureAsync`.
   - **Cloud** submit/poll/download against a Store `Video` connector (fal.ai is in `StoreCatalog.cs:28`; add a **Higgsfield** entry to `StoreCatalog.Create`). Save the mp4 via a generalized `AddGenerated` (`MainWindow.Compute.cs:189`).
2. `DeckTools.cs`: add `Tool("video_generate", ...)` schema `{prompt, model(enum auto|wan|ltx|cloud|runway|fal|higgsfield), seconds(2-10), aspect(16:9|9:16|1:1), image(optional path for image-to-video)}`; add to the openWorld list.
3. `CapabilityRouting.cs`: add `bool VideoGeneration` to `TaskNeeds` + `Tools` + `Describe()`; replace the `NoExecutor="video generation"` branch so: active `Video` connector -> cloud path; else local Comfy video viable (installed + VRAM) or rented/paired GPU -> `VideoGeneration=true`; else keep the helpful throw. Detect `\b(video|animate|clip|\d+\s*second|mp4|motion)\b` generate-style phrasing.
4. `WorkspaceSession.cs:117`: `if (needs.VideoGeneration) names.Add("video_generate");`
5. `MainWindow.Tools.cs` + `MainWindow.Compute.cs`: dispatch `case "video_generate": return await GenerateVideoForTask(...)`; add a `Doing()` arm "Rendering video".
6. Smoke `VideoChecks.cs`: "make a 5 second video of a cat" sets VideoGeneration or Connector (never a silent no-op); tool in allow-list when it fires. Register in `--all` manifest.
- Anime video model routing: reuse `ImageGeneration.AnimeRx` to prefer an anime Wan/LTX finetune when present.

---

## FEATURE 3 — SEO/AEO scraper (`seo_harvest`) + "Searchlight" agent

ONE tool with an `action` enum (not three). Native C# (MCP connectors are locked to Codex/Claude, so native keeps it reachable from local models and batches many fetches in one call). Original code only.

1. New `src/AgentDeck/SeoHarvest.cs` (no WPF): `action` = `keywords` (Google/Bing autocomplete + related), `serp` (organic positions + People-Also-Ask + **AI Overview block = native AEO signal**), `rank` (domain position per query list), `onpage` (title/meta/H1/canonical/JSON-LD/word count), `links` (outbound/competitor). Reuse `WebSearch.Extract` (AngleSharp, already a dep) + a few SERP selectors. Add `SeoFetch.ReadAsync` = a proxy-aware, realistic-UA fetch that still reuses the public-IP SSRF guard (`WebSearch.NotPublic`); do NOT add proxies to `web_read` (keep it SSRF-locked). Round-robin `Settings.SeoProxies`, retry once on 403/429. Mark DOM selectors with `// ponytail:` (Google DOM drifts).
2. `DeckTools.cs`: `Tool("seo_harvest", ...)`, add to read-only list, openWorld true.
3. `CapabilityRouting.cs`: add `bool Seo=false` to record + `Tools`; in `Analyze()` match `\b(seo|serp|keyword research|rank check|backlinks?|competitor|aeo|answer engine|ai overview|share of voice|ai citation)\b` -> `Seo=true` AND `browser=true`.
4. `WorkspaceSession.cs`: `if (needs.Seo) names.Add("seo_harvest");`
5. `MainWindow.Tools.cs`: `case "seo_harvest"` -> handler near `GenerateImageForTask`; build proxy fetcher from `settings.SeoProxies`; prefer DataForSEO REST if `Vault.Key("DATAFORSEO_LOGIN")` is set, else scrape; `AgentActivity.Report`; return serialized report. Export via existing `document_create` (CSV/XLSX). Add a `Doing()` arm.
6. `Models.cs`: append `string[]? SeoProxies = null`. `MainWindow.SettingsTool.cs`: add a `Clean()` arm validating `host:port`.
7. Smoke `SeoHarvestChecks.cs` (model on `WebSearchChecks.cs`) feeding canned SERP HTML. Register in `--all`.
8. **Searchlight agent:** edit `SkillStacks.cs:26-28` "SEO and search" stack: widen Keywords to `["seo","aeo","geo","schema","sitemap","backlink","serp","firecrawl","scrapling","dataforseo","ai-seo","local","maps","programmatic","technical","content","cluster","sxo"]`, rewrite the role to name AEO + the `seo_harvest` workflow, keep the firecrawl connector, default thinker `AgentKit.Auto` (Smart routing). The user's `~/.claude/skills/seo*` auto-attach via `CapabilityRegistry.Discover` + `AgentKnowledge`. SOUL.md: harvest before opinions; AEO = scrape Google AI Overviews natively + check ChatGPT/Perplexity citations via browser; always cite URL + date; never invent rankings; never use ScrapeBox code. `scrapling` stays an optional escalation the agent runs via `terminal_run` only when anti-bot defeats native fetch.

### REA recon of ScrapeBox (JARVIS only — this is why it runs here)
Before/while building `seo_harvest`, use REA + Ghidra on JARVIS to understand ScrapeBox's feature workflow for a **clean-room** build. Legal line: REA to UNDERSTAND the feature set only; copy **no** ScrapeBox code or resources into AgentDeck. ScrapeBox is a native Win32 (Delphi/C++) `.exe`, so expect Ghidra partial coverage (symbol/string names more than full logic), same as the Grok Bot REA pass. Steps: `mcp__rea__open_binary` on the ScrapeBox exe, `inspect_native_exports` / `list_strings` / `search_strings` for its harvest/SERP/proxy/addon feature names, and record the feature list as design intent for `seo_harvest`'s `action` set. Write findings to `A:\Second Brain\raw\research\YYYY-MM-DD-scrapebox-rea.md` (feature list + sources, no copied code). Do not distribute the evidence bundle.

---

## FEATURE 4 — Going Dark privacy mode (build last)

A privacy/anonymity toggle on Trevor's own hardware. Legitimate: local uncensored models, Tor-routed browser, VPN launch, hidden encrypted chats, telemetry off. It never relaxes the minors stop, never bundles illicit content, never bypasses bot/CAPTCHA protection.

The core lever already exists — Going Dark is a global OR over two existing switches, not a new routing path:
- Uncensored: `MainWindow.Runtime.cs:285` sets `needs.Explicit` (routes to `ModelCatalog.Uncensored`). Make it `(settings.GoingDark || uncensoredChats.Contains(project.Id)) && !ModelCatalog.Minor().IsMatch(prompt)`.
- Local-only: `MainWindow.Objective.cs:38 IsLocalOnly` -> add `|| settings.GoingDark`. This alone kills cloud agents, connectors, Gods Eye, and (by design) rented/borrowed GPUs. Image gen is already forced local by `IsLocalOnly`.

New `Settings` fields (append): `bool GoingDark=false, bool GoingDarkTor=false, string TorMode="browser", string TorDir="", string VpnClient="", string WireguardConf="", bool GoingDarkAllowRental=false, bool TelemetryOff=false`. New `Project` field: `bool Hidden=false`.

New partial `MainWindow.GoingDark.cs` with `ApplyGoingDark()` (called from `MainWindow.Settings.cs Save()` next to `ApplyJarvis()`). When on, coerce via a working copy (`Effective()`, so toggling off restores choices): `CaptureChats=false`, `BrainSearch=false`, cloud sync/publish off, personal-Chrome path off. UI (no em dashes): "Going Dark: local uncensored models only, hidden chats shown, browser through Tor, VPN enforced."

- **Hidden vault chats:** add `!p.Hidden || settings.GoingDark` filter in `MainWindow.Sidebar.cs RefreshSidebar`; exclude hidden chats from leak surfaces (`MainWindow.SecondBrain.cs:178`, `MainWindow.Cloud.cs:134,163`, `MainWindow.Sync.cs`, brain-search index). Encrypt hidden chats' `entries:{id}` blob with `Vault.Protect`/`Unprotect` (DPAPI, `Vault.cs:27-31`) on save, try-Unprotect-then-plain on load. A bare bool is not concealment — ship the DPAPI layer in the same change.
- **Tor:** WebView2 env is built once at `MainWindow.Workspace.cs:388-390` with `BrowserDriver.EnvironmentArguments` (`""`). Make it a computed property; when Going Dark + Tor, pass `--proxy-server="socks5://127.0.0.1:9150"` (9050 if bundled `tor.exe`) and `--host-resolver-rules="MAP * ~NOTFOUND , EXCLUDE 127.0.0.1"` (DNS-leak fix). **Load-bearing:** the env is memoized, so toggling Tor must dispose+recreate the WebView2 environment with a separate user-data dir (`data\webview-tor`) and reload the tab. Verify at runtime against `check.torproject.org` and surface the result — do not claim Tor protection you have not verified. Launch Tor via the pinned-download pattern (`NativeTools.FetchAsync` with a pinned version + SHA-256 from torproject.org, into `TorDir`, default `LocalAppData\AgentDeck\tor`), `Process.Start` + `ArgumentList`, loopback only, stop on toggle-off.
- **VPN:** launch the user's installed client via `Process.Start` + `ArgumentList` (Proton / `nordvpn -c` / `mullvad connect` / Windscribe / generic `wireguard /installtunnelservice <WireguardConf>`). Never read/log `.conf` contents or any credential. Status = read-only `NetworkInterface.GetAllNetworkInterfaces` poll shown in the panel. "Kill switch" = AgentDeck refuses its own network tool calls when no VPN adapter is up (`GoingDarkVpnKill`); do NOT claim a system-wide kill switch (that is the WireGuard `AllowedIPs=0.0.0.0/0` config, which is guidance).
- **Off-grid hardening:** in-app (local-only inference, uncensored-only, capture/brain/sync off, Tor browser, stop `FlightRecorder` writes under `TelemetryOff`, clear tor webview + temp dirs on toggle-off, DPAPI vault). Guidance-only panel text (do not do silently): OS/router DoH, Wi-Fi MAC randomization, BitLocker, WireGuard kill-switch config.

### Decisions baked in (Trevor can flip in Settings later)
- **Going Dark vs rental GPUs:** default is strictly local (max privacy; rented/borrowed GPUs excluded by the local-only gate). Add `GoingDarkAllowRental` (default false): when true, rented GPUs are allowed inside Going Dark WITH a clear one-time warning that prompts leave the machine to the rental provider. Do not silently allow cloud GPUs in Going Dark.
- **Local uncensored video:** Feature 2's local Wan/LTX path makes this real on JARVIS. In Going Dark, video uses the local path only; the cloud video providers are disabled (they would leak prompts). If no local video model is installed, say so rather than falling back to cloud.
- **VPN client:** Trevor sets `VpnClient` to whichever he actually uses (ask him; wire only that launcher). Supported strings: `proton|nord|mullvad|windscribe|wireguard`.

Smoke `GoingDarkChecks.cs`: toggle forces `IsLocalOnly` + `Explicit` globally; hidden chats excluded from capture/sync enumerations; minors stop still fires with Going Dark on. Register in `--all`.

---

## Finish protocol
1. Build order: Grok tools -> video -> SEO/AEO + Searchlight -> Going Dark. One commit each, attribution line included.
2. Before each commit run that feature's suite; before the final push run `--all` (expect ~2000+ checks) and the `--suites` meta-check.
3. Push `trevor/local-grok-upgrade:trevor/main` to `neal`. Do not merge to ToolerPrime, do not force-push.
4. If REA on ScrapeBox stalls on bundle limits (likely), report what it confirmed and proceed with the native `seo_harvest` build from the feature list — do not block on full decompilation.
5. Report back to Trevor: what shipped, test counts, and anything that needs his config (VPN client string, DataForSEO key, Tor/VPN install).
