/* DB Migration: shared helpers and the run viewer (preflight, approval, progress, logs, report, reconciliation, script package).
 * Used by the wizard and the Runs page. Every value is escaped before it goes into the page; scripts and reports are only shown or downloaded, never executed here. */
(function () {
  'use strict';
  var HDR = { 'X-VishAi-Request': '1', 'Content-Type': 'application/json' };
  var MG = window.MG = window.MG || {};
  MG.esc = function (s) { return String(s === null || s === undefined ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); };
  MG.n = function (x) { return Number(x || 0).toLocaleString(); };
  MG.api = function (method, path, body) {
    return fetch('/api/migration' + path, { method: method, credentials: 'same-origin', headers: HDR, body: body ? JSON.stringify(body) : undefined }).then(function (r) {
      if (r.redirected && /\/Login/i.test(r.url)) { location.href = '/Login'; throw new Error('Signed out'); }
      return r.json().catch(function () { return {}; }).then(function (j) { if (!r.ok) { var e = new Error(j.error || ('Request failed (' + r.status + ')')); e.advice = j.advice; throw e; } return j; });
    });
  };
  MG.toast = function (msg) { if (window.VA_toast) return window.VA_toast(msg); var t = document.createElement('div'); t.className = 'alert alert-dark position-fixed bottom-0 end-0 m-3 py-2 px-3 small'; t.style.zIndex = 2000; t.textContent = msg; document.body.appendChild(t); setTimeout(function () { t.remove(); }, 2500); };
  MG.download = function (name, text, type) { var a = document.createElement('a'); a.href = URL.createObjectURL(new Blob([text], { type: (type || 'text/plain') + ';charset=utf-8' })); a.download = name; document.body.appendChild(a); a.click(); setTimeout(function () { URL.revokeObjectURL(a.href); a.remove(); }, 500); };
  var esc = MG.esc, n = MG.n;

  MG.badge = function (state) {
    var cls = { completed: 'success', done: 'success', running: 'primary', queued: 'info', approved: 'info', preflighted: 'secondary', draft: 'secondary', failed: 'danger', cancelled: 'warning', skipped: 'warning', pending: 'secondary', scripted: 'success' }[state] || 'secondary';
    return '<span class="badge text-bg-' + cls + '">' + esc(state) + '</span>';
  };

  /** A connection test result as a small card: platform, version, TLS, address, permissions and the advice. */
  MG.connCard = function (r, label) {
    if (!r) return '';
    var ok = r.ok, h = '<div class="mg-conn ' + (ok ? 'ok' : 'bad') + '"><div class="fw-semibold">' + (ok ? '✔ ' : '✖ ') + esc(label || 'Connection') + ' ' + (ok ? 'works' : 'failed') + (ok ? ' <span class="text-muted small">(' + r.ms + ' ms)</span>' : '') + '</div>';
    if (ok) {
      h += '<div class="small">' + esc(r.platform) + ' ' + esc(r.version || '') + ' · ' + esc(r.edition || '') + (r.serviceObjective ? ' · ' + esc(r.serviceObjective) : '') + '</div>';
      h += '<div class="small text-muted">Database ' + esc(r.database || '') + ' · login ' + esc(r.login || '') + ' · ' + (r.encrypted ? '🔒 TLS encrypted' : '⚠ not encrypted') + (r.resolvedAddress ? ' · ' + esc(r.resolvedAddress) + (r.privateAddress ? ' (private address)' : ' (public address)') : '') + '</div>';
      h += '<div class="small">Can read: ' + (r.canRead ? 'yes' : 'no') + ' · can write: ' + (r.canWrite ? 'yes' : 'no') + (r.changeTracking ? ' · Change Tracking on' : '') + (r.collation ? ' · ' + esc(r.collation) : '') + '</div>';
    } else h += '<div class="small text-danger">' + esc(r.error) + '</div>';
    (r.advice || []).forEach(function (a) { h += '<div class="small text-muted mt-1">• ' + esc(a) + '</div>'; });
    return h + '</div>';
  };

  var LEVEL = { error: ['danger', '✖'], warning: ['warning', '⚠'], info: ['secondary', 'ℹ'] };

  function preflightHtml(p) {
    if (!p) return '<div class="text-muted small">The preflight has not been run.</div>';
    var h = '<div class="mb-2">' + (p.ok ? '<span class="badge text-bg-success">Preflight passed</span>' : '<span class="badge text-bg-danger">Preflight found ' + p.errors + ' error(s)</span>') + ' <span class="text-muted small">' + p.warnings + ' warning(s) · ' + n(p.totalSourceRows) + ' source rows in ' + p.tables.length + ' table(s)</span></div>';
    if (p.source) h += MG.connCard(p.source, 'Source'); if (p.destination) h += MG.connCard(p.destination, 'Destination');
    ['error', 'warning', 'info'].forEach(function (lv) {
      var items = p.items.filter(function (i) { return i.level === lv; }); if (!items.length) return;
      h += '<details class="mt-2" ' + (lv !== 'info' ? 'open' : '') + '><summary class="small fw-semibold text-' + LEVEL[lv][0] + '">' + LEVEL[lv][1] + ' ' + lv + 's (' + items.length + ')</summary><table class="table table-sm small mb-0"><tbody>' +
        items.map(function (i) { return '<tr><td class="text-nowrap">' + esc(i.table || '') + '</td><td class="text-nowrap text-muted">' + esc(i.check) + '</td><td>' + esc(i.message) + '</td></tr>'; }).join('') + '</tbody></table></details>';
    });
    if (p.tables.length) h += '<details class="mt-2"><summary class="small fw-semibold">Tables in order (' + p.tables.length + ')</summary><div class="mg-tbl"><table class="table table-sm small"><thead><tr><th>Step</th><th>Source</th><th>Destination</th><th class="text-end">Source rows</th><th class="text-end">Destination rows</th><th>Strategy</th><th>Selection</th><th class="text-end">Batches</th></tr></thead><tbody>' +
      p.tables.map(function (t) { return '<tr><td>' + (t.level + 1) + '</td><td>' + esc(t.table) + '</td><td>' + esc(t.destTable) + '</td><td class="text-end">' + n(t.sourceRows) + '</td><td class="text-end">' + n(t.destinationRows) + '</td><td>' + esc(t.strategy) + '</td><td>' + esc(t.selection) + '</td><td class="text-end">' + n(t.estimatedBatches) + '</td></tr>'; }).join('') + '</tbody></table></div></details>';
    return h;
  }

  function progressHtml(tables) {
    if (!tables.length) return '<div class="text-muted small">Nothing has run yet.</div>';
    return '<div class="mg-tbl"><table class="table table-sm small align-middle"><thead><tr><th>Table</th><th>State</th><th style="min-width:160px">Progress</th><th class="text-end">Read</th><th class="text-end">Inserted</th><th class="text-end">Updated</th><th class="text-end">Deleted</th><th class="text-end">Already there</th><th class="text-end">Batches</th><th class="text-end">Retries</th></tr></thead><tbody>' +
      tables.map(function (t) {
        var pct = t.state === 'done' ? 100 : (t.total ? Math.min(99, Math.round(100 * t.rowsRead / t.total)) : 0);
        return '<tr><td>' + esc(t.table) + (t.error ? '<div class="text-danger">' + esc(t.error) + '</div>' : '') + '</td><td>' + MG.badge(t.state) + '</td><td><div class="progress" style="height:8px"><div class="progress-bar ' + (t.state === 'failed' ? 'bg-danger' : '') + '" style="width:' + pct + '%"></div></div><div class="text-muted">' + pct + '%' + (t.total ? ' of ' + n(t.total) : '') + (t.batchSize ? ' · batch ' + n(t.batchSize) : '') + '</div></td><td class="text-end">' + n(t.rowsRead) + '</td><td class="text-end">' + n(t.rowsInserted) + '</td><td class="text-end">' + n(t.rowsUpdated) + '</td><td class="text-end">' + n(t.rowsDeleted) + '</td><td class="text-end">' + n(t.rowsSkipped) + '</td><td class="text-end">' + n(t.batches) + '</td><td class="text-end">' + n(t.retries) + '</td></tr>';
      }).join('') + '</tbody></table></div>';
  }

  function reportHtml(rep) {
    if (!rep) return '';
    var h = '<div class="mb-2"><span class="mg-stat mg-new">' + n(rep.totalInserted) + ' inserted</span><span class="mg-stat mg-diff">' + n(rep.totalUpdated) + ' updated</span><span class="mg-stat mg-gone">' + n(rep.totalDeleted) + ' deleted</span><span class="mg-stat mg-same">' + n(rep.totalSkipped) + ' already there</span><span class="mg-stat">' + rep.totalRetries + ' retries</span><span class="mg-stat">' + Math.round(rep.seconds) + ' s</span></div>';
    (rep.messages || []).forEach(function (m) { h += '<div class="alert alert-warning small py-1">' + esc(m) + '</div>'; });
    (rep.tables || []).forEach(function (t) { (t.notes || []).forEach(function (m) { h += '<div class="small text-muted">' + esc(t.table) + ': ' + esc(m) + '</div>'; }); });
    if (rep.reconcile && rep.reconcile.length) {
      h += '<h6 class="mt-3">Reconciliation <span class="badge text-bg-' + (rep.reconciled ? 'success' : 'danger') + '">' + (rep.reconciled ? 'every table matches' : 'differences found') + '</span></h6><div class="small text-muted mb-1">Each source row in scope was matched to the destination by its key and compared column by column (a hash of every migrated column).</div>' +
        '<div class="mg-tbl"><table class="table table-sm small"><thead><tr><th>Table</th><th>Key</th><th class="text-end">Source rows in scope</th><th class="text-end">Matched</th><th class="text-end">Missing</th><th class="text-end">Different</th><th class="text-end">Duplicates</th><th></th></tr></thead><tbody>' +
        rep.reconcile.map(function (r) { return '<tr><td>' + esc(r.table) + '</td><td>' + esc(r.keyColumns) + '</td><td class="text-end">' + n(r.sourceRowsInScope) + '</td><td class="text-end">' + n(r.destinationMatched) + '</td><td class="text-end ' + (r.missingOnDestination ? 'text-danger fw-bold' : '') + '">' + n(r.missingOnDestination) + '</td><td class="text-end ' + (r.different ? 'text-danger fw-bold' : '') + '">' + n(r.different) + '</td><td class="text-end ' + (r.destinationDuplicates ? 'text-danger fw-bold' : '') + '">' + n(r.destinationDuplicates) + '</td><td>' + (r.ok ? '✔' : '✖ ' + esc(r.error || '')) + '</td></tr>' +
          ((r.differentSample || []).length ? '<tr><td colspan="8"><details><summary class="small text-danger">' + r.differentSample.length + ' differing row(s)</summary>' + r.differentSample.map(function (d) { return '<div class="small"><b>' + esc(d.key) + '</b>: ' + d.columns.map(function (c) { return esc(c.column) + ' (' + esc(c.source === null ? 'empty' : c.source) + ' → ' + esc(c.destination === null ? 'empty' : c.destination) + ')'; }).join('; ') + '</div>'; }).join('') + '</details></td></tr>' : '') +
          ((r.missingSample || []).length ? '<tr><td colspan="8"><details><summary class="small text-danger">' + r.missingSample.length + ' missing key(s)</summary><div class="small">' + r.missingSample.map(esc).join(' · ') + '</div></details></td></tr>' : ''); }).join('') + '</tbody></table></div>';
    }
    return h;
  }

  /** Mounts the viewer of one run into a container. Returns {stop()}. */
  MG.runView = function (box, runId, opts) {
    opts = opts || {}; var timer = null, lastLog = 0, stopped = false, logs = [], data = null;
    box.innerHTML = '<div class="mg-run"><div class="mg-run-head mb-2"></div><div class="mg-run-actions mb-3"></div><ul class="nav nav-pills small mb-2"><li class="nav-item"><button class="nav-link active no-busy" data-tab="progress" type="button">Progress</button></li><li class="nav-item"><button class="nav-link no-busy" data-tab="preflight" type="button">Preflight</button></li><li class="nav-item"><button class="nav-link no-busy" data-tab="report" type="button">Report &amp; reconciliation</button></li><li class="nav-item"><button class="nav-link no-busy" data-tab="package" type="button">Script package</button></li><li class="nav-item"><button class="nav-link no-busy" data-tab="log" type="button">Log</button></li></ul><div class="mg-run-body"></div></div>';
    var head = box.querySelector('.mg-run-head'), actions = box.querySelector('.mg-run-actions'), body = box.querySelector('.mg-run-body'), tab = opts.tab || 'progress';
    box.querySelectorAll('[data-tab]').forEach(function (x) { x.classList.toggle('active', x.dataset.tab === tab); });
    box.querySelectorAll('[data-tab]').forEach(function (b) { b.addEventListener('click', function () { tab = b.dataset.tab; box.querySelectorAll('[data-tab]').forEach(function (x) { x.classList.toggle('active', x === b); }); draw(); if (tab === 'package') loadPackage(); }); });

    function act(label, cls, fn, title) { var b = document.createElement('button'); b.className = 'btn btn-sm ' + cls + ' me-2 no-busy'; b.type = 'button'; b.textContent = label; if (title) b.title = title; b.addEventListener('click', function () { b.disabled = true; fn().catch(function (e) { MG.toast(e.message); }).then(function () { b.disabled = false; refresh(); }); }); actions.appendChild(b); return b; }

    function drawActions() {
      actions.innerHTML = ''; var r = data.run, mode = r.mode, busy = r.state === 'queued' || r.state === 'running';
      if (busy) { act('Cancel run', 'btn-outline-danger', function () { return MG.api('POST', '/runs/' + runId + '/cancel'); }); return; }
      act(r.state === 'draft' ? 'Run preflight' : 'Run preflight again', 'btn-outline-primary', function () { return MG.api('POST', '/runs/' + runId + '/preflight').then(function () { tab = 'preflight'; box.querySelectorAll('[data-tab]').forEach(function (x) { x.classList.toggle('active', x.dataset.tab === 'preflight'); }); }); });
      var pass = r.state === 'preflighted' || r.state === 'approved' || r.state === 'completed' || r.state === 'failed' || r.state === 'cancelled';
      if (mode === 'script') { if (pass) act('Generate scripts', 'btn-primary', function () { return MG.api('POST', '/runs/' + runId + '/start'); }); }
      else if (r.dryRun) { if (pass) act('Start dry run', 'btn-primary', function () { return MG.api('POST', '/runs/' + runId + '/start'); }, 'Applies every batch and rolls it back: nothing is kept'); }
      else {
        if (r.state === 'preflighted') {
          var wrap = document.createElement('div'); wrap.className = 'd-inline-flex align-items-center gap-2 flex-wrap';
          wrap.innerHTML = '<input class="form-control form-control-sm" style="width:220px" placeholder="Type the destination database name" aria-label="Type the destination database name" id="mg-approve-db"><label class="small"><input type="checkbox" id="mg-approve-del"> allow deleting on the destination (Change Tracking deletes)</label><button class="btn btn-sm btn-warning no-busy" type="button" id="mg-approve-go">Approve writing to the destination</button>';
          actions.appendChild(wrap);
          wrap.querySelector('#mg-approve-go').addEventListener('click', function () { MG.api('POST', '/runs/' + runId + '/approve', { typedDatabase: wrap.querySelector('#mg-approve-db').value, allowDeletes: wrap.querySelector('#mg-approve-del').checked }).then(function () { MG.toast('Approved'); refresh(); }).catch(function (e) { MG.toast(e.message); }); });
        }
        if (r.state === 'approved' || ((r.state === 'failed' || r.state === 'cancelled') && r.approvedBy && r.planMatchesApproval)) act(r.state === 'approved' ? 'Start the migration' : 'Resume the migration', 'btn-success', function () { return MG.api('POST', '/runs/' + runId + '/start'); }, 'Continues from the last checkpoint');
      }
      if (mode === 'script' && r.state === 'completed') act('I ran the scripts: save watermarks', 'btn-outline-secondary', function () { return MG.api('POST', '/runs/' + runId + '/watermarks').then(function (x) { MG.toast('Watermarks saved for ' + x.saved + ' table(s)'); }); }, 'Incremental plans continue from here next time');
      if (data.report) act('Download report (JSON)', 'btn-outline-secondary', function () { location.href = '/api/migration/runs/' + runId + '/report'; return Promise.resolve(); });
    }

    function draw() {
      if (!data) return; var r = data.run;
      head.innerHTML = '<div class="d-flex flex-wrap gap-2 align-items-baseline"><b>' + esc(r.planName) + '</b>' + MG.badge(r.state) + '<span class="badge text-bg-light border">' + esc(r.mode) + (r.dryRun ? ' · dry run' : '') + '</span><span class="text-muted small">' + esc(data.plan ? data.plan.source + ' → ' + data.plan.destination : '') + ' · ' + (data.plan ? data.plan.tables : 0) + ' table(s)</span>' +
        (r.approvedBy ? '<span class="small text-muted">approved by ' + esc(r.approvedBy) + (r.planMatchesApproval ? '' : ' (plan changed since: approve again)') + '</span>' : '') + '</div>' + (r.error ? '<div class="alert alert-danger small py-1 mt-2">' + esc(r.error) + '</div>' : '');
      if (tab === 'progress') body.innerHTML = progressHtml(data.tables);
      else if (tab === 'preflight') body.innerHTML = preflightHtml(data.preflight);
      else if (tab === 'report') body.innerHTML = data.report ? reportHtml(data.report) : '<div class="text-muted small">The report appears when the run finishes.</div>';
      else if (tab === 'log') body.innerHTML = '<div class="mg-tbl" style="max-height:420px"><table class="table table-sm small"><tbody>' + logs.map(function (l) { return '<tr class="' + (l.level === 'error' ? 'table-danger' : l.level === 'warn' ? 'table-warning' : '') + '"><td class="text-nowrap">' + esc(new Date(l.atUtc + (/Z$/.test(l.atUtc) ? '' : 'Z')).toLocaleTimeString()) + '</td><td class="text-nowrap">' + esc(l.table || '') + '</td><td>' + esc(l.message) + '</td></tr>'; }).join('') + '</tbody></table></div>';
    }

    function loadPackage() {
      body.innerHTML = '<div class="text-muted small">Loading…</div>';
      MG.api('GET', '/runs/' + runId + '/package').then(function (p) {
        var m = p.manifest, h = '<div class="mb-2 d-flex gap-2 flex-wrap"><a class="btn btn-sm btn-outline-primary" href="/api/migration/runs/' + runId + '/package/zip">Download the whole package (zip)</a><span class="small text-muted align-self-center">' + (m ? n(m.totalFiles) + ' files · ' + n(m.totalRows) + ' rows · generated ' + esc(m.generatedUtc) : '') + '</span></div><div class="small text-muted mb-2">Run <code>run-all.sqlcmd</code> with sqlcmd from the package folder, connected to the destination, or open the files in order in SSMS / Azure Data Studio. manifest.json lists each file with its row count and SHA-256 checksum. No credentials are stored in the package.</div>';
        h += '<div class="mg-tbl" style="max-height:360px"><table class="table table-sm small"><thead><tr><th>File</th><th class="text-end">Size</th><th>Rows</th><th>SHA-256</th><th></th></tr></thead><tbody>' + p.files.map(function (f) { var mf = null; if (m) m.tables.forEach(function (t) { t.files.forEach(function (x) { if (x.name === f.name) mf = x; }); }); return '<tr><td>' + esc(f.name) + '</td><td class="text-end">' + n(f.bytes) + '</td><td>' + (mf ? n(mf.rows) : '') + '</td><td class="text-muted">' + (mf ? esc(mf.sha256.slice(0, 16)) + '…' : '') + '</td><td><button class="btn btn-sm btn-outline-secondary no-busy" data-file="' + esc(f.name) + '" type="button">Preview</button> <a class="btn btn-sm btn-outline-secondary" href="/api/migration/runs/' + runId + '/package/file?full=true&name=' + encodeURIComponent(f.name) + '">Download</a></td></tr>'; }).join('') + '</tbody></table></div><pre class="mg-code mt-2 d-none" id="mg-file-view"></pre>';
        body.innerHTML = h;
        body.querySelectorAll('[data-file]').forEach(function (b) { b.addEventListener('click', function () { MG.api('GET', '/runs/' + runId + '/package/file?name=' + encodeURIComponent(b.dataset.file)).then(function (x) { var v = body.querySelector('#mg-file-view'); v.classList.remove('d-none'); v.textContent = x.text + (x.truncated ? '\n… (first 200 KB of ' + n(x.bytes) + ' bytes; download for the rest)' : ''); }); }); });
      }).catch(function () { body.innerHTML = '<div class="text-muted small">This run has no script package on disk.</div>'; });
    }

    function refresh() {
      if (stopped) return Promise.resolve();
      return MG.api('GET', '/runs/' + runId).then(function (d) { data = d; drawActions(); if (tab !== 'package') draw(); return MG.api('GET', '/runs/' + runId + '/logs?after=' + lastLog); })
        .then(function (l) { if (l.length) { logs = logs.concat(l); lastLog = l[l.length - 1].id; if (tab === 'log') draw(); } })
        .catch(function (e) { head.innerHTML = '<div class="alert alert-danger small">' + esc(e.message) + '</div>'; })
        .then(function () { var busy = data && (data.run.state === 'queued' || data.run.state === 'running'); clearTimeout(timer); if (!stopped) timer = setTimeout(refresh, busy ? 2000 : 8000); if (opts.onState && data) opts.onState(data); });
    }
    refresh();
    return { stop: function () { stopped = true; clearTimeout(timer); }, refresh: refresh };
  };
})();
