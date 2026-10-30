/* Databases → Connection check: tests every registered SQL connection (and the application database) at once, shows the exact reason for each failure. */
(function () {
  'use strict';
  var M = window.VAMon; if (!M) return;
  var root = document.getElementById('cc-root'); if (!root) return;
  var esc = M.esc, api = M.api;
  var results = {}, running = false, started = false;

  function ago(iso) { return iso ? M.ago(String(iso).replace(' ', 'T') + (/Z|[+-]\d\d:?\d\d$/.test(iso) ? '' : 'Z')) : 'never'; }

  function badge(r) {
    if (r.running) return '<span class="spinner-border spinner-border-sm"></span> testing…';
    if (r.ok === true) return '<span class="badge text-bg-success">Connected</span>';
    if (r.ok === false) return '<span class="badge text-bg-danger">Failed</span>';
    return '<span class="badge text-bg-light border text-muted">Not checked</span>';
  }

  function draw(list) {
    var ok = list.filter(function (r) { return r.ok === true; }).length, bad = list.filter(function (r) { return r.ok === false; }).length;
    var h = '<div class="p-3 d-flex flex-wrap gap-3 align-items-center border-bottom"><div><b>' + list.length + '</b> connections · <span class="text-success"><b>' + ok + '</b> connected</span> · <span class="' + (bad ? 'text-danger' : 'text-muted') + '"><b>' + bad + '</b> failed</span></div>' +
      '<div class="ms-auto d-flex gap-2"><button class="btn btn-sm btn-primary no-busy" id="cc-all"' + (running ? ' disabled' : '') + '>' + (running ? 'Testing…' : '▶ Test all connections') + '</button>' +
      '<button class="btn btn-sm btn-outline-secondary no-busy" id="cc-failed"' + (running || !bad ? ' disabled' : '') + '>Retest failed</button></div></div>' +
      '<div class="table-responsive"><table class="table table-sm align-middle mb-0"><thead><tr><th>Connection</th><th>Server / database</th><th>Result</th><th>Time</th><th>Version</th><th>Login</th><th>Checked</th><th></th></tr></thead><tbody>' +
      list.map(function (r) {
        var live = r.liveState ? '<div class="small ' + (r.liveState === 'offline' ? 'text-danger' : 'text-muted') + '" style="font-size:.72rem">monitoring: ' + (r.liveState === 'offline' ? 'unreachable' : 'connected') + '</div>' : '';
        return '<tr><td><b>' + esc(r.name) + '</b>' + (r.isActive === false ? ' <span class="badge text-bg-secondary">disabled</span>' : '') + live + '</td><td class="small">' + esc(r.server || '') + (r.database && r.server && r.server.indexOf('/') < 0 ? ' / ' + esc(r.database) : '') + '</td>' +
          '<td>' + badge(r) + (r.message && r.ok === false ? '<div class="small text-danger" style="max-width:420px">' + esc(r.message) + '</div>' : '') + (r.attempts > 1 ? '<div class="small text-muted">after ' + r.attempts + ' attempts</div>' : '') + '</td>' +
          '<td class="small">' + (r.ok !== null && r.ok !== undefined && r.ms !== null && r.ms !== undefined ? r.ms + ' ms' : '–') + '</td>' +
          '<td class="small">' + esc(r.version ? r.version + (r.platform ? ' · ' + r.platform : '') : '–') + '</td><td class="small">' + esc(r.login || '–') + '</td>' +
          '<td class="small text-muted">' + ago(r.checkedUtc) + '</td>' +
          '<td class="text-end"><button class="btn btn-sm btn-outline-secondary py-0 no-busy" data-retest="' + r.id + '">Test</button></td></tr>';
      }).join('') + '</tbody></table></div>';
    root.innerHTML = h;
  }

  function sorted() {
    return Object.keys(results).map(function (k) { return results[k]; }).sort(function (a, b) { return (a.ok === true) - (b.ok === true) || a.name.localeCompare(b.name); });
  }

  async function load() {
    try {
      var rows = await api('/connections');
      rows.forEach(function (d) {
        var prev = results[d.id] || {};
        results[d.id] = Object.assign({}, prev, { id: d.id, name: d.name, server: d.server, isActive: d.isActive, liveState: d.liveState, ok: prev.fresh ? prev.ok : (d.lastCheckOk === null ? null : d.lastCheckOk), message: prev.fresh ? prev.message : d.lastCheckMessage,
          ms: prev.fresh ? prev.ms : d.lastCheckMs, checkedUtc: prev.fresh ? prev.checkedUtc : d.lastCheckUtc });
      });
      draw(sorted());
    } catch (e) { root.innerHTML = '<div class="p-3">' + M.alertBox('danger', esc(e.message)) + '</div>'; }
  }

  async function test(ids) {
    if (running) return; running = true;
    var targets = ids || Object.keys(results).map(Number);
    targets.forEach(function (id) { if (results[id]) results[id].running = true; });
    draw(sorted());
    try {
      var out = await api('/connections/check', { ids: ids || [] });
      out.forEach(function (r) {
        results[r.id] = Object.assign({}, results[r.id] || {}, { id: r.id, name: r.name, server: r.server, database: r.database, ok: r.ok, message: r.message, ms: r.connectMs + r.queryMs, version: r.version, platform: r.platform, login: r.login,
          attempts: r.attempts, checkedUtc: r.checkedUtc, running: false, fresh: true });
      });
      // the application database is not in the registered list: make sure its row exists
    } catch (e) { targets.forEach(function (id) { if (results[id]) results[id].running = false; }); root.insertAdjacentHTML('afterbegin', '<div class="p-3">' + M.alertBox('danger', esc(e.message)) + '</div>'); }
    running = false; draw(sorted());
  }

  root.addEventListener('click', function (e) {
    if (e.target.closest('#cc-all')) test(null);
    else if (e.target.closest('#cc-failed')) test(Object.keys(results).filter(function (k) { return results[k].ok === false; }).map(Number));
    else { var b = e.target.closest('[data-retest]'); if (b) test([Number(b.getAttribute('data-retest'))]); }
  });

  // run a full check the first time the tab is opened, so the page never shows stale "Active" guesses
  function start() { if (started) return; started = true; load().then(function () { test(null); }); }
  document.addEventListener('shown.bs.tab', function (e) { if (e.target.getAttribute('data-bs-target') === '#tab-check') start(); });
  if (location.hash === '#tab-check') setTimeout(start, 300);
})();
