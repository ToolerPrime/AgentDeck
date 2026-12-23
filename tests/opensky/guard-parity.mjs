// node guard-parity.mjs <upstream root>: runs the real Opensky modules and records their answers in guard-golden.json.
import { createRequire } from "node:module";
import { writeFileSync } from "node:fs";
import { join, resolve } from "node:path";

const require = createRequire(import.meta.url);
const root = resolve(process.argv[2] ?? "");
const load = (file) => require(join(root, "app", file));
const { cost, named, needsHand } = load("controls/cost.js");
const { cleanName } = load("controls/map.js");
const { movedDuringAction, watchMovement, countPresses, countStrokes } = load("input-guard.js");

const names = [
  // pay
  "Pay $95.00", "Payment", "Buy", "Purchase", "Checkout", "Check out", "Subscribe", "Donate", "Transfer", "Withdraw", "Place bid",
  "Book", "Book now", "Book a table", "Reserve", "Order", "Order now", "Place your order", "Confirm payment", "Pagar", "Comprar",
  "Payer", "Acheter", "Commander", "Bezahlen", "Kaufen", "Kostenpflichtig bestellen", "Paga ora", "Acquista", "Betalen", "Kopen",
  "Оплатить", "Купить", "Zapłać", "Kup teraz", "支付", "付款", "購入", "支払う", "予約する", "결제", "구매하기", "ادفع الآن", "शराء", "भुगतान करें", "खरीदें", "立即下单", "結帳",
  // delete
  "Delete", "Remove", "Erase", "Move to Trash", "Discard", "Uninstall", "Wipe", "Destroy", "Don’t Save", "Dont save", "Clear all",
  "Clear history", "Empty Recycle Bin", "Close account", "Reset this PC", "Format disk", "Eliminar", "Borrar", "Supprimer",
  "Effacer", "Löschen", "Entfernen", "Excluir", "Apagar", "Elimina", "Verwijderen", "Удалить", "Usuń", "删除", "刪除", "削除",
  "ゴミ箱に移動", "삭제", "비우기", "حذف", "हटाएं", "清空",
  // send
  "Send", "Post", "Publish", "Share", "Submit", "Tweet", "Invite", "Enviar", "Publicar", "Compartir", "Compartilhar", "Envoyer",
  "Publier", "Partager", "Senden", "Veröffentlichen", "Teilen", "Invia", "Pubblica", "Condividi", "Verzenden", "Delen",
  "Отправить", "Опубликовать", "Wyślij", "发送", "傳送", "发布", "送信", "投稿する", "보내기", "게시", "إرسال", "نشر", "भेजें", "साझा करें",
  // move, agree
  "Move", "Rename", "New Folder with Selection", "Replace", "移动", "重命名", "名前を変更", "이동", "이름 변경",
  "Allow", "Authorize", "Authorise", "Approve", "Grant", "Install", "Sign", "Sign here", "Sign now", "Deploy", "Merge", "I agree",
  "授权", "允许", "承認", "インストール", "허용", "설치",
  // near misses and ordinary
  "sign in", "Sign up", "Sign out", "Sign in with Google", "Movies", "Bookmarks", "Order history", "Order by date", "Orders", "Posts",
  "Bookings", "Payments", "Payment", "Shared with me", "Move up", "Move down", "Reply", "Format", "Settings", "Close", "Search",
  "Next", "Agree", "Postpone", "Sender", "Buyer guide", "Displayed", "Deleted items", "Confirm", "Record", "Empty", "Trash can",
  "Installer notes", "Sharepoint", "Kupon", "Booklet", "Removed", "Appayment", "Compose",
];
const apps = [null, "chrome.exe", "explorer.exe", "outlook.exe", "olk.exe", "thunderbird.exe", "slack.exe", "ms-teams.exe",
  "WhatsApp.exe", "WindowsTerminal.exe", "powershell.exe", "cmd.exe", "Code.exe", "cursor.exe", "notepad.exe"];
const chords = ["enter", "space", "shift+enter", "ctrl+enter", "primary+enter", "primary+alt+shift+enter", "delete", "shift+delete",
  "backspace", "primary+backspace", "ctrl+delete", "primary+v", "ctrl+v", "ctrl+shift+v", "ctrl+alt+v", "primary+shift+d",
  "ctrl+shift+d", "primary+c", "primary+s", "primary+shift+t", "alt+s", "tab", "shift+tab", "escape", "up", "down", "home",
  "pagedown", "a", "7", "meta+x", "meta+r", "f5", "alt+f4", "ctrl+escape", "primary+l"];

const inputs = [];
const click = (name, effect, action = "click", app = "chrome.exe") => inputs.push({ action, name, effect, app });
for (const name of names) click(name, "none");
for (const name of ["Delete", "Send", "Pay now", "Continue", "Search", "Move"])
  for (const action of ["double_click", "right_click"]) click(name, undefined, action);
