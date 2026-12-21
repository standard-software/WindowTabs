/* Set the theme before styles are loaded. Storage may be unavailable. */
(() => {
  let preference = 'system';
  try { preference = localStorage.getItem('wt-theme') || 'system'; } catch (_) {}
  const requested = new URLSearchParams(location.search).get('theme');
  if (['system', 'light', 'dark'].includes(requested)) preference = requested;
  if (!['system', 'light', 'dark'].includes(preference)) preference = 'system';
  document.documentElement.dataset.preference = preference;
  document.documentElement.dataset.theme = preference === 'system' ? (matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light') : preference;
})();
