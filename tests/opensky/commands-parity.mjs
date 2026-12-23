// Writes commands-golden.json from the real Opensky modules: node commands-parity.mjs <upstream root>
// Replayed by tests/AgentDeck.Smoke --desktopworkflows. Needs no npm install.
import { createRequire } from "node:module";
import { mkdtempSync, rmSync, writeFileSync, readFileSync } from "node:fs";
import { tmpdir } from "node:os";
import path from "node:path";

if (!process.argv[2]) throw Error("usage: node commands-parity.mjs <upstream root>");
if (process.platform !== "win32") throw Error("Generate on Windows: the app list and chords differ elsewhere.");
const root = path.resolve(process.argv[2]);
const require = createRequire(path.join(root, "app", "commands.js"));
const { local, cleanTranscript, normalizeShortcut } = require("./commands");
const { workflow } = require("./workflows");
const { learningCommand } = require("./workflow-learning");

const phrases = [
  "new tab", "open a new tab", "open new tab", "next tab", "previous tab", "last tab", "reopen closed tab", "reopen the last tab",
  "address bar", "select the address bar", "focus the address bar", "find on page", "find on this page", "zoom in", "zoom out", "reset zoom",
  "actual size", "page down", "page up", "select all", "copy selection", "copy the selection", "copy selected text", "bold the selection",
  "italicize selected text", "underline the selection", "go back", "go forward", "switch apps", "scroll to the top", "scroll to the bottom",
  "start of line", "end of line", "select to the start of the line", "select to the end of the line", "select previous word", "select next word",
  "go to next tab", "switch to the previous tab", "switch to tab 3", "tab 9", "go to tab 0", "press the left arrow", "press up arrow key",
  "scroll up", "scroll down", "scroll down a little", "scroll up a bit more", "scroll down more", "scroll up again", "scroll down 250", "scroll down 4000", "scroll sideways",
  "right click", "double-click", "take a screenshot", "screenshot", "click", "click the save button", "record 5 seconds", "record 20", "label Here",
];
const opens = ["calendar", "mail", "calculator", "notes", "files", "browser", "settings", "music", "camera", "spotify", "chrome", "slack", "textedit", "notepad",
  "edge", "word", "excel", "vscode", "whatsapp", "teams", "safari", "google chrome", "microsoft edge", "vs code", "file explorer", "finder", "system preferences",
  "desktop", "downloads", "documents", "pictures", "videos", "terminal", "regedit", "powershell", "cmd", "the calculator app", "my pictures folder", "up finder",
  "chrome folder", "downloads app", "steam", "chrome https://example.com"].map((n) => "open " + n);
const presses = ["enter", "control+enter", "Option + Arrow Right", "cmd+tab", "del", "Command A", "control a", "Shift Tab", "Command Shift P", "Ctrl page down",
  "command .", "primary+.", "ctrl+s", "win+r", "f5", "shift", "command", "a b", "shift tab twice", "control a and click", "ctrl ++ a", "+delete", "ctrl++a",
  "ctrl+enter+", "plus", "+", "enter then click", "enter and click", "space bar", "a+b", "page down", "alt+f4", "ctrl+alt+shift+meta+a", "escape"].map((p) => "press " + p);
const wrapped = ["new tab", "open calculator", "scroll down", "press enter", "select all"].flatMap((c) => [
  c.toUpperCase(), "  " + c + ".  ", "please " + c, "Hey Opensky, " + c, "Hey, Open Sky, can you " + c + "?", "could you " + c + " please", "don't " + c, c + " and then close it",
]);
const other = ["type hello world", "TYPE Keep  My Spacing.", "  type  x", "type ", "type press Command A", "press enter.", "press enter please", "Please press primary+.",
  "stop", "wait", "switch to the notepad window", "what is on my screen", "email Bob the report", "", "open", "scroll", "打开Chrome", "按向左键", "Desplázate hacia abajo"];
const sentences = [...new Set([...phrases, ...opens, ...presses, ...wrapped, ...other])];
const commands = sentences.map((input) => ({ input, expected: local(input, "auto") ?? null }));

const shortcuts = ["control+return", "Ctrl + Option + Del", "cmd+shift+p", "win+r", "opt+bs", "esc", "cr", "Space Bar", "arrow_right", "shift+pgdn", "alt+prior",
  "next", "equal", "dash", "forwardslash", "rightbracket", "+delete", "ctrl++a", "primary + +", "a+b"].map((input) => ({ input, expected: normalizeShortcut(input) }));
