// The HUD page under plain node, with a stubbed DOM: node tests/watts/hud_test.cjs
'use strict';
const fs = require('node:fs'), path = require('node:path'), vm = require('node:vm'), assert = require('node:assert/strict');
const root = path.join(__dirname, '../../src/AgentDeck/Jarvis');
const page = fs.readFileSync(path.join(root, 'hud.html'), 'utf8');
const script = page.slice(page.lastIndexOf('<script>') + 8, page.lastIndexOf('</script>'));

function load({ art = true, webgl = true, reduced = false, scripts = true } = {}) {
  const sent = [], timers = new Map(), frames = new Map(), draws = [], elements = new Map(), events = {};
  let next = 1;
  const classes = () => { const set = new Set(); return { contains: (c) => set.has(c), add: (c) => set.add(c), remove: (c) => set.delete(c),
    toggle(c, on = !set.has(c)) { on ? set.add(c) : set.delete(c); return on; } }; };
  const gl = new Proxy({}, { get: (_, k) => k === 'getShaderParameter' ? () => true : k === 'drawArrays' ? () => draws.push('gl') : () => ({}) });
  function element(id) {
    const attributes = {}, listeners = {};
    const el = { id, classList: classes(), style: {}, dataset: {}, textContent: '', innerHTML: '', hidden: false, clientWidth: 100, clientHeight: 100, listeners,
      firstChild: { data: '' }, setAttribute: (k, v) => { attributes[k] = String(v); }, getAttribute: (k) => attributes[k] ?? null,
      addEventListener: (k, f) => (listeners[k] ??= []).push(f), appendChild() {}, querySelector: () => element(), querySelectorAll: () => [],
      getContext: (kind) => kind === 'webgl' ? (webgl ? gl : null) : { clearRect() {}, drawImage: (_, x, y) => draws.push(x / 384 + 5 * y / 384), beginPath() {}, moveTo() {}, lineTo() {}, stroke() {} } };
    return el;
  }
  const get = (id) => { if (!elements.has(id)) elements.set(id, element(id)); return elements.get(id); };
  const on = (k, f) => (events[k] ??= []).push(f);
  const motion = { matches: reduced, addEventListener() {}, removeEventListener() {} };
  const document = { hidden: false, title: '', body: element('body'), documentElement: element('html'), getElementById: get, querySelector: (s) => get(s),
    querySelectorAll: () => [], createElement: () => element(), addEventListener: on, removeEventListener() {} };
  const box = { document, console: { warn() {}, log() {} }, Intl, Math, JSON, Number, Promise,
    matchMedia: () => motion, performance: { now: () => 0 }, localStorage: { getItem: () => null, setItem() {} },
    setTimeout: (f, ms) => { timers.set(next, { f, ms }); return next++; }, clearTimeout: (id) => timers.delete(id), setInterval: () => 0,
    requestAnimationFrame: (f) => { frames.set(next, f); return next++; }, cancelAnimationFrame: (id) => frames.delete(id),
    addEventListener: on, innerWidth: 380, innerHeight: 470, devicePixelRatio: 1,
    Image: class { set src(v) { this.url = v; } get naturalWidth() { return 1920; } decode() { return art === true || art === 'no-orbs' && this.url === 'Watts/watts.png' ? Promise.resolve() : Promise.reject(new Error('missing')); } },
    chrome: { webview: { postMessage: (m) => sent.push(m), addEventListener: (k, f) => on('host', f), postMessageWithAdditionalObjects: (m, files) => sent.push(m + ':' + files.length) } } };
  box.window = box;
  vm.createContext(box);
  if (scripts) for (const f of ['Watts/clips.js', 'Watts/player.js']) vm.runInContext(fs.readFileSync(path.join(root, f), 'utf8'), box);
  vm.runInContext(script, box);
  const emit = (target, kind, e) => (target[kind] || []).forEach((f) => f(e));
  let n = 0;
  return {
    sent, timers, frames, draws, document, get,
    post: (data) => emit(events, 'host', { data }),
    watts(clip, shot) { this.post({ watts: { clip, shot, n: ++n } }); },
    visibility(hidden) { document.hidden = hidden; emit(events, 'visibilitychange', {}); },
    fire: (id, kind, e = {}) => emit(get(id).listeners, kind, { button: 0, preventDefault() {}, ...e }),
    window: (kind, e) => emit(events, kind, { preventDefault() {}, target: { tagName: 'DIV' }, ...e }),
    frame() { const all = [...frames.values()]; frames.clear(); all.forEach((f) => f(16)); },
    run(match) { for (const [id, t] of [...timers]) if (match(t)) { timers.delete(id); t.f(); } },
    clip: () => box.document.getElementById('watts').getAttribute('aria-label')?.split(' ').pop(),
    has: (c) => document.body.classList.contains(c),
  };
}
const settle = () => new Promise((r) => setImmediate(r));
const passed = (m) => console.log('PASS: ' + m);