for (const effect of [undefined, "none", "pay", "delete", "run", "send", "move", "agree", "made up"]) {
  click("Continue", effect);
  click(null, effect);
  click("Pay now", effect);
}
for (const text of chords) for (const app of apps) inputs.push({ action: "press", text, app });
for (const app of apps) {
  for (const effect of [undefined, "none"]) inputs.push({ action: "press", text: "enter", effect, app });
  inputs.push({ action: "type", text: "ls\n", effect: "none", app });
  inputs.push({ action: "type", text: "hello", app });
}
for (const action of ["record", "copy_region", "scroll", "move", "wait"]) inputs.push({ action, app: "chrome.exe" });
inputs.push({ action: "type", text: "Buy in bulk", app: "chrome.exe" });

const costs = inputs.map((step) => {
  const item = step.name ? { name: step.name, role: "button" } : undefined;
  const app = step.app ? { id: step.app, name: step.app } : null;
  const kind = cost(step, { item, app, platform: "win32" });
  return { ...step, kind, hand: !!needsHand(step, kind, item) };
});

const nameKinds = names.map((name) => ({ name, kind: named(name) }));
const clean = [...names,
  "user@test.org", "secret", "Secret santa", "sk-private", "task-list", "ghp_abc", "xoxb-1", "Bearer abc", "bearers", "otp code",
  "adoption", "éotp", "a\nDelete", "123 456 789", "4111 1111 1111 1111", "4111-1111-1111-1111", "Invoice 12345", "Invoice 123456",
  "https://example.org", "ftp://x", "www.example.org", "‮txt", "a​b", "x".repeat(96), "x".repeat(25), "x".repeat(26),
  "x".repeat(97), "word ".repeat(12), "password", "Passwords", "passcode", "token", "tokens", "API key", "api_key", "apikey",
  "Verification code", "  검색  ", "  two   spaces  ", "", "abcdefgh-ijklmnop-qrstuvwx-yz", "Version 1.2.3", "Page 2 of 10",
].map((name) => ({ name, out: cleanName(name) }));

const modes = ["sensitive", "standard", "controller"];
const drift = [];
for (const mode of modes)
  for (const [dx, dy] of [[0, 0], [5, 0], [6, 0], [7, 7], [10, 0], [10, 1], [11, 0], [16, 0], [16, 1], [0, -17]])
    drift.push({ mode, dx, dy, moved: movedDuringAction(mode, { x: -20, y: 80 }, { x: -20 + dx, y: 80 + dy }) });
const traces = {
  crawl: Array.from({ length: 70 }, (_, i) => [i, 0, 45 * i]),
  jump: [[0, 0, 0], [17, 0, 10000]],
  push: [[0, 0, 0], [8, 0, 45], [16, 0, 90], [24, 0, 135]],
  stall: [[0, 0, 0], [16, 0, 10000], [20, 0, 10045]],
  diagonal: [[5, 5, 0], [9, 9, 45], [12, 12, 90], [20, 5, 135]],
  still: [[300, 300, 0], [300, 300, 45], [305, 300, 90], [300, 306, 135]],
};
const watch = [];
for (const mode of modes)
  for (const [trace, samples] of Object.entries(traces)) {
    const moved = watchMovement(mode);
    let first = -1;
    samples.some(([x, y, t], i) => moved({ x, y }, t) && ((first = i), true));
    watch.push({ mode, trace, samples, first });
  }

// Each step is the raw GetAsyncKeyState of the keys that are not zero.
const looks = [
  [], [[1, 1]], [], [[2, -32767]], [[2, -32768]], [], [[2, -32768]], [[13, -32767]], [[13, -32768], [65, -32768]],
  [[17, -32768], [162, -32768], [16, -32768]], [[17, -32768], [13, -32768]], [[195, -32768], [218, -32768]],
  [[1, -32768], [65, -32768]], [[1, -32768], [65, -32768]], [], [[4, 1], [5, -32768], [6, 1]], [[91, -32768], [82, -32768]],
];
let state = new Map();
const read = (key) => {
  const value = state.get(key) ?? 0;
  if (value & 1) state.set(key, value & ~1);
  return value;
};
const held = countPresses(read);
const strokes = countStrokes(held);
const counts = looks.map((look) => {
  state = new Map(look);
  const s = strokes();
  return { look, clicks: held.clicks(), strokes: s };
});

const golden = { upstream: "Opensky v0.9.9 (5002669de200)", cost: costs, named: nameKinds, clean, drift, watch, counts };
const rows = Object.entries(golden).map(([key, value]) =>
  `${JSON.stringify(key)}: ${Array.isArray(value) ? "[\n" + value.map((v) => JSON.stringify(v)).join(",\n") + "\n]" : JSON.stringify(value)}`);
writeFileSync(new URL("guard-golden.json", import.meta.url), "{\n" + rows.join(",\n") + "\n}\n");
console.log(Object.fromEntries(Object.entries(golden).filter(([, v]) => Array.isArray(v)).map(([k, v]) => [k, v.length])));