const transcripts = ["Scroll down.", "press primary+.", "press .", "run workflow note with .", "run workflow note with apples!", "type hi...", "open Chrome?"]
  .map((input) => ({ input, expected: cleanTranscript(input) }));
const learning = ["learn workflow find text", "learn workflow", "review workflow", "please review workflow {oops", "cancel workflow", "Hey, Open Sky, could you learn workflow a!",
  "Please learn workflow Select View", "learn workflow ../file", "learn workflow 8-view", "Explain how I can learn workflows", "learn workflows"]
  .map((input) => ({ input, expected: learningCommand(input) ?? null }));

const save = (name, ...lines) => `save workflow ${name} ${JSON.stringify(lines)}`;
const flows = [
  ["list workflows", save("find-text", "find on page", "type {{query}}"), "List workflows.", "Run workflow find text with Apples then press Enter.",
    save("find-text", "scroll down"), "delete workflow find-text", "run workflow find-text"],
  [save("sample", "new tab", "type {{one}}", "type {{two}}"), "run workflow sample", "run workflow sample with yes", 'run workflow sample {"one":"x","two":3}',
    'run workflow sample {"one":"x","two":"y","z":"a"}', 'run workflow sample {"one":"x","__proto__":"z"}', 'run workflow sample {"one":"{{two}}","two":"click"}', "run workflow sample ["],
  ["save workflow ../notes []", "save workflow sample [", save("a", "zoom in", "unknown"), save("b", "type store me"), save("c", "type {{bad name}}"),
    save("d", "press {{key}}"), save("e", "scroll down 4000"), save("f", ...Array(9).fill("wait")), save("g"), save("8x", "wait"), save("h".repeat(49), "wait"),
    save("i", "stop"), save("j", "wait 3 seconds"), save("k", "switch to notepad"), save("l", "wait", "Wait")],
  [save("states", "expect selected Page 1", "click Next", "wait for named checked items", "expect Reports"), "run workflow states",
    save("open-it", "open calculator", "open files"), "run workflow open-it", save("mail-it", "open calendar"), save("shot", "screenshot"), save("lbl", "label Here"),
    save("rec", "record 5 seconds"), save("long", "click " + "x".repeat(97)), save("by", "click {{target}}"), "run workflow by with " + "x".repeat(97), "run workflow by with Reports",
    save("secret", "type {{password}}")],
  [save("press it", "press enter", "click", "right click", "scroll up 212"), "run workflow press it", "Run Workflow press-it please", "delete workflow press-it now"],
  [{ text: save("v", "new tab"), voice: true }, { text: save("v", "new tab"), draft: true }, { text: "run workflow v", draft: true }, { text: "delete workflow v", voice: true },
    { text: "Run workflow v.", voice: true }, { text: "run workflow v with", voice: true }, "delete workflow v with x", "delete workflow v"],
];
const workflows = [];
for (const flow of flows) {
  const directory = mkdtempSync(path.join(tmpdir(), "workflow-parity-"));
  const calls = [];
  for (const entry of flow) {
    const { text, voice = false, draft = false } = typeof entry === "string" ? { text: entry } : entry;
    let steps = null;
    const call = { text, voice, draft, ok: true };
    try {
      const result = await workflow(text, { directory, voice, draft, guard: { signal: new AbortController().signal }, run: async (s) => { steps = s; } });
      if (steps) call.steps = steps.map((s) => ({ action: s.action, text: s.text, dy: s.dy, state: !!s.condition }));
      else call.result = result;
    } catch {
      call.ok = false;
    }
    calls.push(call);
  }
  rmSync(directory, { recursive: true, force: true });
  workflows.push(calls);
}
const out = new URL("./commands-golden.json", import.meta.url);
writeFileSync(out, JSON.stringify({ upstream: JSON.parse(readFileSync(path.join(root, "package.json"), "utf8")).version, commands, shortcuts, transcripts, learning, workflows }, null, 1) + "\n");
console.log(`${commands.length} sentences, ${workflows.flat().length} workflow commands, ${shortcuts.length + transcripts.length + learning.length} other cases`);
