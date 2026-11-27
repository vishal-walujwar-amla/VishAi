/* VishAi alert bell + popups. Runs on every signed-in page: polls the alert summary, updates the bell and pops up new alerts. */
(function () {
  'use strict';
  var bell = document.getElementById('va-bell'); if (!bell) return;
  var holder = document.getElementById('va-toasts');
  var KEY = 'va-alerts-known', timer = null, stopped = false;

  function esc(s) { return String(s === null || s === undefined ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function load() { try { return JSON.parse(localStorage.getItem(KEY) || 'null'); } catch (e) { return null; } }
  function store(m) { try { localStorage.setItem(KEY, JSON.stringify(m)); } catch (e) { /* storage unavailable */ } }

  function beep() {
    try {
      var C = window.AudioContext || window.webkitAudioContext; if (!C) return; var c = new C(), o = c.createOscillator(), g = c.createGain();
      o.type = 'sine'; o.frequency.value = 880; g.gain.value = 0.06; o.connect(g); g.connect(c.destination); o.start(); setTimeout(function () { o.stop(); c.close(); }, 260);
    } catch (e) { /* needs a user gesture on some browsers */ }
  }

  function toast(a, sound) {
    if (!holder) return;
    var el = document.createElement('div'); el.className = 'va-toast ' + (a.severity === 'crit' ? 'crit' : 'warn'); el.setAttribute('role', 'alert'); el.tabIndex = 0;
    el.addEventListener('keydown', function (e) { if ((e.key === 'Enter' || e.key === ' ') && e.target === el) { e.preventDefault(); el.click(); } });
    el.innerHTML = '<div class="t-title"><span>' + (a.severity === 'crit' ? '🔴' : '🟠') + ' ' + esc(a.targetName) + '</span><span style="cursor:pointer" data-x>✕</span></div>' +
      '<div><b>' + esc(a.title) + '</b></div><div class="t-sub">' + esc(a.detail || '') + '</div><div class="t-sub mt-1">Click for details and fix · <a href="#" data-clear-t style="color:inherit;text-decoration:underline">Clear</a></div>';
    el.addEventListener('click', function (e) {
      if (e.target.closest('[data-x]')) { el.remove(); return; }
      if (e.target.closest('[data-clear-t]')) {
        e.preventDefault();
        fetch('/api/monitor/alerts/dismiss', { method: 'POST', credentials: 'same-origin', headers: { 'X-VishAi-Request': '1', 'Content-Type': 'application/json' }, body: JSON.stringify({ id: a.id }) }).then(function () { el.remove(); clearTimeout(timer); poll(); });
        return;
      }
      el.remove();
      // Details and the fix open in the alert drawer on top of this page, so nothing you were doing here is lost.
      if (window.VAAlertCenter) window.VAAlertCenter.open(a.id); else location.href = '/Monitor/Instance?id=' + a.targetId + '&tab=alerts';
    });
    holder.appendChild(el);
    while (holder.children.length > 4) holder.firstChild.remove();
    setTimeout(function () { if (el.isConnected) el.remove(); }, a.severity === 'crit' ? 45000 : 15000);
    if (sound && a.severity === 'crit') beep();
  }

  async function poll() {
    if (stopped || document.hidden) return schedule();
    try {
      var r = await fetch('/api/monitor/alerts/summary', { credentials: 'same-origin', headers: { 'X-VishAi-Request': '1' } });
      if (r.redirected && /\/Login/i.test(r.url)) { stopped = true; return; }
      if (!r.ok) return schedule();
      var s = await r.json();
      var n = (s.crit || 0) + (s.warn || 0), badge = bell.querySelector('.badge');
      badge.textContent = n > 99 ? '99+' : n; badge.classList.toggle('d-none', n === 0);
      badge.className = 'badge rounded-pill ' + (s.crit ? 'bg-danger' : 'bg-warning text-dark') + (n === 0 ? ' d-none' : '');
      bell.classList.toggle('has-crit', (s.crit || 0) > 0);
      bell.title = n === 0 ? 'No open alerts' : (s.crit || 0) + ' critical, ' + (s.warn || 0) + ' warning alert(s) open';

      var known = load(), fresh = known === null, next = {};
      (s.latest || []).forEach(function (a) {
        next[a.id] = a.severity;
        if (fresh || !s.popups || !s.enabled || a.acked) return;
        if (known[a.id] === undefined || (known[a.id] === 'warn' && a.severity === 'crit')) toast(a, s.sound);
      });
      store(next);   // ids that closed simply drop out, so a re-opened problem pops up again
    } catch (e) { /* offline: try again later */ }
    schedule();
  }
  function schedule() { clearTimeout(timer); timer = setTimeout(poll, 15000); }

  window.addEventListener('va-alerts-changed', function () { clearTimeout(timer); poll(); });
  document.addEventListener('visibilitychange', function () { if (!document.hidden) { clearTimeout(timer); poll(); } });
  poll();
})();
