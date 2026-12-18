// Fig. 2: models spiral into a black hole and AgentDeck bursts out the far side with a routed task.
// A WebGL shader draws the hole, disk and stars; a 2D canvas on top draws the model names and sparks.
(() => {
  const stage = document.querySelector('.hole-stage');
  if (!stage) return;
  const [glc, fxc] = stage.querySelectorAll('canvas');
  const card = stage.querySelector('.deck-card');
  const [taskEl, pickEl, whyEl] = ['task', 'pick', 'why'].map(k => stage.querySelector('.route-' + k));
  const toggle = document.querySelector('.hole-toggle');
  const narrow = matchMedia('(max-width:700px)');

  const MODELS = ['Claude', 'ChatGPT', 'Qwen', 'Llama', 'Codex', 'Gemma', 'Mistral', 'DeepSeek', 'Phi', 'Hermes'];
  const ROUTES = [
    ['Refactor a 4,000-line module', 'Claude', 'strongest at long edits'],
    ['Summarize 60 log files', 'Qwen', 'runs on your PC, costs nothing'],
    ['Review the migration plan', 'ChatGPT', 'a second opinion'],
    ['Rename a config key', 'Llama', 'local and fast']
  ];
  const TILT = .3, CYCLE = 6.5, LIFE = 11, TURNS = 1.55, TAU = Math.PI * 2;
  const clamp = v => Math.min(1, Math.max(0, v));
  const frac = v => v - Math.floor(v);

  let W = 0, H = 0, dpr = 1, cx = 0, cy = 0, R = 1, dir = [1, 0];
  let t = 0, last = 0, raf = 0, lastBurst = -1, nextBurst = 1.4, route = 0;
  let inView = false, paused = false;
  const sparks = [];

  // ---- WebGL: hole, lensed stars, accretion disk, burst glow ----
  const FRAG = `
precision highp float;
uniform vec2 uRes, uC, uDir;
uniform float uR, uT, uFlash, uCharge, uPx;
const float TILT = ${TILT};
float hash(vec2 p){ p = fract(p * vec2(123.34, 456.21)); p += dot(p, p + 45.32); return fract(p.x * p.y); }
float noise(vec2 p){ vec2 i = floor(p), f = fract(p); f = f * f * (3. - 2. * f);
  return mix(mix(hash(i), hash(i + vec2(1, 0)), f.x), mix(hash(i + vec2(0, 1)), hash(i + vec2(1, 1)), f.x), f.y); }
float stars(vec2 p){ vec2 g = floor(p), f = fract(p) - .5;
  float d = length(f - (vec2(hash(g + 7.1), hash(g + 3.7)) - .5) * .7);
  return step(.87, hash(g)) * smoothstep(.035 + .075 * hash(g + 5.9), 0., d) * (.3 + .7 * hash(g + 1.3)); }
vec4 disk(vec2 p){
  vec2 q = vec2(p.x, p.y / TILT);
  float rd = length(q), a = atan(q.y, q.x);
  float band = smoothstep(1.55, 2.2, rd) * smoothstep(5.4, 3.1, rd);
  float arms = (.5 + .5 * sin(a * 3. + 6. * log(rd) + uT * 1.5)) * (.55 + .45 * sin(a * 5. + 11. * log(rd) + uT * 2.3 + 1.7));
  float c = cos(uT * .3), s = sin(uT * .3);
  float clump = noise(mat2(c, -s, s, c) * q * 1.4);
  float rings = .55 + .45 * noise(vec2(rd * 8. - uT * .2, 3.));
  float dens = band * rings * (.3 + .7 * arms) * (.55 + .7 * clump);
  float heat = clamp(2.1 / rd, 0., 1.);
  vec3 col = mix(vec3(.04, .3, .22), vec3(.57, .9, .74), heat);
  col = mix(col, vec3(.94, 1., .97), pow(heat, 3.) * .85);
  return vec4(col * dens * (1. - .5 * cos(a)) * (1.15 + uCharge), dens);
}
void main(){
  vec2 p = (gl_FragCoord.xy - uC) / uR;
  float r = length(p);
  vec3 col = vec3(0.); // light only: the page galaxy shows through wherever nothing covers it
  vec2 lp = p * (1. - 1.8 / (r * r + .05));
  col += vec3(.75, .92, .86) * stars(lp * uR / (34. * uPx)) * .55 * smoothstep(6., 2.5, r);
  col += vec3(.16, .5, .38) * .12 * exp(-r * .42) * (1. + uCharge);
  vec4 d = disk(p);
  float front = step(p.y, 0.);
  col += d.rgb * (1. - front);
  float ang = atan(p.y, p.x);
  // Lensed far side of the disk: its light bends over the top of the shadow (and, thinner, under it),
  // so a ring just outside the shadow shows the same spiral arms as the disk instead of lumpy blobs.
  vec4 ld = disk(vec2(cos(ang), sin(ang) * TILT) * (1.6 + (r - 1.05) * 6.));
  float lens = smoothstep(1.02, 1.09, r) * smoothstep(1.62, 1.2, r) * mix(.35, 1., smoothstep(-.4, .6, p.y / r));
  col += ld.rgb * lens * 1.25;
  col += vec3(.62, .95, .8) * exp(-pow((r - 1.2) / .22, 2.)) * (.16 + .22 * uCharge);
  col += vec3(.92, 1., .96) * exp(-pow((r - 1.035) / .022, 2.)) * .95;
  vec2 e = min(gl_FragCoord.xy, uRes - gl_FragCoord.xy);
  float edge = smoothstep(0., 90. * uPx, min(e.x, e.y)); // the burst fades out before the frame, so no hard cut
  float along = dot(p, uDir), perp = dot(p, vec2(-uDir.y, uDir.x));
  float jet = smoothstep(0., 1.4, along) * exp(-pow(perp / (.4 + .34 * along), 2.)) * exp(-along * .24);
  col += vec3(.57, .9, .74) * jet * uFlash * edge * (.65 + .5 * noise(vec2(along * 1.4 - uT * 7., perp * 3.)));
  col += vec3(.8, 1., .9) * uFlash * edge * exp(-r * r * .13) * .7;
  float shadow = smoothstep(.95, 1.03, r), cover = d.a * .55 * front;
  col = col * shadow * (1. - cover) + d.rgb * front;
  col += (hash(gl_FragCoord.xy + uT) - .5) / 255.;
  gl_FragColor = vec4(col, 1. - shadow * (1. - cover));
}`;
  const gl = glc.getContext('webgl', { antialias: false });
  let uni = null;
  if (gl) {
    const sh = (type, src) => { const s = gl.createShader(type); gl.shaderSource(s, src); gl.compileShader(s); return s; };
    const prog = gl.createProgram();
    gl.attachShader(prog, sh(gl.VERTEX_SHADER, 'attribute vec2 p;void main(){gl_Position=vec4(p,0.,1.);}'));
    gl.attachShader(prog, sh(gl.FRAGMENT_SHADER, FRAG));
    gl.linkProgram(prog);
    if (gl.getProgramParameter(prog, gl.LINK_STATUS)) {
      gl.useProgram(prog);
      gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());
      gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1, -1, 3, -1, -1, 3]), gl.STATIC_DRAW);
      gl.enableVertexAttribArray(0);
      gl.bindAttribLocation(prog, 0, 'p');
      gl.vertexAttribPointer(gl.getAttribLocation(prog, 'p'), 2, gl.FLOAT, false, 0, 0);
      uni = Object.fromEntries(['uRes', 'uC', 'uDir', 'uR', 'uT', 'uFlash', 'uCharge', 'uPx'].map(n => [n, gl.getUniformLocation(prog, n)]));
    }
  }
  if (!uni) { stage.classList.add('no-gl'); glc.hidden = true; } // CSS paints a plain hole instead

  const fx = fxc.getContext('2d');

  function resize() {
    const box = stage.getBoundingClientRect();
    W = box.width; H = box.height;
    dpr = Math.min(devicePixelRatio || 1, 2);
    for (const c of [glc, fxc]) { c.width = Math.round(W * dpr); c.height = Math.round(H * dpr); }
    if (narrow.matches) { cx = W * .5; cy = H * .3; R = W * .105; dir = [0, 1]; }
    else { cx = W * .36; cy = H * .5; R = Math.min(H * .125, W * .06); dir = [1, 0]; }
    // The deck flies out of the hole: tell the CSS animation where the hole is relative to the card.
    const out = card.parentElement;
    card.style.setProperty('--fx', (cx - (out.offsetLeft + card.offsetLeft + card.offsetWidth / 2)) + 'px');
    card.style.setProperty('--fy', (cy - (out.offsetTop + card.offsetTop + card.offsetHeight / 2)) + 'px');
    if (uni) gl.viewport(0, 0, glc.width, glc.height);
    if (!raf) draw(); // keep a still frame current while paused or off screen
  }

  function burst() {
    lastBurst = t;
    const [task, pick, why] = ROUTES[route++ % ROUTES.length];
    taskEl.textContent = task; pickEl.textContent = pick; whyEl.textContent = why;
    card.classList.remove('burst'); void card.offsetWidth; card.classList.add('burst');
    const reach = (narrow.matches ? H : W) * .9;
    for (let i = 0, n = narrow.matches ? 110 : 260; i < n; i++) spark((.2 + Math.random() ** 2) * reach, (Math.random() - Math.random()) * .75, .8 + Math.random() * 1.5, i % 6 ? 1.6 : 3.2);
  }

  function spark(speed, angle, life, width = 1.4) {
    const c = Math.cos(angle), s = Math.sin(angle), off = (Math.random() - .5) * R * .7;
    sparks.push({
      x: cx + dir[0] * R - dir[1] * off, y: cy + dir[1] * R + dir[0] * off,
      vx: (dir[0] * c - dir[1] * s) * speed, vy: (dir[1] * c + dir[0] * s) * speed, life, max: life, width
    });
  }

  function chip(name, i, far) {
    const u = frac(t / LIFE + i / MODELS.length);
    const r0 = (cx - 24) / R; // names start inside the frame, never sliced by its edge
    const r = 1 + (r0 - 1) * (1 - u) ** 1.35;
    const a = Math.PI + (frac(i * 2.399) - .5) * .9 + TURNS * TAU * u ** 1.9;
    if ((Math.sin(a) < 0) !== far) return;
    const fan = (frac(i * .618 + .31) - .5) * H * .62 * (1 - u) ** 1.6; // names arrive spread out, then settle into the disk
    const k = clamp((2.8 - r) / 1.8); // how far the hole has stretched it
    const s = (.5 + .5 * clamp((r - 1) / 3.5)) * (1 + .16 * Math.sin(a));
    let turn = Math.atan2(Math.cos(a) * TILT, -Math.sin(a));
    if (turn > Math.PI / 2) turn -= Math.PI; else if (turn < -Math.PI / 2) turn += Math.PI;
    const size = narrow.matches ? 13 : 17;
    const x = cx + R * r * Math.cos(a), y = cy + R * r * Math.sin(a) * TILT + fan;
    fx.font = `700 ${size}px "Space Grotesk",Arial,sans-serif`;
    const w = fx.measureText(name).width + size * 1.4, h = size * 1.9;
    // Fade near the frame (no hard cut) and as the hole takes it.
    const edge = clamp((Math.min(x, W - x) - w * s * .6) / 50) * clamp((Math.min(y, H - y) - h * s * .6) / 40);
    const alpha = clamp(u / .05) * edge * clamp((r - 1.3) / .6);
    if (alpha <= .01) return;
    fx.save();
    fx.translate(x, y);
    fx.rotate(turn * k);
    fx.scale(s * (1 + 1.4 * k), s * (1 - .7 * k)); // spaghettified along its orbit as it nears the horizon
    fx.globalAlpha = alpha;
    fx.beginPath();
    fx.roundRect ? fx.roundRect(-w / 2, -h / 2, w, h, 4) : fx.rect(-w / 2, -h / 2, w, h);
    fx.fillStyle = `rgba(${27 + 118 * k | 0},${32 + 198 * k | 0},${34 + 154 * k | 0},${.92 - .5 * k})`; fx.fill(); // the label heats into a mint streak
    fx.strokeStyle = k > .02 ? `rgba(145,230,188,${.3 + .7 * k})` : '#4a565b'; fx.lineWidth = 1.2; fx.stroke();
    fx.globalAlpha = alpha * clamp(1 - 1.6 * k);
    fx.fillStyle = '#e7efec'; fx.textAlign = 'center'; fx.textBaseline = 'middle';
    fx.fillText(name, 0, size * .06);
    fx.restore();
  }

  function draw(dt = 0) {
    const since = t - lastBurst;
    const flash = lastBurst < 0 ? 0 : Math.exp(-since * 1.7);
    const charge = lastBurst < 0 ? clamp(t / nextBurst) ** 2 : clamp(since / CYCLE) ** 3;
    if (uni) {
      gl.uniform2f(uni.uRes, glc.width, glc.height);
      gl.uniform2f(uni.uC, cx * dpr, (H - cy) * dpr);
      gl.uniform2f(uni.uDir, dir[0], -dir[1]);
      gl.uniform1f(uni.uR, R * dpr); gl.uniform1f(uni.uT, t); gl.uniform1f(uni.uPx, dpr);
      gl.uniform1f(uni.uFlash, flash); gl.uniform1f(uni.uCharge, charge);
      gl.drawArrays(gl.TRIANGLES, 0, 3);
    }
    fx.setTransform(dpr, 0, 0, dpr, 0, 0);
    fx.clearRect(0, 0, W, H);
    MODELS.forEach((name, i) => chip(name, i, true));
    fx.globalCompositeOperation = 'destination-out'; // names on the far side pass behind the hole
    fx.beginPath(); fx.arc(cx, cy, R * .98, 0, TAU); fx.fill();
    fx.globalCompositeOperation = 'source-over';
    MODELS.forEach((name, i) => chip(name, i, false));

    fx.globalCompositeOperation = 'lighter';
    if (lastBurst >= 0 && since < 1.2) { // shock ring in the disk plane
      fx.strokeStyle = `rgba(145,230,188,${(1 - since / 1.2) ** 2 * .7})`; fx.lineWidth = 2;
      fx.beginPath(); fx.ellipse(cx, cy, R * (1.2 + since * 7), R * (1.2 + since * 7) * TILT, 0, 0, TAU); fx.stroke();
    }
    if (lastBurst >= 0 && Math.random() < dt * 16) spark((narrow.matches ? H : W) * (.12 + Math.random() * .12), (Math.random() - .5) * .3, 1.3);
    fx.lineCap = 'round';
    for (let i = sparks.length - 1; i >= 0; i--) {
      const p = sparks[i], drag = Math.exp(-dt * 1.6);
      p.vx *= drag; p.vy *= drag; p.x += p.vx * dt; p.y += p.vy * dt; p.life -= dt;
      if (p.life <= 0) { sparks.splice(i, 1); continue; }
      fx.strokeStyle = `rgba(145,230,188,${(p.life / p.max) ** 1.5})`;
      fx.lineWidth = p.width;
      fx.beginPath(); fx.moveTo(p.x, p.y); fx.lineTo(p.x - p.vx * .045, p.y - p.vy * .045); fx.stroke();
    }
    fx.globalCompositeOperation = 'source-over';
  }

  function frame(now) {
    const dt = last ? Math.min((now - last) / 1000, .05) : 0;
    last = now; t += dt;
    if (t >= nextBurst) { burst(); nextBurst = t + CYCLE; }
    draw(dt);
    raf = requestAnimationFrame(frame);
  }
  function sync() {
    const run = inView && !paused && !document.hidden;
    if (run && !raf) { last = 0; raf = requestAnimationFrame(frame); }
    if (!run && raf) { cancelAnimationFrame(raf); raf = 0; }
  }

  stage.classList.add('armed'); // the deck stays hidden until the first burst
  new ResizeObserver(resize).observe(stage);
  new IntersectionObserver(([e]) => { inView = e.isIntersecting; sync(); }, { threshold: .15 }).observe(stage);
  document.addEventListener('visibilitychange', sync);
  toggle.addEventListener('click', () => {
    paused = !paused;
    toggle.textContent = paused ? 'Play' : 'Pause';
    sync();
  });
})();
