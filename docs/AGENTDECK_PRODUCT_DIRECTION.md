# AgentDeck product direction

Confirmed by Trevor on December 9, 2026. Reference discussion: https://chatgpt.com/share/6b199181-ca40-83e9-ab39-1be72e8cf741

AgentDeck is an open-source, model-independent agent workspace. Its advantage should be effective routing of models, tools and consenting computers for the user's goal, rather than one permanently selected large model.

## Required behavior

- Establish the end goal and task requirements, including fresh research, browser target, images, image generation, files and commands. Keep the goal and bounded conversation context across model changes.
- Select models that can complete the requested action with the available tools and permissions. Then optimize for cost, latency, context capacity and available compute. Do not send tool work to a text-only worker or treat a skill document as a working tool.
- Discover local and authorized remote model inventories. A laptop can request inference from a home computer without moving the browser, terminal or project to that computer.
- Separate inference sharing from browser/computer-control permissions. The owner controls pairing, revocation, shared models, resource limits and which actions are available. Sharing is opt-in.
- Keep browser, terminal, files, changes and artifacts tied to the active task. Show the chosen model, compute device, tool target and reason for switching. Never report a remote or generated artifact that was not produced.
- Prefer a capable economical model for routine work, and escalate when a required capability or a verified failure calls for it. Existing provider pause, credits, usage and explicit-only policies remain binding.
- Apply the same routing to any supported task: research, writing, coding, documents, analysis, browser actions, generated media and recurring work. Trevor clarified that YouTube research was an example, not a product boundary or a special workflow.
- Combine requirements when a task spans tools (for example, research documentation, edit code, run checks and schedule a report). A project folder or coding keyword must not suppress a required browser or force an unrelated request into a worktree.
- Image-generation work must use a configured generation tool. A text model's ability to describe an image is not image-generation support.
- Routines can belong to the smart router or a saved agent. Users can request a routine in chat, see and manage schedules in the right panel, and review results and run history. Scheduled work uses the same model/compute routing as interactive work. It runs in its own chat, always asks before a change, and takes no answer within 30 minutes as No.

## Constraints and facts

- Existing platform: Windows x64, .NET 8 WPF. Preserve the current charcoal/mint design and operating workflows.
- Tailscale supplies private connectivity; Syncthing may synchronize chosen files. Neither combines RAM across computers or transfers another account's permission to control a device.
- Remote inference runs a complete model on the selected machine. Combining model layers/RAM across multiple machines is a separate distributed-tensor feature.
- Capability and memory decisions use discovered model metadata and measured availability. Model names, benchmark figures and hardware assertions in the reference conversation are not acceptance evidence.
- Keys and private machine configuration stay out of Git and shared project files.
