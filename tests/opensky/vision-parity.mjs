// node vision-parity.mjs <upstream root>: runs the real Opensky v0.9.9 modules and writes vision-golden.json for --desktopvision.
import { createRequire } from "node:module";
import { writeFileSync } from "node:fs";
import { resolve, join } from "node:path";

const root = resolve(process.argv[2] ?? "");
const require = createRequire(join(root, "app", "x.js"));
const { View, validRegion } = require("./zoom");
const { numberCommand, Numbers } = require("./controls/numbers");

// A fixed generator so the file only changes when upstream does.
let seed = 7;
const random = (n) => ((seed = (seed * 48271) % 2147483647) % n);

const regions = [];
const addRegion = (x, y, w, h) => regions.push({ x, y, w, h, valid: validRegion({ x, y, w, h }) });
for (const side of [9, 10, 11, 499, 500, 501]) { addRegion(0, 0, side, 20); addRegion(0, 0, 20, side); }
for (const [x, y] of [[0, 0], [-1, 0], [0, -1], [500, 500], [501, 500], [500, 501], [990, 990], [991, 0], [10.5, 0], [0, 0.25]]) { addRegion(x, y, 500, 500); addRegion(x, y, 10, 10); }
for (let i = 0; i < 20; i++) addRegion(random(1100) - 50, random(1100) - 50, random(560), random(560));

// translate is private to zoom.js, so it is reached the way the app reaches it: View.read with a region, then View.resolve.
const data = (n) => "data:image/png;base64," + Buffer.from([n, n, n]).toString("base64");
async function translate(region, point) {
  const bounds = { width: 1000, height: 1000 };
  const client = { frame: async () => data(1), zoom: async () => ({ image: data(2), frame: data(3), region, bounds }), act() {} };
  const view = new View(client);
  await view.read(() => true);
  const { box } = view.resolve([{ action: "zoom", ...region, effect: "none" }]);
  await view.read(() => true, box);
  try {
    const [step] = view.resolve([{ action: "click", ...point, effect: "none" }]).steps;
    return { x: step.x, y: step.y };
  } catch (error) {
    if (!/Invalid position/.test(error.message)) throw error;
    return null;
  }
}
const translations = [];
for (const region of [{ x: 0, y: 0, w: 500, h: 500 }, { x: 400, y: 300, w: 200, h: 150 }, { x: 990, y: 990, w: 10, h: 10 }, { x: 137, y: 611, w: 333, h: 77 }])
  for (const [x, y] of [[0, 0], [500, 500], [999, 999], [1000, 500], [500, 1000], [995, 0], [123.5, 876.25], [random(1001), random(1001)]])
    translations.push({ region, x, y, expected: await translate(region, { x, y }) });

// AgentDeck keeps its own voice parser (VoiceControl.Parse); `ours` marks what it answers differently, and why.
const said = ["show numbers", "show the numbers", "Show numbers.", "please show numbers", "Hey Opensky, please show numbers.", "can you show numbers",
  "hide numbers", "Hide the numbers!", "click 7", "Click 7.", "click number 7", "click seven", "click number twenty-one, please.", "click twenty one",
  "click forty eight", "click 48", "click 1", "click 49", "click 99", "click fifty", "click 0", "click 07", "click 4.5", "click 999", "click 7 and scroll",
  "click number five twice", "click", "type click 7", "label show numbers", "click the Save button", "show page numbers", "click nine", "click nineteen",
  "click zero", "click number one", "显示编号", "点击编号 2", "display numbers", "click control 4", "press 3", "repeat this workflow", "clear labels"];
const ours = {
  "please show numbers": [null, "no spoken filler words"], "Hey Opensky, please show numbers.": [null, "no Opensky wake phrase"],
  "can you show numbers": [null, "no spoken filler words"], "click number twenty-one, please.": [null, "no spoken filler words"],
  "click 49": ["49", "numbers run to 99, not 48"], "click 99": ["99", "numbers run to 99, not 48"], "click fifty": ["50", "numbers run to 99, not 48"],
  "click 07": ["7", "a leading zero is accepted"], "click 999": ["999", "no upper limit for digits; an unknown number finds no control"],
  "display numbers": ["show", "extra AgentDeck wording"], "click control 4": ["4", "extra AgentDeck wording"], "press 3": ["3", "extra AgentDeck wording"],
  "clear labels": ["hide", "extra AgentDeck wording"], "repeat this workflow": ["repeat", "AgentDeck only command"],
  "显示编号": [null, "English only"], "点击编号 2": [null, "English only"],
};
const commands = said.map((input) => {
  const value = numberCommand(input);
  const expected = value === undefined || value === 0 ? null : String(value);
  const [own, why] = ours[input] ?? [];
  return why ? { input, expected, ours: own, why } : { input, expected };
});

// layout is private to numbers.js, so it is reached through "show numbers" with a stand-in control source.
async function layout(items, size) {
  let points = [];
  const numbers = new Numbers({ guard: { signal: { aborted: false }, map: async () => items }, size: () => size, show: (p) => (points = p), hide() {} });
  await numbers.run("show");
  const targets = numbers.targets ?? [];
  numbers.clear(true);
  return { points, targets };
}
const layouts = [];
async function addLayout(width, height, items) {
  const scaled = items.map((i) => ({ ...i, x: Math.round(i.left + i.w / 2), y: Math.round(i.top + i.h / 2), role: "button" }));
  const { points, targets } = await layout(scaled, { width, height });
  layouts.push({ width, height, items: scaled.map(({ left, top, w, h, x, y }) => ({ left, top, w, h, x, y })), expected: points.map((p, n) => ({ index: scaled.indexOf(targets[n]), x: p.x, y: p.y })) });
}
await addLayout(1000, 800, [{ left: 100, top: 62.5, w: 60, h: 37.5 }, { left: 400, top: 62.5, w: 60, h: 37.5 }]);
await addLayout(1000, 800, [{ left: 0, top: 0, w: 10, h: 12.5 }, { left: 12, top: 0, w: 10, h: 12.5 }, { left: 990, top: 987.5, w: 10, h: 12.5 }]);
await addLayout(1000, 800, [0, 1, 2].map((i) => ({ left: 100 + i * 66, top: 62.5, w: 60, h: 37.5 })));
await addLayout(1000, 1000, [{ left: 100, top: 100, w: 60, h: 30 }, { left: 100, top: 100, w: 60, h: 30 }]);
await addLayout(1000, 1000, Array.from({ length: 60 }, (_, i) => ({ left: (i % 10) * 90 + 40, top: Math.floor(i / 10) * 100 + 40, w: 20, h: 20 })));
for (let n = 0; n < 20; n++)
  await addLayout([1000, 1568, 800][n % 3], [1000, 882, 600][n % 3], Array.from({ length: 3 + random(30) }, () => ({ left: random(940), top: random(940), w: 5 + random(55), h: 5 + random(40) })));

const golden = { source: "Opensky v0.9.9 (5002669de200)", regions, translations, commands, layouts };
writeFileSync(new URL("./vision-golden.json", import.meta.url), JSON.stringify(golden) + "\n");
console.log(Object.entries(golden).filter(([, v]) => Array.isArray(v)).map(([k, v]) => `${k} ${v.length}`).join(", "));
