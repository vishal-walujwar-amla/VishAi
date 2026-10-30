(function () {
  var root = document.documentElement;
  var reduce = window.matchMedia && matchMedia('(prefers-reduced-motion: reduce)').matches;

  // ---- Theme toggle ----
  function paint() {
    var dark = root.getAttribute('data-bs-theme') === 'dark';
    document.querySelectorAll('[data-theme-toggle]').forEach(function (b) {
      var icon = b.classList.contains('va-icon-btn');
      b.textContent = dark ? (icon ? '\u2600\uFE0F' : '\u2600\uFE0F Light') : (icon ? '\uD83C\uDF19' : '\uD83C\uDF19 Dark');
      b.title = dark ? 'Switch to light theme' : 'Switch to dark theme';
      b.setAttribute('aria-label', dark ? 'Switch to light theme' : 'Switch to dark theme');
    });
  }
  document.addEventListener('click', function (e) {
    var t = e.target.closest('[data-theme-toggle]');
    if (!t) return;
    var next = root.getAttribute('data-bs-theme') === 'dark' ? 'light' : 'dark';
    root.setAttribute('data-bs-theme', next);
    try { localStorage.setItem('vishai-theme', next); } catch (err) {}
    paint();
  });
  paint();

  // ---- Count-up animation for dashboard numbers ----
  document.querySelectorAll('.stat').forEach(function (el) {
    var target = parseInt(el.textContent.replace(/[^\d]/g, ''), 10);
    if (isNaN(target) || target === 0 || reduce) return;
    var start = null, dur = 700;
    function step(ts) {
      if (start === null) start = ts;
      var p = Math.min((ts - start) / dur, 1);
      el.textContent = Math.round(target * (1 - Math.pow(1 - p, 3))).toLocaleString();
      if (p < 1) requestAnimationFrame(step); else el.textContent = target.toLocaleString();
    }
    el.textContent = '0';
    requestAnimationFrame(step);
  });

  // ---- Confirmation for destructive actions: data-confirm="..." on a form, or on the button that submits it ----
  document.addEventListener('submit', function (e) {
    var f = e.target, btn = e.submitter;
    var msg = (btn && btn.getAttribute('data-confirm')) || f.getAttribute('data-confirm');
    if (msg && !window.confirm(msg)) { e.preventDefault(); e.stopImmediatePropagation(); }
  }, true);
  document.addEventListener('click', function (e) {
    var a = e.target.closest('a[data-confirm]');
    if (a && !window.confirm(a.getAttribute('data-confirm'))) e.preventDefault();
  });

  // ---- Busy state on submit so users see something is happening; a second submit of the same form is ignored ----
  document.addEventListener('submit', function (e) {
    var f = e.target;
    if (e.defaultPrevented || f.method.toLowerCase() !== 'post') return;
    if (f.dataset.submitting === '1') { e.preventDefault(); return; }
    if (!f.classList.contains('no-once')) { f.dataset.submitting = '1'; setTimeout(function () { delete f.dataset.submitting; }, 8000); }   // a POST that answers with a download never navigates, so the guard expires
    var btn = e.submitter || f.querySelector('button[type=submit], button:not([type])');
    if (!btn || btn.classList.contains('no-busy')) return;
    setTimeout(function () {
      btn.classList.add('is-busy');
      btn.setAttribute('aria-busy', 'true');
      f.querySelectorAll('button').forEach(function (b) { if (b !== btn) b.disabled = true; });
    }, 0);
  });
  // Restore buttons when returning via back/forward cache.
  window.addEventListener('pageshow', function (e) {
    if (!e.persisted) return;
    document.querySelectorAll('form[data-submitting]').forEach(function (f) { delete f.dataset.submitting; });
    document.querySelectorAll('.is-busy').forEach(function (b) { b.classList.remove('is-busy'); });
    document.querySelectorAll('button:disabled').forEach(function (b) { b.disabled = false; });
  });

  // ---- Auto-dismiss success toasts ----
  document.querySelectorAll('.alert-success.alert-dismissible').forEach(function (a) {
    setTimeout(function () {
      if (window.bootstrap && a.isConnected) bootstrap.Alert.getOrCreateInstance(a).close();
    }, 6000);
  });
})();
