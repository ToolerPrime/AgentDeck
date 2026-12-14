# ADR 0004: Ultron is the primary agent, run as a pinned worker

Date: 2026-12-14. Status: accepted on branch `claude/ultron-primary`, not merged.

## Context

The owner asked for OpenUltron or OpenJarvis, whichever is better, as AgentDeck's primary agent. OpenUltron is a fork of OpenJarvis whose new work is an everyday PC agent. ADR 0001 kept OpenJarvis out of the process because AgentDeck already had each part; it has no equivalent of this agent loop.

## Decision

- Use OpenUltron's agent loop and tools from a pinned commit in a separate Python process that AgentDeck starts, over stdin and stdout. Do not copy its source into the repository, run its server or open a port.
- AgentDeck keeps the model choice, approvals, routing and stored secrets.
- Ultron leads only the work it is good at. The capability router still owns code, images, documents, connected apps and hard tasks.
- Ultron is off until set up, so existing installs behave as before after an update.

## Alternatives

- Port the loop to C#: no Python, but thousands of lines of browser and Windows automation to rewrite and then track.
- Run Ultron's own server: less code here, but a second store, a local port, its cloud default and no AgentDeck approvals.
- OpenJarvis instead: the same framework without the PC agent.

## Consequences

- Updating Ultron means changing the pinned commit and rerunning `tests/ultron/host_test.py`, because the worker replaces upstream internals by name.
- About 5,700 lines of young upstream code run with the user's rights. The worker's gate is the boundary, not a sandbox.
