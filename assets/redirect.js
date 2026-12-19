(() => {
  const supported = ['en','ja','zh-Hans','zh-Hant','ko','de','fr','es','pt','it'];
  let saved; try { saved = localStorage.getItem('wt-language'); } catch (_) {}
  const match = value => {
    const tag = value.toLowerCase();
    if (tag.startsWith('zh')) return /hant|tw|hk|mo/.test(tag) ? 'zh-Hant' : 'zh-Hans';
    return supported.find(l => l === tag.split('-')[0]);
  };
  const selected = supported.includes(saved) ? saved : (navigator.languages || [navigator.language]).map(match).find(Boolean) || 'en';
  location.replace(new URL(selected + '/', location.href));
})();
