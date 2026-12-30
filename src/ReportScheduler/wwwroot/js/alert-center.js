/* Alert drawer: the bell opens a side panel on whatever page you are on. You read the open alerts, their evidence, and fix, acknowledge or
 * clear them right there; the page underneath keeps its state (no navigation, no reload). Ctrl/middle-click on the bell still opens the full
 * Alerts page. Buttons are shown only when the account may use them (data-can-* on the bell, worked out by the same rules as the server),
 * and the server checks every call again. Fixes use the audited DBA action dialog, loaded on first use. */
(function () {
  'use strict';
  var bell = document.getElementById('va-bell'); if (!bell || window.VAAlertCenter) return;
  var can = { view: bell.getAttribute('data-can-view') === '1', ack: bell.getAttribute('data-can-ack') === '1', fix: bell.getAttribute('data-can-fix') === '1' };
  var HDR = { 'X-VishAi-Request': '1' };
  var el = null, oc = null, state = 'active', rows = [], open = {}, focusId = null, timer = null, loading = false, lastFocus = null;
  var only = null;   // { targetId, name, kind }: the drawer opened from one server's tile shows that server's alerts only

  function esc(s) { return String(s === null || s === undefined ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function when(iso) {
    if (!iso) return '';
    var ms = Date.now() - Date.parse(String(iso) + (/Z|[+-]\d\d:?\d\d$/.test(iso) ? '' : 'Z')), m = Math.max(0, Math.round(ms / 60000));
    return m < 1 ? 'just now' : m < 90 ? m + ' min ago' : m < 2880 ? Math.round(m / 60) + ' h ago' : Math.round(m / 1440) + ' d ago';
  }
  async function call(path, body) {
    var r = await fetch('/api/monitor' + path, body === undefined ? { credentials: 'same-origin', headers: HDR }
      : { method: 'POST', credentials: 'same-origin', headers: Object.assign({ 'Content-Type': 'application/json' }, HDR), body: JSON.stringify(body) });
    var d = null; try { d = await r.json(); } catch (e) { /* empty body */ }
    if (r.status === 403) throw new Error('Your account does not allow this. Ask an administrator.');
    if (!r.ok) throw new Error((d && (d.error || d.title)) || ('The server answered ' + r.status + '.'));
    return d;
  }

  // ---------------------------------------------------------------- scripts for evidence and fixes, loaded once on first use
  var loaded = {};
  function script(src) {
    if (!src) return Promise.resolve();
    if (!loaded[src]) loaded[src] = new Promise(function (ok, fail) { var s = document.createElement('script'); s.src = src; s.onload = ok; s.onerror = function () { delete loaded[src]; fail(new Error('Could not load ' + src.split('?')[0] + '. Check the connection and try again.')); }; document.head.appendChild(s); });
    return loaded[src];
  }
  async function helpers(withFix) {
    var u = function (k) { return bell.getAttribute('data-js-' + k); };
    if (!window.VAMon) await script(u('monitor'));
    if (!window.VAAlertView) await script(u('alerts'));
    if (withFix) {
      if (!window.VAC) await script(u('charts'));
      if (!window.VAMon.openAction) await script(u('dba'));
      if (!window.VAFix) await script(u('fix'));
    }
  }

  // ---------------------------------------------------------------- drawer
  function build() {
    if (el) return;
    el = document.createElement('aside');
    el.className = 'offcanvas offcanvas-end va-ac'; el.id = 'va-alert-center'; el.tabIndex = -1;
    el.setAttribute('aria-labelledby', 'va-ac-title'); el.setAttribute('data-no-filter', '');
    el.innerHTML =
      '<div class="offcanvas-header va-ac-head"><div><h2 class="h5 mb-0" id="va-ac-title">Alerts</h2><div class="small text-muted" id="va-ac-sum" aria-live="polite"></div></div>' +
      '<button type="button" class="btn-close" data-bs-dismiss="offcanvas" aria-label="Close alerts"></button></div>' +
      '<div class="va-ac-bar"><div class="btn-group btn-group-sm" role="group" aria-label="Which alerts">' +
      '<button type="button" class="btn btn-outline-secondary no-busy" data-ac-state="active" aria-pressed="true">Needs attention</button>' +
      '<button type="button" class="btn btn-outline-secondary no-busy" data-ac-state="acked" aria-pressed="false">Acknowledged</button>' +
      '<button type="button" class="btn btn-outline-secondary no-busy" data-ac-state="open" aria-pressed="false">All open</button></div>' +
      '<button type="button" class="btn btn-sm btn-link no-busy ms-auto" data-ac-reload title="Refresh now">↻ Refresh</button></div>' +
      '<div class="va-ac-only px-3 pb-2 d-none" id="va-ac-only"></div>' +
      '<div class="offcanvas-body va-ac-body" id="va-ac-list"></div>' +
      '<div class="va-ac-foot"><a class="btn btn-sm btn-outline-primary" href="/Monitor/Alerts">Open the full Alerts page</a>' +
      (can.ack ? '<button type="button" class="btn btn-sm btn-outline-secondary no-busy" data-ac-ackall>Acknowledge all</button>' : '') + '</div>';
    document.body.appendChild(el);
    // No backdrop and the page keeps scrolling: the drawer sits beside your work instead of taking it over.
    oc = new bootstrap.Offcanvas(el, { backdrop: false, scroll: true, keyboard: true });
    el.addEventListener('shown.bs.offcanvas', function () { bell.setAttribute('aria-expanded', 'true'); var f = el.querySelector('[data-ac-focus]') || el.querySelector('.btn-close'); if (f) f.focus(); });
    el.addEventListener('hidden.bs.offcanvas', function () { bell.setAttribute('aria-expanded', 'false'); clearTimeout(timer); if (lastFocus && lastFocus.isConnected) lastFocus.focus(); });
    el.addEventListener('click', onClick);
  }

  function sev(a) { return a.severity === 'crit' ? '<span class="badge bg-danger">Critical</span>' : '<span class="badge bg-warning text-dark">Warning</span>'; }
  function item(a) {
    var isOpen = !!open[a.id], hasEv = !!a.evidenceJson;
    var details = '';
    if (isOpen) {
      details = '<div class="va-ac-detail" id="va-ac-d-' + a.id + '">' +
        (hasEv && window.VAAlertView ? window.VAAlertView.html(a) : '<div class="small">' + esc(a.detail || 'No more detail was recorded for this alert.') + '</div>') +
        '<div class="small text-muted mt-2">Opened ' + esc(when(a.openedUtc)) + ' · last seen ' + esc(when(a.lastSeenUtc)) + (a.occurrences > 1 ? ' · seen ' + a.occurrences + ' times' : '') +
        (a.ackedUtc ? ' · acknowledged by ' + esc(a.ackedBy || '') : '') + '</div>' +
        '<div class="va-ac-actions">' +
        (can.fix ? '<button type="button" class="btn btn-sm btn-success no-busy" data-fix="' + a.id + '" data-fix-target="' + a.targetId + '" title="Works out the fix on the live server; nothing runs before you review and confirm it">⚡ Fix</button>' : '') +
        (can.ack && !a.ackedUtc ? '<button type="button" class="btn btn-sm btn-outline-secondary no-busy" data-ac-ack="' + a.id + '" title="Mark as seen: it stops popping up">Acknowledge</button>' : '') +
        (can.ack ? '<button type="button" class="btn btn-sm btn-outline-danger no-busy" data-ac-clear="' + a.id + '" title="Hide it from the bell and the lists while the problem lasts. It closes by itself when the problem ends.">Clear</button>' : '') +
        '<button type="button" class="btn btn-sm btn-outline-primary no-busy" data-vishai-ask="' + esc('Explain this alert on ' + a.targetName + ' and what I should check or do: ' + a.title + '. ' + (a.detail || '')) + '">🤖 Ask VishAI</button>' +
        '<a class="btn btn-sm btn-link" href="/Monitor/Instance?id=' + a.targetId + '">Open server</a></div></div>';
    }
    return '<article class="va-ac-item ' + (a.severity === 'crit' ? 'crit' : 'warn') + (isOpen ? ' open' : '') + '" data-ac-id="' + a.id + '">' +
      '<button type="button" class="va-ac-toggle no-busy" data-ac-toggle="' + a.id + '" aria-expanded="' + isOpen + '" aria-controls="va-ac-d-' + a.id + '"' + (a.id === focusId ? ' data-ac-focus' : '') + '>' +
      '<span class="va-ac-line">' + sev(a) + '<span class="va-ac-server">' + esc(a.targetName) + '</span><span class="va-ac-age">' + esc(when(a.lastSeenUtc || a.openedUtc)) + '</span></span>' +
      '<span class="va-ac-title">' + esc(a.title) + '</span>' +
      (!isOpen && a.detail && !hasEv ? '<span class="va-ac-sub">' + esc(a.detail) + '</span>' : '') +
      '<span class="va-ac-more" aria-hidden="true">' + (isOpen ? 'Hide details ▴' : 'Details and fix ▾') + '</span></button>' + details + '</article>';
  }

  function render(err) {
    var list = el.querySelector('#va-ac-list');
    el.querySelectorAll('[data-ac-state]').forEach(function (b) { var on = b.getAttribute('data-ac-state') === state; b.classList.toggle('active', on); b.setAttribute('aria-pressed', on); });
    if (!can.view) { list.innerHTML = '<div class="va-ac-empty">Your account cannot see monitoring alerts. Ask an administrator for the Monitoring permission.</div>'; return; }
    if (err) { list.innerHTML = '<div class="alert alert-danger small m-2" role="alert">' + esc(err) + ' <button type="button" class="btn btn-sm btn-link p-0 no-busy" data-ac-reload>Try again</button></div>'; return; }
    var crit = rows.filter(function (a) { return a.severity === 'crit'; }).length;
    var ob = el.querySelector('#va-ac-only');
    ob.classList.toggle('d-none', !only);
    ob.innerHTML = only ? '<span class="badge rounded-pill text-bg-secondary">Server: ' + esc(only.name || ('#' + only.targetId)) + '</span> <button type="button" class="btn btn-sm btn-link p-0 no-busy" data-ac-all>Show every server</button>' : '';
    el.querySelector('#va-ac-sum').textContent = rows.length === 0 ? 'Nothing open here' : rows.length + ' alert(s)' + (crit ? ', ' + crit + ' critical' : '');
    list.innerHTML = rows.length ? rows.map(item).join('') :
      '<div class="va-ac-empty">' + (state === 'active' ? 'No alert needs attention. 🎉' : state === 'acked' ? 'No acknowledged alerts are open.' : 'No open alerts.') + '</div>';
    if (focusId) { var f = list.querySelector('[data-ac-id="' + focusId + '"]'); if (f) f.scrollIntoView({ block: 'nearest' }); }
  }

  async function load(quiet) {
    if (!el || loading) return;
    loading = true;
    if (!quiet) el.querySelector('#va-ac-list').innerHTML = '<div class="va-ac-empty"><span class="spinner-border spinner-border-sm me-2" aria-hidden="true"></span>Loading alerts…</div>';
    try {
      if (can.view) {
        var got = await call('/alerts?state=' + state + '&take=100' + (only ? '&targetId=' + encodeURIComponent(only.targetId) : ''));
        rows = got.filter(function (a) { return !a.closedUtc; });
        if (only && only.kind && !quiet) {                                   // opened from a warning on a tile: unfold that warning's alert
          var k = rows.filter(function (a) { return a.kind === only.kind; })[0] || (rows.length === 1 ? rows[0] : null);
          if (k) { open[k.id] = true; focusId = k.id; }
          only.kind = null;
        }
        if (rows.some(function (a) { return open[a.id] && a.evidenceJson; })) { try { await helpers(false); } catch (e) { /* plain detail is shown */ } }
      }
      // Re-render only when nothing inside is being typed into or a dialog from it is open.
      if (!quiet || !el.contains(document.activeElement) || document.activeElement === el) render();
    } catch (e) { render(e.message); }
    finally { loading = false; }
    clearTimeout(timer); if (el.classList.contains('show')) timer = setTimeout(function () { load(true); }, 30000);
  }

  async function onClick(e) {
    var t;
    if ((t = e.target.closest('[data-ac-state]'))) { state = t.getAttribute('data-ac-state'); focusId = null; load(); return; }
    if (e.target.closest('[data-ac-reload]')) { load(); return; }
    if (e.target.closest('[data-ac-all]')) { only = null; focusId = null; load(); return; }
    if ((t = e.target.closest('[data-ac-toggle]'))) {
      var id = Number(t.getAttribute('data-ac-toggle')); open[id] = !open[id]; focusId = id;
      var a = rows.filter(function (r) { return r.id === id; })[0];
      if (open[id] && a && a.evidenceJson && !window.VAAlertView) { try { await helpers(false); } catch (err) { /* plain detail */ } }
      render(); var btn = el.querySelector('[data-ac-toggle="' + id + '"]'); if (btn) btn.focus();
      return;
    }
    if ((t = e.target.closest('[data-fix]')) && !window.VAFix) {
      // First fix on this page: load the dialog, then run it (alert-fix.js handles later clicks itself).
      e.preventDefault(); e.stopPropagation(); t.disabled = true;
      try { await helpers(true); window.VAFix.run(Number(t.getAttribute('data-fix')), Number(t.getAttribute('data-fix-target'))); }
      catch (err) { note(err.message, true); }
      t.disabled = false; return;
    }
    if ((t = e.target.closest('[data-ac-ack]'))) { await act(t, '/alerts/ack', { id: Number(t.getAttribute('data-ac-ack')) }, 'Acknowledged.'); return; }
    if ((t = e.target.closest('[data-ac-clear]'))) { await act(t, '/alerts/dismiss', { id: Number(t.getAttribute('data-ac-clear')) }, 'Cleared. It comes back if the problem gets worse.'); return; }
    if ((t = e.target.closest('[data-ac-ackall]'))) {
      if (!confirm('Acknowledge every alert that needs attention? They stop popping up and move to Acknowledged.')) return;
      await act(t, '/alerts/ack', { all: true }, 'All acknowledged.');
    }
  }
  async function act(btn, path, body, done) {
    btn.disabled = true;
    try { await call(path, body); note(done); window.dispatchEvent(new Event('va-alerts-changed')); await load(true); render(); }
    catch (err) { note(err.message, true); btn.disabled = false; }
  }
  function note(text, bad) {
    var s = el.querySelector('#va-ac-sum'); s.textContent = text; s.classList.toggle('text-danger', !!bad);
    setTimeout(function () { s.classList.remove('text-danger'); }, 4000);
  }

  /** opts.targetId (+ name, kind): only that server's alerts, the first one of that kind unfolded. Without opts: every server. */
  function show(id, opts) {
    build();
    only = opts && opts.targetId !== undefined && opts.targetId !== null ? { targetId: Number(opts.targetId), name: opts.name || '', kind: opts.kind || null } : null;
    if (only) { state = 'open'; focusId = null; }
    if (id) { focusId = Number(id); open[focusId] = true; if (state === 'acked') state = 'open'; }
    if (!el.classList.contains('show')) { lastFocus = document.activeElement; oc.show(); }
    load();
  }

  bell.setAttribute('role', 'button'); bell.setAttribute('aria-haspopup', 'dialog'); bell.setAttribute('aria-controls', 'va-alert-center'); bell.setAttribute('aria-expanded', 'false');
  bell.addEventListener('click', function (e) {
    if (e.ctrlKey || e.metaKey || e.shiftKey || e.button === 1 || !window.bootstrap) return;   // open the full page in a new tab as usual
    e.preventDefault();
    if (el && el.classList.contains('show') && !only) oc.hide(); else show();
  });
  bell.addEventListener('keydown', function (e) { if (e.key === ' ') { e.preventDefault(); bell.click(); } });
  window.addEventListener('va-alerts-changed', function () { if (el && el.classList.contains('show') && !loading) load(true); });
  window.VAAlertCenter = { open: show };
})();
