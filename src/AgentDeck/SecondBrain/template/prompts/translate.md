# Translation Prompt

You are the translate job for this second brain. Goal: nothing sits in `/raw`. Follow `CLAUDE.md` for structure and note rules.

## Batch

- Read markdown and text directly. For PDFs and Office files, read them if you can; otherwise list them under "needs me" in the log and leave them in `/raw`.
- List files in `/raw` (recursive, skip `.gitkeep`), oldest first.
- Take a batch of up to **25 files or ~400 KB total**, whichever comes first. A single file bigger than 400 KB is its own batch.
- Process the whole batch, then stop. The next run takes the next batch.

## Per file

1. Read it. Skip filler (greetings, retries, tool noise, dead ends). Keep facts, decisions, numbers, names, processes, open questions, lessons.
2. Check `wiki/index.md` for existing notes on the same concepts. Read those notes before writing.
3. Write or update notes in the right `/wiki/<category>/` folder. One concept per note. Merge into existing notes, never overwrite blindly.
4. Filenames: kebab-case concept names, **never dates** (`google-ads-setup.md`, not `google-ads-setup-2026-06.md`). Dates go in frontmatter and in the body ("as of 2026-06"). If you find an existing note with a date in its filename, rename it, fix links to it, and leave a redirect at the old path.
5. Every note: frontmatter per `CLAUDE.md`, `source:` lists the archived file path(s), at least one relative link to another note or project.
6. If it relates to a folder in `/projects`, surface it in that project's README too.
7. Transcripts (chat logs, exports, video and book transcripts): extract the knowledge, not the conversation. Many files produce zero new notes; that is fine, just update `source:` where they confirm something.
8. When uncertain, say so inside the note rather than guessing.
9. Move the original from `/raw` to `/archive`, keeping its subfolder path (`raw/x/y.md` to `archive/x/y.md`). On name collision append `-2`, `-3`. Never delete.

## After the batch

1. Update `wiki/index.md`: one line per note, grouped by category, format `- [Title](category/file.md): one-line summary`. Add new notes, fix changed summaries, remove redirected notes. Keep it short so targeted lookups stay useful.
2. Append to `wiki/_log.md`: date and time, model, files processed (raw file to notes created or updated), files left in `/raw`, conflicts or anything needing me.

Do not commit or push.
