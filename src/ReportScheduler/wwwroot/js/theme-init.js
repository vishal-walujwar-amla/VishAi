(function () {
  // Runs in <head> before anything is drawn, so a page never flashes the wrong colours.
  // A theme = Bootstrap's base (light/dark) + an optional variant (data-va-theme) defined in css/themes.css.
  var THEMES = {
    light: { base: 'light', label: 'Light', sw: '#ffffff' },
    dark: { base: 'dark', label: 'Dark', sw: '#212529' },
    midnight: { base: 'dark', label: 'Midnight blue', sw: '#0b1220' },
    dim: { base: 'dark', label: 'Dim grey', sw: '#1f2227' },
    sepia: { base: 'light', label: 'Sepia (warm paper)', sw: '#f6f0e4' },
    contrast: { base: 'dark', label: 'High contrast', sw: '#000000' }
  };
  var root = document.documentElement;
  function apply(name) {
    var t = THEMES[name] ? name : 'light';
    root.setAttribute('data-bs-theme', THEMES[t].base);
    if (t === 'light' || t === 'dark') root.removeAttribute('data-va-theme'); else root.setAttribute('data-va-theme', t);
    try { localStorage.setItem('vishai-theme', t); } catch (e) { /* ignore */ }
    try { document.dispatchEvent(new CustomEvent('va-theme', { detail: t })); } catch (e) { /* ignore */ }
    return t;
  }
  function current() { var v = root.getAttribute('data-va-theme'); return v && THEMES[v] ? v : root.getAttribute('data-bs-theme') === 'dark' ? 'dark' : 'light'; }
  window.VATheme = { list: THEMES, apply: apply, current: current };
  var saved = null;
  try { saved = localStorage.getItem('vishai-theme'); } catch (e) { /* ignore */ }
  var theme = saved && THEMES[saved] ? saved : (window.matchMedia && matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light');
  root.setAttribute('data-bs-theme', THEMES[theme].base);
  if (theme !== 'light' && theme !== 'dark') root.setAttribute('data-va-theme', theme);
})();
