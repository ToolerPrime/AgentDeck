// Feature cards play their little loop once when they scroll in, and keep looping while the pointer is on them.
(() => {
  const cards = document.querySelectorAll('.feat');
  if (!cards.length || matchMedia('(prefers-reduced-motion:reduce)').matches) return;
  const replay = c => { c.classList.remove('play'); void c.offsetWidth; c.classList.add('play'); };
  const io = new IntersectionObserver(entries => {
    for (const e of entries) if (e.isIntersecting) { replay(e.target); io.unobserve(e.target); }
  }, { threshold: .45 });
  for (const c of cards) {
    io.observe(c);
    c.addEventListener('pointerenter', () => { c.classList.add('loop'); replay(c); });
    c.addEventListener('pointerleave', () => c.classList.remove('loop'));
  }
})();