(async () => {
  let p = load(); await settle();
  assert(p.has('watts') && p.clip() === 'idle' && p.frames.size === 0 && p.timers.size === 1);
  passed('Watts loads, plays idle, and the WebGL loop is stopped');

  for (const clip of ['idle', 'listening', 'thinking', 'speaking', 'working', 'approval', 'error', 'sleep']) { p.watts(clip); assert.equal(p.clip(), clip); }
  for (const shot of ['idea', 'success']) { p.watts('idle', shot); assert.equal(p.clip(), shot); p.watts('working'); assert.equal(p.clip(), shot); p.run((t) => t.ms > 700); assert.equal(p.clip(), 'working'); }
  passed('All ten clips play, and a one-shot gives way to the latest state');

  for (const latched of ['error', 'approval']) {
    p.watts(latched);
    p.post({ state: 'Standing by' }); p.post({ level: 0.4 }); p.post({ state: 'Speaking', said: 'hello' }); p.post({ state: 'Thinking' });
    assert.equal(p.clip(), latched);
    p.watts(latched, 'success'); assert.equal(p.clip(), latched);
    assert(p.get('alert').textContent.length > 0);
  }
  passed('Error and approval stay latched through state, level and speech messages, and say so in words');

  p.watts('working');
  p.post({ watts: { clip: 'error', n: 1 } }); p.post({ watts: { clip: 'nonsense', n: 999 } }); p.post({ watts: null }); p.post(null); p.post('not json'); p.post(7);
  assert.equal(p.clip(), 'working');
  passed('Stale, unknown and malformed messages change nothing');

  p.post({ heard: 'hi' }); p.post({ said: 'there' }); p.post({ level: 0.1 });
  assert.equal(p.get('heard').textContent, '\u201Chi\u201D'); assert.equal(p.get('said').textContent, 'there'); assert.equal(p.clip(), 'working'); assert(p.has('watts'));
  passed('Partial messages only change what they name');

  for (const [hide, show] of [[() => p.post({ hidden: true }), () => p.post({ hidden: false })], [() => p.visibility(true), () => p.visibility(false)]]) {
    hide();
    assert.equal(p.timers.size, 0); assert.equal(p.frames.size, 0);
    const before = p.draws.length;
    p.watts('thinking'); p.watts('speaking', 'success'); p.post({ level: 1, state: 'Speaking' });
    assert.equal(p.draws.length, before); assert.equal(p.timers.size, 0); assert.equal(p.frames.size, 0);
    show();
    assert.equal(p.clip(), 'speaking'); assert(p.draws.length > before && p.timers.size === 1);
    p.watts('working');
  }
  passed('Hidden draws no frames and runs no timers; showing it repaints the current state');

  p.post({ persona: 'Ultron' });
  assert(!p.has('watts') && p.frames.size === 1 && p.timers.size === 0 && p.document.title === 'Ultron');
  p.fire('talk', 'click', { detail: 1 }); assert.equal(p.sent.at(-1), 'talk');
  p.post({ hidden: true }); assert.equal(p.frames.size, 0); p.post({ hidden: false }); assert.equal(p.frames.size, 1);
  p.post({ persona: 'Jarvis' });
  assert(p.has('watts') && p.frames.size === 0 && p.clip() === 'working' && p.document.title === 'Watts');
  passed('Ultron keeps the core and its look; Jarvis is shown as Watts');

  p.post({ compact: true });
  assert(p.has('compact') && p.get('orb').getAttribute('src') === 'Watts/watts-thinking.png' && p.timers.size === 0 && p.frames.size === 0);
  p.watts('listening'); assert.equal(p.get('orb').getAttribute('src'), 'Watts/watts-listening.png');
  p.watts('approval'); assert.equal(p.get('orb').getAttribute('src'), 'Watts/watts-idle.png'); assert.equal(p.get('alert').textContent, 'Approval needed');
  p.post({ compact: false }); assert.equal(p.clip(), 'approval');
  passed('Compact mode shows the orb pictures without animating');

  p = load(); await settle();
  p.fire('talk', 'mousedown', { screenX: 10, screenY: 10 }); p.fire('talk', 'click', { detail: 1 }); p.run((t) => t.ms === 250);
  assert.equal(p.sent.at(-1), 'talk');
  p.watts('speaking'); p.fire('talk', 'click', { detail: 0 }); assert.equal(p.sent.at(-1), 'interrupt');
  p.watts('idle');
  let count = p.sent.length;
  p.fire('talk', 'click', { detail: 1 }); p.fire('talk', 'click', { detail: 2 }); p.fire('talk', 'dblclick'); p.run((t) => t.ms === 250);
  assert.deepEqual(p.sent.slice(count), ['full']);
  count = p.sent.length;
  p.fire('talk', 'mousedown', { screenX: 10, screenY: 10 }); p.window('mousemove', { buttons: 1, screenX: 40, screenY: 10 }); p.fire('talk', 'click', { detail: 1 }); p.run((t) => t.ms === 250);
  assert.deepEqual(p.sent.slice(count), ['drag']);
  p.window('contextmenu', {}); assert.equal(p.sent.at(-1), 'menu');
  p.window('drop', { dataTransfer: { files: [{}, {}] } }); assert.equal(p.sent.at(-1), 'drop:2');
  passed('Click talks or interrupts, double-click expands, drag moves, right-click opens the menu, drop sends files');

  p = load({ art: false }); await settle();
  p.watts('error');
  assert(!p.has('watts') && p.frames.size === 1);
  p.frame(); assert(p.draws.includes('gl'));
  p = load({ scripts: false }); await settle();
  assert(!p.has('watts') && p.frames.size === 1);
  p = load({ art: 'no-orbs' }); await settle(); p.post({ compact: true });
  assert(p.has('watts') && p.clip() === 'idle');
  passed('Missing art or scripts keep the WebGL core; missing orbs keep the character');

  p = load({ webgl: false }); await settle(); p.watts('working'); assert(p.has('watts') && p.clip() === 'working' && p.frames.size === 0);
  passed('Without WebGL, Watts still shows');

  p = load({ reduced: true }); await settle();
  for (const clip of ['idle', 'thinking', 'approval']) { p.watts(clip); assert.equal(p.clip(), clip); assert.equal(p.timers.size, 0); }
  passed('Reduced motion holds a still frame per state');
})().catch((e) => { console.error(e); process.exit(1); });
