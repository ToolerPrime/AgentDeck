# Project memory and continuation

Each project family (the main chat and its sessions) has one memory, saved as `project-memory:{id}` in the AgentDeck database. No other project reads it, and deleting the project deletes it. No model call is made to record, recall or hand off.

## Decision records

A memory item carries optional fields: topic, status (active, proposed, superseded, expired, revoked), authority (user, agent, import), reason, source link, review date, the id it supersedes, and pinned. Memory saved earlier loads unchanged.

- The same text is stored once.
- A new active decision on the same topic supersedes the old one. The old one stays as history.
- An agent's or import's decision never overrides the user's. It is stored as proposed.
- A reason is only what was written down (given, or a "because" clause). Otherwise the answer says no reason was recorded.
- Forget removes the text and leaves a hashed tombstone, so learning and import cannot add it again. The user can.
- Undo takes back the user's last change (one step). Until the next change, the undo slot still holds what was forgotten.

## Asking in chat

These whole, one-line messages are answered from the record, with a button to the source message or note. Anything else goes to the model.

- why did we choose X / why was that decided
- what did we decide about X
- record a decision about X: Y because Z
- change the decision about X to Y because Z
- for this run only, change the decision about X to Y
- forget the decision about X / pin that decision / unpin the decision about X
- undo that (only right after a memory change) / undo the last memory change

"That" means the decision last talked about in the chat, or the only one used in the last answer. When nothing is recorded the answer says so; it never looks in another project.

## What a prompt gets

Standing instructions, then pinned items, active decisions and the newest facts, then items that match the request, up to 3,500 characters. A resume checkpoint adds up to about 2,400, so a turn stays within 6,000. Superseded, proposed, expired and revoked items are not sent. Items from local-only chats never go to a cloud model. Mission Control lists the memory used in the last answer, with Why, Source, Pin, Forget and Undo.

When the record has nothing on a "why" question and Second Brain search is on, AgentDeck looks in the wiki notes that belong to the project: the file name starts with the project's or its folder's name, or the front matter says `project: name`. It reads lines under a Decisions heading and lines that start with "Decision". The answer names the note and has a button that opens it. Nothing is copied into the project's memory, and notes of other projects are not read for this.

## Facts and earlier messages

- An agent saves facts by ending a reply with a `memory` block, one line each. A saved agent keeps them in its own MEMORY.md, a saved team in its team notes, and any other chat in the project's memory as kind `fact`.
- `until 2027-01-05: ...` is no longer sent after that day. `forget: ...` takes a saved fact back, but never one the user typed, recorded or pinned.
- A fact from a chat kept on this PC is marked and never goes to a cloud model.
- Codex, Claude, Gemini, Grok and Droid get up to 40,000 characters of the recent chat, hosted models and large models on another computer up to 24,000. A model on this PC gets 12,000: the newest messages whole and the ones before them in short.
- Up to three older messages that share words with the request come along by themselves, from this chat (also after Compact) and from the other chats of the project. The `recall` tool searches the same places further back, and the saved facts.
- Neither ever looks in a hidden or archived chat or in another project. A chat kept on this PC is found only from one that stays here too, and a chat shared with a team finds only that team's chats.
- When Codex or Claude is on and the mode is not a local one, a message about more of the chat than a local model gets goes to them.

## Checkpoint and handoff

`project-checkpoint:{id}` records the goal, branch and commit, changed files, completed actions with their evidence (tool receipt, verified download, validation exit), failed attempts, open questions, decision ids, next step, provider and time. It is built from saved checklists, downloads and entries.

It is added to a prompt when the message asks to continue, or the last run stopped unfinished within a day. The checkout is compared first and differences are listed. Actions with a receipt are "already done, do not repeat". Actions that may have happened, including ones only the agent reported, are "unknown whether it happened: check first, never replay".

A usage-limit handoff sends the same section to the next provider and logs a receipt: how many facts the prompt holds, the decision ids and a hash, with no content. In team runs each step is given the active decisions with their ids.
