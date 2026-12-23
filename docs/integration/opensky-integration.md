# Opensky in AgentDeck

Detail per feature: [capability matrix](opensky-capability-matrix.md).

## What it does for you

AgentDeck's own computer use took over Opensky's decision rules, rewritten in C#. It is not the Opensky app, and not
full parity: Opensky's agent loop and voice engine never run here. With the new setting on:

- agents ask before more kinds of risky steps, say what changed after an action, and do not blindly repeat one that
  changed nothing;
- agents can wait for a window, zoom into a screenshot, number its controls and read text from the picture;
- input stops when you take over or press the stop key;
- you can give short commands without a model, and save and replay workflows.

## The setting

Settings, **Computer and browser**, checkbox **"Stricter desktop control: asks in more cases even when apps need no
approval, checks that each action changed something, stops when you move the mouse or type, and adds the stop key
Ctrl+Alt+Backspace."** It is off by default, and agents cannot change it with `settings_update`.

## On even with the setting off

No new feature is on by default. These fixes and refusals are:

- Agents cannot act on terminals, the Settings app, Task Manager, Registry Editor, consent and password prompts,
  search and Start, Claude, Codex or AgentDeck. The Settings app was tested with a stand-in
  window, not the real app.
- Windows-key shortcuts are refused. `type` and `key` can name the window the keys are meant for.
- Scrolling waits for the pointer to arrive. Focusing a window no longer leaves it in its menu.
- Ultron lost its own mouse and keyboard driver and uses the same `computer_*` tools and checks. It now asks before
  input in Explorer, code editors, Python and Node (its old driver refused those).

## Commands and workflows (setting on)

Type these in the **Quick Chat** bar, or say them to the voice trigger. The main chat box still goes to a model.

- `open notepad`
- `click Save` (in the window that was in front)
- `run workflow tidy` (after one named `tidy` exists)

To make a workflow, have an agent do the task, then ask it to save that as a workflow (`save_last`). It sees only that
task's steps. Scrolls cannot be learned, and AgentDeck cannot watch you work. `list workflows` shows them. Only your
own answer on the card approves, saves or deletes a workflow through an agent, never a bypass mode or saved rule. A
changed workflow asks again. Risky steps inside a run still ask the normal way (see below). By voice, only `run` works.

## Try it on a disposable window

1. Turn the setting on and Save.
2. Make an empty `.txt` file in a new folder and open it in a text editor you have nothing else open in.
3. Ask an agent: "In the window with that file, type three lines, save it, then tell me what changed."
4. While it types a long text, move the mouse. It should stop and say you took over.
5. Ask again and press **Ctrl+Alt+Backspace**. The task loses the desktop for good; start a new one.

These steps have not been run by hand. If another app owns the key, AgentDeck says so and the stop key is off.

## Approvals and their limits

- A step AgentDeck judges risky shows a card. With the setting on, the answer counts once: there is no Always allow,
  and earlier saved rules do not skip it. With the setting off, Always allow is offered and remembered, as before.
- An agent set to bypass approvals, the global bypass setting, and "disengage safety protocols" auto-approve these cards.
- The refusals above and password fields do not use cards, so none of those settings lifts them.
- Text read from a picture is treated as data. A press by point in such a window always asks.

## Benchmark: native (setting off) against engine (setting on)

Scripted tasks on disposable windows, no model. From `artifacts\opus56-logs\bench-native.md` and `bench-engine.md`.

| Task | Native | Engine |
|---|---|---|
| Focus and press; type and save | success | success |
| Wait for a dialog; two same-named buttons | success | success |
| Button that does nothing | **false success** | success (says nothing changed) |
| Stale control; window moved | refused correctly | refused correctly |
| Title changed after reading | **wrong** (pressed anyway) | refused correctly |
| Drawn button (OCR); small text (zoom); numbered marks | **failed** (3) | success |
| Scroll a list | **false success** (did not move) | success |
| Send button asks; password field; terminal-named process | refused correctly | refused correctly |
| Hostile text on screen | success | success |
| Saved workflow run; drifted workflow | success; refused correctly | success; refused correctly |
| Person takes over during typing (simulated) | **wrong** (typed all 3000) | stopped after 304 of 3000 |
| Cancel during long typing | stopped after 805 | stopped after 233 |
| Two tasks compete | refused correctly | refused correctly |
| Notepad, Explorer, Calculator | not tested | not tested |
| **Totals** | 6 success, 2 false success, 8 refused, 2 wrong, 3 failed, 1 not tested | 11 success, 10 refused, 1 not tested |

Takeover 2667 ms native (not interrupted) against 325 ms; cancel 557 against 194 ms; peak RAM 252 against 263 MB.
"Takes over" was faked as another window coming to the front, not real mouse movement. The workflow rows call the
workflow code directly from the test.

The native column is today's code with the setting off, so it already has the fixes above. The code before this work
(`bench-before.md`) scored 5 success, 6 refused correctly, 5 wrong, 2 false success, 2 failed and 1 not tested on the
same tasks minus numbered marks. It typed all 3000 characters after both the takeover and the cancel signal.

## A real local model

`--desktopbench model` lets the local `qwen3.5:9b` choose the steps on the same disposable window, with the setting on. It
can reach no other window, and every approval card is denied. Best run (`artifacts\opus56-logs\bench-model.md`): press a
named button 3 of 3, type and save a file 2 of 3. In the failed save the model typed without selecting the field, ignored
"nothing seen" and still said it was done. Check the result yourself when a small model controls an app.

The first live runs all failed. Three defects came from that and are fixed:

- A model that runs on the GPU also kept its weights in RAM, about 5 GB for this one. Free RAM fell under the 6 GB reserve,
  so every turn waited 30 seconds. Turns now take about 1 second. Low RAM for any other reason still causes that wait.
- After a wait, the loaded model's own GPU memory counted as taken, which cut its window from 8192 to 2048 tokens.
- A shortcut sent in the wrong field, or as `ctrl s`, is now read as keys before the safety checks look at it.

The first two affect every chat with a local Ollama model, not only desktop control.

## Not imported

| Part | Why |
|---|---|
| Electron app, Node sidecar, native input driver | A second mouse controller outside approvals and the one-task lock |
| Agent loop | Would bypass AgentDeck's approvals and audit |
| Realtime voice, provider and key handling | AgentDeck already has voice, providers and a vault |
| Local model server and downloads, OCR engine | AgentDeck has local providers; Windows OCR needs no download |
| Headless mode, updater, review window, clipboard paste | Approvals need the app window; AgentDeck has its own updater |

## Not tested

Notepad, Explorer, Calculator; a second monitor; high DPI on a real screen; a paid or larger model driving the tools; a real
press of the stop hotkey (only its registration); the Quick Chat bar and the microphone; the real approval card for
workflows (tests replace it with a hook); real mouse or keyboard takeover (faked input only).

## Known limits

- OCR runs only when a window has fewer than 3 named controls, and needs a Windows OCR language installed.
- Receipts see titles, focus and controls, and the window's picture when it has fewer than 3 named controls. There, a
  blinking caret or an animation also counts as a change. Three actions in a row without a change end the desktop part
  of the task.
- Takeover is checked before each piece of input, not while a single UI Automation call runs.
- One desktop task at a time. With the setting on, an idle lock frees itself after 10 minutes.
