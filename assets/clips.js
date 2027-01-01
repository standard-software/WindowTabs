/* Feature clips: only the ones on screen play. Reduced motion shows controls instead. */
(() => {
  const clips = [...document.querySelectorAll('.feature-clip')];
  if (!clips.length) return;
  if (matchMedia('(prefers-reduced-motion: reduce)').matches || !('IntersectionObserver' in window)) {
    clips.forEach(clip => { clip.controls = true; });
    return;
  }
  const paused = new WeakSet();
  const watch = new IntersectionObserver(entries => entries.forEach(({target, isIntersecting}) => {
    if (!isIntersecting) target.pause();
    else if (!paused.has(target)) target.play().catch(() => { target.controls = true; });
  }), {threshold: 0.35});
  clips.forEach(clip => {
    watch.observe(clip);
    clip.tabIndex = 0;
    clip.setAttribute('role', 'button');
    clip.title = 'クリックで一時停止／再生';
    const toggle = () => {
      if (clip.paused) { paused.delete(clip); clip.play().catch(() => {}); }
      else { paused.add(clip); clip.pause(); }
    };
    clip.addEventListener('click', toggle);
    clip.addEventListener('keydown', e => { if (e.key === ' ' || e.key === 'Enter') { e.preventDefault(); toggle(); } });
  });
})();
