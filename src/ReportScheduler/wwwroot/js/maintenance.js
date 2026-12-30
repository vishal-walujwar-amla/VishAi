// Command center › Maintenance: the latest fleet scan (backups, fragmented indexes, missing indexes, stale statistics) with fixes for many
// databases at once through VABulk (bulk-actions.js) and the normal action dialog (dba.js). Read from /api/monitor/actions/maint/*.
(function () {
  'use strict';
  var root = document.getElementById('cc-maint');
  if (!root) return;
  var HDR = { 'Content-Type': 'application/json', 'X-VishAi-Request': '1' };
  function esc(s) { return String(s === null || s === undefined ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function j(r) { return r.json().catch(function () { return {}; }).then(function (d) { if (!r.ok) { var e = new Error(d.error || ('Request failed (' + r.status + ')')); e.status = r.status; throw e; } return d; }); }
  function get(p) { return fetch('/api/monitor' + p, { credentials: 'same-origin', headers: { 'X-VishAi-Request': '1' } }).then(j); }
  function post(p, b) { return fetch('/api/monitor' + p, { method: 'POST', credentials: 'same-origin', headers: HDR, body: JSON.stringify(b || {}) }).then(j); }
  function num(n) { return n === null || n === undefined ? '' : Number(n).toLocaleString(); }
  function ago(iso) {
    if (!iso) return 'never';
    var s = Math.max(0, (Date.now() - new Date(/Z$|[+-]\d\d:\d\d$/.test(iso) ? iso : iso + 'Z').getTime()) / 1000);
    return s < 90 ? 'just now' : s < 5400 ? Math.round(s / 60) + ' min ago' : s < 172800 ? Math.round(s / 3600) + ' h ago' : Math.round(s / 86400) + ' days ago';
  }
  function when(iso) { return iso ? new Date(/Z$/.test(iso) ? iso : iso + 'Z').toLocaleString() : '—'; }

  var KEY = 'vishai-maint';
  var S = { tab: 'backups', find: '', all: false, sel: {}, data: null, timer: null };
  var fold = false; try { fold = localStorage.getItem('va-mt-fold') === '1'; } catch (e) { /* ignore */ }   // folded panel: one line of counts
  try { var saved = JSON.parse(localStorage.getItem(KEY) || '{}'); if (saved.tab) S.tab = saved.tab; S.all = !!saved.all; } catch (e) { /* ignore */ }
  function save() { try { localStorage.setItem(KEY, JSON.stringify({ tab: S.tab, all: S.all })); } catch (e) { /* ignore */ } }

  function dbKey(d) { return d.targetId + '|' + d.database; }

  function load() {
    return get('/actions/maint/latest').then(function (d) {
      S.data = d; draw();
      var running = d.scan && (d.scan.status === 'Queued' || d.scan.status === 'Running');
      clearTimeout(S.timer);
      if (running) S.timer = setTimeout(load, 3000);
    }).catch(function (e) {
      if (e.status === 403) { root.hidden = true; return; }   // no right to run DBA actions: no panel
      root.innerHTML = '<div class="card mb-3"><div class="card-body text-danger small">' + esc(e.message) + '</div></div>';
    });
  }

  function rowsFor(tab) {
    var r = S.data && S.data.result; if (!r) return [];
    var f = S.find.toLowerCase();
    var dbs = r.databases.filter(function (d) { return !f || (d.server + ' ' + d.database).toLowerCase().indexOf(f) >= 0; });
    if (tab === 'backups') return dbs.filter(function (d) { return d.backup && (S.all || d.backup.severity > 0); });
    if (tab === 'frag') return dbs.filter(function (d) { return d.fragCount > 0; });
    if (tab === 'stats') return dbs.filter(function (d) { return d.statsCount > 0; });
    if (tab === 'missing') { var out = []; dbs.forEach(function (d) { d.missing.forEach(function (m, i) { out.push({ d: d, m: m, i: i }); }); }); return out; }
    if (tab === 'errors') return dbs.filter(function (d) { return d.error; });
    return [];
  }

  function counts() {
    var r = S.data && S.data.result; if (!r) return {};
    var c = { backups: 0, frag: 0, stats: 0, missing: 0, errors: 0 };
    r.databases.forEach(function (d) {
      if (d.backup && d.backup.severity > 0) c.backups++;
      if (d.fragCount > 0) c.frag++;
      if (d.statsCount > 0) c.stats++;
      c.missing += d.missing.length;
      if (d.error) c.errors++;
    });
    c.errors += r.servers.filter(function (s) { return s.error; }).length;
    return c;
  }

  function cb(key) { return '<input class="form-check-input" type="checkbox" data-mk="' + esc(key) + '"' + (S.sel[key] ? ' checked' : '') + ' aria-label="Select">'; }
  function sevBadge(sev) { return sev >= 2 ? '<span class="badge text-bg-danger">Critical</span>' : sev === 1 ? '<span class="badge text-bg-warning">Warning</span>' : '<span class="badge text-bg-success">OK</span>'; }

  function table(head, rows, empty) {
    if (!rows.length) return '<div class="text-muted small p-2">' + esc(empty) + '</div>';
    return '<div class="table-responsive" style="max-height:24rem"><table class="table table-sm align-middle mb-0" data-no-sort><thead><tr><th style="width:1.5rem"><input class="form-check-input" type="checkbox" data-mall aria-label="Select all"></th>' +
      head.map(function (h) { return '<th>' + esc(h) + '</th>'; }).join('') + '</tr></thead><tbody>' + rows.join('') + '</tbody></table></div>';
  }

  function tabBody() {
    var rows = rowsFor(S.tab), html = '', bar = '';
    if (S.tab === 'backups') {
      html = table(['Server', 'Database', 'State', 'Last full', 'Last differential', 'Last log', 'Recovery', 'Why'], rows.map(function (d) {
        var b = d.backup;
        return '<tr><td>' + cb(dbKey(d)) + '</td><td>' + esc(d.server) + '</td><td>' + esc(d.database) + '</td><td>' + sevBadge(b.severity) + '</td><td>' + esc(when(b.full)) + '</td><td>' + esc(when(b.diff)) + '</td><td>' + esc(when(b.log)) +
          '</td><td>' + esc(b.recovery) + '</td><td class="small">' + esc(b.text) + '</td></tr>';
      }), S.all ? 'No backup information (Azure SQL Database takes its backups itself).' : 'Every scanned database follows its backup schedule.');
      bar = '<button class="btn btn-sm btn-primary" data-mact="backup">💾 Back up selected</button><div class="form-check form-switch ms-2"><input class="form-check-input" type="checkbox" id="mt-all"' + (S.all ? ' checked' : '') + '><label class="form-check-label small" for="mt-all">Show every database</label></div>';
    } else if (S.tab === 'frag') {
      html = table(['Server', 'Database', 'Fragmented indexes', 'Rebuild (≥30%)', 'Reorganize', 'Worst', 'Biggest'], rows.map(function (d) {
        var rb = d.frag.filter(function (f) { return f.action === 'REBUILD'; }).length, worst = d.frag.reduce(function (a, f) { return Math.max(a, f.pct); }, 0);
        var big = d.frag.slice().sort(function (a, b) { return b.pages - a.pages; })[0];
        return '<tr><td>' + cb(dbKey(d)) + '</td><td>' + esc(d.server) + '</td><td>' + esc(d.database) + '</td><td>' + num(d.fragCount) + '</td><td>' + num(rb) + '</td><td>' + num(d.frag.length - rb) + '</td><td>' + worst.toFixed(1) + '%</td><td class="small">' +
          (big ? esc(big.schema + '.' + big.table + ' · ' + big.index) + ' (' + num(big.pages) + ' pages, ' + big.pct.toFixed(1) + '%)' : '') +
          '<details class="mt-1"><summary class="small">All ' + d.frag.length + '</summary><table class="table table-sm small mb-0"><tbody>' + d.frag.map(function (f) {
            return '<tr><td>' + esc(f.schema + '.' + f.table) + '</td><td>' + esc(f.index) + '</td><td>' + f.pct.toFixed(1) + '%</td><td>' + num(f.pages) + ' pages</td><td>' + esc(f.action) + '</td></tr>'; }).join('') + '</tbody></table></details></td></tr>';
      }), 'No index of 1,000 pages or more is 5% fragmented or worse.');
      bar = '<button class="btn btn-sm btn-primary" data-mact="index_maintenance">🧹 Maintain indexes on selected</button><span class="small text-muted ms-2">Reorganizes 5–30%, rebuilds above 30%, biggest first.</span>';
    } else if (S.tab === 'stats') {
      html = table(['Server', 'Database', 'Stale statistics', 'Most changed'], rows.map(function (d) {
        var top = d.stats[0];
        return '<tr><td>' + cb(dbKey(d)) + '</td><td>' + esc(d.server) + '</td><td>' + esc(d.database) + '</td><td>' + num(d.statsCount) + '</td><td class="small">' +
          (top ? esc(top.schema + '.' + top.table + ' · ' + top.stat) + ': ' + num(top.modified) + ' of ' + num(top.rows) + ' rows changed (' + top.pct.toFixed(0) + '%), updated ' + esc(when(top.lastUpdated)) : '') + '</td></tr>';
      }), 'No statistics with 20% of their rows changed (or a week old with 10,000+ changes).');
      bar = '<button class="btn btn-sm btn-primary" data-mact="update_stats_all">📊 Update statistics on selected</button><span class="small text-muted ms-2">Runs sp_updatestats: only statistics that changed.</span>';
    } else if (S.tab === 'missing') {
      html = table(['Server', 'Database', 'Table', 'Key columns', 'Included', 'Impact', 'Uses', ''], rows.map(function (x) {
        var k = 'm|' + dbKey(x.d) + '|' + x.i, m = x.m;
        return '<tr><td>' + cb(k) + '</td><td>' + esc(x.d.server) + '</td><td>' + esc(x.d.database) + '</td><td>' + esc(m.schema + '.' + m.table) + '</td><td class="small">' + esc(m.keys) + '</td><td class="small">' + esc(m.include || '') +
          '</td><td>' + m.impact.toFixed(0) + '%</td><td>' + num(m.uses) + '</td><td><button class="btn btn-sm btn-outline-primary" data-mcreate="' + esc(k) + '">Create…</button></td></tr>';
      }), 'SQL Server suggests no missing index (suggestions are kept only since the last restart).');
      bar = '<button class="btn btn-sm btn-outline-secondary" data-mact="script">📋 Copy CREATE INDEX script for selected</button><span class="small text-muted ms-2">Suggestions from the optimizer: check each one; similar suggestions often share one index.</span>';
    } else if (S.tab === 'errors') {
      var srv = (S.data.result.servers || []).filter(function (s) { return s.error || s.note; });
      html = (srv.length ? '<ul class="small mb-2">' + srv.map(function (s) { return '<li><b>' + esc(s.server) + '</b>: ' + esc(s.error || s.note) + '</li>'; }).join('') + '</ul>' : '') +
        (rows.length ? '<ul class="small mb-0">' + rows.map(function (d) { return '<li><b>' + esc(d.server + ' / ' + d.database) + '</b>: ' + esc(d.error) + '</li>'; }).join('') + '</ul>' : '');
      if (!html) html = '<div class="text-muted small p-2">Every server and database was read.</div>';
    }
    return '<div class="d-flex flex-wrap align-items-center gap-2 mb-2">' + bar + '<input class="form-control form-control-sm ms-auto" style="max-width:16rem" id="mt-find" placeholder="Find a server or database" value="' + esc(S.find) + '"></div>' + html;
  }

  function draw() {
    var d = S.data || {}, sc = d.scan, c = counts();
    var running = sc && (sc.status === 'Queued' || sc.status === 'Running');
    var head = '<div class="d-flex flex-wrap align-items-center gap-2"><h5 class="mb-0 me-2">🛠 Maintenance</h5><span class="small text-muted" id="mt-status">' +
      (running ? '<span class="spinner-border spinner-border-sm me-1"></span>Scanning… ' + num(sc.done) + (sc.total ? ' of ' + num(sc.total) : '') + ' database(s)' :
        d.resultOf ? 'Last scan ' + esc(ago(d.resultOf.finishedUtc)) + (sc && sc.error ? ' · ' + esc(sc.error) : '') : 'Not scanned yet') + '</span>' +
      '<button class="btn btn-sm btn-outline-primary ms-auto no-busy" id="mt-scan"' + (running ? ' disabled' : '') + '>🔎 Scan all servers</button>' +
      (d.result ? '<button class="btn btn-sm btn-link no-busy" id="mt-fold" aria-expanded="' + !fold + '">' + (fold ? 'Show ▾' : 'Hide ▴') + '</button>' : '') + '</div>' +
      '<div class="small text-muted mt-1">Backups, fragmented indexes, missing indexes and stale statistics in every database of the monitored servers. Read-only; fixes run as DBA actions (previewed, checked by the guardrails and audited), on many databases at once.</div>';
    if (!d.result) { root.innerHTML = '<div class="card mb-3"><div class="card-body">' + head + '</div></div>'; return; }
    if (fold) {   // folded: one line of counts, each one opens its tab
      root.innerHTML = '<div class="card mb-3"><div class="card-body py-2">' + head.replace(/<div class="small text-muted mt-1">[\s\S]*$/, '') + '<div class="d-flex flex-wrap gap-2 mt-1 small">' +
        [['backups', '💾 Backups', c.backups], ['frag', '🧩 Fragmentation', c.frag], ['missing', '📇 Missing indexes', c.missing], ['stats', '📊 Statistics', c.stats]].map(function (t) {
          return '<button type="button" class="btn btn-sm ' + (t[2] ? 'btn-outline-warning' : 'btn-outline-secondary') + ' py-0 no-busy" data-mopen="' + t[0] + '">' + t[1] + ' <b>' + num(t[2]) + '</b></button>'; }).join('') + '</div></div></div>';
      return;
    }
    var tabs = [['backups', '💾 Backups', c.backups], ['frag', '🧩 Fragmentation', c.frag], ['missing', '📇 Missing indexes', c.missing], ['stats', '📊 Statistics', c.stats], ['errors', '⚠ Not read', c.errors]];
    root.innerHTML = '<div class="card mb-3"><div class="card-body">' + head +
      '<ul class="nav nav-tabs mt-2 mb-2" role="tablist">' + tabs.map(function (t) {
        return '<li class="nav-item"><button type="button" class="nav-link' + (S.tab === t[0] ? ' active' : '') + '" data-mtab="' + t[0] + '">' + t[1] + ' <span class="badge ' + (t[2] ? (t[0] === 'errors' ? 'text-bg-secondary' : 'text-bg-warning') : 'text-bg-light') + '">' + num(t[2]) + '</span></button></li>';
      }).join('') + '</ul><div id="mt-body">' + tabBody() + '</div></div></div>';
  }

  function selected() {
    var r = S.data.result, out = [];
    r.databases.forEach(function (d) { if (S.sel[dbKey(d)]) out.push({ targetId: d.targetId, server: d.server, database: d.database }); });
    return out;
  }
  function selectedMissing() {
    return rowsFor('missing').filter(function (x) { return S.sel['m|' + dbKey(x.d) + '|' + x.i]; });
  }
  function bracketList(s) { return (s || '').trim(); }

  root.addEventListener('click', function (e) {
    var fo = e.target.closest('#mt-fold, [data-mopen]');
    if (fo) { fold = fo.id === 'mt-fold' ? !fold : false; if (fo.hasAttribute('data-mopen')) S.tab = fo.getAttribute('data-mopen'); try { localStorage.setItem('va-mt-fold', fold ? '1' : '0'); } catch (x) { /* ignore */ } draw(); return; }
    var t = e.target.closest('[data-mtab]'); if (t) { S.tab = t.getAttribute('data-mtab'); save(); draw(); return; }
    if (e.target.closest('#mt-scan')) {
      var b = e.target.closest('#mt-scan'); b.disabled = true;
      post('/actions/maint/scan', {}).then(load).catch(function (er) { b.disabled = false; alert(er.message); });
      return;
    }
    var c = e.target.closest('[data-mcreate]');
    if (c) {
      var x = rowsFor('missing').filter(function (r) { return 'm|' + dbKey(r.d) + '|' + r.i === c.getAttribute('data-mcreate'); })[0];
      if (!x || !window.VAMon || !window.VAMon.openAction) return;
      window.VAMon.openAction('index_create', { database: x.d.database, schema: x.m.schema, table: x.m.table, columns: bracketList(x.m.keys), include: bracketList(x.m.include) }, x.d.targetId);
      return;
    }
    var a = e.target.closest('[data-mact]'); if (!a) return;
    var act = a.getAttribute('data-mact');
    if (act === 'script') {
      var list = selectedMissing();
      if (!list.length) { alert('Tick at least one suggestion.'); return; }
      var script = list.map(function (x) {
        return '-- ' + x.d.server + ' · impact ' + x.m.impact.toFixed(0) + '%, used ' + x.m.uses + ' times\nUSE [' + x.d.database.replace(/]/g, ']]') + '];\nCREATE NONCLUSTERED INDEX [IX_' + x.m.table.replace(/[^A-Za-z0-9_]/g, '') + '_' + (x.i + 1) + '] ON [' +
          x.m.schema.replace(/]/g, ']]') + '].[' + x.m.table.replace(/]/g, ']]') + '] (' + x.m.keys + ')' + (x.m.include ? ' INCLUDE (' + x.m.include + ')' : '') + ';\nGO';
      }).join('\n\n');
      (navigator.clipboard ? navigator.clipboard.writeText(script) : Promise.reject()).then(function () { a.textContent = '✔ Copied ' + list.length + ' statement(s)'; setTimeout(draw, 2500); })
        .catch(function () { window.prompt('Copy the script:', script); });
      return;
    }
    if (!window.VABulk) return;
    var targets = selected();
    var titles = { backup: 'Back up ' + targets.length + ' database(s)', index_maintenance: 'Maintain indexes in ' + targets.length + ' database(s)', update_stats_all: 'Update statistics in ' + targets.length + ' database(s)' };
    window.VABulk.open({ key: act, only: [act], targets: targets, title: titles[act], values: act === 'backup' ? { type: 'Full' } : {}, onDone: function () { /* fixes show in the next scan */ } });
  });

  root.addEventListener('change', function (e) {
    var k = e.target.getAttribute('data-mk');
    if (k) { S.sel[k] = e.target.checked; return; }
    if (e.target.hasAttribute('data-mall')) {
      var on = e.target.checked;
      root.querySelectorAll('#mt-body [data-mk]').forEach(function (i) { i.checked = on; S.sel[i.getAttribute('data-mk')] = on; });
      return;
    }
    if (e.target.id === 'mt-all') { S.all = e.target.checked; save(); document.getElementById('mt-body').innerHTML = tabBody(); }
  });
  root.addEventListener('input', function (e) {
    if (e.target.id !== 'mt-find') return;
    S.find = e.target.value;
    var pos = e.target.selectionStart;
    document.getElementById('mt-body').innerHTML = tabBody();
    var f = document.getElementById('mt-find'); f.focus(); try { f.setSelectionRange(pos, pos); } catch (er) { /* ignore */ }
  });

  load();
})();
