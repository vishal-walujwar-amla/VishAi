/* DBA Intelligence Phase 2: performance, blocking and deadlocks, queries, recommendations, configuration. */
(function () {
  'use strict';
  var D = window.VADba; if (!D) return;
  var esc = D.esc, $ = D.$, api = D.api, chip = D.chip, sevChip = D.sevChip, box = D.box, toast = D.toast;
  D.instanceTabs = D.instanceTabs || {};
  /** These checks need a SQL Server host or a managed instance. Azure SQL Database has its own tab (resources). */
  function hostedOrMi(d) { var p = d.info && d.info.platformClass; return !p || p === 'OnPremSqlServer' || p === 'AzureVm' || p === 'ManagedInstance' || p === 'Unknown'; }
  D.hostedOrMi = hostedOrMi;

  // ------------------------------------------------------------------ small SVG line chart
  function chart(title, points, o) {
    o = o || {};
    if (!points || points.length < 2) return '<div class="dba-vol"><div class="fw-semibold small">' + esc(title) + '</div><div class="text-muted small py-3">Not enough data yet.</div></div>';
    var W = 560, H = 120, pad = 30, vals = points.map(function (p) { return p.v; });
    var max = o.max != null ? o.max : Math.max.apply(null, vals.concat(o.crit || 0, o.warn || 0)) * 1.1 || 1, min = o.min != null ? o.min : 0;
    var t0 = Date.parse(points[0].t), t1 = Date.parse(points[points.length - 1].t) || t0 + 1;
    function X(t) { return pad + (Date.parse(t) - t0) / Math.max(1, t1 - t0) * (W - pad - 6); }
    function Y(v) { return H - 18 - (Math.min(max, Math.max(min, v)) - min) / Math.max(1e-9, max - min) * (H - 28); }
    var line = points.map(function (p) { return X(p.t).toFixed(1) + ',' + Y(p.v).toFixed(1); }).join(' ');
    var band = '';
    if (o.band && o.band.length > 1) {   // what is usual at this time: median to 95th percentile of past readings
      var up = o.band.map(function (b) { return X(b.t).toFixed(1) + ',' + Y(b.p95).toFixed(1); }), dn = o.band.slice().reverse().map(function (b) { return X(b.t).toFixed(1) + ',' + Y(b.p50).toFixed(1); });
      band = '<polygon points="' + up.concat(dn).join(' ') + '" fill="rgba(34,197,94,.16)"><title>Usual range for this time (median to 95th percentile)</title></polygon>';
    }
    var area = pad + ',' + (H - 18) + ' ' + line + ' ' + X(points[points.length - 1].t).toFixed(1) + ',' + (H - 18);
    function ref(v, color, text) { return v == null ? '' : '<line x1="' + pad + '" x2="' + (W - 6) + '" y1="' + Y(v).toFixed(1) + '" y2="' + Y(v).toFixed(1) + '" stroke="' + color + '" stroke-dasharray="4 3" stroke-width="1"/><text x="' + (W - 8) + '" y="' + (Y(v) - 2).toFixed(1) + '" text-anchor="end" font-size="9" fill="' + color + '">' + text + '</text>'; }
    var last = points[points.length - 1];
    var fmtT = function (t) { return new Date(t).toLocaleTimeString(undefined, { hour: '2-digit', minute: '2-digit', hour12: false }); };
    return '<div class="dba-vol"><div class="d-flex justify-content-between"><div class="fw-semibold small">' + esc(title) + '</div><div class="small"><b>' + esc((o.fmt || function (v) { return v.toFixed(1); })(last.v)) + '</b> ' + esc(o.unit || '') + '</div></div>' +
      '<svg viewBox="0 0 ' + W + ' ' + H + '" width="100%" height="' + H + '" role="img" aria-label="' + esc(title) + '"><polygon points="' + area + '" fill="rgba(99,102,241,.12)"/>' + band + ref(o.warn, '#ea8a0c', 'warn ' + o.warn) + ref(o.crit, '#dc2626', 'crit ' + o.crit) +
      '<polyline fill="none" stroke="#6366f1" stroke-width="1.6" points="' + line + '"/><text x="' + pad + '" y="' + (H - 4) + '" font-size="9" fill="currentColor" opacity=".6">' + fmtT(points[0].t) + '</text><text x="' + (W - 6) + '" y="' + (H - 4) + '" text-anchor="end" font-size="9" fill="currentColor" opacity=".6">' + fmtT(last.t) + '</text>' +
      '<text x="4" y="' + (Y(max) + 8) + '" font-size="9" fill="currentColor" opacity=".6">' + (max >= 100 ? Math.round(max) : max.toFixed(1)) + '</text><text x="4" y="' + (H - 18) + '" font-size="9" fill="currentColor" opacity=".6">' + min + '</text></svg></div>';
  }
  D.chart = chart;

  // ================================================================== performance tab
  D.instanceTabs.performance = {
    visible: hostedOrMi,
    label: 'Performance',
    render: function (el, ctx) {
      var hours = Number(sessionStorage.getItem('dba-perf-hours') || 6);
      async function load() {
        el.innerHTML = '<div class="text-muted p-3">Loading…</div>';
        var r; try { r = await api('GET', '/targets/' + ctx.id + '/performance?hours=' + hours); } catch (e) { el.innerHTML = box('danger', esc(e.message)); return; }
        var cs = r.counters, th = r.thresholds || {}, s = r.series, l = r.latest;
        var notMeasured = cs && cs.status !== 'Supported';
        el.innerHTML = '<div class="d-flex justify-content-between align-items-center mb-2"><div class="small text-muted">Collected every minute from performance counters, the scheduler ring buffer and file statistics. Cumulative counters are turned into rates; a restart or a cleared counter skips that interval instead of inventing a number.</div>' +
          '<select id="p-h" class="form-select form-select-sm w-auto">' + [1, 6, 24, 48].map(function (x) { return '<option value="' + x + '" ' + (x === hours ? 'selected' : '') + '>Last ' + x + ' h</option>'; }).join('') + '</select></div>' +
          (notMeasured ? box('warning', '<b>Counters not measured.</b> ' + esc(cs.detail || cs.status)) : '') +
          (r.baseline && r.baseline.unusual && r.baseline.unusual.length ? box('info', '<b>Unusual for this time.</b> ' + r.baseline.unusual.map(function (u) { return esc(u.summary); }).join(' ') + ' <span class="text-muted">(' + esc(r.baseline.unusual[0].confidence) + ' confidence: unusual is not the same as wrong.)</span>') : '') +
          (r.baseline && r.baseline.kind ? '<div class="small text-muted mb-2">The green band is what is usual for the same ' + (r.baseline.kind === 'HourOfWeek' ? 'hour of the week' : 'hour of the day') + ', from this server\'s own history (median to 95th percentile).</div>' : '<div class="small text-muted mb-2">Baselines appear after three days of history.</div>') +
          (r.counterResets.length ? box('info', 'Counters were reset or the server restarted at ' + r.counterResets.slice(-3).map(function (x) { return esc(D.local(x.t)); }).join(', ') + '. Those intervals are left blank on purpose.') : '') +
          '<div class="row g-3 mb-3">' + [['CPU (SQL Server)', l.cpu, '%'], ['Page life expectancy', l.ple, 's'], ['Memory grants pending', l.grants, ''], ['Batch requests/sec', l.batch, '']].map(function (k) { return '<div class="col-6 col-lg-3"><div class="dba-vol"><div class="small text-muted">' + k[0] + '</div><div class="fs-4 fw-semibold">' + (k[1] == null ? '—' : Number(k[1]).toFixed(k[1] > 100 ? 0 : 1)) + ' <span class="small text-muted">' + k[2] + '</span></div></div></div>'; }).join('') + '</div>' +
          '<div class="row g-3 mb-3"><div class="col-lg-6">' + chart('CPU used by SQL Server', s.cpu, { max: 100, warn: th.cpuWarn, crit: th.cpuCrit, unit: '%', band: r.baseline && r.baseline.cpu }) + '</div><div class="col-lg-6">' + chart('Batch requests per second', s.batch, { unit: '/s', band: r.baseline && r.baseline.batch }) + '</div>' +
          '<div class="col-lg-6">' + chart('Page life expectancy', s.ple, { unit: 's', fmt: function (v) { return v.toFixed(0); } }) + '</div><div class="col-lg-6">' + chart('Memory grants pending', s.grants, { unit: '', fmt: function (v) { return v.toFixed(0); } }) + '</div>' +
          '<div class="col-lg-6">' + chart('User connections', s.connections, { unit: '', fmt: function (v) { return v.toFixed(0); } }) + '</div><div class="col-lg-6">' + chart('Highest transaction log usage', s.logMax, { max: 100, warn: th.logWarn, crit: th.logCrit, unit: '%' }) + '</div></div>' +
          '<div class="row g-3"><div class="col-lg-7"><div class="card"><div class="p-3 pb-2 fw-semibold">Disk latency by database <span class="small text-muted fw-normal">(only intervals with enough I/O)</span></div><div class="table-responsive"><table class="table table-sm align-middle mb-0"><thead><tr><th>File group</th><th>Latest</th><th>Average</th><th>Worst</th><th>Operations</th></tr></thead><tbody>' +
          (r.io.length ? r.io.map(function (x) { var warn = x.kind === 'log' ? th.logWriteWarnMs : th.dataReadWarnMs, crit = x.kind === 'log' ? th.logWriteCritMs : th.dataReadCritMs; var c = x.latestMs >= crit ? 'text-danger' : x.latestMs >= warn ? 'text-warning' : ''; return '<tr><td>' + esc(x.scope) + '</td><td class="' + c + '"><b>' + x.latestMs + ' ms</b></td><td>' + x.avgMs + ' ms</td><td>' + x.maxMs + ' ms</td><td class="small">' + (x.latestOps != null ? Math.round(x.latestOps).toLocaleString() : '') + '</td></tr>'; }).join('') : '<tr><td colspan="5" class="p-3 text-muted">No I/O measured yet.</td></tr>') + '</tbody></table></div></div></div>' +
          '<div class="col-lg-5"><div class="card mb-3"><div class="p-3 pb-2 fw-semibold">Waits in this period <span class="small text-muted fw-normal">(selected types)</span></div><div class="table-responsive"><table class="table table-sm mb-0"><tbody>' +
          (r.waits.length ? r.waits.slice(0, 10).map(function (w) { return '<tr><td class="dba-mono">' + esc(w.type) + '</td><td class="text-end">' + (w.totalMs / 1000).toFixed(1) + ' s</td></tr>'; }).join('') : '<tr><td class="p-3 text-muted">None recorded.</td></tr>') + '</tbody></table></div></div>' +
          '<div class="card"><div class="p-3 pb-2 fw-semibold">Transaction logs and tempdb</div><div class="table-responsive"><table class="table table-sm mb-0"><tbody>' +
          (r.logs.length ? r.logs.map(function (x) { return '<tr><td>' + esc(x.database) + '</td><td class="' + (x.usedPct >= th.logCrit ? 'text-danger' : x.usedPct >= th.logWarn ? 'text-warning' : '') + '"><b>' + x.usedPct + '%</b></td><td class="small text-muted">' + esc(x.reuseWait || '') + '</td></tr>'; }).join('') : '<tr><td class="p-3 text-muted">No log above 50% used.</td></tr>') +
          (r.tempdb ? '<tr><td>tempdb data</td><td colspan="2">' + (r.tempdb.usedPct != null ? '<b>' + r.tempdb.usedPct.toFixed(1) + '%</b> of its limit' : (r.tempdb.usedMb != null ? Math.round(r.tempdb.usedMb) + ' MB used (files have no size limit)' : '')) + '</td></tr>' : '') + '</tbody></table></div></div></div></div>';
      }
      el.onchange = function (e) { if (e.target.id === 'p-h') { hours = Number(e.target.value); sessionStorage.setItem('dba-perf-hours', hours); load(); } };
      load();
    }
  };

  // ================================================================== blocking + deadlocks tab
  function chainRows(chain, headSession) {
    if (!chain || !chain.length) return '';
    return '<table class="table table-sm mb-0 small"><thead><tr><th>Blocked session</th><th>Behind</th><th>Waiting</th><th>Wait type</th><th>Login</th><th>Database</th><th>Statement (normalized)</th></tr></thead><tbody>' +
      chain.map(function (b) { return '<tr><td style="padding-left:' + (0.5 + b.Depth * 0.8) + 'rem">' + b.SessionId + '</td><td>' + b.BlockerId + '</td><td>' + Math.round(b.WaitMs / 1000) + ' s</td><td class="dba-mono">' + esc(b.WaitType || '') + '</td><td>' + esc(b.Login || '') + '</td><td>' + esc(b.Database || '') + '</td><td class="dba-mono">' + esc(b.Statement || '') + '</td></tr>'; }).join('') + '</tbody></table>';
  }

  D.instanceTabs.blocking = {
    visible: hostedOrMi,
    label: 'Blocking & deadlocks',
    render: function (el, ctx) {
      var hours = 6;
      async function load() {
        el.innerHTML = '<div class="text-muted p-3">Loading…</div>';
        var b, dl; try { b = await api('GET', '/targets/' + ctx.id + '/blocking?hours=' + hours); dl = await api('GET', '/targets/' + ctx.id + '/deadlocks?hours=' + Math.max(hours, 168)); } catch (e) { el.innerHTML = box('danger', esc(e.message)); return; }
        var latest = b.episodes[0];
        el.innerHTML = '<div class="row g-3 mb-3"><div class="col-lg-7">' + chart('Longest blocking wait', b.series, { unit: 's', fmt: function (v) { return v.toFixed(0); } }) + '</div>' +
          '<div class="col-lg-5"><div class="dba-vol h-100"><div class="fw-semibold small mb-1">Open transactions</div>' + (b.openTransactions && b.openTransactions.length ? '<table class="table table-sm mb-0 small"><thead><tr><th>Session</th><th>Login</th><th>Database</th><th>Open for</th></tr></thead><tbody>' + b.openTransactions.map(function (t) { return '<tr><td>' + t.session + '</td><td>' + esc(t.login || '') + '</td><td>' + esc(t.database || '') + '</td><td class="' + (t.seconds >= 1800 ? 'text-warning' : '') + '">' + D.dur(Math.round(t.seconds / 60)) + '</td></tr>'; }).join('') + '</tbody></table>' : '<div class="small text-muted">No open transactions seen.</div>') + '<div class="small text-muted mt-1">' + (b.openTransactionsAt ? 'as of ' + esc(D.ago(b.openTransactionsAt)) : '') + '</div></div></div></div>' +
          '<div class="card mb-3"><div class="p-3 pb-2 fw-semibold">Blocking snapshots <span class="small text-muted fw-normal">(' + (b.lastCollectedUtc ? 'last checked ' + esc(D.ago(b.lastCollectedUtc)) : 'not checked yet') + ')</span></div>' +
          (b.episodes.length ? b.episodes.slice(0, 20).map(function (ep) { return '<details class="px-3 pb-2" ' + (ep === latest ? 'open' : '') + '><summary class="small">' + esc(D.local(ep.t)) + ' · ' + ep.heads.length + ' head blocker(s) · longest wait ' + Math.max.apply(null, ep.heads.map(function (h) { return h.maxWaitSeconds; })) + ' s</summary>' +
            ep.heads.map(function (h) { return '<div class="border rounded p-2 my-2"><div><b>Session ' + h.session + '</b> blocks ' + h.blocked + ' session(s) · ' + esc(h.login || '') + (h.host ? ' @ ' + esc(h.host) : '') + (h.program ? ' · ' + esc(h.program) : '') + (h.database ? ' · ' + esc(h.database) : '') + ' · head status <b>' + esc(h.status || '?') + '</b>' + (h.openTranSeconds != null ? ' · transaction open ' + D.dur(Math.round(h.openTranSeconds / 60)) : '') + '</div>' +
              (h.statement ? '<div class="dba-mono mt-1">' + esc(h.statement) + '</div>' : '') + '<div class="small text-muted my-1">Waits: ' + esc(h.waitTypes || '') + (h.waitResources ? ' · ' + esc(h.waitResources) : '') + '</div>' + chainRows(h.chain, h.session) + '</div>'; }).join('') + '</details>'; }).join('') : '<div class="p-3 text-muted">No blocking seen in the last ' + hours + ' hours.</div>') + '</div>' +
          '<div class="card"><div class="p-3 pb-2 d-flex justify-content-between"><div class="fw-semibold">Deadlocks <span class="small text-muted fw-normal">(from the system_health session, each stored once)</span></div><button class="btn btn-outline-secondary btn-sm" data-exp="deadlocks">Export</button></div>' +
          (dl.items.length ? '<div class="px-3 small text-muted">' + dl.total + ' in the last ' + Math.round(dl.hours / 24) + ' days. ' + (dl.byDay.length ? 'Per day: ' + dl.byDay.slice(-7).map(function (d) { return esc(d.day.slice(5)) + ' ' + d.count; }).join(' · ') : '') + '</div><div class="table-responsive"><table class="table table-sm mb-0"><thead><tr><th>When</th><th>Objects</th><th>Sessions</th><th>Summary</th></tr></thead><tbody>' +
            dl.items.map(function (d) { return '<tr style="cursor:pointer" data-dl="' + d.id + '"><td class="small text-nowrap">' + esc(D.local(d.occurredUtc)) + '</td><td class="small">' + esc(d.objects || '') + '</td><td>' + d.processCount + '</td><td class="small">' + esc(d.summary || '') + '</td></tr><tr class="d-none" id="dl-' + d.id + '"><td colspan="4" class="bg-body-tertiary"></td></tr>'; }).join('') + '</tbody></table></div>' : '<div class="p-3 text-muted">No deadlocks recorded.</div>') + '</div>';
      }
      el.onclick = async function (e) {
        var x = e.target.closest('[data-exp]'); if (x) { D.download(x.getAttribute('data-exp'), 'csv', ctx.id); return; }
        var row = e.target.closest('[data-dl]'); if (!row) return;
        var id = row.getAttribute('data-dl'), det = $('#dl-' + id, el); if (!det) return;
        if (!det.classList.contains('d-none')) { det.classList.add('d-none'); return; }
        det.classList.remove('d-none'); var cell = det.firstElementChild; cell.innerHTML = 'Loading…';
        try {
          var d = await api('GET', '/deadlocks/' + id), g = d.graph || { processes: [], resources: [] };
          cell.innerHTML = '<div class="p-2"><div class="small mb-2">' + esc(d.summary || '') + '</div><table class="table table-sm small mb-2"><thead><tr><th>Session</th><th></th><th>Login</th><th>Application</th><th>Database</th><th>Isolation</th><th>Waiting for</th><th>Statement (normalized)</th></tr></thead><tbody>' +
            g.processes.map(function (p) { return '<tr class="' + (p.Victim ? 'table-danger' : '') + '"><td>' + (p.Spid == null ? '' : p.Spid) + '</td><td>' + (p.Victim ? '<b>victim</b>' : '') + '</td><td>' + esc(p.Login || '') + '</td><td>' + esc(p.App || '') + '</td><td>' + esc(p.Database || '') + '</td><td>' + esc(p.IsolationLevel || '') + '</td><td class="dba-mono">' + esc(p.WaitResource || '') + '</td><td class="dba-mono">' + esc(p.Statement || '') + '</td></tr>'; }).join('') + '</tbody></table>' +
            '<div class="small text-muted">Resources: ' + g.resources.map(function (r) { return esc(r.Kind + ' ' + (r.Object || '') + (r.Index ? ' / ' + r.Index : '')); }).join(' · ') + '</div></div>';
        } catch (err) { cell.innerHTML = box('danger', esc(err.message)); }
      };
      load();
    }
  };

  // ================================================================== queries tab
  D.instanceTabs.queries = {
    visible: hostedOrMi,
    label: 'Queries',
    render: function (el, ctx) {
      var sort = 'cpu', minutes = 60;
      async function load() {
        el.innerHTML = '<div class="text-muted p-3">Loading…</div>';
        var r; try { r = await api('GET', '/targets/' + ctx.id + '/queries?minutes=' + minutes + '&sort=' + sort); } catch (e) { el.innerHTML = box('danger', esc(e.message)); return; }
        el.innerHTML = '<div class="d-flex flex-wrap justify-content-between align-items-center gap-2 mb-2"><div class="small text-muted" style="max-width:760px">' + esc(r.note) + '</div><div class="d-flex gap-2"><select id="q-m" class="form-select form-select-sm w-auto">' + [30, 60, 240, 1440].map(function (x) { return '<option value="' + x + '" ' + (x === minutes ? 'selected' : '') + '>Last ' + (x >= 60 ? x / 60 + ' h' : x + ' min') + '</option>'; }).join('') + '</select>' +
          '<select id="q-s" class="form-select form-select-sm w-auto">' + [['cpu', 'Most CPU'], ['reads', 'Most reads'], ['elapsed', 'Most elapsed time'], ['executions', 'Most executions']].map(function (x) { return '<option value="' + x[0] + '" ' + (x[0] === sort ? 'selected' : '') + '>' + x[1] + '</option>'; }).join('') + '</select></div></div>' +
          (!r.enough ? box('info', 'Two collections are needed before differences can be shown. Query statistics are collected every five minutes.') : '') +
          '<div class="card"><div class="table-responsive"><table class="table table-sm align-middle mb-0"><thead><tr><th>Query</th><th>Database</th><th class="text-end">Runs</th><th class="text-end">CPU</th><th class="text-end">Share</th><th class="text-end">Avg CPU</th><th class="text-end">Avg elapsed</th><th class="text-end">Avg reads</th></tr></thead><tbody>' +
          (r.items.length ? r.items.map(function (q) { return '<tr><td style="max-width:420px"><details><summary class="dba-mono text-truncate" style="max-width:420px">' + esc((q.text || '').slice(0, 90)) + '</summary><div class="dba-mono mt-1" style="white-space:pre-wrap">' + esc(q.text || '') + '</div><div class="small text-muted">hash ' + esc(q.hash) + (q.skippedIntervals ? ' · ' + q.skippedIntervals + ' interval(s) skipped after a reset' : '') + '</div></details></td><td class="small">' + esc(q.database || '') + '</td><td class="text-end">' + q.executions.toLocaleString() + '</td><td class="text-end">' + (q.cpuMs / 1000).toFixed(1) + ' s</td><td class="text-end ' + (q.sharePct >= 30 ? 'text-warning fw-semibold' : '') + '">' + q.sharePct + '%</td><td class="text-end">' + q.avgCpuMs + ' ms</td><td class="text-end">' + q.avgElapsedMs + ' ms</td><td class="text-end">' + Number(q.avgReads).toLocaleString() + '</td></tr>'; }).join('') : '<tr><td colspan="8" class="p-3 text-muted">No query activity measured in this period.</td></tr>') + '</tbody></table></div></div>';
      }
      el.onchange = function (e) { if (e.target.id === 'q-s') { sort = e.target.value; load(); } if (e.target.id === 'q-m') { minutes = Number(e.target.value); load(); } };
      load();
    }
  };

  // ================================================================== recommendations (shared by the tab and the page)
  function recCard(r) {
    return '<details class="card mb-2" data-rec="' + r.id + '"><summary class="p-3" style="cursor:pointer">' + sevChip(r.severity) + ' ' + chip(r.status) + ' <span class="badge text-bg-light border ms-1" title="How sure the module is">' + esc(r.confidence) + ' confidence</span> <b class="ms-1">' + esc(r.title) + '</b>' +
      '<div class="small text-muted mt-1">' + esc(r.ruleId) + (r.target ? ' · ' + esc(r.target) : '') + (r.databaseName ? ' · ' + esc(r.databaseName) : '') + ' · first seen ' + esc(D.ago(r.firstSeenUtc)) + '</div><div class="small mt-1">' + esc(r.summary || '') + '</div></summary><div class="px-3 pb-3" data-rec-body="' + r.id + '"><div class="text-muted small">Open to load the details.</div></div></details>';
  }
  function bindRecs(root, reload) {
    root.addEventListener('toggle', async function (e) {
      var det = e.target; if (!det.matches || !det.matches('details[data-rec]') || !det.open) return;
      var id = det.getAttribute('data-rec'), body = $('[data-rec-body="' + id + '"]', det); if (body.getAttribute('data-loaded')) return;
      try {
        var r = await api('GET', '/recommendations/' + id); body.setAttribute('data-loaded', '1');
        body.innerHTML = (r.status === 'Dismissed' ? box('secondary', 'Dismissed by ' + esc(r.dismissedBy || '') + ': ' + esc(r.dismissReason || '') + (r.dismissedUntilUtc ? ' (until ' + esc(D.utc(r.dismissedUntilUtc)) + ')' : '')) : '') + D.contract(r.detail) +
          '<div class="mt-3 d-flex gap-2">' + (r.detail && r.detail.reviewScript ? '<button class="btn btn-outline-secondary btn-sm" data-copy="' + id + '">Copy script</button>' : '') +
          (D.isOp() && r.status === 'Open' ? '<button class="btn btn-outline-secondary btn-sm" data-dismiss="' + id + '">Dismiss…</button>' : '') + (D.isOp() && r.status === 'Dismissed' ? '<button class="btn btn-outline-primary btn-sm" data-reopen="' + id + '">Reopen</button>' : '') + '</div>';
        body._script = r.detail && r.detail.reviewScript;
      } catch (err) { body.innerHTML = box('danger', esc(err.message)); }
    }, true);
    root.addEventListener('click', async function (e) {
      var c = e.target.closest('[data-copy]'); if (c) { var b = $('[data-rec-body="' + c.getAttribute('data-copy') + '"]', root); try { await navigator.clipboard.writeText(b._script || ''); toast('Script copied. Review it before running it anywhere.'); } catch (x) { toast('Could not copy.', 'danger'); } return; }
      var d = e.target.closest('[data-dismiss]'); if (d) {
        var id = d.getAttribute('data-dismiss');
        D.modal('Dismiss this recommendation', '<p class="small text-muted">It stays dismissed until the date you choose (or until you reopen it). A reason is required and is recorded in the audit log.</p><label class="form-label small">Reason</label><input id="m-r" class="form-control mb-2" placeholder="e.g. Used by the month-end report"><label class="form-label small">Hide until (optional, your time)</label><input id="m-u" type="datetime-local" class="form-control">',
          [{ text: 'Cancel', cls: 'btn-outline-secondary' }, { text: 'Dismiss', onClick: async function (el) { var u = $('#m-u', el).value; await api('POST', '/recommendations/' + id + '/dismiss', { reason: $('#m-r', el).value, untilUtc: u ? new Date(u).toISOString() : null }); toast('Dismissed.'); reload(); return false; } }]);
        return;
      }
      var o = e.target.closest('[data-reopen]'); if (o) { try { await api('POST', '/recommendations/' + o.getAttribute('data-reopen') + '/reopen'); toast('Reopened.'); reload(); } catch (err) { toast(err.message, 'danger'); } }
    });
  }

  D.instanceTabs.advice = {
    visible: hostedOrMi,
    label: 'Recommendations',
    render: function (el, ctx) {
      var f = { status: 'Open', rule: '' };
      var bound = false;
      async function load() {
        el.innerHTML = '<div class="text-muted p-3">Loading…</div>';
        var r; try { r = await api('GET', '/recommendations?' + D.qs({ targetId: ctx.id, status: f.status, rule: f.rule, pageSize: 100 })); } catch (e) { el.innerHTML = box('danger', esc(e.message)); return; }
        var fam = { IDX: 'Indexes', STAT: 'Statistics', CFG: 'Configuration', QRY: 'Queries' };
        el.innerHTML = '<div class="small text-muted mb-2">Advice, not alerts: it never opens an incident or sends a message. Every item says what was measured, what is only inferred, the risks, how to confirm it worked and how to undo it. Scripts are for you to review; this product never runs them.</div>' +
          '<div class="d-flex flex-wrap gap-2 align-items-center mb-2"><div class="btn-group btn-group-sm">' + [['Open', 'Open'], ['Dismissed', 'Dismissed'], ['Resolved', 'Resolved'], ['all', 'All']].map(function (s) { return '<button class="btn btn-outline-secondary ' + (f.status === s[0] ? 'active' : '') + '" data-rs="' + s[0] + '">' + s[1] + '</button>'; }).join('') + '</div>' +
          '<div class="btn-group btn-group-sm"><button class="btn btn-outline-secondary ' + (f.rule === '' ? 'active' : '') + '" data-rf="">All kinds</button>' + Object.keys(fam).map(function (k) { return '<button class="btn btn-outline-secondary ' + (f.rule === k ? 'active' : '') + '" data-rf="' + k + '">' + fam[k] + '</button>'; }).join('') + '</div><span class="small text-muted ms-auto">' + r.total + ' item(s)</span><button class="btn btn-outline-secondary btn-sm" data-exp="recommendations">Export</button></div>' +
          (r.items.length ? r.items.map(recCard).join('') : '<div class="card p-4 text-center text-muted">Nothing here.' + (f.status === 'Open' ? ' Index and statistics advice is gathered once a day, configuration advice every six hours.' : '') + '</div>');
      }
      if (!bound) { bindRecs(el, load); bound = true; }
      el.onclick = null;
      el.addEventListener('click', function (e) { var s = e.target.closest('[data-rs]'); if (s) { f.status = s.getAttribute('data-rs'); load(); } var r = e.target.closest('[data-rf]'); if (r) { f.rule = r.getAttribute('data-rf'); load(); } var x = e.target.closest('[data-exp]'); if (x) D.download('recommendations', 'csv', ctx.id); });
      load();
    }
  };

  // ================================================================== configuration tab
  D.instanceTabs.config = {
    visible: hostedOrMi,
    label: 'Configuration',
    render: function (el, ctx) {
      api('GET', '/targets/' + ctx.id + '/config').then(function (r) {
        var sv = r.server;
        el.innerHTML = '<div class="small text-muted mb-2">A snapshot is stored only when something changed, so this is the history of changes to server settings and database options.</div><div class="row g-3"><div class="col-lg-5"><div class="card"><div class="p-3 pb-2 fw-semibold">Server settings' + (sv ? ' <span class="small text-muted fw-normal">' + esc(D.ago(sv.atUtc)) + '</span>' : '') + '</div>' +
          (sv ? '<table class="table table-sm mb-0"><tbody>' + Object.keys(sv.settings).map(function (k) { return '<tr><td>' + esc(k) + '</td><td class="text-end">' + esc(sv.settings[k] == 2147483647 ? '2147483647 (unlimited)' : sv.settings[k]) + '</td></tr>'; }).join('') + '</tbody></table>' : '<div class="p-3 text-muted">Not collected yet (every six hours).</div>') + '</div></div>' +
          '<div class="col-lg-7"><div class="card mb-3"><div class="p-3 pb-2 fw-semibold">Change history</div>' + (r.history.length ? '<div class="table-responsive"><table class="table table-sm mb-0"><thead><tr><th>When</th><th>Scope</th><th>Change</th></tr></thead><tbody>' + r.history.map(function (h) { return '<tr><td class="small text-nowrap">' + esc(D.local(h.atUtc)) + '</td><td class="small">' + esc(h.scope) + '</td><td class="small">' + h.changes.map(function (c) { return esc(c.setting) + ': <s>' + esc(c.from) + '</s> → <b>' + esc(c.to) + '</b>'; }).join('<br>') + '</td></tr>'; }).join('') + '</tbody></table></div>' : '<div class="p-3 text-muted">No changes recorded since monitoring started.</div>') + '</div>' +
          '<div class="card"><div class="p-3 pb-2 fw-semibold">Database options</div><div class="table-responsive"><table class="table table-sm mb-0 small"><thead><tr><th>Database</th><th>Auto-close</th><th>Auto-shrink</th><th>Page verify</th><th>Auto stats</th><th>Compat.</th></tr></thead><tbody>' +
          (r.databases.length ? r.databases.map(function (d) { var o = d.options; return '<tr><td>' + esc(d.name) + '</td><td class="' + (o.AutoClose ? 'text-warning' : '') + '">' + (o.AutoClose ? 'ON' : 'off') + '</td><td class="' + (o.AutoShrink ? 'text-warning' : '') + '">' + (o.AutoShrink ? 'ON' : 'off') + '</td><td class="' + (o.PageVerify !== 'CHECKSUM' ? 'text-warning' : '') + '">' + esc(o.PageVerify) + '</td><td>' + (o.AutoCreateStats ? 'create' : '') + ' ' + (o.AutoUpdateStats ? 'update' : '') + '</td><td>' + esc(o.CompatLevel) + '</td></tr>'; }).join('') : '<tr><td colspan="6" class="p-3 text-muted">Not collected yet.</td></tr>') + '</tbody></table></div></div></div></div>';
      }).catch(function (e) { el.innerHTML = box('danger', esc(e.message)); });
    }
  };

  // ================================================================== global recommendations page
  D.pages.recommendations = function (root) {
    var f = { status: 'Open', rule: '', q: '', page: 1 }, targets = [];
    async function load() {
      var r; try { r = await api('GET', '/recommendations?' + D.qs({ status: f.status, rule: f.rule, q: f.q, page: f.page, pageSize: 50 })); } catch (e) { root.innerHTML = '<div class="p-3">' + box('danger', esc(e.message)) + '</div>'; return; }
      var fam = { IDX: 'Indexes', STAT: 'Statistics', CFG: 'Configuration', QRY: 'Queries' };
      var pages = Math.max(1, Math.ceil(r.total / r.pageSize));
      root.innerHTML = '<div class="small"><a href="/Dba">← DBA Intelligence</a></div><h3 class="mb-1">💡 Recommendations</h3><div class="text-muted small mb-3">Index, statistics, query and configuration advice across every monitored server. Advice never opens an incident or sends a message. Each item shows what was measured, what is inferred, risks, how to confirm and how to undo. Scripts are for review only.</div>' +
        '<div class="card p-2 mb-3"><div class="d-flex flex-wrap gap-2 align-items-center"><div class="btn-group btn-group-sm">' + [['Open', 'Open'], ['Dismissed', 'Dismissed'], ['Resolved', 'Resolved'], ['all', 'All']].map(function (s) { return '<button class="btn btn-outline-secondary ' + (f.status === s[0] ? 'active' : '') + '" data-rs="' + s[0] + '">' + s[1] + '</button>'; }).join('') + '</div>' +
        '<div class="btn-group btn-group-sm"><button class="btn btn-outline-secondary ' + (f.rule === '' ? 'active' : '') + '" data-rf="">All kinds</button>' + Object.keys(fam).map(function (k) { return '<button class="btn btn-outline-secondary ' + (f.rule === k ? 'active' : '') + '" data-rf="' + k + '">' + fam[k] + '</button>'; }).join('') + '</div>' +
        '<input id="r-q" class="form-control form-control-sm w-auto" placeholder="Search" value="' + esc(f.q) + '"><span class="small text-muted ms-auto">' + r.total + ' item(s)</span><button class="btn btn-outline-secondary btn-sm" data-exp="recommendations">Export CSV</button></div></div>' +
        (r.items.length ? r.items.map(recCard).join('') : '<div class="card p-4 text-center text-muted">Nothing here.</div>') +
        (pages > 1 ? '<div class="small mt-2">Page ' + r.page + ' of ' + pages + ' <button class="btn btn-sm btn-outline-secondary py-0 ms-2" data-pg="-1" ' + (r.page <= 1 ? 'disabled' : '') + '>Prev</button> <button class="btn btn-sm btn-outline-secondary py-0" data-pg="1" ' + (r.page >= pages ? 'disabled' : '') + '>Next</button></div>' : '');
      var q = $('#r-q', root); var t = null; q.addEventListener('input', function () { clearTimeout(t); t = setTimeout(function () { f.q = q.value; f.page = 1; load().then(function () { var n = $('#r-q', root); n.focus(); n.setSelectionRange(n.value.length, n.value.length); }); }, 400); });
    }
    bindRecs(root, load);
    root.addEventListener('click', function (e) {
      var s = e.target.closest('[data-rs]'); if (s) { f.status = s.getAttribute('data-rs'); f.page = 1; load(); return; }
      var r = e.target.closest('[data-rf]'); if (r) { f.rule = r.getAttribute('data-rf'); f.page = 1; load(); return; }
      var p = e.target.closest('[data-pg]'); if (p) { f.page += Number(p.getAttribute('data-pg')); load(); return; }
      var x = e.target.closest('[data-exp]'); if (x) D.download('recommendations', 'csv');
    });
    load();
  };
})();
