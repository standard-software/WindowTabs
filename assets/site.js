(() => {
  'use strict';
  const root = document.documentElement;
  const theme = document.getElementById('theme');
  const osTheme = matchMedia('(prefers-color-scheme: dark)');
  const applyTheme = preference => {
    root.dataset.preference = preference;
    root.dataset.theme = preference === 'system' ? (osTheme.matches ? 'dark' : 'light') : preference;
    window.updateThemeShots();
  };
  if (theme) {
    theme.value = root.dataset.preference || 'system';
    theme.addEventListener('change', () => {
      applyTheme(theme.value);
      try { localStorage.setItem('wt-theme', theme.value); } catch (_) {}
      const url = new URL(location.href); url.searchParams.delete('theme'); history.replaceState(null, '', url);
    });
    osTheme.addEventListener('change', () => { if (theme.value === 'system') applyTheme('system'); });
  }
  document.querySelectorAll('[data-language]').forEach(link => link.addEventListener('click', () => {
    try { localStorage.setItem('wt-language', link.dataset.language); } catch (_) {}
    if (location.hash && link.pathname.endsWith('guide.html')) link.hash = location.hash;
  }));
  document.querySelectorAll('.languages').forEach(menu => {
    document.addEventListener('click', e => { if (!menu.contains(e.target)) menu.open = false; });
    menu.addEventListener('keydown', e => { if (e.key === 'Escape') { menu.open = false; menu.querySelector('summary').focus(); } });
  });
  document.querySelectorAll('[data-enable]').forEach(el => { el.disabled = false; el.removeAttribute('data-enable'); });
})();
