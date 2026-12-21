# W900 refinement workflow

The AgentDeck skill orchestrates the deterministic runner via its normal Terminal tool and permission mode. The runner uses Blender locally and optionally an explicitly configured OpenAI-compatible vision inference endpoint. The 32B+ model must already be deployed by its operator; no automatic purchase, model download, or external image upload occurs. A Qwen2.5-VL-32B-Instruct deployment is one example of a suitable endpoint, not a tested or installed model here. The endpoint response must identify the exact requested model; that is not independent proof of model parameter count.

## Local test

```powershell
python .\Blender\refine.py --source '.\w900_reefer.blend' --run '.\w900-next-run' --iterations 3
```

Run from the AgentDeck installation output directory or src/AgentDeck. Use a new run directory each time. `--no-render` skips rendering only for offline geometry tests. `--proposal-file` accepts a JSON file with a typed proposal for controlled testing. The initial target is an approximate front-photo measurement, not a factory dimension or whole-truck visual similarity metric.

## Blender MCP (optional backend)

1. Run the same command with `--prepare-mcp` to create the isolated input. Open `isolated-input.blend` in a separate Blender instance; use the official Blender MCP addon on loopback port 9877 (or configure `--mcp-port` to match a dedicated instance). Do not expose the MCP listener publicly.
2. Invoke the local test command with `--backend mcp`. The worker refuses if the active file is not the expected isolated run file. The script transmits only a trusted local worker and a typed job, never source from the vision model. If connection fails, no fallback runs against another scene.

## Remote vision GPU

Use the same run command with `--endpoint https://YOUR_APPROVED_HOST/v1/chat/completions --model YOUR_EXACT_MODEL_ID --allow-remote-images`. Set the endpoint key in the environment beforehand, not in the prompt or a command history. The selected reference image and two local draft renders are the only image inputs sent. No API key is needed for an authenticated local tunnel. A model must return exact JSON typed scale edits; the response's model ID must match. Model identification does not independently verify GPU or weights. Never expose Blender MCP to the GPU. If a paid instance is necessary, confirm provider, price and maximum runtime first.

## Acceptance and source of truth

Every pass starts from the last accepted candidate and checks object set, vertex counts, protected mesh bounds, finite geometry, front envelope, per-metric non-regression and strictly improved normalized score. Stop at tolerance, rejected proposal, or iteration limit; keep logs and candidates. `accepted.blend` is the accepted mesh snapshot, not a rewrite of build_w900.py. `report.json` contains the exact typed accepted transforms, which may be replayed against a freshly rebuilt matching model using the worker. Morphology beyond the grille, texture, topology quality, and physical clearance require additional calibrated references and gates; do not call this 1:1. MCP and remote-host integration require real endpoint testing.

Set the reference path in a copy of targets.json before using the optional remote workflow. Pass the copy with --targets.
