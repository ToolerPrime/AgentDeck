# Local model evidence for routing

Inventory snapshot from December 20, 2026. Ollama's 13 tags map to four model sources. LM Studio lists 13 language model IDs plus a separate embedding model. These counts include aliases. No weights were loaded for this review.

## What to try first

Use the cheapest eligible route with a verified result for the same task and runtime. Compare cold start, time to first answer, total time, peak memory and retries. A short prompt can still require a connector. Count a task as successful only when the intended result can be checked. Background authentication, installing a tool and displaying a plan do not count.

The numbers below describe published checkpoints under different evaluation setups. They do not rank local builds against each other. Model names identify probable families only. Changes in quantization, chat template, context, tuning or tool parser require new tests. A **yes** in the tools column means the runtime advertised support at inventory time.

| LM Studio model IDs | Tools | Candidate tasks and evidence |
|---|---|---|
| `qwen4-35b-a3b`, `qwen4-35b-a3b-uncensored` | No for both | Evaluate difficult code planning, visual design briefs and long multi-step analysis. The [Qwen4 card](https://huggingface.co/Qwen/Qwen4-35B-A3B) lists Terminal-Bench 4.1 at 21.2 and DeepSWE at 61.8. The modified build has no comparable score here. The regular local model is 32.94 GB on disk. Avoid cold starts for page lookups. |
| `nanbeige4.3-3b` | No | Trial short structured extraction and offline reasoning. The [publisher](https://huggingface.co/Nanbeige/Nanbeige4.3-3B) reports 68.57 on Terminal-Bench 2.1 and 12.15 on 4.1. Repeated transformer passes may affect latency. Test the local parser before using it as an agent. |
| `inkling-2-mini` | No | Compare document synthesis, code review and long-context analysis. [Red Hat](https://huggingface.co/RedHatAI/Inkling-2-Mini) reports 79.0% BrowseComp with compaction and 48.2% DeepSWE v1.1. It has 26.4B total parameters despite activating 5.4B. |
| `ornith-1.5-9b-abliterated` | Yes | Candidate small code and tool worker. The [base model](https://huggingface.co/ornith-ai/Ornith-1.5-9B) reports 47.5 SWE-bench Pro and 46.2 Terminal-Bench 2.1 with Terminus-2. Verify modified weights and parser separately. |
| `huihui-qwen3.8-27b-abliterated` | Yes | Evaluate difficult debugging and technical research. [Base Qwen3.8](https://huggingface.co/Qwen/Qwen3.8-27B) reports 61.7 SWE-bench Pro. Use a measured quality gain to justify the memory cost. |
| `qwen/qwen3-coder-30b` | Yes | Specialist candidate for repository changes, tests and repair. [Qwen3-Coder](https://huggingface.co/Qwen/Qwen3-Coder-30B-A3B-Instruct) documents its own function-call format. Check tool parsing and patch validity. |
| `huihui-qwen3-vl-8b-instruct-abliterated` | Yes | Test screenshot interpretation, OCR and interface navigation. [Qwen3-VL](https://huggingface.co/Qwen/Qwen3-VL-8B-Instruct) describes visual navigation and code from screenshots. Ollama results below do not automatically transfer. |
| `huihui-qwen3-14b-abliterated-v2@q4_k_m`, `huihui-qwen3-14b-abliterated-v2@q4_k_s` | No for both | Test brand voice, blog drafts, dialogue and revisions using a fixed writing brief. [Qwen3-14B](https://huggingface.co/Qwen/Qwen3-14B) describes creative writing and optional thinking. Score factual edits separately from style. |
| `google/gemma-4-12b-qat`, `gemma-4-12b-it-abliterated-uncensored` | Yes for both | Compare general writing, document extraction and image understanding. [Google's family table](https://huggingface.co/google/gemma-4-12B-it-qat-w4a16-ct) lists the 12B Unified model at 69.0% on Tau2 average. Validate each build independently. |
| `huihui-gemma-4-26b-a4b-it-qat-unquantized-abliterated` | Yes | Candidate for more demanding multimodal summaries. The same [family table](https://huggingface.co/google/gemma-4-12B-it-qat-w4a16-ct) gives 26B A4B 68.2% on Tau2 average. Larger total size alone does not establish a tool advantage. |

Reserve `text-embedding-nomic-embed-text-v1.5` for retrieval embeddings. For visual generation, select a separate renderer and workflow. A vision model can interpret a reference, write a shot list or critique output without having the ability to render images or video.

## Ollama tags and direct evidence

Tags omit the default `:latest` suffix. The December 19 local checks covered terminal, Second Brain, local GitHub status and browser. They cannot establish authorization or performance on live Gmail and Drive. Keep statistics per exact runtime and template.

| Source | Tags sharing the model source | Local evidence |
|---|---|---|
| Qwen3.8 27B | `huihuiqwen38`, `huihui-qwen3.8-27b`, `agentdeck-hermes-029f31fde3e6ea26:64k`, `agentdeck-hermes-e31dd1c84246b862:64k` | All advertise tools. No exact four-check pass established here. |
| Qwen3-VL 8B | `huihuiqwenvl`, `huihui-qwen3-vl-8b`, `agentdeck-hermes-7b34db19efa60c90:64k`, `agentdeck-hermes-66f10999b817e2ad:64k` | All advertise tools. The configured `huihuiqwenvl` passed 4/4 directly, 4/4 with Hermes and 4/4 with Jarvis using synthetic audio. First local candidate for those tested tasks. |
| Qwen3 14B Q4_K_S | `agentdeck-qwen14-tools`, `huihuiqwen14s`, `huihui-qwen3-14b:q4_k_s` | First two advertise tools. The tools alias passed 4/4 while `huihuiqwen14s` failed 0/4. The raw tag omits tool support. |
| Qwen3 14B Q4_K_M | `huihuiqwen14`, `huihui-qwen3-14b:q4_k_m` | Only the first advertises tools. Compare on writing before escalating to a larger local model. |

## What the public reports can establish

- [Hugging Face community testing](https://huggingface.co/Qwen/Qwen4-35B-A3B/discussions/167) measures repeated responses over 269 local turns. [One Reddit user](https://www.reddit.com/r/LocalLLM/comments/1ynca8r/running_qwen435ba3b_as_a_local_agent_executor/) reports intermittent failures on multistep Qwen4 tasks with a different quantization. Test both repeated output and verified actions.
- [LocalLLaMA discussion of Qwen3-Coder with Cline](https://www.reddit.com/r/LocalLLaMA/comments/1n3ldon/qwen3coder_is_mind_blowing_on_local_hardware/) includes positive coding reports alongside tool formatting problems. These anecdotes suggest regression cases and carry no numerical weight.
- [Andon Labs Make Me a Million-Bench](https://andonlabs.com/evals/mmm-bench) tested three hosted models running five businesses each. None made a profit. GPT-6.2 Astra lost the least while making no sales. This is a reason to track outcomes and costs together. It supplies no score for these installed local builds or for other Astra versions.


## What happens on this PC

The original category study still informs math, design, fact checking and social research. Hermes is an execution layer for compatible tools. Its adapter cannot take hosted connector requests here. Google Drive and Gmail require a connected, authorized Claude or Codex route. A missing connection needs the connection flow. Changing models alone cannot confer permission.

For ordinary Auto chat, a recognized greeting can finish inside AgentDeck. Other tasks pass through capability, context, access and provider checks. An explicit model pin, a fixed effort, local-only mode, Token-max, quality-first or a dedicated worker can change the choices below. Models listed by a CLI are candidates, subject to authentication and remaining quota.

| Task | Hosted starting point when needed | Reason |
|---|---|---|
| Single page, inbox list, formatting | [Luna](https://openai.com/index/introducing-gpt-6-sol-and-luna/) or [Haiku](https://www.anthropic.com/claude-haiku-5-5) | Low effort for a bounded read. Haiku uses its own default effort. |
| Blog, creative script, code explanation, multi-step tool work | GPT-6.2 Sol or [Sonnet](https://www.anthropic.com/claude-sonnet-5-5) | Standard effort. A request for a video script should not start a render. |
| Screen and visual tasks | [GPT-6.1 Terra](https://openai.com/index/introducing-gpt-6-1-terra/) | Prefer on the standard Codex route when advertised. Test computer use separately from ordinary web navigation. |
| Building a game, complex debugging, in-depth research | [Astra](https://openai.com/index/introducing-gpt-6-3-astra/) or [Opus](https://www.anthropic.com/claude-opus-5-5) | High effort. A hard task does not automatically request maximum effort. |

Codex's visible cache also lists GPT-6.2 Astra, 6 Astra, 6.1 Sol, 6 Sol and 5.6 Luna. An unsupported selection can step to a listed model near the requested tier. Hidden reserve and automatic review IDs are excluded. Claude's catalog includes Fable 5.2 as a manual option. A provider reaching the configured usage threshold sits out until its usage window resets. If a new limit appears mid-turn, a backup must pass the same capability checks. Automatic quota retry skips connectors, pinned choices, and turns with recorded tool calls to avoid duplicate actions.

Local ranking uses small task preferences, recent per-runtime successes and model-attributable failures, broad capability history, loaded state, size, endpoint latency and median completion time after three successes in that task. Only the task category is added to routing history. Old records still count for general capability. A completed writing run measures completion, not editorial quality. The coefficients are engineering estimates. There is no online benchmark feed or claim that every candidate was tested. For routine automatic work, avoid cold starts at 20B parameters or 16 GiB of weights when a smaller eligible candidate or enabled subscription is available. This is not a hard RAM cap.

## Rendering choices

| Output | Compatible workflow to prefer |
|---|---|
| Cartoon, comic or illustration | Style-matched SDXL checkpoint, otherwise the SDXL base when available |
| Photographic still | [Z-Image Turbo](https://huggingface.co/Tongyi-MAI/Z-Image-Turbo) |
| Poster with lettering | Ideogram when supported |
| General image | FLUX.2 Klein when available |
| Silent cartoon or realistic clip | [Wan 2.2 TI2V 5B](https://huggingface.co/Wan-AI/Wan2.2-TI2V-5B), preferring a style-specific variant when installed |
| Dialogue, synchronized sound | [LTX 2.5](https://huggingface.co/Lightricks/LTX-2.5) with the required encoder and VAEs |

The inventory includes the general Wan TI2V 5B Q8 and LTX 2.5 22B distilled Q4. No dedicated cartoon video checkpoint was confirmed. The presence of Qwen Image, MiniMax or Wan I2V files alone does not establish a working graph. Renderer selection was tested with fixtures. A blind comparison using identical prompts, aspect ratios and durations is still needed to establish visual quality. Named models and configured providers can override defaults.

## Context switching on an RTX 5070 with 12 GB

A short Ollama probe asked nemotron-3-nano:4b to select a synthetic lookup function with order 482. All four selections were correct. No external order system was contacted.

| Window | Request | Total | Load | Ollama reported VRAM |
|---|---|---:|---:|---:|
| 8K | Cold | 10.318 s | 8.618 s | 2818 MiB |
| 8K | Repeat | 0.235 s | 0.019 s | 2818 MiB |
| 32K | Switch | 7.720 s | 7.181 s | 3083 MiB |
| 32K | Repeat | 0.207 s | 0.004 s | 3083 MiB |

Single observations with a repeated prompt. Reported VRAM refers to model allocation, excluding other processes. Use the same warm context for chat and tools, grow on demand within the estimated GPU budget and reassess after idle expiry. The estimate cannot guarantee residency. Ollama's [memory settings](https://docs.ollama.com/faq) also affect the result.

[TensorFold supports Windows](https://github.com/ashhart/TensorFold/blob/main/docs/WINDOWS.md). Check the [supported checkpoints](https://github.com/ashhart/TensorFold/blob/main/docs/supported-models.md) before testing another backend. A nominal 27 billion weights at four bits takes about 12.57 GiB before cache, runtime buffers or a draft model. Test that configuration on a larger GPU. Compare the latency of one request separately from [aggregate throughput across streams](https://ai.satyajit.si/articles/qwen3-8-27b-throughput-week).

## Automatic local context sizing

AgentDeck budgets local context by runtime for both sessions and named agents.

- Ollama starts with a small window, reuses a recent compatible resident context and grows when the request would leave less than 1,024 tokens for a reply. Tool runs trim older results first. The conservative GPU estimate caps new windows at 32K. CPU fallback, loaded weights, image size and tokenization can still affect latency.
- LM Studio with the lms CLI and /api/v1/models reuses a compatible instance or starts a uniquely named instance with a 120-second idle expiry. Unload targets that identifier only. AgentDeck will not resize a user-managed instance. Older servers without load controls use their own settings.
- Managed llama.cpp uses its running server context for tool budgeting. External servers use their own reported limits. Hermes keeps its required context check.

## Optional TensorFold endpoint

Start a compatible [TensorFold server](https://github.com/ashhart/TensorFold/blob/main/docs/quickstart.md) on loopback. Under Settings, Local servers, choose Detect and save. The default is http://127.0.0.1:8080/v1/. If llama.cpp already occupies that port, use a separate port and enter the URL manually. AgentDeck recognizes the [native capability metadata](https://github.com/ashhart/TensorFold/blob/main/docs/api.md) and sends chat requests through the existing OpenAI-compatible client. This does not install a runtime, convert Ollama weights or allocate a rental. Test tool calls for the selected checkpoint before relying on them.
