/* Native video controls remain available with or without scripting. */
(() => {
  const videos = [...document.querySelectorAll('.cinema video')];
  const motion = matchMedia('(prefers-reduced-motion: reduce)');
  const stopped = new WeakSet();
  const onScreen = new WeakSet();
  // One pause event follows each pause; quick scrolling can queue several.
  const automatic = new WeakMap();
  function pause(video) {
    if (!video.paused) {
      automatic.set(video, (automatic.get(video) || 0) + 1);
      video.pause();
    }
  }
  videos.forEach(video => {
    video.addEventListener('pause', () => {
      const count = automatic.get(video) || 0;
      if (count) automatic.set(video, count - 1);
      else if (onScreen.has(video) && !document.hidden) stopped.add(video);
    });
    video.addEventListener('play', () => { stopped.delete(video); });
  });
  const start = video => {
    if (!motion.matches && !document.hidden && onScreen.has(video) && !stopped.has(video)) video.play().catch(() => {});
  };
  if ('IntersectionObserver' in window) {
    const observer = new IntersectionObserver(entries => {
      entries.forEach(({target, isIntersecting}) => {
        if (isIntersecting) onScreen.add(target);
        else onScreen.delete(target);
        if (isIntersecting) start(target);
        else pause(target);
      });
    }, {threshold: .5});
    videos.forEach(video => observer.observe(video));
  }
  motion.addEventListener('change', () => { if (motion.matches) videos.forEach(pause); });
  document.addEventListener('visibilitychange', () => { videos.forEach(document.hidden ? pause : start); });
})();

/* Keep the address on the part being read, so that it can be copied as a link. */
(() => {
  const anchors = [...document.querySelectorAll('#movie, .cinema-scene[id], .cinema-detail[id], .clip[id], #guide, #download')];
  if (!anchors.length) return;
  // After a link or a reload, leave the address as it is until the next scroll.
  let keep = Boolean(location.hash);
  let timer = 0;
  // Opened by a link: go straight there instead of gliding down the whole page.
  const root = document.documentElement;
  if (keep) root.style.scrollBehavior = 'auto';
  function current() {
    if (innerHeight + scrollY >= document.documentElement.scrollHeight - 2) return anchors[anchors.length - 1];
    let found = null;
    for (const anchor of anchors) if (anchor.getBoundingClientRect().top <= innerHeight * .35) found = anchor;
    return found;
  }
  function update() {
    if (keep) { keep = false; return; }
    const anchor = current();
    const hash = anchor ? '#' + anchor.id : '';
    if (hash !== location.hash) history.replaceState(history.state, '', location.pathname + location.search + hash);
  }
  const later = () => { clearTimeout(timer); timer = setTimeout(update, 150); };
  addEventListener('scroll', later, {passive: true});
  addEventListener('hashchange', () => { keep = true; later(); });
  let touched = false;
  ['wheel', 'touchstart', 'keydown', 'pointerdown'].forEach(type => addEventListener(type, () => { touched = true; }, {once: true, passive: true}));
  addEventListener('load', () => {
    // The pictures have their size now; settle on the linked part.
    const target = document.getElementById(location.hash.slice(1));
    const settle = () => {
      if (target && !touched) { keep = true; target.scrollIntoView({behavior: 'instant'}); }
      later();
    };
    settle();
    setTimeout(() => { settle(); root.style.scrollBehavior = ''; }, 300);
  });
})();
