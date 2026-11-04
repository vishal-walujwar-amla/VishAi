/* DB Migration wizard:
 * Source → Destination → Tables → Dependencies → Column mapping → Strategy → Execution mode → SQL preview → Dry run → Execute → Reconcile.
 * The browser only builds a plan and asks the server to check, approve and run it. Nothing is written to a destination without the approval step. */
(function () {
  'use strict';
  var root = document.getElementById('mgw-root'); if (!root) return;
  var MG = window.MG, esc = MG.esc, n = MG.n, $ = function (id) { return document.getElementById(id); };
  var STEPS = [['src', 'Source'], ['dst', 'Destination'], ['tables', 'Tables'], ['deps', 'Dependencies'], ['map', 'Column mapping'], ['strategy', 'Strategy'], ['mode', 'Execution mode'], ['preview', 'SQL preview'], ['dry', 'Dry run'], ['exec', 'Execute'], ['rec', 'Reconcile']];
  var S = { step: 0, max: 0, servers: [], dbs: {}, src: { ref: '', database: '' }, dst: { ref: '', database: '' }, conn: {}, all: null, allKey: '', selected: {}, disc: null, discKey: '', plan: { name: '', mode: 'direct', tables: [], options: { batchSize: 5000, minBatchSize: 250, maxBatchSize: 50000, adaptive: true, targetBatchSeconds: 6, maxParallelTables: 2, commandTimeoutSeconds: 300, maxRetries: 6, scriptRowsPerStatement: 500, scriptMaxStatementKb: 1024, useWatermarks: true, watchDestinationResources: true } }, dryRun: null, execRun: null, views: {} };
  var panel = $('mgw-panel'), bar = $('mgw-steps'), nav = $('mgw-nav');

  // ------------------------------------------------------------------ plumbing
  function endpointKey() { return [S.src.ref, S.src.database, S.dst.ref, S.dst.database].join('|'); }
  function planFor() { var p = JSON.parse(JSON.stringify(S.plan)); p.source = { ref: S.src.ref, database: S.src.database }; p.destination = { ref: S.dst.ref, database: S.dst.database }; return p; }
  function discTable(name) { return S.disc ? S.disc.tables.filter(function (t) { return t.table === name; })[0] : null; }
  function planTable(name) { return S.plan.tables.filter(function (t) { return t.table === name; })[0]; }
  function chosen() { return Object.keys(S.selected).filter(function (k) { return S.selected[k]; }); }
  function stopViews() { Object.keys(S.views).forEach(function (k) { if (S.views[k]) S.views[k].stop(); S.views[k] = null; }); }

  function drawSteps() {
    bar.innerHTML = STEPS.map(function (s, i) { return '<button type="button" class="mgw-step no-busy ' + (i === S.step ? 'active' : i <= S.max ? 'done' : '') + '" data-i="' + i + '" ' + (i > S.max ? 'disabled' : '') + '><span>' + (i + 1) + '</span> ' + esc(s[1]) + '</button>'; }).join('');
    var on = bar.querySelector('.mgw-step.active'); if (on && window.innerWidth < 576 && on.scrollIntoView) on.scrollIntoView({ block: 'nearest', inline: 'center' });   // phones: the strip swipes, keep the current step in view
    bar.querySelectorAll('[data-i]').forEach(function (b) { b.addEventListener('click', function () { go(Number(b.dataset.i)); }); });
    nav.innerHTML = '<button class="btn btn-outline-secondary no-busy" id="mgw-back" type="button" ' + (S.step === 0 ? 'disabled' : '') + '>← Back</button><span class="text-muted small" id="mgw-hint"></span><button class="btn btn-primary no-busy ms-auto" id="mgw-next" type="button" ' + (S.step === STEPS.length - 1 ? 'disabled' : '') + '>Next →</button>';
    $('mgw-back').addEventListener('click', function () { go(S.step - 1); }); $('mgw-next').addEventListener('click', next);
  }
  function hint(t) { var h = $('mgw-hint'); if (h) h.textContent = t || ''; }
  function go(i) { stopViews(); S.step = Math.max(0, Math.min(STEPS.length - 1, i)); S.max = Math.max(S.max, S.step); drawSteps(); panel.innerHTML = ''; RENDER[STEPS[S.step][0]](); window.scrollTo(0, 0); }
  function next() {
    var id = STEPS[S.step][0], bad = null;
    if (id === 'src' && (!S.src.ref || !S.src.database)) bad = 'Choose the source server and database.';
    if (id === 'dst' && (!S.dst.ref || !S.dst.database)) bad = 'Choose the destination server and database.';
    if (id === 'dst' && S.src.ref === S.dst.ref && S.src.database.toLowerCase() === S.dst.database.toLowerCase()) bad = 'The source and the destination are the same database.';
    if (id === 'tables' && chosen().length === 0) bad = 'Tick at least one table.';
    if (id === 'deps' && S.disc && S.disc.cycles.length) bad = 'These tables point at each other in a cycle. Remove one from the selection, or migrate them in two passes by hand.';
    if (id === 'deps' && S.disc && S.disc.tables.some(function (t) { return !t.destExists; })) bad = 'A selected table does not exist on the destination. This tool never creates tables: create it first (see Compare databases), or untick it.';
    if (id === 'mode' && !($('mgw-name').value || '').trim()) bad = 'Give the plan a name.';
    if (bad) { MG.toast(bad); hint(bad); return; }
    go(S.step + 1);
  }

  // ------------------------------------------------------------------ steps 1-2: connections
  function serverOptions(sel) {
    var groups = {}; S.servers.forEach(function (x) { (groups[x.group] = groups[x.group] || []).push(x); });
    var h = '<option value="">Choose a server…</option>'; Object.keys(groups).forEach(function (g) { h += '<optgroup label="' + esc(g) + '">' + groups[g].map(function (x) { return '<option value="' + esc(x.ref) + '"' + (x.ref === sel ? ' selected' : '') + '>' + esc(x.name) + '</option>'; }).join('') + '</optgroup>'; }); return h;
  }
  function endpointStep(side, title, blurb, isDest) {
    var e = S[side];
    panel.innerHTML = '<div class="card p-3"><h5>' + title + '</h5><div class="text-muted small mb-3">' + blurb + '</div><div class="row g-2 mb-2"><div class="col-md-6"><label class="form-label small mb-1" for="mgw-' + side + '-srv">Server or saved connection</label><select id="mgw-' + side + '-srv" class="form-select form-select-sm">' + serverOptions(e.ref) + '</select></div><div class="col-md-4"><label class="form-label small mb-1" for="mgw-' + side + '-db">Database</label><select id="mgw-' + side + '-db" class="form-select form-select-sm"><option value="">Database…</option></select></div><div class="col-md-2 d-flex align-items-end"><button class="btn btn-sm btn-outline-primary w-100" id="mgw-' + side + '-test" type="button">Test connection</button></div></div>' +
      '<div class="small text-muted">Not in the list? <a href="/Migration/Connections">Add a connection</a> (SQL Server, Azure SQL Database or Managed Instance; SQL login, Windows login or Microsoft Entra). Credentials are stored encrypted and never shown again.</div><div id="mgw-' + side + '-out" class="mt-3">' + (S.conn[side] ? MG.connCard(S.conn[side], isDest ? 'Destination' : 'Source') : '') + '</div></div>';
    var loadDbs = function () {
      var ref = $('mgw-' + side + '-srv').value, sel = $('mgw-' + side + '-db'); e.ref = ref; if (!ref) { sel.innerHTML = '<option value="">Database…</option>'; return Promise.resolve(); }
      sel.innerHTML = '<option value="">Loading…</option>';
      return (S.dbs[ref] ? Promise.resolve(S.dbs[ref]) : MG.api('GET', '/ep/databases?ref=' + encodeURIComponent(ref)).then(function (l) { S.dbs[ref] = l; return l; }))
        .then(function (l) { sel.innerHTML = '<option value="">Database…</option>' + l.map(function (d) { return '<option' + (d === e.database ? ' selected' : '') + '>' + esc(d) + '</option>'; }).join(''); })
        .catch(function (x) { sel.innerHTML = '<option value="">' + esc(x.message) + '</option>'; $('mgw-' + side + '-out').innerHTML = '<div class="mg-conn bad"><div class="small text-danger">' + esc(x.message) + '</div>' + (x.advice || []).map(function (a) { return '<div class="small text-muted">• ' + esc(a) + '</div>'; }).join('') + '</div>'; });
    };
    $('mgw-' + side + '-srv').addEventListener('change', function () { e.database = ''; S.conn[side] = null; loadDbs(); });
    $('mgw-' + side + '-db').addEventListener('change', function () { e.database = this.value; S.conn[side] = null; $('mgw-' + side + '-out').innerHTML = ''; });
    $('mgw-' + side + '-test').addEventListener('click', function () {
      if (!e.ref || !$('mgw-' + side + '-db').value) { MG.toast('Choose a server and a database first.'); return; } e.database = $('mgw-' + side + '-db').value;
      var out = $('mgw-' + side + '-out'); out.innerHTML = '<div class="text-muted small">Connecting…</div>';
      MG.api('POST', '/ep/test', { ref: e.ref, database: e.database, destination: !!isDest }).then(function (r) { S.conn[side] = r; out.innerHTML = MG.connCard(r, isDest ? 'Destination' : 'Source'); }).catch(function (x) { out.innerHTML = '<div class="alert alert-danger small">' + esc(x.message) + '</div>'; });
    });
    loadDbs();
  }

  // ------------------------------------------------------------------ step 3: tables
  function tablesStep() {
    panel.innerHTML = '<div class="card p-3"><h5>Table selection</h5><div class="text-muted small mb-2">Tick the tables to migrate. Parents of the chosen tables are offered in the next step. The destination must already have the tables (this tool never creates or alters tables).</div><div class="d-flex gap-2 mb-2 flex-wrap"><input type="search" class="form-control form-control-sm" style="max-width:280px" id="mgw-t-filter" placeholder="Filter tables…" aria-label="Filter tables"><button class="btn btn-sm btn-outline-secondary no-busy" id="mgw-t-all" type="button">Tick shown</button><button class="btn btn-sm btn-outline-secondary no-busy" id="mgw-t-none" type="button">Untick all</button><span class="small text-muted align-self-center" id="mgw-t-count"></span></div><div id="mgw-t-list" class="mg-tbl" style="max-height:480px"></div></div>';
    var draw = function () {
      var f = ($('mgw-t-filter').value || '').toLowerCase(), rows = S.all.filter(function (t) { return !f || t.name.toLowerCase().indexOf(f) >= 0; });
      $('mgw-t-list').innerHTML = '<table class="table table-sm small align-middle"><thead><tr><th></th><th>Table</th><th class="text-end">Rows</th><th>Key</th><th>On destination</th><th>Change Tracking</th></tr></thead><tbody>' + rows.map(function (t) { return '<tr><td><input type="checkbox" data-t="' + esc(t.name) + '" ' + (S.selected[t.name] ? 'checked' : '') + ' aria-label="Select ' + esc(t.name) + '"></td><td>' + esc(t.name) + '</td><td class="text-end">' + n(t.rows) + '</td><td>' + (t.hasKey ? '✔' : '<span class="text-danger">none</span>') + '</td><td>' + (t.onDestination ? '✔' : '<span class="text-danger">missing</span>') + '</td><td>' + (t.changeTracking ? '✔' : '') + '</td></tr>'; }).join('') + '</tbody></table>';
      $('mgw-t-count').textContent = chosen().length + ' selected of ' + S.all.length;
      $('mgw-t-list').querySelectorAll('[data-t]').forEach(function (c) { c.addEventListener('change', function () { S.selected[c.dataset.t] = c.checked; $('mgw-t-count').textContent = chosen().length + ' selected of ' + S.all.length; S.discKey = ''; }); });
    };
    var show = function () { draw(); $('mgw-t-filter').addEventListener('input', draw); $('mgw-t-all').addEventListener('click', function () { var f = ($('mgw-t-filter').value || '').toLowerCase(); S.all.forEach(function (t) { if (!f || t.name.toLowerCase().indexOf(f) >= 0) S.selected[t.name] = true; }); S.discKey = ''; draw(); }); $('mgw-t-none').addEventListener('click', function () { S.selected = {}; S.discKey = ''; draw(); }); };
    if (S.all && S.allKey === endpointKey()) return show();
    $('mgw-t-list').innerHTML = '<div class="text-muted small">Reading the source…</div>';
    MG.api('POST', '/discover', { source: S.src, destination: S.dst }).then(function (r) { S.all = r.tables; S.allKey = endpointKey(); show(); }).catch(function (e) { $('mgw-t-list').innerHTML = '<div class="alert alert-danger small">' + esc(e.message) + '</div>' + (e.advice || []).map(function (a) { return '<div class="small text-muted">• ' + esc(a) + '</div>'; }).join(''); });
  }

  // ------------------------------------------------------------------ discovery shared by steps 4-6
  function discover(cb) {
    var key = endpointKey() + '|' + chosen().sort().join(',');
    if (S.disc && S.discKey === key) return cb();
    panel.innerHTML = '<div class="text-muted">Reading both structures and working out the order, mapping and the safest way to select changes…</div>';
    MG.api('POST', '/discover', { source: S.src, destination: S.dst, tables: chosen() }).then(function (d) {
      S.disc = d; S.discKey = key;
      var keep = {}; S.plan.tables.forEach(function (t) { keep[t.table] = t; }); S.plan.tables = [];
      d.tables.forEach(function (t) {
        var old = keep[t.table];
        if (old) { S.plan.tables.push(old); return; }
        S.plan.tables.push({ table: t.table, destTable: t.destTable && t.destTable !== t.table ? t.destTable : null, columns: t.columns, strategy: 'insert', key: [], identity: t.hasIdentity ? 'preserve' : 'none', naturalKey: [], mode: 'full', column: null, from: null, to: null, filter: null, applyDeletes: false, overlapMinutes: 5 });
      });
      cb();
    }).catch(function (e) { panel.innerHTML = '<div class="alert alert-danger">' + esc(e.message) + '</div>'; });
  }

  // ------------------------------------------------------------------ step 4: dependencies
  function depsStep() {
    discover(function () {
      var d = S.disc, h = '<div class="card p-3"><h5>Dependency discovery</h5><div class="text-muted small mb-2">Parents are loaded before children, using the foreign keys of the source. Tables in the same step do not depend on each other and can run in parallel. Foreign keys are never disabled.</div>';
      if (d.cycles.length) h += '<div class="alert alert-danger small">These tables point at each other in a cycle, so no order satisfies every foreign key: <b>' + esc(d.cycles[0].join(', ')) + '</b>. Remove one of them from the selection or migrate them in two passes by hand.</div>';
      if (d.selfReferencing.length) h += '<div class="alert alert-warning small">Self-referencing: ' + esc(d.selfReferencing.join(', ')) + '. Rows load in key order, so a row that points at a higher key than its own is rejected by the foreign key.</div>';
      if (d.missingParents.length) h += '<div class="alert alert-warning small">The chosen tables point at tables that are not selected: <b>' + esc(d.missingParents.join(', ')) + '</b>. Their rows must already exist on the destination with the same ids. <button class="btn btn-sm btn-outline-primary no-busy ms-2" id="mgw-add-parents" type="button">Add them to the migration</button></div>';
      d.tables.forEach(function (t) { if (!t.destExists) h += '<div class="alert alert-danger small">' + esc(t.table) + ' does not exist on the destination.</div>'; });
      h += '<ol class="mb-0">' + d.levels.map(function (l) { return '<li class="mb-1"><span class="text-muted small">step ' + '</span> ' + l.map(function (t) { var dt = discTable(t); return '<span class="badge text-bg-light border me-1">' + esc(t) + ' <span class="text-muted">' + n(dt ? dt.rows : 0) + '</span></span>'; }).join('') + '</li>'; }).join('') + '</ol></div>';
      panel.innerHTML = h;
      var b = $('mgw-add-parents'); if (b) b.addEventListener('click', function () { d.missingParents.forEach(function (p) { S.selected[p] = true; }); S.discKey = ''; depsStep(); });
    });
  }

  // ------------------------------------------------------------------ step 5: column mapping
  var TRANSFORMS = [['', 'copy as is'], ['trim', 'trim spaces'], ['upper', 'UPPER'], ['lower', 'lower'], ['default:', 'default if empty…'], ['constant:', 'constant value…']];
  function mappingStep() {
    discover(function () {
      var h = '<div class="card p-3"><h5>Column mapping</h5><div class="text-muted small mb-2">Columns are matched by name. Change the destination table or column, leave a column out, or transform it on the way. Computed and rowversion columns are always left out. Findings show where a value may not fit.</div>';
      S.disc.tables.forEach(function (dt, i) {
        var pt = planTable(dt.table), errs = dt.findings.filter(function (f) { return f.level === 'error'; }).length, warns = dt.findings.filter(function (f) { return f.level === 'warning'; }).length;
        h += '<details class="mb-2 border rounded p-2" ' + (errs ? 'open' : '') + '><summary class="fw-semibold">' + esc(dt.table) + ' <span class="text-muted small">→ ' + esc(pt.destTable || dt.table) + ' · ' + pt.columns.length + ' columns' + (errs ? ' · <span class="text-danger">' + errs + ' error(s)</span>' : '') + (warns ? ' · <span class="text-warning-emphasis">' + warns + ' warning(s)</span>' : '') + '</span></summary><div class="mt-2" id="mgw-map-' + i + '"></div></details>';
      });
      panel.innerHTML = h + '</div>';
      S.disc.tables.forEach(function (dt, i) { drawMap(i); });
    });
  }
  function drawMap(i) {
    var dt = S.disc.tables[i], pt = planTable(dt.table), box = $('mgw-map-' + i); if (!box) return;
    var dcols = dt.destColumns || [], mapped = {}; pt.columns.forEach(function (c) { mapped[c.source] = c; });
    var h = '<div class="row g-2 mb-2"><div class="col-md-5"><label class="form-label small mb-1">Destination table</label><input class="form-control form-control-sm" data-dest value="' + esc(pt.destTable || dt.table) + '" aria-label="Destination table"></div><div class="col-md-3 d-flex align-items-end"><button class="btn btn-sm btn-outline-secondary no-busy" data-reload type="button">Reload destination columns</button></div></div>';
    h += '<div class="mg-tbl" style="max-height:340px"><table class="table table-sm small align-middle"><thead><tr><th>Source column</th><th>Type</th><th>→ Destination column</th><th>Transform</th><th>Use</th></tr></thead><tbody>';
    (dt.sourceColumns || []).forEach(function (c) {
      var m = mapped[c.name], lock = c.computed;
      var tr = m && m.transform ? (m.transform.indexOf('default:') === 0 ? 'default:' : m.transform.indexOf('constant:') === 0 ? 'constant:' : m.transform) : '', val = m && m.transform && m.transform.indexOf(':') > 0 ? m.transform.slice(m.transform.indexOf(':') + 1) : '';
      h += '<tr><td>' + esc(c.name) + (c.identity ? ' <span class="badge text-bg-light border">identity</span>' : '') + '</td><td class="text-muted">' + esc(c.type) + '</td><td>' + (lock ? '<span class="text-muted">left out</span>' : '<select class="form-select form-select-sm" data-col="' + esc(c.name) + '">' + '<option value="">(leave out)</option>' + dcols.filter(function (d) { return !d.computed; }).map(function (d) { return '<option' + (m && m.dest.toLowerCase() === d.name.toLowerCase() ? ' selected' : '') + ' value="' + esc(d.name) + '">' + esc(d.name) + ' (' + esc(d.type) + ')</option>'; }).join('') + '</select>') + '</td><td>' + (lock ? '' : '<div class="d-flex gap-1"><select class="form-select form-select-sm" data-tr="' + esc(c.name) + '">' + TRANSFORMS.map(function (t) { return '<option value="' + t[0] + '"' + (t[0] === tr ? ' selected' : '') + '>' + t[1] + '</option>'; }).join('') + '</select><input class="form-control form-control-sm ' + (tr.indexOf(':') > 0 ? '' : 'd-none') + '" data-trv="' + esc(c.name) + '" value="' + esc(val) + '" aria-label="Transform value"></div>') + '</td><td>' + (m ? '✔' : '') + '</td></tr>';
    });
    h += '</tbody></table></div>';
    if (dt.findings.length) h += '<div class="mt-2">' + dt.findings.map(function (f) { return '<div class="small text-' + (f.level === 'error' ? 'danger' : f.level === 'warning' ? 'warning-emphasis' : 'muted') + '">' + (f.level === 'error' ? '✖' : f.level === 'warning' ? '⚠' : 'ℹ') + ' ' + esc(f.check) + ': ' + esc(f.message) + '</div>'; }).join('') + '</div>';
    box.innerHTML = h;
    var sync = function () {
      var cols = [];
      box.querySelectorAll('[data-col]').forEach(function (sel) { if (!sel.value) return; var name = sel.dataset.col, t = box.querySelector('[data-tr="' + name + '"]'), v = box.querySelector('[data-trv="' + name + '"]'), tv = t ? t.value : ''; var m = { source: name, dest: sel.value }; if (tv) m.transform = tv.slice(-1) === ':' ? tv + (v ? v.value : '') : tv; cols.push(m); });
      pt.columns = cols; var d = box.querySelector('[data-dest]'); pt.destTable = d.value.trim() && d.value.trim() !== dt.table ? d.value.trim() : null;
    };
    box.querySelectorAll('[data-col],[data-tr],[data-trv],[data-dest]').forEach(function (el) { el.addEventListener('change', function () { if (el.dataset.tr) { var v = box.querySelector('[data-trv="' + el.dataset.tr + '"]'); v.classList.toggle('d-none', el.value.slice(-1) !== ':'); } sync(); }); });
    box.querySelector('[data-reload]').addEventListener('click', function () { sync(); MG.api('POST', '/ep/columns', { destination: S.dst, tables: [pt.destTable || dt.table] }).then(function (r) { dt.destColumns = r.columns; var m = {}; (dt.sourceColumns || []).forEach(function (c) { var d = r.columns.filter(function (x) { return x.name.toLowerCase() === c.name.toLowerCase() && !x.computed; })[0]; if (d && !c.computed) m[c.name] = d.name; }); pt.columns = Object.keys(m).map(function (k) { return { source: k, dest: m[k] }; }); drawMap(i); }).catch(function (e) { MG.toast(e.message); }); });
  }

  // ------------------------------------------------------------------ step 6: strategy
  function modeLabel(m) { return { 'full': 'Whole table every time', 'pk-range': 'New rows by key range', 'modified-date': 'Modified date column', 'rowversion': 'Rowversion column', 'change-tracking': 'Change Tracking', 'cdc': 'Change Data Capture (recommended only: not executable in this build)', 'filter': 'Custom filter' }[m] || m; }
  function strategyStep() {
    discover(function () {
      var o = S.plan.options;
      var h = '<div class="card p-3"><h5>Migration strategy</h5><div class="text-muted small mb-2">For every table: how rows are written (insert missing, update changed, or both), what happens to identity values, and how to select only what changed. The advisor recommends the safest selection method from what the source database really offers and states what each method cannot see.</div>' +
        '<div class="mb-2 d-flex gap-2 flex-wrap"><button class="btn btn-sm btn-outline-primary no-busy" id="mgw-use-rec" type="button">Use the recommended selection for every table</button><button class="btn btn-sm btn-outline-secondary no-busy" id="mgw-all-upsert" type="button">Upsert everywhere</button></div>';
      S.disc.tables.forEach(function (dt, i) { h += '<div class="border rounded p-2 mb-2" id="mgw-st-' + i + '"></div>'; });
      h += '<h6 class="mt-3">Throughput and safety</h6><div class="row g-2 small">' +
        field('mgw-o-batch', 'Batch size (rows)', o.batchSize) + field('mgw-o-par', 'Tables in parallel', o.maxParallelTables) + field('mgw-o-timeout', 'Command timeout (s)', o.commandTimeoutSeconds) + field('mgw-o-retries', 'Retries per batch', o.maxRetries) + field('mgw-o-min', 'Smallest batch', o.minBatchSize) + field('mgw-o-max', 'Largest batch', o.maxBatchSize) +
        '<div class="col-md-12"><label><input type="checkbox" id="mgw-o-adapt" ' + (o.adaptive ? 'checked' : '') + '> adaptive batch size (grows while batches are quick, shrinks when slow or throttled)</label> &nbsp; <label><input type="checkbox" id="mgw-o-res" ' + (o.watchDestinationResources ? 'checked' : '') + '> pause when the destination is under pressure (Azure CPU / IO / log-write limits, log fullness)</label> &nbsp; <label><input type="checkbox" id="mgw-o-wm" ' + (o.useWatermarks ? 'checked' : '') + '> use and save watermarks for incremental runs</label></div></div></div>';
      panel.innerHTML = h;
      S.disc.tables.forEach(function (dt, i) { drawStrategy(i); });
      $('mgw-use-rec').addEventListener('click', function () { S.disc.tables.forEach(function (dt, i) { var rec = dt.options.filter(function (x) { return x.recommended && x.mode !== 'cdc'; })[0] || dt.options.filter(function (x) { return x.mode === 'full'; })[0]; applyOption(planTable(dt.table), rec); drawStrategy(i); }); });
      $('mgw-all-upsert').addEventListener('click', function () { S.plan.tables.forEach(function (t) { t.strategy = 'upsert'; }); S.disc.tables.forEach(function (dt, i) { drawStrategy(i); }); });
      ['batch:batchSize', 'par:maxParallelTables', 'timeout:commandTimeoutSeconds', 'retries:maxRetries', 'min:minBatchSize', 'max:maxBatchSize'].forEach(function (p) { var k = p.split(':'); $('mgw-o-' + k[0]).addEventListener('change', function () { o[k[1]] = Number(this.value); }); });
      $('mgw-o-adapt').addEventListener('change', function () { o.adaptive = this.checked; }); $('mgw-o-res').addEventListener('change', function () { o.watchDestinationResources = this.checked; }); $('mgw-o-wm').addEventListener('change', function () { o.useWatermarks = this.checked; });
    });
  }
  function field(id, label, v) { return '<div class="col-md-2"><label class="form-label mb-1" for="' + id + '">' + label + '</label><input id="' + id + '" type="number" class="form-control form-control-sm" value="' + esc(v) + '"></div>'; }
  function applyOption(pt, o) { if (!o) return; pt.mode = o.mode; pt.column = o.column || null; if (o.mode !== 'full' && pt.strategy === 'insert') pt.strategy = 'upsert'; pt.applyDeletes = false; }
  function drawStrategy(i) {
    var dt = S.disc.tables[i], pt = planTable(dt.table), box = $('mgw-st-' + i); if (!box) return;
    var cols = dt.sourceColumns || [], rec = dt.options.filter(function (x) { return x.recommended; })[0];
    var h = '<div class="d-flex flex-wrap gap-2 align-items-baseline mb-1"><b>' + esc(dt.table) + '</b><span class="text-muted small">' + n(dt.rows) + ' rows' + (dt.destinationRows ? ' · ' + n(dt.destinationRows) + ' already on the destination' : '') + '</span></div>';
    h += '<div class="row g-2 align-items-end"><div class="col-md-2"><label class="form-label small mb-1">Write</label><select class="form-select form-select-sm" data-f="strategy"><option value="insert">Insert missing rows</option><option value="update">Update existing rows</option><option value="upsert">Update and insert</option></select></div>' +
      '<div class="col-md-2"><label class="form-label small mb-1">Identity values</label><select class="form-select form-select-sm" data-f="identity"><option value="preserve">Keep the source ids</option><option value="remap">New ids on the destination</option><option value="none">No identity</option></select></div>' +
      '<div class="col-md-3 ' + (pt.identity === 'remap' ? '' : 'd-none') + '" data-nk><label class="form-label small mb-1">Natural key (matches rows, comma separated)</label><input class="form-control form-control-sm" data-f="naturalKey" value="' + esc((pt.naturalKey || []).join(', ')) + '"></div>' +
      '<div class="col-md-3"><label class="form-label small mb-1">Select rows</label><select class="form-select form-select-sm" data-f="mode">' + ['full', 'pk-range', 'modified-date', 'rowversion', 'change-tracking', 'filter'].map(function (m) { return '<option value="' + m + '">' + esc(modeLabel(m)) + '</option>'; }).join('') + '</select></div>' +
      '<div class="col-md-2 ' + (['modified-date', 'rowversion', 'pk-range'].indexOf(pt.mode) >= 0 ? '' : 'd-none') + '" data-colwrap><label class="form-label small mb-1">Column</label><select class="form-select form-select-sm" data-f="column"><option value=""></option>' + cols.map(function (c) { return '<option' + (pt.column && pt.column.toLowerCase() === c.name.toLowerCase() ? ' selected' : '') + '>' + esc(c.name) + '</option>'; }).join('') + '</select></div></div>';
    h += '<div class="row g-2 mt-1"><div class="col-md-3 ' + (['modified-date', 'rowversion', 'change-tracking', 'pk-range'].indexOf(pt.mode) >= 0 ? '' : 'd-none') + '" data-fromwrap><label class="form-label small mb-1">Start from (blank = saved watermark)</label><input class="form-control form-control-sm" data-f="from" value="' + esc(pt.from || '') + '"></div>' +
      '<div class="col-md-3 ' + (pt.mode === 'pk-range' ? '' : 'd-none') + '" data-towrap><label class="form-label small mb-1">Up to key</label><input class="form-control form-control-sm" data-f="to" value="' + esc(pt.to || '') + '"></div>' +
      '<div class="col-md-6 ' + (pt.mode === 'filter' ? '' : 'd-none') + '" data-filterwrap><label class="form-label small mb-1">Condition on the source (use t.Column; read-only; checked and compiled by the source)</label><input class="form-control form-control-sm" data-f="filter" value="' + esc(pt.filter || '') + '" placeholder="t.ModifiedDate >= \'2025-01-01\' AND t.StoreId = 7"></div>' +
      '<div class="col-md-3 ' + (pt.mode === 'change-tracking' ? '' : 'd-none') + '" data-delwrap><label class="small mt-4"><input type="checkbox" data-f="applyDeletes" ' + (pt.applyDeletes ? 'checked' : '') + '> also delete on the destination what was deleted on the source (needs authorisation when approving)</label></div></div>';
    h += '<details class="mt-2"><summary class="small">' + (rec ? '★ Recommended: <b>' + esc(modeLabel(rec.mode)) + (rec.column ? ' (' + esc(rec.column) + ')' : '') + '</b>' : 'Recommendations') + ' · all ' + dt.options.length + ' options and their limits</summary>' +
      dt.options.map(function (o) { return '<div class="small border-top pt-1 mt-1"><b>' + (o.recommended ? '★ ' : '') + esc(modeLabel(o.mode)) + (o.column ? ' (' + esc(o.column) + ')' : '') + '</b> <button class="btn btn-sm btn-link no-busy py-0" data-use="' + esc(o.mode) + '|' + esc(o.column || '') + '" type="button" ' + (o.mode === 'cdc' ? 'disabled' : '') + '>use this</button><div>' + esc(o.why) + '</div><ul class="mb-1 text-muted">' + o.limits.map(function (l) { return '<li>' + esc(l) + '</li>'; }).join('') + '</ul></div>'; }).join('') + '</details>';
    box.innerHTML = h;
    box.querySelector('[data-f=strategy]').value = pt.strategy; box.querySelector('[data-f=identity]').value = pt.identity; box.querySelector('[data-f=mode]').value = pt.mode === 'cdc' ? 'full' : pt.mode;
    box.querySelectorAll('[data-f]').forEach(function (el) { el.addEventListener('change', function () {
      var f = el.dataset.f, v = el.type === 'checkbox' ? el.checked : el.value;
      if (f === 'naturalKey') pt.naturalKey = String(v).split(',').map(function (s) { return s.trim(); }).filter(Boolean);
      else pt[f] = (v === '' ? null : v);
      if (f === 'identity' || f === 'mode') drawStrategy(i);
    }); });
    box.querySelectorAll('[data-use]').forEach(function (b) { b.addEventListener('click', function () { var p = b.dataset.use.split('|'); applyOption(pt, { mode: p[0], column: p[1] || null }); drawStrategy(i); }); });
  }

  // ------------------------------------------------------------------ step 7: execution mode
  function modeStep() {
    var m = S.plan.mode;
    panel.innerHTML = '<div class="card p-3"><h5>Execution mode</h5><div class="mb-3"><label class="form-label small mb-1" for="mgw-name">Plan name</label><input class="form-control form-control-sm" id="mgw-name" maxlength="100" style="max-width:420px" value="' + esc(S.plan.name) + '" placeholder="for example: 9x-SPSI to Azure, first load"></div>' +
      [['script', 'A · Generate SQL scripts', 'Reads the source and writes SQL files (INSERT, UPDATE or UPSERT through a staging table), one transaction per batch, with a manifest of row counts and SHA-256 checksums and a SQLCMD package. Nothing is written to the destination: you review, download and run the scripts yourself. Files are streamed to disk, large values included.'],
       ['direct', 'B · Direct data transfer', 'Two independent connections; the application streams rows from the source and writes them to the destination in idempotent batches (SqlBulkCopy into a staging table, then one transaction). Durable checkpoints, safe retry of transient errors and throttling, resume after failure, reconciliation at the end.'],
       ['hybrid', 'C · Hybrid', 'Generates the scripts as in A, shows them, runs the preflight, asks for your explicit approval, then executes exactly those scripts against the destination (each file is checked against its checksum first) and keeps them for audit and repeatability.']].map(function (o) {
        return '<label class="d-block border rounded p-2 mb-2 ' + (m === o[0] ? 'border-primary' : '') + '"><input type="radio" name="mgw-mode" value="' + o[0] + '" ' + (m === o[0] ? 'checked' : '') + '> <b>' + o[1] + '</b><div class="small text-muted ms-4">' + o[2] + '</div></label>'; }).join('') +
      '<div class="d-flex gap-2 flex-wrap mt-2"><button class="btn btn-sm btn-outline-secondary no-busy" id="mgw-save" type="button">Save this plan</button><select class="form-select form-select-sm" id="mgw-load" style="max-width:260px" aria-label="Load a saved plan"><option value="">Load a saved plan…</option></select><button class="btn btn-sm btn-outline-secondary no-busy" id="mgw-export" type="button">Download the plan (JSON)</button></div></div>';
    panel.querySelectorAll('[name=mgw-mode]').forEach(function (r) { r.addEventListener('change', function () { S.plan.mode = r.value; modeStep(); }); });
    $('mgw-name').addEventListener('input', function () { S.plan.name = this.value; });
    $('mgw-save').addEventListener('click', function () { S.plan.name = $('mgw-name').value; MG.api('PUT', '/plans', { plan: planFor() }).then(function () { MG.toast('Plan saved'); loadPlans(); }).catch(function (e) { MG.toast(e.message); }); });
    $('mgw-export').addEventListener('click', function () { MG.download((S.plan.name || 'plan') + '.json', JSON.stringify(planFor(), null, 2), 'application/json'); });
    loadPlans();
  }
  var savedPlans = [];
  function loadPlans() { MG.api('GET', '/plans').then(function (l) { savedPlans = l; var s = $('mgw-load'); if (!s) return; s.innerHTML = '<option value="">Load a saved plan…</option>' + l.map(function (p) { return '<option value="' + p.id + '">' + esc(p.name) + '</option>'; }).join(''); s.onchange = function () { var p = savedPlans.filter(function (x) { return String(x.id) === s.value; })[0]; if (!p) return; S.plan = p.plan; S.src = { ref: p.plan.source.ref || '', database: p.plan.source.database || '' }; S.dst = { ref: p.plan.destination.ref || '', database: p.plan.destination.database || '' }; S.selected = {}; p.plan.tables.forEach(function (t) { S.selected[t.table] = true; }); S.disc = null; S.discKey = ''; S.all = null; S.conn = {}; MG.toast('Plan loaded: check the steps again before running'); modeStep(); }; }); }

  // ------------------------------------------------------------------ step 8: SQL preview
  function previewStep() {
    var names = S.plan.tables.map(function (t) { return t.table; });
    panel.innerHTML = '<div class="card p-3"><h5>SQL preview</h5><div class="text-muted small mb-2">The exact statements the engine runs for a table (read from the source, staging and apply on the destination), followed by the first rows as a script would carry them. Nothing is executed on the destination here.</div><div class="d-flex gap-2 mb-2"><select class="form-select form-select-sm" id="mgw-pv-t" style="max-width:360px" aria-label="Table">' + names.map(function (t) { return '<option>' + esc(t) + '</option>'; }).join('') + '</select><button class="btn btn-sm btn-primary" id="mgw-pv-go" type="button">Show SQL</button><button class="btn btn-sm btn-outline-secondary no-busy" id="mgw-pv-dl" type="button">Download</button></div><pre class="mg-code" id="mgw-pv-out" style="max-height:520px">Choose a table and press Show SQL.</pre></div>';
    $('mgw-pv-go').addEventListener('click', function () { var b = this; b.disabled = true; $('mgw-pv-out').textContent = 'Preparing…'; MG.api('POST', '/preview', { plan: planFor(), table: $('mgw-pv-t').value }).then(function (r) { $('mgw-pv-out').textContent = r.sql; }).catch(function (e) { $('mgw-pv-out').textContent = e.message; }).then(function () { b.disabled = false; }); });
    $('mgw-pv-dl').addEventListener('click', function () { MG.download($('mgw-pv-t').value.replace(/[^\w.]+/g, '_') + '-preview.sql', $('mgw-pv-out').textContent); });
  }

  // ------------------------------------------------------------------ steps 9-11: runs
  function startRun(kind, container, key) {
    container.innerHTML = '<div class="text-muted small">Creating the run and running the preflight…</div>';
    MG.api('POST', '/runs', { plan: planFor(), dryRun: kind === 'dry' }).then(function (r) {
      S[key] = r.id; return MG.api('POST', '/runs/' + r.id + '/preflight').catch(function (e) { MG.toast(e.message); });
    }).then(function () { container.innerHTML = ''; S.views[key] = MG.runView(container, S[key], { onState: function (d) { var st = d.run.state; if (d.run.state === 'completed' || st === 'failed') { /* shown in the viewer */ } } }); })
      .catch(function (e) { container.innerHTML = '<div class="alert alert-danger small">' + esc(e.message) + '</div>'; });
  }
  function dryStep() {
    var script = S.plan.mode === 'script';
    panel.innerHTML = '<div class="card p-3"><h5>' + (script ? 'Preflight (script mode)' : 'Dry run') + '</h5><div class="text-muted small mb-2">' + (script ? 'Script generation never writes to the destination. The preflight checks both connections, the mapping and the selection first.' : 'The preflight checks both connections, permissions, the mapping, type fit, dependency order and every selection method. The dry run then reads the source and applies every batch to the destination inside a transaction that is rolled back: it reports exactly what would be inserted, updated or skipped, and keeps nothing.') + '</div><div id="mgw-dry"></div></div>';
    if (S.dryRun) { S.views.dry = MG.runView($('mgw-dry'), S.dryRun, {}); $('mgw-dry').insertAdjacentHTML('beforebegin', '<button class="btn btn-sm btn-outline-secondary mb-2 no-busy" id="mgw-dry-new" type="button">Start over with the current plan</button>'); $('mgw-dry-new').addEventListener('click', function () { S.dryRun = null; stopViews(); dryStep(); }); }
    else { var b = document.createElement('button'); b.className = 'btn btn-primary'; b.textContent = script ? 'Run the preflight' : 'Run preflight and dry run'; b.type = 'button'; $('mgw-dry').appendChild(b); b.addEventListener('click', function () { startRun(script ? 'real' : 'dry', $('mgw-dry'), 'dryRun'); }); }
  }
  function execStep() {
    var mode = S.plan.mode, what = mode === 'script' ? 'generate the script package' : mode === 'hybrid' ? 'generate the scripts, approve, and run exactly those scripts on the destination' : 'approve and write to the destination';
    panel.innerHTML = '<div class="card p-3"><h5>Execute</h5><div class="text-muted small mb-2">Create the run for the plan as it is now, then ' + what + '. ' + (mode === 'script' ? '' : '<b>Approval:</b> you type the destination database name; the approval is tied to this exact plan, so changing the plan invalidates it. Foreign keys, check constraints and triggers stay on. Deletes on the destination need their own tick.') + '</div><div id="mgw-exec"></div></div>';
    if (S.execRun) { S.views.exec = MG.runView($('mgw-exec'), S.execRun, {}); }
    else { var b = document.createElement('button'); b.className = 'btn btn-primary'; b.textContent = 'Create the run and run the preflight'; b.type = 'button'; $('mgw-exec').appendChild(b); b.addEventListener('click', function () { startRun('real', $('mgw-exec'), 'execRun'); }); }
  }
  function recStep() {
    panel.innerHTML = '<div class="card p-3"><h5>Reconcile</h5><div class="text-muted small mb-2">After the data is written the tool reads both sides in key order and compares them row by row (a hash of every migrated column): scoped row counts, primary-key matches, column-level differences and duplicates. The result is part of the run report.</div><div id="mgw-rec"></div></div>';
    if (!S.execRun) { $('mgw-rec').innerHTML = '<div class="text-muted small">Run the migration in the previous step first.</div>'; return; }
    S.views.rec = MG.runView($('mgw-rec'), S.execRun, { tab: 'report' });
    $('mgw-rec').insertAdjacentHTML('beforeend', '<div class="small text-muted mt-3">All runs are listed under <a href="/Migration/Runs">Migration runs</a>. For incremental plans, run the same plan again later: each table continues from its saved watermark.</div>');
  }

  var RENDER = { src: function () { endpointStep('src', 'Source connection', 'Where the data comes from. The tool only reads from the source; a read-only login is enough (and safer).', false); },
    dst: function () { endpointStep('dst', 'Destination connection', 'Where the data must end up: SQL Server, Azure SQL Database, Elastic Pool, Hyperscale or Managed Instance. Writes need your explicit approval later. There is no linked server between the two: the application carries the data.', true); },
    tables: tablesStep, deps: depsStep, map: mappingStep, strategy: strategyStep, mode: modeStep, preview: previewStep, dry: dryStep, exec: execStep, rec: recStep };

  MG.api('GET', '/ep/servers').then(function (s) { S.servers = s; drawSteps(); RENDER.src(); }).catch(function (e) { panel.innerHTML = '<div class="alert alert-danger">' + esc(e.message) + '</div>'; });
  drawSteps();
})();
