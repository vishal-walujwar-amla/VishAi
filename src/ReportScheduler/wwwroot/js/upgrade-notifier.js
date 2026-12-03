/* "Znode is upgrading": an app-wide pop-up while a ZnodeUpgrade run is queued, running or waiting for a decision.
 * It shows on every page, so whoever starts an upgrade (or anyone else) sees it after moving to another menu, with the client project,
 * database, step, progress and time so far. When a run ends the card says how it ended for a few seconds.
 * Data: GET {api}/runs/open (same right as opening ZnodeUpgrade; a 401/403 stops it quietly) and {api}/runs/{id} for the end state.
 * Settings on the <script> tag: data-api (default /api/znode-upgrade), data-open (run page, {id} is replaced; default /ZnodeUpgrade?run={id}).
 * Shared by VishAi and Znode UpgradeKit: keep the two copies identical. */
(function () {
  'use strict';
  if (window.ZupNotifier) return;
  var me = document.currentScript || {}, ds = me.dataset || {};
  var API = ds.api || '/api/znode-upgrade', OPEN = ds.open || '/ZnodeUpgrade?run={id}';
  var KEY = 'zun-min', FAST = 5000, SLOW = 20000, DONE_MS = 12000;
  var host, timer, tick, runs = [], seen = {}, ended = {}, minimized = false, stopped = false;
  window.ZupNotifier = { refresh: function () { poll(); } };

  try { minimized = sessionStorage.getItem(KEY) === '1'; } catch (e) { }
  var esc = function (s) { return String(s == null ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); };
  var utc = function (s) { return s ? new Date(/Z$|[+-]\d\d:\d\d$/.test(s) ? s : s + 'Z') : null; };
  var clock = function (ms) {
    if (!(ms >= 0)) return '';
    var s = Math.floor(ms / 1000), h = Math.floor(s / 3600), m = Math.floor(s % 3600 / 60);
    return h ? h + ' h ' + (m < 10 ? '0' : '') + m + ' min' : m ? m + ' min ' + (s % 60 < 10 ? '0' : '') + s % 60 + ' s' : s % 60 + ' s';
  };
  var get = function (u) {
    return fetch(API + u, { credentials: 'same-origin', headers: { Accept: 'application/json' } }).then(function (r) {
      if (r.status === 401 || r.status === 403) { stopped = true; throw new Error('no access'); }
      if (!r.ok) throw new Error('HTTP ' + r.status);
      return r.json();
    });
  };

  var GEAR = '<svg class="zun-gear" viewBox="0 0 24 24" aria-hidden="true"><path fill="currentColor" d="M19.4 13a7.5 7.5 0 0 0 0-2l2.1-1.6-2-3.5-2.5 1a7.6 7.6 0 0 0-1.7-1L15 3.3h-4l-.4 2.6a7.6 7.6 0 0 0-1.7 1l-2.5-1-2 3.5L6.6 11a7.5 7.5 0 0 0 0 2l-2.1 1.6 2 3.5 2.5-1c.5.4 1.1.8 1.7 1l.4 2.6h4l.4-2.6c.6-.2 1.2-.6 1.7-1l2.5 1 2-3.5L19.4 13ZM13 15.5a3.5 3.5 0 1 1 0-7 3.5 3.5 0 0 1 0 7Z"/></svg>';

  function ensureHost() {
    if (host) return host;
    host = document.createElement('div');
    host.className = 'zun-host'; host.setAttribute('role', 'status'); host.setAttribute('aria-live', 'polite');
    document.body.appendChild(host);
    host.addEventListener('click', function (e) {
      var t = e.target.closest('[data-zun]'); if (!t) return;
      var a = t.getAttribute('data-zun');
      if (a === 'min' || a === 'max') { minimized = a === 'min'; try { sessionStorage.setItem(KEY, minimized ? '1' : '0'); } catch (x) { } render(); }
      if (a === 'close-done') { delete ended[t.getAttribute('data-id')]; render(); }
    });
    return host;
  }

  function title(r) { return r.projectName || r.databaseName; }
  function state(r) {
    if (r.status === 'Paused') return { cls: 'zun-paused', head: 'Znode upgrade is waiting', line: 'Stopped on an error: someone must choose Retry, Ignore, Stop or Resume' };
    if (r.status === 'Queued') return { cls: 'zun-queued', head: 'Znode upgrade is starting', line: 'Waiting for the background worker' };
    return { cls: 'zun-running', head: 'Znode is upgrading', line: r.progress || 'Running' };
  }

  function card(r) {
    var st = state(r), total = r.totalSteps || 0, done = r.completedSteps || 0;
    var pct = total ? Math.min(99, Math.round(done * 100 / total)) : 0;
    var since = utc(r.startedUtc || r.createdUtc);
    return '<article class="zun-card ' + st.cls + '">' +
      '<div class="zun-top"><span class="zun-icon">' + GEAR + '<span class="zun-pulse"></span></span>' +
      '<div class="zun-head"><div class="zun-kicker">' + esc(st.head) + '<span class="zun-dots"><i></i><i></i><i></i></span></div>' +
      '<div class="zun-title" title="' + esc(title(r)) + '">' + esc(title(r)) + '</div>' +
      '<div class="zun-sub">' + (r.projectName ? esc(r.databaseName) + ' · ' : '') + esc(r.instanceName || '') + (r.stage ? ' · ' + esc(r.stage) : '') + '</div></div></div>' +
      '<div class="zun-bar" role="progressbar" aria-valuemin="0" aria-valuemax="100" aria-valuenow="' + pct + '" aria-label="Upgrade progress"><span style="width:' + Math.max(pct, 4) + '%"></span></div>' +
      '<div class="zun-line">' + esc(st.line) + '</div>' +
      '<div class="zun-foot"><span>' + done + ' / ' + total + ' scripts' + (since ? ' · <span class="zun-time" data-since="' + since.getTime() + '">' + clock(Date.now() - since.getTime()) + '</span>' : '') + ' · by ' + esc(r.createdBy || '?') + '</span>' +
      '<a class="zun-open" href="' + esc(OPEN.replace('{id}', r.id)) + '">' + (r.status === 'Paused' ? 'Decide' : 'Open') + ' ›</a></div></article>';
  }

  function doneCard(id, d) {
    var ok = /^Completed/i.test(d.status), warn = /Exclusion|Warning/i.test(d.status || '') || (d.status === 'Completed' && d.notification && /exclusion/i.test(d.notification));
    var head = ok ? (warn ? 'Upgrade finished with exclusions' : 'Upgrade finished') : d.status === 'Stopped' ? 'Upgrade stopped' : 'Upgrade failed';
    return '<article class="zun-card zun-done ' + (ok ? (warn ? 'zun-warn' : 'zun-ok') : 'zun-bad') + '">' +
      '<div class="zun-top"><span class="zun-icon zun-check" aria-hidden="true">' + (ok ? '✓' : '!') + '</span>' +
      '<div class="zun-head"><div class="zun-kicker">' + esc(head) + '</div><div class="zun-title">' + esc(d.title) + '</div>' +
      '<div class="zun-sub">' + esc(d.finalVersion ? 'Version now ' + d.finalVersion : d.databaseName || '') + '</div></div>' +
      '<button type="button" class="zun-x" data-zun="close-done" data-id="' + id + '" aria-label="Close">×</button></div>' +
      '<div class="zun-foot"><span></span><a class="zun-open" href="' + esc(OPEN.replace('{id}', id)) + '">Result ›</a></div></article>';
  }

  function render() {
    var live = runs, doneIds = Object.keys(ended);
    if (!live.length && !doneIds.length) { if (host) host.innerHTML = ''; return; }
    ensureHost();
    if (minimized && live.length) {
      host.innerHTML = '<button type="button" class="zun-pill ' + state(live[0]).cls + '" data-zun="max" title="Show the upgrades in progress">' + GEAR +
        '<span>' + (live.length === 1 ? 'Upgrading ' + esc(title(live[0])) : live.length + ' upgrades running') + '</span></button>';
      return;
    }
    host.innerHTML = '<div class="zun-panel">' +
      (live.length ? '<div class="zun-bar-top"><span>' + (live.length > 1 ? live.length + ' upgrades in progress' : 'Upgrade in progress') + '</span>' +
        '<button type="button" class="zun-x" data-zun="min" title="Minimise (keeps running)" aria-label="Minimise">–</button></div>' : '') +
      live.map(card).join('') + doneIds.map(function (id) { return doneCard(id, ended[id]); }).join('') + '</div>';
  }

  function poll() {
    clearTimeout(timer);
    if (stopped) return;
    get('/runs/open?light=true').then(function (all) {
      var now = (all || []).filter(function (r) { return r.status === 'Queued' || r.status === 'Running' || r.status === 'Paused'; });
      var ids = {};
      now.forEach(function (r) { ids[r.id] = true; if (!seen[r.id]) { seen[r.id] = r; if (minimized) { minimized = false; try { sessionStorage.setItem(KEY, '0'); } catch (x) { } } } else seen[r.id] = r; });
      // a run seen on this page that is no longer open has ended: say how, for a few seconds
      Object.keys(seen).forEach(function (id) {
        if (ids[id]) return;
        var last = seen[id]; delete seen[id];
        get('/runs/' + id).then(function (d) {
          var r = d && d.run || {};
          ended[id] = { status: r.status, finalVersion: r.finalVersion, notification: r.notification, databaseName: r.databaseName, title: title(last) };
          render(); setTimeout(function () { delete ended[id]; render(); }, DONE_MS);
        }).catch(function () { });
      });
      runs = now; render();
    }).catch(function () { }).then(function () {
      if (!stopped && !document.hidden) timer = setTimeout(poll, runs.length ? FAST : SLOW);
    });
  }

  // the "time so far" counts every second without asking the server
  tick = setInterval(function () {
    if (!host) return;
    host.querySelectorAll('.zun-time').forEach(function (el) { el.textContent = clock(Date.now() - +el.getAttribute('data-since')); });
  }, 1000);
  document.addEventListener('visibilitychange', function () { if (!document.hidden) poll(); });
  // a run started on this page shows at once
  document.addEventListener('zup:run-started', function () { setTimeout(poll, 800); });
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', poll); else poll();
})();
