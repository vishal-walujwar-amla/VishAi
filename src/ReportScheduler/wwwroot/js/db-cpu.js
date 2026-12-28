/* VishAi database CPU drill-down: what is using one database's CPU right now and over the last hour.
 * window.VADbCpu.open({ targetId, database, server }). Needs monitor.js (VAMon); charts.js (VAC) draws the CPU chart when present.
 * Data: GET /api/monitor/dbcpu. Everything from the server is escaped; statement text opens in VAMon.openText. */
(function () {
  'use strict';
  var M = window.VAMon; if (!M) return;
  var esc = M.esc;
  var el = null, modal = null, cur = null, timer = null, tab = 'now', last = null;

  function num(v) { return v === null || v === undefined || v === '' || isNaN(Number(v)) ? null : Number(v); }
  function ms(v) { v = num(v); if (v === null) return '–'; return v >= 60000 ? (v / 60000).toFixed(1) + ' min' : v >= 1000 ? (v / 1000).toFixed(1) + ' s' : Math.round(v) + ' ms'; }
  function n0(v) { v = num(v); return v === null ? '–' : Math.round(v).toLocaleString(); }
  function pct(v) { v = num(v); return v === null ? '–' : v.toFixed(v < 10 ? 1 : 0) + '%'; }
  function col(d, name) { return d && d.columns ? d.columns.indexOf(name) : -1; }
  function rows(part) { return part && part.data && part.data.rows ? part.data.rows : []; }
  function short(t, n) { t = String(t || '').replace(/\s+/g, ' ').trim(); return t.length > n ? t.slice(0, n) + '…' : t; }
  function textCell(t, title) {
    if (!t) return '<span class="text-muted">–</span>';
    return '<a href="#" class="font-monospace small text-break text-reset" data-cpu-text="' + esc(t) + '" data-cpu-title="' + esc(title) + '" title="Show the whole statement">' + esc(short(t, 140)) + '</a>';
  }
  function err(part) { return '<div class="alert alert-warning small mb-0">' + esc(part.error) + '</div>'; }
  function src(part) { return part && part.source ? '<div class="small text-muted mt-1">Source: ' + esc(part.source) + '</div>' : ''; }

  function ensure() {
    if (el) return;
    el = document.createElement('div');
    el.className = 'modal fade'; el.id = 'va-dbcpu'; el.tabIndex = -1;
    el.innerHTML = '<div class="modal-dialog modal-xl modal-dialog-scrollable"><div class="modal-content">' +
      '<div class="modal-header"><div><h5 class="modal-title mb-0" id="dc-title">CPU</h5><div class="small text-muted" id="dc-sub"></div></div>' +
      '<div class="ms-auto d-flex align-items-center gap-2"><div class="form-check form-switch mb-0 small"><input class="form-check-input" type="checkbox" id="dc-live" checked><label class="form-check-label" for="dc-live">Live (10 s)</label></div>' +
      '<button type="button" class="btn btn-sm btn-outline-secondary no-busy" id="dc-refresh">↻ Refresh</button><button type="button" class="btn-close" data-bs-dismiss="modal" aria-label="Close"></button></div></div>' +
      '<div class="modal-body"><div id="dc-verdict"></div>' +
      '<ul class="nav nav-tabs mt-3" role="tablist">' +
      ['now:Running now', 'history:CPU history', 'top:Top CPU queries', 'waits:Waits'].map(function (x) { var p = x.split(':'); return '<li class="nav-item"><a href="#" class="nav-link" data-dc-tab="' + p[0] + '">' + p[1] + '</a></li>'; }).join('') +
      '</ul><div id="dc-body" class="pt-3"></div></div></div></div>';
    document.body.appendChild(el);   // under <body>: a modal inside the page is covered by Bootstrap's backdrop
    modal = new bootstrap.Modal(el);
    el.addEventListener('hidden.bs.modal', function () { stop(); cur = null; });
    el.addEventListener('click', onClick);
    el.querySelector('#dc-live').addEventListener('change', function () { if (this.checked) start(); else stop(); });
  }

  function start() { stop(); timer = setInterval(function () { if (cur && !document.hidden) load(true); }, 10000); }
  function stop() { if (timer) clearInterval(timer); timer = null; }

  function open(o) {
    if (!window.bootstrap || !o || !o.database) return;
    ensure();
    cur = { targetId: o.targetId, database: o.database, server: o.server || '' };
    tab = 'now'; last = null;
    el.querySelector('#dc-title').textContent = '⚡ CPU & activity · ' + o.database;
    el.querySelector('#dc-sub').textContent = o.server || '';
    el.querySelector('#dc-verdict').innerHTML = '<div class="text-muted small">Reading what runs in ' + esc(o.database) + '…</div>';
    el.querySelector('#dc-body').innerHTML = '';
    modal.show();
    load(false);
    if (el.querySelector('#dc-live').checked) start();
  }

  function load(quiet) {
    var c = cur; if (!c) return;
    var b = el.querySelector('#dc-refresh'); b.disabled = true;
    M.api('/dbcpu?targetId=' + encodeURIComponent(c.targetId) + '&database=' + encodeURIComponent(c.database)).then(function (r) {
      if (cur !== c) return;
      last = r; draw();
    }).catch(function (e) {
      if (cur !== c) return;
      if (!quiet || !last) el.querySelector('#dc-verdict').innerHTML = '<div class="alert alert-danger small mb-0">' + esc(e.message) + '</div>';
    }).then(function () { b.disabled = false; });
  }

  function draw() {
    var r = last; if (!r) return;
    el.querySelector('#dc-sub').textContent = [r.server, r.platform, 'read ' + new Date(r.generatedUtc).toLocaleTimeString()].filter(Boolean).join(' · ');
    var v = r.verdict || {}, cls = v.level === 'crit' ? 'alert-danger' : v.level === 'warn' ? 'alert-warning' : 'alert-success';
    el.querySelector('#dc-verdict').innerHTML = '<div class="alert ' + cls + ' mb-0"><div class="fw-semibold mb-1">' + esc(v.headline) + '</div>' +
      '<div class="row g-3"><div class="col-md-6"><div class="small fw-semibold">What we see</div><ul class="small mb-0 ps-3">' + (v.facts || []).map(function (f) { return '<li>' + esc(f) + '</li>'; }).join('') + '</ul></div>' +
      '<div class="col-md-6"><div class="small fw-semibold">What to do</div><ol class="small mb-0 ps-3">' + (v.steps || []).map(function (f) { return '<li>' + esc(f) + '</li>'; }).join('') + '</ol></div></div>' +
      (r.redacted ? '<div class="small mt-2 opacity-75">Literal values in statements are shown as ? (administrators see them).</div>' : '') + '</div>';
    el.querySelectorAll('[data-dc-tab]').forEach(function (a) {
      a.classList.toggle('active', a.getAttribute('data-dc-tab') === tab);
      var n = a.getAttribute('data-dc-tab') === 'now' ? rows(r.running).length : null;
      if (n !== null) a.textContent = 'Running now (' + n + ')';
    });
    var body = el.querySelector('#dc-body');
    body.innerHTML = tab === 'now' ? drawRunning(r) : tab === 'history' ? drawHistory(r) : tab === 'top' ? drawTop(r) : drawWaits(r);
    if (tab === 'history') chart(r);
  }

  function drawRunning(r) {
    var p = r.running; if (p.error) return err(p);
    var d = p.data, R = rows(p);
    if (!R.length) return '<div class="text-muted">Nothing is running in this database right now (sleeping connections are not shown). The CPU history and top queries show what ran before.</div>' + src(p);
    var i = function (n) { return col(d, n); };
    return '<div class="table-responsive"><table class="table table-sm align-middle mb-0" data-no-sort><thead><tr><th>Session</th><th>CPU</th><th>Elapsed</th><th>Reads</th><th>Status / wait</th><th>Who</th><th>Statement</th>' + (r.canKill ? '<th></th>' : '') + '</tr></thead><tbody>' +
      R.map(function (x) {
        var blk = num(x[i('blocking_session_id')]) || 0, sid = x[i('session_id')];
        var wait = x[i('wait_type')] ? esc(x[i('wait_type')]) + ' · ' + ms(x[i('wait_ms')]) : '<span class="text-success">on CPU</span>';
        return '<tr><td class="fw-semibold">' + esc(sid) + (blk ? '<div class="small text-danger">blocked by ' + esc(blk) + '</div>' : '') + '</td>' +
          '<td class="fw-semibold">' + ms(x[i('cpu_ms')]) + '</td><td>' + ms(x[i('elapsed_ms')]) + '</td><td>' + n0(x[i('logical_reads')]) + '</td>' +
          '<td class="small">' + esc(x[i('status')]) + ' · ' + esc(x[i('command')]) + '<div>' + wait + '</div>' + (num(x[i('percent_complete')]) ? '<div>' + pct(x[i('percent_complete')]) + ' done</div>' : '') + '</td>' +
          '<td class="small">' + esc(x[i('login_name')]) + '<div class="text-muted">' + esc([x[i('host_name')], x[i('program_name')]].filter(Boolean).join(' · ')) + '</div></td>' +
          '<td>' + (x[i('object_name')] ? '<div class="small fw-semibold">' + esc(x[i('object_name')]) + '</div>' : '') + textCell(x[i('statement_text')], 'Session ' + sid) + '</td>' +
          (r.canKill ? '<td><button type="button" class="btn btn-sm btn-outline-danger no-busy" data-dc-kill="' + esc(sid) + '">Kill</button></td>' : '') + '</tr>';
      }).join('') + '</tbody></table></div>' + src(p);
  }

  function drawHistory(r) {
    var p = r.history, h = '';
    if (p.error) h += err(p);
    else if (!rows(p).length) h += '<div class="text-muted">No CPU history was returned.</div>';
    else h += '<div id="dc-chart" style="min-height:200px"></div>' + stats(p) + src(p);
    var s = r.share;
    if (s && s.data && rows(s).length) {
      var d = s.data;
      h += '<h6 class="mt-3">CPU by database (plan cache, last hour)</h6><table class="table table-sm mb-0" data-no-sort><thead><tr><th>Database</th><th>CPU</th><th>Share</th></tr></thead><tbody>' +
        rows(s).map(function (x) {
          var me = String(x[col(d, 'database_name')] || '').toLowerCase() === String(r.database).toLowerCase();
          return '<tr' + (me ? ' class="fw-semibold"' : '') + '><td>' + esc(x[col(d, 'database_name')] || '(unknown)') + (me ? ' ◀' : '') + '</td><td>' + ms(x[col(d, 'cpu_ms')]) + '</td><td>' + pct(x[col(d, 'cpu_share_percent')]) + '</td></tr>';
        }).join('') + '</tbody></table>' + src(s);
    } else if (s && s.error) h += '<div class="mt-3">' + err(s) + '</div>';
    else if (s && s.source) h += '<div class="small text-muted mt-2">' + esc(s.source) + '</div>';
    return h;
  }
  function stats(p) {
    var d = p.data, ci = col(d, 'cpu_percent'), vals = rows(p).map(function (x) { return num(x[ci]); }).filter(function (v) { return v !== null; });
    if (!vals.length) return '';
    var avg = vals.reduce(function (a, b) { return a + b; }, 0) / vals.length, peak = Math.max.apply(null, vals);
    return '<div class="small text-muted mt-1">Average ' + pct(avg) + ' · peak ' + pct(peak) + ' · ' + vals.length + ' points</div>';
  }
  function chart(r) {
    var box = el.querySelector('#dc-chart'); if (!box || !window.VAC) { if (box) box.innerHTML = '<div class="small text-muted">Chart not available on this page.</div>'; return; }
    var d = r.history.data, t = col(d, 'end_time');
    var defs = [['cpu_percent', 'CPU', 'crit'], ['other_cpu_percent', 'Other programs', 'slate'], ['data_io_percent', 'Data IO', 'blue'], ['log_io_percent', 'Log IO', 'violet'], ['workers_percent', 'Workers', 'amber']];
    var series = defs.filter(function (s) { return col(d, s[0]) >= 0; }).map(function (s) {
      var c = col(d, s[0]);
      return { name: s[1], color: window.VAC.colors[s[2]], type: s[0] === 'cpu_percent' ? 'area' : 'line', unit: '%',
        data: rows(r.history).map(function (x) { return [new Date(x[t]).getTime(), num(x[c])]; }).sort(function (a, b) { return a[0] - b[0]; }) };
    }).filter(function (s) { return s.data.some(function (p) { return p[1] !== null; }); });
    box.innerHTML = '';
    window.VAC.line(box, series, { height: 220, yMax: 100, yMin: 0, unit: '%', legend: true, thresholds: [{ v: 80, color: window.VAC.colors.crit, label: '80%' }] });
  }

  function drawTop(r) {
    var p = r.topQueries; if (p.error) return err(p) + src(p);
    var d = p.data, R = rows(p);
    if (!R.length) return '<div class="text-muted">No query used CPU in this database in the last hour.</div>' + src(p);
    var i = function (n) { return col(d, n); };
    return '<div class="table-responsive"><table class="table table-sm align-middle mb-0" data-no-sort><thead><tr><th>Share</th><th>Total CPU</th><th>Avg CPU</th><th>Runs</th><th>Avg time</th><th>Avg reads</th><th>Plans</th><th>Last run</th><th>Query</th></tr></thead><tbody>' +
      R.map(function (x) {
        var share = num(x[i('cpu_share_percent')]) || 0;
        return '<tr><td style="min-width:90px"><div class="fw-semibold">' + pct(share) + '</div><div class="cat-bar"><i class="' + (share >= 40 ? 'low' : share >= 20 ? 'mid' : '') + '" style="width:' + Math.max(2, Math.min(100, share)) + '%"></i></div></td>' +
          '<td>' + ms(x[i('total_cpu_ms')]) + '</td><td>' + ms(x[i('avg_cpu_ms')]) + '</td><td>' + n0(x[i('executions')]) + '</td><td>' + ms(x[i('avg_duration_ms')]) + '</td><td>' + n0(x[i('avg_reads')]) + '</td>' +
          '<td>' + (num(x[i('plan_count')]) > 1 ? '<span class="badge text-bg-warning" title="More than one plan: a plan change may be the cause">' + n0(x[i('plan_count')]) + '</span>' : n0(x[i('plan_count')])) + '</td>' +
          '<td class="small">' + (x[i('last_execution_time')] ? esc(M.ago(x[i('last_execution_time')])) : '–') + '</td>' +
          '<td>' + (x[i('object_name')] ? '<div class="small fw-semibold">' + esc(x[i('object_name')]) + '</div>' : '') + (x[i('query_id')] !== null && x[i('query_id')] !== undefined ? '<div class="small text-muted">Query Store id ' + esc(x[i('query_id')]) + '</div>' : '') + textCell(x[i('query_text')], 'Top CPU query') + '</td></tr>';
      }).join('') + '</tbody></table></div>' + src(p);
  }

  function drawWaits(r) {
    var p = r.waits; if (p.error) return err(p) + src(p);
    var d = p.data, R = rows(p);
    if (!R.length) return '<div class="text-muted">No waits to show.</div>' + src(p);
    var cols = d.columns;
    return '<table class="table table-sm mb-0" data-no-sort><thead><tr>' + cols.map(function (c) { return '<th>' + esc(c.replace(/_/g, ' ')) + '</th>'; }).join('') + '</tr></thead><tbody>' +
      R.map(function (x) { return '<tr>' + x.map(function (v, k) { var c = cols[k]; return '<td>' + (/_ms$/.test(c) ? ms(v) : /percent/.test(c) ? pct(v) : typeof v === 'number' ? n0(v) : esc(v)) + '</td>'; }).join('') + '</tr>'; }).join('') +
      '</tbody></table>' + src(p) + '<div class="small text-muted mt-1">SOS_SCHEDULER_YIELD = queries waiting for their turn on a busy CPU; CXPACKET/CXCONSUMER = parallel queries; PAGEIOLATCH = reading from disk; LCK_M_* = blocking.</div>';
  }

  function onClick(e) {
    var t = e.target.closest('[data-dc-tab]'); if (t) { e.preventDefault(); tab = t.getAttribute('data-dc-tab'); draw(); return; }
    if (e.target.closest('#dc-refresh')) { load(false); return; }
    var x = e.target.closest('[data-cpu-text]');
    if (x) {
      // Shown in place (a second Bootstrap modal on top of this one would close both on Escape).
      e.preventDefault();
      var cell = x.parentNode, open = cell.querySelector('.dc-full');
      if (open) { open.remove(); return; }
      var box = document.createElement('div'); box.className = 'dc-full mt-1';
      box.innerHTML = '<pre class="small p-2 mb-1 border rounded" style="white-space:pre-wrap;max-height:320px;overflow:auto;background:var(--bs-tertiary-bg);color:var(--bs-body-color)"></pre>' +
        '<button type="button" class="btn btn-sm btn-outline-secondary no-busy" data-dc-copy>Copy</button>';
      box.querySelector('pre').textContent = x.getAttribute('data-cpu-text');
      cell.appendChild(box);
      return;
    }
    var cp = e.target.closest('[data-dc-copy]'); if (cp) { M.copy(cp.parentNode.querySelector('pre').textContent); cp.textContent = 'Copied ✔'; return; }
    var k = e.target.closest('[data-dc-kill]');
    if (k && cur) {
      var sid = Number(k.getAttribute('data-dc-kill'));
      if (!confirm('Kill session ' + sid + ' in ' + cur.database + '?\n\nIts open transaction will be rolled back. This is written to the audit log.')) return;
      k.disabled = true;
      M.api('/kill', { targetId: cur.targetId, sessionId: sid, database: cur.database }).then(function (r) {
        if (r && (r.blocked || r.error)) { alert(r.blocked || r.error); k.disabled = false; } else load(false);
      }).catch(function (er) { alert(er.message); k.disabled = false; });
    }
  }

  window.VADbCpu = { open: open };
})();
