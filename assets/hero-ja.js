/* The gallery swaps supplied photographs only. */
(() => {
  const gallery = document.querySelector('.hero-gallery');
  if (!gallery) return;
  const image = gallery.querySelector('img');
  const picture = gallery.querySelector('picture');
  const link = gallery.querySelector('.image-link');
  const caption = gallery.querySelector('figcaption');
  const buttons = [...gallery.querySelectorAll('[data-hero-theme]')];
  function select(button) {
    const url = '../assets/shots/ja/h4-hero-' + button.dataset.heroTheme;
    const dark = document.documentElement.dataset.theme === 'dark';
    const suffix = dark ? '-dark' : '';
    picture.querySelectorAll('source').forEach(source => {
      const size = source.media ? (source.media.includes('1250') ? '-medium' : '-mobile') : '';
      source.dataset.light = url + size + '.png';
      source.dataset.dark = url + size + '-dark.png';
      source.srcset = url + size + suffix + '.png';
      source.type = 'image/png';
    });
    image.src = link.href = url + suffix + '.png';
    image.alt = caption.textContent = button.textContent + ' / タブとウィンドウのプレビュー';
    buttons.forEach(item => item.setAttribute('aria-pressed', String(item === button)));
  }
  window.addEventListener('shot-theme-change', () => select(buttons.find(b => b.getAttribute('aria-pressed') === 'true')));
  buttons.forEach((button, index) => {
    button.addEventListener('click', () => select(button));
    button.addEventListener('keydown', event => {
      const offset = {ArrowRight:1, ArrowDown:1, ArrowLeft:-1, ArrowUp:-1}[event.key];
      if (!offset && event.key !== 'Home' && event.key !== 'End') return;
      event.preventDefault();
      const next = event.key === 'Home' ? 0 : event.key === 'End' ? buttons.length-1 : (index+offset+buttons.length)%buttons.length;
      buttons[next].focus();
      select(buttons[next]);
    });
  });
})();
