(() => {
  const supported = [...document.querySelectorAll('[data-language]')].map(a => a.dataset.language);
  let saved; try { saved = localStorage.getItem('wt-language'); } catch (_) {}
  const match = value => {
    let tag = (value || '').toLowerCase();
    const exact = wanted => supported.find(l => l.toLowerCase() === wanted);
    if (exact(tag)) return exact(tag);
    if (tag.startsWith('zh')) {
      const chinese = exact(/hant|tw|hk|mo/.test(tag) ? 'zh-hant' : 'zh-hans');
      if (chinese) return chinese;
    }
    while (tag) {
      if (exact(tag)) return exact(tag);
      tag = tag.includes('-') ? tag.slice(0, tag.lastIndexOf('-')) : '';
    }
    return undefined;
  };
  const selected = supported.includes(saved) ? saved : (navigator.languages || [navigator.language]).map(match).find(Boolean) || 'en';
  location.replace(new URL(selected + '/', location.href));
})();
