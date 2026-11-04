/* VishAI progress: for anything that takes more than a moment, a card says what is happening, how long it has run and how long it should still take.
 * Two sources, so it works everywhere:
 *  - requests this page starts (a query, a scan, an import...) are timed here; the server may add steps and a percentage (header X-VishAi-Op)
 *  - jobs that run on their own (data quality scan, performance review, audit, AI tuning, DBA action, backup) are read from /api/ops/active, so they show up even after a refresh.
 * The time left comes from how long the same kind of operation took before (kept in this browser and by the server), or from real progress when the server has it. */
(function () {
  'use strict';
  if (!document.getElementById('va-bell') || /^\/m(\/|$)/i.test(location.pathname) || window.VAProgress) return;
  var DELAY = 1200, HIST = 'va-op-history', host, cards = {}, serverOps = {}, mine = {}, pollTimer = null, lastPoll = 0, idleSince = Date.now(), fastUntil = 0;
  var reduce = window.matchMedia && matchMedia('(prefers-reduced-motion: reduce)').matches;
  var origFetch = window.fetch.bind(window);

  // ------------------------------------------------------------------ what counts as slow work, and what to call it
  var LABELS = [
    [/\/api\/monitor\/changes\/investigate/, 'Security investigation', 'investigate'],
    [/\/api\/monitor\/changes\/run$/, 'Starting the change audit', 'audit-start'],
    [/\/api\/migration\/discover/, 'Reading both structures', 'migration-discover'],
    [/\/api\/migration\/preview/, 'Preparing the SQL preview', 'migration-preview'],
    [/\/api\/migration\/runs\/[0-9a-f-]+\/preflight/, 'Running the migration preflight', 'migration-preflight'],
    [/\/api\/migration\/compare/, 'Comparing records by business key', 'migration-records'],
    [/\/api\/migration\/script/, 'Writing the migration script', 'migration-script'],
    [/\/api\/migration\/schema/, 'Comparing table structure and procedures', 'migration-schema'],
    [/\/api\/migration\/rowcounts/, 'Counting rows in every table', 'migration-rows'],
    [/\/api\/toolkit\/run-many/, 'Running one statement on several servers', 'toolkit-many'],
    [/\/api\/toolkit\/run$/, 'Running your statement', 'toolkit-run'],
    [/\/api\/toolkit\/import\/preview/, 'Reading the spreadsheet', 'toolkit-import'],
    [/\/api\/toolkit\/import\/commit/, 'Importing the spreadsheet', 'toolkit-import'],
    [/\/api\/toolkit\/vault\/\d+\/test/, 'Testing the connection', 'vault-test'],
    [/\/api\/monitor\/console/, 'Running your statement', 'console'],
    [/\/api\/monitor\/actions/, 'Running a DBA action', 'actions'],
    [/\/api\/monitor\/fix/, 'Applying the fix', 'fix'],
    [/\/api\/monitor\/tuning/, 'AI tuning', 'tuning'],
    [/\/api\/monitor\/connections\/check/, 'Checking every connection', 'conn-check'],
    [/\/api\/monitor\/site24x7\/(connect|collect|test)/, 'Talking to Site24x7', 'site24x7'],
    [/\/api\/insights\/assistant/, 'Writing your query', 'assistant'],
    [/\/api\/insights\/rules\/test/, 'Testing the rule', 'rule-test'],
    [/\/api\/insights\/runs\/start/, 'Starting the scan', 'runs-start'],
    [/\/api\/backups?\//, 'Backup request', 'backup'],
    [/\/api\/dba\/.+\/(collect|run|test)/, 'DBA Intelligence', 'dba-run'],
  ];
  var QUIET = /\/api\/(ops|prefs|sage|vishai\/(chat|status|feedback)|monitor\/(fleet|alerts|audit)|toolkit\/(access|tabs|queries|servers|vault$|grants))/;
  var HEAVY_GET = /\/api\/(monitor\/(dbhealth|changes\/probe|databases)|insights\/schema|monitor\/site24x7\/report)/;

  // A page that shows its own progress for a kind of work (the ZnodeUpgrade pages: run card, steps, log) says so with data-va-own-progress="znode".
  // There, no card repeats it: neither the job read from /api/ops/active nor the page's own requests (start, stop, upload...). Elsewhere the card is the only notice.
  var OWN_API = { znode: /^\/api\/znode-upgrade\// };
  function ownKinds() { var el = document.querySelector('[data-va-own-progress]'); return el ? el.getAttribute('data-va-own-progress').split(',').map(function (s) { return s.trim(); }) : []; }
  function owned(kind) { return ownKinds().indexOf(kind) >= 0; }
  function ownedPath(path) { return ownKinds().some(function (k) { return OWN_API[k] && OWN_API[k].test(path); }); }

  function describe(url, method, init) {
    var path = url.replace(location.origin, '').split('?')[0];
    if (!/^\/api\//.test(path) || QUIET.test(path) || ownedPath(path)) return null;
    var hit = null; LABELS.forEach(function (l) { if (!hit && l[0].test(path)) hit = l; });
    if (method === 'GET' && !HEAVY_GET.test(path) && !(init && init.vaLabel)) return null;
    var key = hit ? hit[2] : method + ' ' + path.replace(/\/\d+(?=\/|$)/g, '/:id').replace(/[0-9a-f]{8}-[0-9a-f-]{27}/gi, ':id');
    return { key: (init && init.vaKey) || key, label: (init && init.vaLabel) || (hit ? hit[1] : 'Working'), path: path };
  }

  // ------------------------------------------------------------------ history and the time-left rule (the same rule as the server's Eta.Compute)
  function hist() { try { return JSON.parse(localStorage.getItem(HIST) || '{}'); } catch (e) { return {}; } }
  function remember(key, ms) { try { var h = hist(); var a = (h[key] || []).concat([Math.round(ms)]).slice(-12); h[key] = a; localStorage.setItem(HIST, JSON.stringify(h)); } catch (e) { /* storage unavailable */ } }
  function median(a) { a = (a || []).filter(function (x) { return x > 0; }).sort(function (x, y) { return x - y; }); if (!a.length) return null; var m = a.length >> 1; return a.length % 2 ? a[m] : (a[m - 1] + a[m]) / 2; }
  function eta(elapsed, expected, percent) {
    if (percent > 0 && percent < 100 && elapsed >= 2000) {
      var byRate = elapsed * (100 - percent) / percent;
      if (expected > 0) { var w = percent / 100; return { rem: byRate * w + Math.max(0, expected - elapsed) * (1 - w), over: false }; }
      return { rem: byRate, over: false };
    }
    if (expected > 0) return elapsed > expected * 1.15 ? { rem: null, over: true } : { rem: Math.max(0, expected - elapsed), over: false };
    return { rem: null, over: false };
  }
  function clock(ms) { var s = Math.max(0, Math.round(ms / 1000)), m = Math.floor(s / 60); return m >= 60 ? Math.floor(m / 60) + ':' + pad(m % 60) + ':' + pad(s % 60) : m + ':' + pad(s % 60); }
  function pad(n) { return (n < 10 ? '0' : '') + n; }
  // 'attention' = waiting for a person (nothing runs: no spinner, the clock does not tick); it stays until the person decides
  function live(state) { return state === 'running' || state === 'attention'; }
  function esc(s) { return String(s === null || s === undefined ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }

  // ------------------------------------------------------------------ the cards
  function ensureHost() {
    if (host) return host;
    host = document.createElement('div'); host.id = 'va-ops'; host.className = 'vp-host'; host.setAttribute('role', 'status'); host.setAttribute('aria-live', 'polite');
    document.body.appendChild(host); return host;
  }
  function card(id) {
    if (cards[id]) return cards[id];
    var el = document.createElement('div'); el.className = 'vp-card'; el.setAttribute('data-op', id);
    el.innerHTML = '<div class="vp-head"><span class="vp-spin" aria-hidden="true"></span><div class="vp-title"></div><button type="button" class="vp-x" aria-label="Hide" title="Hide">×</button></div>' +
      '<div class="vp-msg"></div><div class="vp-bar"><i></i></div><div class="vp-time"></div>';
    el.querySelector('.vp-x').addEventListener('click', function () { el.classList.add('vp-hidden'); el._hidden = true; });
    ensureHost().appendChild(el); cards[id] = { el: el, startedAt: Date.now(), state: 'running' }; return cards[id];
  }
  function paint(id, d) {
    var c = card(id), el = c.el;
    if (el._hidden && live(d.state)) return;
    el.className = 'vp-card vp-' + d.state + (el._hidden ? ' vp-hidden' : '');
    el.querySelector('.vp-title').innerHTML = '<b>VishAI</b> · ' + esc(d.label) + (d.link && live(d.state) ? ' <a href="' + esc(d.link) + '">' + (d.state === 'attention' ? 'decide' : 'open') + '</a>' : '');
    var msg = d.state === 'done' ? 'Finished.' : d.state === 'failed' ? (d.error || 'It did not finish.') : d.state === 'stopped' ? (d.error || 'Stopped.')
      : (d.message || (d.step != null && d.total ? 'Step ' + d.step + ' of ' + d.total : 'Working…'));
    el.querySelector('.vp-msg').textContent = msg;
    var bar = el.querySelector('.vp-bar'), fill = bar.firstChild, t = el.querySelector('.vp-time');
    var pct = d.percent != null ? d.percent : (d.expected && d.state === 'running' ? Math.min(95, d.elapsed * 100 / d.expected) : null);
    if (d.state !== 'running') { bar.classList.remove('vp-ind'); fill.style.width = d.state === 'done' ? '100%' : (pct != null ? pct + '%' : '100%'); }
    else if (pct == null) { bar.classList.add('vp-ind'); fill.style.width = ''; }
    else { bar.classList.remove('vp-ind'); fill.style.width = Math.max(3, Math.min(98, pct)) + '%'; }
    var line;
    if (d.state === 'done') line = 'Done in ' + clock(d.elapsed);
    else if (d.state === 'failed' || d.state === 'stopped') line = 'Stopped after ' + clock(d.elapsed);
    else if (d.state === 'attention') line = 'Ran for ' + clock(d.elapsed) + ' · paused, waiting for your decision';
    else {
      var e = eta(d.elapsed, d.expected, d.percent);
      line = 'Elapsed ' + clock(d.elapsed) + (d.queued ? ' · waiting in the queue' : e.rem != null ? ' · about ' + clock(e.rem) + ' left' : e.over ? ' · taking longer than the usual ' + clock(d.expected) + ', still working' : ' · no estimate yet (first time)');
      if (e.rem != null && d.expected && d.percent == null) line += ' (usually ' + clock(d.expected) + ')';
    }
    t.textContent = line;
    el.setAttribute('aria-label', d.label + '. ' + msg + ' ' + line);
  }
  function drop(id, delay) { var c = cards[id]; if (!c) return; setTimeout(function () { if (c.el.parentNode) { c.el.classList.add('vp-leave'); setTimeout(function () { c.el.remove(); }, reduce ? 0 : 350); } delete cards[id]; }, delay); }

  // ------------------------------------------------------------------ requests started by this page
  var local = {};
  window.fetch = function (input, init) {
    var url = typeof input === 'string' ? input : (input && input.url) || '';
    var method = ((init && init.method) || (input && input.method) || 'GET').toUpperCase();
    var d = null; try { d = describe(url, method, init); } catch (e) { d = null; }
    if (!d) {
      var plain = origFetch(input, init);
      if (method !== 'GET' && /\/api\//.test(url) && !/\/api\/(ops|prefs|sage)/.test(url)) plain.then(function () { fastUntil = Date.now() + 45000; setTimeout(function () { poll(true); }, 250); }, function () { });
      return plain;
    }
    var id = 'req-' + Math.random().toString(36).slice(2, 10) + Date.now().toString(36);
    if (method !== 'GET') { init = Object.assign({}, init || {}); var h = new Headers(init.headers || (input && input.headers) || {}); h.set('X-VishAi-Op', id); init.headers = h; }
    var started = Date.now(), expected = median((hist()[d.key] || []));
    mine[id] = true;
    var op = local[id] = { id: id, key: d.key, label: d.label, started: started, expected: expected, state: 'running', shown: false };
    var timer = setTimeout(function () { if (op.state === 'running') { op.shown = true; tick(); poll(true); } }, DELAY);
    var settle = function (ok, err) {
      clearTimeout(timer); var took = Date.now() - started; op.state = ok ? 'done' : 'failed'; op.took = took; op.error = err;
      if (ok && took > 500) remember(d.key, took);
      if (op.shown) { paint(id, { label: op.label, state: op.state, elapsed: took, error: err }); drop(id, ok ? 2200 : 6000); }
      delete local[id]; idleSince = Date.now();
      if (method !== 'GET') { fastUntil = Date.now() + 45000; setTimeout(function () { poll(true); }, 250); }   // it may have queued a background job
    };
    var p = origFetch(input, init);
    p.then(function (r) { settle(r.ok, r.ok ? null : 'The server answered with an error (' + r.status + ').'); }, function (e) { settle(false, 'The request did not complete: ' + (e && e.message || 'network error') + '.'); });
    return p;
  };

  function tick() {
    var now = Date.now();
    Object.keys(local).forEach(function (id) {
      var o = local[id]; if (!o.shown) return;
      var s = serverOps[id];                       // the server's step / percentage for this very request, when it reports one
      paint(id, { label: o.label, state: 'running', elapsed: now - o.started, expected: (s && s.expectedMs) || o.expected, percent: s && s.percent != null ? s.percent : null, step: s && s.step, total: s && s.total, message: s && s.message });
    });
    Object.keys(serverOps).forEach(function (id) {
      if (local[id] || mine[id]) return; var s = serverOps[id];
      paint(id, { label: s.label, state: s.state, elapsed: s.elapsedMs + (s.state === 'running' ? now - s._at : 0), expected: s.expectedMs, percent: s.percent, step: s.step, total: s.total, message: s.message, link: s.link, error: s.error, queued: s.message === 'Waiting in the queue…' });
    });
  }

  // ------------------------------------------------------------------ jobs and server-side progress
  function poll(force) {
    var now = Date.now(); if (document.hidden && !force) return;
    var busy = Object.keys(local).some(function (k) { return local[k].shown; }) || Object.keys(serverOps).length > 0 || now < fastUntil;
    if (!force && now - lastPoll < (busy ? 1800 : 9000)) return;
    lastPoll = now;
    origFetch('/api/ops/active', { credentials: 'same-origin', headers: { 'X-VishAi-Request': '1' } }).then(function (r) { return r.ok ? r.json() : []; }).then(function (list) {
      var seen = {};
      list.forEach(function (o) {
        seen[o.id] = true; o._at = Date.now();
        if (owned(o.kind)) { delete serverOps[o.id]; return; }   // this page shows it itself
        if (mine[o.id]) { if (live(o.state)) serverOps[o.id] = o; else delete serverOps[o.id]; return; }   // our own request: settle() shows its end
        if (!live(o.state)) { if (serverOps[o.id] && cards[o.id]) serverOps[o.id] = o; else delete serverOps[o.id]; return; }   // never show something that ended before we saw it
        serverOps[o.id] = o;
      });
      Object.keys(serverOps).forEach(function (id) {
        if (mine[id]) return;
        var op = serverOps[id];
        if (seen[id]) { if (!live(op.state)) { paint(id, { label: op.label, state: op.state, elapsed: op.elapsedMs, link: op.link, error: op.error }); delete serverOps[id]; drop(id, op.state === 'done' ? 2600 : 8000); } return; }
        // a job that vanished from the list has finished
        delete serverOps[id];
        // a job that vanished without reporting how it ended: only a running one counts as finished; a paused one was stopped or decided elsewhere
        if (cards[id]) { var ended = op.state === 'running' ? 'done' : 'stopped'; paint(id, { label: op.label, state: ended, elapsed: op.elapsedMs + (op.state === 'running' ? Date.now() - op._at : 0), link: op.link, error: ended === 'stopped' ? 'No longer waiting: it was stopped or resumed on another screen.' : null }); if (ended === 'done') remember('job:' + op.kind, op.elapsedMs); drop(id, 3500); }
      });
      tick();
    }).catch(function () { /* offline or signed out: the next poll tries again */ });
  }

  setInterval(function () { tick(); poll(false); }, 1000);
  document.addEventListener('visibilitychange', function () { if (!document.hidden) poll(true); });
  setTimeout(function () { poll(true); }, 1500);   // a job started before this page was opened shows straight away

  window.VAProgress = { eta: eta, clock: clock, median: median, active: function () { return Object.keys(cards).length; } };
})();
