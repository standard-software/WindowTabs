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
