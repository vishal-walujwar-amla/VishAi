(function () {
  var root = document.documentElement;
  var saved = null;
  try { saved = localStorage.getItem('vishai-theme'); } catch (e) {}
  var theme = saved || (window.matchMedia && matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light');
  root.setAttribute('data-bs-theme', theme);
})();
