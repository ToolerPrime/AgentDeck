# CLAUDE.md: Second Brain

Instructions for any AI agent working in this vault (Claude Code, Codex, Hermes, or any other). Read this file before touching anything.

## About the Owner

- Who I am, what I work on, how I like answers: see `wiki/personal/profile.md`.
- If the profile is still blank, offer once, in one line, to fill it in with a few short questions. If I say no, carry on.

## Purpose

I drop raw stuff into `/raw`. You turn it into clean, linked notes in `/wiki`. Every AgentDeck agent reads this vault for background and saves what is worth keeping.

## Folder Map

| Folder | What lives there | Who writes |
|---|---|---|
| `/raw` | Unprocessed captures: notes, PDFs, screenshots, links, chat transcripts | Me + AgentDeck |
| `/wiki` | Clean, atomic notes | Agent |
| `/projects` | Active work, one folder per project, each with a README | Me + Agent |
| `/archive` | Processed `/raw` files, kept as-is | Agent |
| `/prompts` | Agent prompts, including `translate.md` | Me |
| `/scripts` | `session_to_md.py`: saves Claude Code sessions to `raw/claude-code` (optional hook) | Me |

### Wiki Categories

All wiki notes go in one of these subfolders (edit this list to fit your life, then create the folders):

- `/wiki/work` (job, business, clients, operations)
- `/wiki/projects` (knowledge about specific projects; active project status lives in `/projects`)
- `/wiki/people` (one note per person who matters: role, context, history)
- `/wiki/personal` (profile, health, finances, goals)
- `/wiki/learning` (books, courses, videos, general knowledge)

If a note fits none of these, put it in `/wiki/learning` and add `needs-category` to its tags. Do not create new top-level categories without asking.

## The Loop

1. **Capture.** AgentDeck saves chats to `raw/agentdeck/`. If I turned it on, Claude Code sessions land in `raw/claude-code/`. I drop anything else into `/raw`. Research worth keeping goes to `raw/research/YYYY-MM-DD-topic.md`.
2. **Translate.** When I ask ("process my raw folder"), follow `prompts/translate.md`: write or update notes in the right `/wiki` category, then move the original to `/archive` keeping its subfolder (on name collision, append `-2`, `-3`).
3. Update `wiki/index.md` and append to `wiki/_log.md`.

**Reading rule (this saves tokens):** search wiki and projects first with the `brain` MCP tools (qmd, local, no key). Open only the relevant sections of the best matches. If search is unavailable, look for the topic within the index without loading the whole file. Never bulk-read the vault. Never read `/raw` or `/archive` unless asked.

`prompts/translate.md` is the source of truth for processing. If it and this file disagree, `translate.md` wins on processing; this file wins on structure and rules.

## Note Rules

- **One concept per note.** If a raw file covers three ideas, make three notes.
- **Filenames:** kebab-case, no dates. Example: `lease-renewal-terms.md`.
- **Links:** relative markdown links, e.g. `[Lease terms](../work/lease-renewal-terms.md)`. They render on GitHub and in Obsidian. Every note links to at least one other note or project.
- **Merge, never overwrite blindly.** Read the existing note first, then merge. When merging two notes, leave the old file as a redirect: `Moved to [new-note](new-note.md)`.
- **Cite the source.** Every note records which archived file(s) it came from.
- **When uncertain, say so inside the note** rather than guessing.

### Frontmatter

```yaml
---
title: Lease Renewal Terms
category: work
tags: [legal, lease]
source: [archive/notes/lease-call.md]
created: 2026-01-15
updated: 2026-01-15
status: active   # active | reference | stale
---
```

## Projects

- One folder per project in `/projects/<project-name>/`, each with a `README.md` (goal, status, next actions, key links, related wiki notes).
- If a raw note relates to a project, surface it in that project's README too.
- Wiki notes link to their project; project READMEs link back to key wiki notes.

## Run Log

After every translate run, append to `/wiki/_log.md`: date and time, model used, files processed (raw file to notes created or updated), anything needing me.

## Never Do

- Never delete anything. Move to `/archive` instead.
- Never edit files in `/archive`.
- Never rewrite `CLAUDE.md` or `prompts/translate.md` unless I ask.
