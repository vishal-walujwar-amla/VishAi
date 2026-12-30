// Guardrails: every changing call to this app's API carries the request header the server requires (it refuses a call without it, so a
// cross-site form or script cannot act for the signed-in person). Added here once, before any other script runs.
(function () {
  if (!window.fetch || window.fetch.__vaHeader) return;
  var orig = window.fetch;
  var wrapped = function (input, init) {
    try {
      var url = typeof input === 'string' ? input : (input && input.url) || '';
      var method = ((init && init.method) || (input && input.method) || 'GET').toUpperCase();
      var same = url.charAt(0) === '/' && url.charAt(1) !== '/' || url.indexOf(location.origin + '/') === 0;
      if (same && method !== 'GET' && method !== 'HEAD' && /^(https?:\/\/[^/]+)?\/api\//.test(url)) {
        init = Object.assign({}, init || {});
        var h = new Headers(init.headers || (input && input.headers) || {});
        if (!h.has('X-VishAi-Request')) h.set('X-VishAi-Request', '1');
        init.headers = h;
      }
    } catch (e) { /* never block a request because of this helper */ }
    return orig.call(this, input, init);
  };
  wrapped.__vaHeader = true;
  window.fetch = wrapped;
})();

(function () {
  var root = document.documentElement;
  var reduce = window.matchMedia && matchMedia('(prefers-reduced-motion: reduce)').matches;

  // ---- Theme menu ----
  // The header button opens a menu of themes (css/themes.css); the choice is kept in this browser.
  function themeIcon() { return root.getAttribute('data-bs-theme') === 'dark' ? '\uD83C\uDF19' : '\u2600\uFE0F'; }
  function paint() {
    var T = window.VATheme, cur = T ? T.current() : 'light', label = T ? T.list[cur].label : cur;
    document.querySelectorAll('[data-theme-toggle]').forEach(function (b) {
      var icon = b.classList.contains('va-icon-btn');
      b.textContent = icon ? themeIcon() : themeIcon() + ' Theme: ' + label;
      b.title = 'Colour theme: ' + label;
      b.setAttribute('aria-label', 'Colour theme: ' + label + '. Choose another');
      b.setAttribute('aria-haspopup', 'menu');
    });
  }
  function closeThemeMenu() {
    var m = document.querySelector('.va-theme-menu'); if (!m) return;
    var b = m.__btn; m.remove(); if (b) b.setAttribute('aria-expanded', 'false');
  }
  function openThemeMenu(btn) {
    var T = window.VATheme; if (!T) return;
    closeThemeMenu();
    var wrap = btn.parentElement;
    if (!wrap.classList.contains('va-theme-wrap')) { var w = document.createElement('span'); w.className = 'va-theme-wrap'; btn.parentNode.insertBefore(w, btn); w.appendChild(btn); wrap = w; }
    var m = document.createElement('div'); m.className = 'va-theme-menu'; m.setAttribute('role', 'menu'); m.setAttribute('aria-label', 'Colour theme'); m.__btn = btn;
    var cur = T.current();
    Object.keys(T.list).forEach(function (k) {
      var it = document.createElement('button'); it.type = 'button'; it.setAttribute('role', 'menuitemradio'); it.setAttribute('aria-checked', String(k === cur)); it.setAttribute('data-theme-pick', k);
      var sw = document.createElement('span'); sw.className = 'sw'; sw.style.background = T.list[k].sw;
      it.appendChild(sw); it.appendChild(document.createTextNode(T.list[k].label)); m.appendChild(it);
    });
    wrap.appendChild(m); btn.setAttribute('aria-expanded', 'true');
    var first = m.querySelector('[aria-checked=true]') || m.querySelector('button'); if (first) first.focus();
  }
  document.addEventListener('click', function (e) {
    var pick = e.target.closest('[data-theme-pick]');
    if (pick && window.VATheme) { var b = pick.closest('.va-theme-menu').__btn; window.VATheme.apply(pick.getAttribute('data-theme-pick')); closeThemeMenu(); paint(); if (b) b.focus(); return; }
    var t = e.target.closest('[data-theme-toggle]');
    if (t) { if (document.querySelector('.va-theme-menu') && document.querySelector('.va-theme-menu').__btn === t) closeThemeMenu(); else openThemeMenu(t); return; }
    if (!e.target.closest('.va-theme-menu')) closeThemeMenu();
  });
  document.addEventListener('keydown', function (e) {
    var m = document.querySelector('.va-theme-menu'); if (!m) return;
    var items = Array.prototype.slice.call(m.querySelectorAll('button')), i = items.indexOf(document.activeElement);
    if (e.key === 'Escape') { var b = m.__btn; closeThemeMenu(); if (b) b.focus(); e.preventDefault(); }
    else if (e.key === 'ArrowDown') { items[(i + 1) % items.length].focus(); e.preventDefault(); }
    else if (e.key === 'ArrowUp') { items[(i - 1 + items.length) % items.length].focus(); e.preventDefault(); }
  });
  document.addEventListener('va-theme', paint);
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

// Guardrails: a change the server refused with needsConfirm asks the person to type the name it shows, then the caller sends it again as confirmText.
window.VAGuard = {
  ask: function (r) {
    if (!r || !r.needsConfirm || !r.confirmTarget) return null;
    var t = window.prompt((r.blocked || r.error || 'This change needs confirmation.') + '\n\nType ' + r.confirmTarget + ' to run it:', '');
    if (t === null) return null;
    t = t.trim();
    if (t.toLowerCase() !== String(r.confirmTarget).toLowerCase()) { window.alert('The name did not match. Nothing was run.'); return null; }
    return t;
  }
};

// Drop-down panels built on <details class="trf-pick"> (or data-dropdown): close on a press outside, on Escape, and when another one opens.
// Listens to pointerdown in the capture phase because the traffic globe (MapLibre) and the SVG map swallow click events,
// which is why the Website traffic webstore list stayed open (2026-12-29).
(function () {
  var SEL = 'details.trf-pick[open], details[data-dropdown][open]';
  function closeAll(except) {
    document.querySelectorAll(SEL).forEach(function (d) { if (d !== except && !d.contains(except)) d.open = false; });
  }
  document.addEventListener('pointerdown', function (e) {
    var t = e.target instanceof Element ? e.target : null;
    var inside = t && t.closest('details.trf-pick, details[data-dropdown]');
    closeAll(inside);
  }, true);
  document.addEventListener('focusin', function (e) {
    var t = e.target instanceof Element ? e.target : null;
    if (!t) return;
    closeAll(t.closest('details.trf-pick, details[data-dropdown]'));   // Tab out of the panel closes it too
  });
  document.addEventListener('keydown', function (e) {
    if (e.key !== 'Escape') return;
    var open = document.querySelectorAll(SEL); if (!open.length) return;
    open.forEach(function (d) {
      var had = d.contains(document.activeElement);
      d.open = false;
      if (had) { var s = d.querySelector('summary'); if (s) s.focus(); }
    });
  });
})();

// <details data-remember="key">: open or closed as the person left it (this browser).
(function () {
  'use strict';
  function key(d) { return 'va-det:' + d.getAttribute('data-remember'); }
  document.addEventListener('DOMContentLoaded', function () {
    Array.prototype.forEach.call(document.querySelectorAll('details[data-remember]'), function (d) {
      var v = null; try { v = localStorage.getItem(key(d)); } catch (e) { /* ignore */ }
      if (v === '1') d.open = true; else if (v === '0') d.open = false;
    });
  });
  document.addEventListener('toggle', function (e) {
    var d = e.target; if (!d || !d.matches || !d.matches('details[data-remember]')) return;
    try { localStorage.setItem(key(d), d.open ? '1' : '0'); } catch (x) { /* ignore */ }
  }, true);
})();
