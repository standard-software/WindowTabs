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
    picture.querySelectorAll('source').forEach(source => {
      if (source.media) {
        source.srcset = url + (source.media.includes('1250') ? '-medium.png' : '-mobile.png');
        source.dataset.light = source.dataset.dark = source.srcset;
      } else source.srcset = url + '.webp';
    });
    image.src = link.href = url + '.png';
    image.alt = caption.textContent = button.textContent + ' / タブとウィンドウのプレビュー';
    buttons.forEach(item => item.setAttribute('aria-pressed', String(item === button)));
  }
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
