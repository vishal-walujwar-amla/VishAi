/* ZnodeUpgrade from 9x to 10x: Database → Upgrade → Result on one page, plus the shared script library. The server enforces every rule again; text from the server is escaped. */
(function () {
  var root = document.getElementById('zu-root'); if (!root) return;
  var esc = PF.esc, HDR = { 'X-VishAi-Request': '1', 'Content-Type': 'application/json' };
  function api(method, path, body) {
    return fetch('/api/znode-upgrade' + path, { method: method, credentials: 'same-origin', headers: HDR, body: body === undefined ? undefined : JSON.stringify(body) }).then(function (r) {
      return r.json().catch(function () { return {}; }).then(function (j) { if (!r.ok) { var e = new Error(j.error || (r.status === 413 ? 'The file is larger than the server accepts.' : 'Request failed (' + r.status + ')')); e.data = j; throw e; } return j; });
    });
  }
  function $(id) { return document.getElementById(id); }
  function q(s) { return encodeURIComponent(s == null ? '' : s); }
  function box(kind, html) { return '<div class="alert alert-' + kind + ' small py-2 mb-2" role="' + (kind === 'danger' ? 'alert' : 'status') + '">' + html + '</div>'; }
  function badge(kind, text) { return '<span class="badge text-bg-' + kind + '">' + esc(text) + '</span>'; }
  function list(items) { return items && items.length ? '<ul class="mb-0 ps-3">' + items.map(function (x) { return '<li>' + esc(x) + '</li>'; }).join('') + '</ul>' : ''; }
  function modal(id) { return bootstrap.Modal.getOrCreateInstance($(id)); }
  var RUN = { Queued: 'secondary', Running: 'primary', Paused: 'danger', Completed: 'success', CompletedWithExclusions: 'warning', Stopped: 'dark' };
  var RUN_TEXT = { Paused: 'Stopped on error', CompletedWithExclusions: 'Completed with exclusions' };
  var STEP = { Pending: 'light border', Running: 'primary', Completed: 'success', Failed: 'danger', 'Skipped by User': 'warning' };
  function runBadge(s) { return badge(RUN[s] || 'secondary', RUN_TEXT[s] || s); }
  function stepBadge(s, kind) { return s === 'Failed' && kind === 'stopped' ? badge('dark', 'Stopped by user') : badge(STEP[s] || 'secondary', s); }
  function dur(ms) { if (ms == null) return ''; var m = Math.round(ms / 60000); return ms < 60000 ? 'under a minute' : m < 60 ? 'about ' + m + ' min' : 'about ' + Math.floor(m / 60) + ' h' + (m % 60 ? ' ' + (m % 60) + ' min' : ''); }
  function elapsedMs(a) { return a ? Math.max(0, new Date() - new Date(a + (/Z$/.test(a) ? '' : 'Z'))) : 0; }
  function ago(min) { return min == null ? '' : min < 90 ? min + ' min ago' : min < 48 * 60 ? Math.round(min / 60) + ' hours ago' : Math.round(min / 1440) + ' days ago'; }
  // a measured time, the same wording as the server's ZupNotify.Exact
  function exact(ms) {
    if (ms == null) return ''; if (ms < 1000) return 'under a second';
    var s = Math.floor(ms / 1000), h = Math.floor(s / 3600), m = Math.floor(s % 3600 / 60); s = s % 60;
    return h ? h + ' h ' + (m < 10 ? '0' : '') + m + ' min' : m ? m + ' min ' + (s < 10 ? '0' : '') + s + ' s' : s + ' s';
  }
  function timing(r) {
    if (!r.execMs && r.elapsedMs == null) return '';
    return 'execution time <b>' + exact(r.execMs) + '</b>' + (r.elapsedMs != null && r.waitingMs >= 1000 ? ' · total elapsed ' + exact(r.elapsedMs) + ' (' + exact(r.waitingMs) + ' waiting for a decision)' : '');
  }
  function ver(name, desc) { return '<b>' + esc(name == null ? '(empty)' : name) + '</b>' + (desc ? ' <span class="text-muted">— ' + esc(desc) + '</span>' : ''); }

  var S = { ref: '', db: '', check: null, sel: {}, skip: {}, excl: {}, runId: null, run: null, lastLog: 0, logs: [], timer: null, lib: [], orderDirty: false, file: null };
  var mode = root.getAttribute('data-mode');
  // what this page was showing (instance, database, project, run), kept in this browser and in the address bar, so leaving for another menu and
  // coming back reopens the same upgrade. The upgrade itself runs on the server and never depends on this page being open.
  var LAST_KEY = 'zu-last';
  function readLast() { try { return JSON.parse(localStorage.getItem(LAST_KEY) || '{}') || {}; } catch (e) { return {}; } }
  var LAST = readLast();
  function remember(patch) {
    if (mode !== 'upgrade') return;
    var v = readLast(); Object.keys(patch).forEach(function (k) { v[k] = patch[k]; });
    try { localStorage.setItem(LAST_KEY, JSON.stringify(v)); } catch (e) { }
    var p = new URLSearchParams();
    if (v.ref) p.set('ref', v.ref); if (v.db) p.set('db', v.db); if (v.run) p.set('run', v.run);
    try { history.replaceState(null, '', location.pathname + (p.toString() ? '?' + p : '')); } catch (e) { }
  }
  // what this person may do (the server checks every request again)
  var CAN_MANAGE = root.getAttribute('data-can-manage') === '1', CAN_RUN = root.getAttribute('data-can-run') === '1';

  // ================================================================ run view (Upgrade page and History page)
  function loadRun(id, reset) {
    if (reset !== false && S.runId !== id) { S.lastLog = 0; S.logs = []; }
    S.runId = id;
    return api('GET', '/runs/' + id + '?afterLog=' + S.lastLog).then(function (d) {
      if (mode === 'upgrade' && readLast().run !== id) remember({ run: id, ref: d.run.connRef, db: d.run.databaseName });
      (d.logs || []).forEach(function (l) { S.logs.push(l); S.lastLog = Math.max(S.lastLog, l.id); });
      S.run = d; renderRun(d); renderResult(d); steps();
      if (mode === 'upgrade' && S.openShownFor !== id) { S.openShownFor = id; loadOpen(); }   // the panel above no longer lists the run shown here
      clearTimeout(S.timer);
      if (d.run.status === 'Queued' || d.run.status === 'Running') S.timer = setTimeout(function () { loadRun(id, false); }, 2000);
      else if (mode === 'upgrade' && S.check && S.prevStatus && S.prevStatus !== d.run.status) refreshCheck(true);
      S.prevStatus = d.run.status;
    }).catch(function (e) {
      if (mode === 'upgrade' && readLast().run === id) remember({ run: null });   // a run that no longer exists is not reopened again
      $('zu-run').innerHTML = box('danger', esc(e.message));
    });
  }

  // every upgrade still holding a database, on top of the page, refreshed while the page is open
  function loadOpen() {
    if (mode !== 'upgrade') return;
    clearTimeout(S.openTimer);
    api('GET', '/runs/open').then(function (all) {
      var el = $('zu-open'), list = all.filter(function (r) { return r.id !== S.runId; });
      el.innerHTML = !list.length ? '' : '<section class="card border-primary p-2 px-3 mb-3"><div class="d-flex flex-wrap align-items-center gap-2 mb-1"><b>' + (S.runId ? 'Other upgrades in progress or stopped' : 'Upgrades in progress or stopped') + ' (' + list.length + ')</b>' +
        '<span class="small text-muted">They keep running on the server while you use other menus or close the browser.</span></div>' +
        '<div class="table-responsive"><table class="table table-sm align-middle mb-0 zu-tbl" data-no-sort><tbody>' + list.map(function (r) {
          var shown = S.runId === r.id;
          return '<tr' + (shown ? ' class="table-active"' : '') + '><td>' + runBadge(r.status) + '</td><td><b>' + esc(r.databaseName) + '</b> <span class="small text-muted">on ' + esc(r.instanceName) + (r.stage ? ' · ' + esc(r.stage) : '') + '</span>' +
            '<div class="small">' + esc(r.progress || (r.status === 'Paused' ? 'Stopped on an error: waiting for a decision' : r.status === 'Queued' ? 'Waiting for the background worker' : '')) + '</div></td>' +
            '<td class="small text-nowrap">' + r.completedSteps + ' / ' + r.totalSteps + ' scripts</td><td class="small text-muted text-nowrap">run #' + r.id + ' · ' + esc(r.createdBy || '') + '</td>' +
            '<td class="text-end text-nowrap">' + (r.resume && CAN_RUN ? '<button type="button" class="btn btn-sm btn-primary me-1 zu-resume-run" data-id="' + r.id + '">▶ Resume</button>' : '') + (shown ? '<span class="small text-muted">shown below</span>' : '<button type="button" class="btn btn-sm ' + (r.resume ? 'btn-outline-secondary' : 'btn-primary') + ' zu-open-run" data-id="' + r.id + '">Open</button>') + '</td></tr>';
        }).join('') + '</tbody></table></div></section>';
      el.querySelectorAll('.zu-resume-run').forEach(function (b) {
        b.onclick = function () { var r = list.filter(function (x) { return x.id === +b.getAttribute('data-id'); })[0]; if (!r) return; openRun(r); resumeRun(r.id, null); };
      });
      el.querySelectorAll('.zu-open-run').forEach(function (b) {
        b.onclick = function () { var r = list.filter(function (x) { return x.id === +b.getAttribute('data-id'); })[0]; if (r) openRun(r); };
      });
    }).catch(function () { }).then(function () { if (!document.hidden) S.openTimer = setTimeout(loadOpen, 10000); });
  }
  document.addEventListener('visibilitychange', function () { if (!document.hidden && mode === 'upgrade') loadOpen(); });

  // show a run with its database selected, as if the person had just started it here
  function openRun(r) {
    remember({ run: r.id, ref: r.connRef, db: r.databaseName });
    if (r.projectId && S.proj !== r.projectId && S.projects && S.projects.some(function (p) { return p.id === r.projectId; })) { S.proj = r.projectId; $('zu-proj').value = $('zu-proj2').value = String(r.projectId); renderProject(); }
    if ($('zu-inst').value !== r.connRef || S.db !== r.databaseName) { $('zu-inst').value = r.connRef; instChanged(r.databaseName); }
    loadRun(r.id).then(function () { loadOpen(); var x = $('zu-run'); if (x && x.scrollIntoView) x.scrollIntoView({ behavior: 'smooth', block: 'start' }); });
  }

  // the run as a flow diagram (one node per script, From → To versions, coloured by status) and a script timeline (shared VAFlow)
  function drawFlow(d) {
    if (!window.VAFlow || !d || !$('zu-flow')) return;
    var r = d.run;
    VAFlow.flow($('zu-flow'), d.steps.map(function (s) {
      var stopped = s.status === 'Failed' && s.failureKind === 'stopped';
      return {
        seq: s.seq, name: String(s.fileName || '').replace(/\.sql$/i, ''), sub: '🔖 ' + (s.fromVersion || '?') + ' → ' + (s.toVersion || '?'),
        detail: s.versionAfter ? 'version after: ' + s.versionAfter : s.batchesTotal ? s.batchesDone + '/' + s.batchesTotal + ' batches' : (s.status === 'Pending' ? 'waiting' : ''),
        status: stopped ? 'Stopped' : s.status, statusText: stopped ? 'Stopped by user' : s.status === 'Failed' ? 'Failed: decision needed' : s.status,
        durationMs: s.totalMs > 0 ? s.totalMs : s.durationMs, tail: 'r' + s.revisionNo + (s.attempts > 1 ? ' ×' + s.attempts : ''), tailTone: s.attempts > 1 ? 'warn' : '',
        tip: s.seq + '. ' + s.fileName + ' (revision ' + s.revisionNo + ')\nFrom ' + (s.fromVersion || '?') + ' to ' + (s.toVersion || '?') + '\nStatus: ' + s.status + (s.error ? '\n' + s.error : '') + (s.note ? '\n' + s.note : '')
      };
    }), { start: 'from ' + (r.startVersion || '?'), startTip: 'Version before the upgrade: ' + (r.startVersion || 'unknown'), endStatus: r.status,
      endText: r.finalVersion ? 'now ' + r.finalVersion : r.status, label: 'Upgrade of ' + r.databaseName + ': ' + d.steps.length + ' script(s)', empty: 'No script in this run.' });
    var gb = $('zu-gantt-box');
    if (gb && gb.open) VAFlow.gantt($('zu-gantt'), d.steps.map(function (s) { return { seq: s.seq, name: s.fileName, status: s.status, startedUtc: s.startedUtc, finishedUtc: s.finishedUtc }; }), { empty: 'No script has started yet.' });
  }
  if (window.VAFlow) VAFlow.onResize(function () { drawFlow(S.run); });

  function renderRun(d) {
    var r = d.run, live = r.status === 'Queued' || r.status === 'Running';
    var done = d.steps.filter(function (s) { return s.status === 'Completed' || s.status === 'Skipped by User'; }).length;
    var pct = r.totalSteps ? Math.round(100 * done / r.totalSteps) : 0;
    var h = '<div class="d-flex flex-wrap justify-content-between align-items-start gap-2 mb-2"><div><h6 class="mb-1">Run #' + r.id + ' ' + runBadge(r.status) + (r.cancelRequested ? ' ' + badge('warning', 'stop requested') : '') + '</h6>' +
      '<div class="small text-muted">' + esc(r.instanceName) + ' / <b>' + esc(r.databaseName) + '</b> · started by ' + esc(r.createdBy || '') + ' · ' + esc(PF.time(r.createdUtc)) + '</div></div>';
    if (mode === 'upgrade' && CAN_RUN && (live || r.status === 'Paused')) h += '<button type="button" class="btn btn-sm btn-outline-danger" id="zu-stop">' + (r.status === 'Running' ? 'Stop after this script' : 'Stop Upgrade') + '</button>';
    if (mode === 'history' && r.status === 'Paused') h += '<a class="btn btn-sm btn-outline-primary" href="/ZnodeUpgrade?run=' + r.id + '">Open to decide</a>';
    var rs = r.status === 'Stopped' && r.resume;
    if (rs && rs.can && CAN_RUN) h += mode === 'upgrade' ? '<button type="button" class="btn btn-sm btn-primary" id="zu-resume">▶ Resume from Step ' + rs.nextSeq + ' of ' + r.totalSteps + '</button>'
      : '<a class="btn btn-sm btn-outline-primary" href="/ZnodeUpgrade?run=' + r.id + '">Open to resume</a>';
    h += '</div>';
    if (rs) h += rs.can ? box('info', '<b>Stopped with ' + rs.left + ' of ' + r.totalSteps + ' step(s) left.</b> Resume continues this same run from Step ' + rs.nextSeq + ': completed steps are not run again, and the step counter, attempts and execution time carry on. ' +
        (rs.needsDecision ? 'It was stopped while waiting for a decision on a failed script, so resuming reopens that decision (Retry After Fix or Ignore).' : 'A script that was cancelled inside its protecting transaction runs again from its start.') + '<div id="zu-resume-msg" class="small mt-1"></div>')
      : (rs.why && rs.left ? '<div class="small text-muted mb-2">Cannot be resumed: ' + esc(rs.why) + '</div>' : '');
    if (live) h += '<div class="fw-semibold mb-1" id="zu-progress">' + esc(r.progress || (r.status === 'Queued' ? 'Waiting for the background worker…' + (r.queuedMs > 15000 ? ' (queued ' + exact(r.queuedMs) + ' ago; it starts as soon as a worker is free — other background jobs may be ahead of it)' : '') : 'Running…')) + '</div>' +
      '<div class="small text-muted mb-1" id="zu-eta">' + (timing(r) ? timing(r).replace('execution time', 'Execution time') + ' · ' : '') +
      (r.remainingMs == null ? 'time left: no estimate yet (the first run of these scripts is being timed)' : r.remainingMs < 60000 && r.remainingComplete ? 'almost done' : dur(r.remainingMs) + ' left' + (r.remainingComplete ? '' : ' for the scripts with an estimate')) + '</div>' +
      '<div class="progress mb-2" role="progressbar" aria-label="Upgrade progress" aria-valuenow="' + pct + '" aria-valuemin="0" aria-valuemax="100"><div class="progress-bar progress-bar-striped progress-bar-animated" style="width:' + pct + '%"></div></div>';
    if (window.VAFlow) h += '<div class="va-diagram mb-1" id="zu-flow" aria-label="Upgrade flow"></div>' +
      '<details class="mb-2" id="zu-gantt-box"' + (S.ganttOpen ? ' open' : '') + '><summary class="small">⏳ Script timeline</summary><div class="va-diagram mt-2" id="zu-gantt"></div></details>';
    h += '<div class="table-responsive"><table class="table table-sm align-middle zu-tbl mb-2" data-no-sort><thead><tr><th>Order</th><th>Script</th><th>Rev.</th><th>Status</th><th>Details</th></tr></thead><tbody>' +
      d.steps.map(function (s) {
        var info = [];
        if (s.batchesTotal) info.push(s.batchesDone + '/' + s.batchesTotal + ' batches');
        if (s.excludedBatches) info.push('excluded batch ' + s.excludedBatches);
        if (s.versionAfter) info.push('version after: ' + s.versionAfter);
        if (s.totalMs > 0) info.push(exact(s.totalMs) + (s.attempts > 1 ? ' over ' + s.attempts + ' attempts' : ''));
        else if (s.durationMs != null && s.status !== 'Pending') info.push(exact(s.durationMs));
        return '<tr class="' + (s.status === 'Failed' && s.failureKind !== 'stopped' ? 'table-danger' : s.status === 'Failed' ? 'table-secondary' : s.status === 'Running' ? 'table-primary' : '') + '"><td>' + s.seq + '</td><td>' + esc(s.fileName) + '</td><td>r' + s.revisionNo + '</td><td>' + stepBadge(s.status, s.failureKind) + '</td><td class="small">' + esc(info.join(' · ')) + (s.note ? '<div class="text-muted">' + esc(s.note) + '</div>' : '') + '</td></tr>';
      }).join('') + '</tbody></table></div>';
    var failed = d.steps.filter(function (s) { return s.status === 'Failed'; })[0];
    if (r.status === 'Paused') h += failed ? failedPanel(d, failed) : box('danger', esc(r.error || 'The run could not continue.')) + (mode === 'upgrade' && CAN_RUN ? '<button type="button" class="btn btn-sm btn-primary me-2" id="zu-act-retry">Retry</button>' : '');
    h += '<details class="mt-2"><summary class="small">Detailed log (' + S.logs.length + ')</summary><div class="zu-log mt-2" id="zu-log">' + S.logs.map(function (l) {
      return '<div class="' + esc(l.level) + '">' + esc(PF.time(l.utc)) + (l.seq ? ' · step ' + l.seq : '') + (l.batch ? ' · batch ' + l.batch : '') + (l.line ? ' · line ' + l.line : '') + ' · ' + esc(l.text) + '</div>';
    }).join('') + '</div></details>';
    $('zu-run').innerHTML = h;
    drawFlow(d);
    var gb = $('zu-gantt-box'); if (gb) gb.addEventListener('toggle', function () { S.ganttOpen = gb.open; if (gb.open) drawFlow(S.run); });
    if ($('zu-stop')) $('zu-stop').onclick = stopRun;
    if ($('zu-resume')) $('zu-resume').onclick = function () { resumeRun(r.id, $('zu-resume-msg')); };
    if ($('zu-act-retry')) $('zu-act-retry').onclick = function () { openRetry(); };
    if ($('zu-act-edit')) $('zu-act-edit').onclick = function () { openFile({ revisionId: failed.latestRevisionId || failed.revisionId }); };
    if ($('zu-act-ignore')) $('zu-act-ignore').onclick = openIgnore;
    if (failed && $('zu-context')) showContext(failed);
  }

  function failedPanel(d, s) {
    var kind = s.failureKind === 'check' ? 'Version checkpoint' : s.failureKind === 'interrupted' ? 'Interrupted (outcome unknown)' : s.failureKind === 'stopped' ? 'Stopped by a user (batch cancelled)' : 'SQL error';
    var h = '<div class="border border-danger rounded p-2 mb-2"><div class="fw-semibold text-danger mb-1">Stopped at Step ' + s.seq + ' — ' + esc(s.fileName) + ' (revision ' + s.revisionNo + ')</div>' +
      '<dl class="zu-kv mb-2"><dt>Problem</dt><dd>' + esc(kind) + '</dd>' + (s.failedBatch ? '<dt>Batch</dt><dd>' + s.failedBatch + ' of ' + s.batchesTotal + (s.errorLine ? ', line ' + s.errorLine : '') + '</dd>' : '') +
      '<dt>Error</dt><dd class="text-danger">' + esc(s.error) + '</dd>' + (s.atomic && s.tranOpenAtFailure ? '<dt>Database</dt><dd class="text-success">↩ Everything this script changed was rolled back: the database is as it was before this script. Fix the cause, then Retry After Fix (no restore needed).</dd>'
        : s.tranOpenAtFailure ? '<dt>Transaction</dt><dd>A transaction was open' + (s.tranStartBatch ? ' (begun in batch ' + s.tranStartBatch + ')' : '') + ' and was rolled back.</dd>'
        : s.failureKind === 'sql' ? '<dt>Database</dt><dd class="text-warning">This script ran without a protecting transaction: batches before the failed one stay applied.</dd>' : '') +
      '<dt>Remaining</dt><dd>' + d.steps.filter(function (x) { return x.status === 'Pending'; }).length + ' step(s) still pending</dd></dl>' +
      (s.errorLine ? '<div class="small text-muted">SQL around the failure:</div><pre class="zu-context mb-2" id="zu-context">Loading…</pre>' : '');
    if (mode === 'upgrade') h += '<div class="d-flex flex-wrap gap-2"><button type="button" class="btn btn-sm btn-outline-secondary" id="zu-act-edit">' + (CAN_MANAGE ? 'View/Edit Script' : 'View Script') + '</button>' +
      (CAN_RUN ? '<button type="button" class="btn btn-sm btn-primary" id="zu-act-retry">Retry After Fix</button><button type="button" class="btn btn-sm btn-warning" id="zu-act-ignore">Ignore This Change &amp; Continue</button>' : '<span class="small text-muted align-self-center">Someone allowed to run upgrades must decide how to continue.</span>') + '</div>' +
      (CAN_MANAGE ? '' : '<div class="small text-muted mt-1">Fixing the script itself needs an administrator (it saves a new revision); then use Retry After Fix and attach the latest revision.</div>');
    return h + '</div>';
  }

  function showContext(s) {
    api('GET', '/revisions/' + s.revisionId).then(function (rev) {
      var lines = rev.content.split(/\r?\n/), at = s.errorLine, from = Math.max(1, at - 8), to = Math.min(lines.length, at + 8), out = [];
      for (var i = from; i <= to; i++) out.push('<span class="' + (i === at ? 'zu-hit' : '') + '">' + String(i).padStart(5, ' ') + '  ' + esc(lines[i - 1]) + '</span>');
      $('zu-context').innerHTML = out.join('\n');
    }).catch(function (e) { $('zu-context').textContent = e.message; });
  }

  function renderResult(d) {
    var el = $('zu-result'); if (!el) return;
    var r = d.run;
    if (r.status === 'Queued' || r.status === 'Running') { el.innerHTML = '<div class="text-muted small">The result appears when the run finishes or stops.</div>'; return; }
    var kind = r.status === 'Completed' ? 'success' : r.status === 'CompletedWithExclusions' ? 'warning' : 'danger';
    var by = function (st) { return d.steps.filter(function (s) { return st === 'Stopped' ? s.status === 'Failed' && s.failureKind === 'stopped' : s.status === st && !(st === 'Failed' && s.failureKind === 'stopped'); }).map(function (s) { return 'Step ' + s.seq + ' — ' + s.fileName + ' (r' + s.revisionNo + ')'; }); };
    var h = box(kind, esc(r.notification || '')) +
      '<dl class="zu-kv mb-2"><dt>Instance / database</dt><dd>' + esc(r.instanceName) + ' / <b>' + esc(r.databaseName) + '</b></dd>' +
      '<dt>Previous version</dt><dd>' + ver(r.startVersion, r.startDescription) + '</dd>' +
      (timing(r) ? '<dt>Execution time</dt><dd id="zu-time">' + timing(r).replace('execution time ', '') + ' <span class="text-muted small">(time the scripts ran, every attempt included)</span></dd>' : '') +
      '<dt>Current version</dt><dd id="zu-current">' + (r.finalVersion != null ? ver(r.finalVersion, r.finalDescription) : '<span class="text-danger">unavailable</span> <span class="text-muted">— ' + esc(r.finalError || 'not read') + '</span>') +
      (r.finalReadUtc ? ' <span class="text-muted small">(read ' + esc(PF.time(r.finalReadUtc)) + ')</span>' : '') + '</dd></dl>';
    var groups = [['Completed scripts', by('Completed'), 'success'], [r.status === 'Stopped' && by('Stopped').length ? 'Stopped by user (rolled back where protected)' : 'Failed changes', r.status === 'Stopped' && by('Stopped').length ? by('Stopped') : by('Failed'), r.status === 'Stopped' && by('Stopped').length ? 'dark' : 'danger'], ['Changes skipped by the user', by('Skipped by User'), 'warning'], ['Pending scripts', by('Pending'), 'secondary']];
    h += '<div class="row g-2 mb-2">' + groups.map(function (g) {
      return '<div class="col-12 col-md-6 col-xl-3"><div class="border rounded p-2 h-100"><div class="small fw-semibold">' + badge(g[2], g[1].length) + ' ' + esc(g[0]) + '</div><div class="small">' + (g[1].length ? list(g[1]) : '<span class="text-muted">none</span>') + '</div></div></div>';
    }).join('') + '</div>';
    var na = d.issues.filter(function (i) { return i.notApplied; }), hist = d.issues.filter(function (i) { return !i.notApplied; });
    h += '<div class="d-flex flex-wrap justify-content-between align-items-center gap-2"><h6 class="mb-0">Changes Not Applied (' + na.length + ')</h6><div class="d-flex gap-2">' +
      '<a class="btn btn-sm btn-outline-secondary" href="/api/znode-upgrade/runs/' + r.id + '/report.csv">Download report (CSV)</a>' +
      '<a class="btn btn-sm btn-outline-secondary" href="/api/znode-upgrade/runs/' + r.id + '/report.html">Report (HTML)</a>' +
      '<a class="btn btn-sm btn-outline-primary" href="/api/znode-upgrade/runs/' + r.id + '/files.zip">Report + SQL files (zip)</a></div></div>';
    h += na.length ? issueTable(na) : '<div class="text-muted small my-2">Every selected change was applied.</div>';
    if (hist.length) h += '<details class="mt-2"><summary class="small">Resolved failures (history, ' + hist.length + ')</summary>' + issueTable(hist) + '</details>';
    el.innerHTML = h;
    if (mode === 'upgrade' && CAN_RUN && S.check && !$('zu-result-save')) {
      var wrap = document.createElement('div'); wrap.id = 'zu-result-save'; wrap.className = 'mt-3';
      wrap.innerHTML = '<button type="button" class="btn btn-outline-primary">💾 Save project for UAT and Production</button>'; el.appendChild(wrap);
      wrap.querySelector('button').onclick = function () { saveProjectForm('zu-result-save'); };
    }
    el.querySelectorAll('.zu-issue-edit').forEach(function (b) { b.onclick = function () { openFile({ revisionId: +b.getAttribute('data-rev') }); }; });
  }

  function issueTable(items) {
    return '<div class="table-responsive"><table class="table table-sm zu-tbl mt-2" data-no-sort><thead><tr><th>Script (revision)</th><th>Failed / skipped statement or batch</th><th>Error</th><th>User\'s reason</th><th>Execution status</th><th></th></tr></thead><tbody>' +
      items.map(function (i) {
        var sql = i.sql ? '<details><summary class="small">' + (i.batch ? 'Batch ' + i.batch + (i.line ? ' (line ' + i.line + ')' : '') : 'SQL') + '</summary><pre class="zu-sql">' + esc(i.sql) + '</pre></details>' : (i.batch ? 'Batch ' + i.batch : '<span class="text-muted">whole script</span>');
        return '<tr><td>' + esc(i.fileName) + ' <span class="text-muted">(r' + i.revisionNo + ')</span><div class="small text-muted">step ' + i.seq + '</div></td><td>' + sql + '</td><td class="small text-danger">' + esc(i.error || '') + '</td><td class="small">' + esc(i.reason || '') +
          (i.userName ? '<div class="text-muted">' + esc(i.userName) + ' · ' + esc(PF.time(i.utc)) + '</div>' : '') + '</td><td class="small">' + esc(i.status) + '</td><td><button type="button" class="btn btn-sm btn-outline-secondary zu-issue-edit" data-rev="' + i.revisionId + '">' + (CAN_MANAGE ? 'View/Edit File' : 'View File') + '</button></td></tr>';
      }).join('') + '</tbody></table></div>';
  }

  function resumeRun(id, msgEl) {
    if (!confirm('Resume run #' + id + '?\n\nIt continues from the step where it stopped. Steps that completed are not run again. The database version is checked first: if the database was changed since the stop, resuming is refused and you start a new run instead.')) return;
    if (msgEl) msgEl.textContent = 'Checking the database and resuming…';
    api('POST', '/runs/' + id + '/resume').then(function (res) {
      if (msgEl) msgEl.textContent = res.message;
      S.prevStatus = 'Queued'; remember({ run: id }); loadRun(id).then(function () { loadOpen(); if (S.check) refreshCheck(true); });
    }).catch(function (e) { if (msgEl) msgEl.innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>'; else alert(e.message); });
  }

  function stopRun() {
    var running = S.run && S.run.run.status === 'Running';
    if (!confirm(running ? 'Stop now? The batch that is running is cancelled on the server within a few seconds.\n\nA script running inside its protecting transaction is rolled back completely. A script without it keeps the batches that already finished. Remaining scripts stay pending, and Resume continues this run from the same step later.' : 'Stop this upgrade? Remaining scripts stay pending and the database is released. Nothing is rolled back. You can resume it later from the same step.')) return;
    api('POST', '/runs/' + S.runId + '/stop').then(function () {
      loadRun(S.runId, false);
      // follow the stop closely: it normally completes within a few seconds
      if (running) [3000, 6000, 10000].forEach(function (ms) { setTimeout(function () { if (S.runId) loadRun(S.runId, false); }, ms); });
    }).catch(function (e) { alert(e.message); });
  }

  // ================================================================ retry and ignore
  function openRetry(revisionId) {
    $('zu-retry-msg').textContent = ''; $('zu-retry-body').innerHTML = '<div class="text-muted small">Loading…</div>'; modal('zu-retry').show();
    api('GET', '/runs/' + S.runId + '/retry-plan' + (revisionId ? '?revisionId=' + revisionId : '')).then(function (p) {
      S.retry = p;
      if (p.resume) { $('zu-retry-body').innerHTML = box('info', list(p.notes)); return; }
      var h = '<p class="small mb-2">Step ' + p.stepSeq + ' — <b>' + esc(p.fileName) + '</b>. Only the chosen scope runs again; batches that already committed are not repeated unless you choose so.</p>';
      h += '<div class="mb-2"><div class="small fw-semibold">Revision to run</div>' +
        '<div class="form-check"><input class="form-check-input" type="radio" name="zu-rrev" id="zu-rrev-a" value="' + p.attachedRevision.id + '"' + (p.useRevision.id === p.attachedRevision.id ? ' checked' : '') + '><label class="form-check-label small" for="zu-rrev-a">Revision ' + p.attachedRevision.revisionNo + ' (the one this run used)</label></div>' +
        (p.latestRevisionId && p.latestRevisionId !== p.attachedRevision.id ? '<div class="form-check"><input class="form-check-input" type="radio" name="zu-rrev" id="zu-rrev-l" value="' + p.latestRevisionId + '"' + (p.useRevision.id === p.latestRevisionId ? ' checked' : '') + '><label class="form-check-label small" for="zu-rrev-l">Latest saved revision (attach it to this run)</label></div>' : '<div class="small text-muted">To change the script, use View/Edit Script and save a revision first.</div>') + '</div>';
      h += box('secondary', list(p.notes));
      h += '<label class="form-label small mb-0" for="zu-rstart">Continue from</label><select id="zu-rstart" class="form-select form-select-sm mb-2">' + (p.defaultStart == null ? '<option value="">— choose —</option>' : '') +
        p.batches.map(function (b) { return '<option value="' + b.index + '"' + (b.index === p.defaultStart ? ' selected' : '') + '>Batch ' + b.index + ' (line ' + b.startLine + ')' + (b.index <= p.committedThrough ? ' — already committed' : '') + ': ' + esc(b.preview.slice(0, 90)) + '</option>'; }).join('') +
        '<option value="' + p.maxStart + '"' + (p.defaultStart === p.maxStart ? ' selected' : '') + '>No batches — re-check the version only</option></select>' +
        '<div class="form-check mb-2"><input class="form-check-input" type="checkbox" id="zu-rack"><label class="form-check-label small" for="zu-rack">Run already committed batches again (only if the script is safe to repeat)</label></div>' +
        (p.cannotBeAtomic.length ? '<div class="small text-muted mb-2">This script runs batch by batch (no automatic undo): ' + esc(p.cannotBeAtomic.slice(0, 3).join('; ')) + '.</div>'
          : '<div class="form-check mb-2"><input class="form-check-input" type="checkbox" id="zu-rnotran"' + (p.noTransaction || p.suggestNoTransaction ? ' checked' : '') + '><label class="form-check-label small" for="zu-rnotran">Run without the protecting transaction' +
            (p.suggestNoTransaction ? ' <b>(needed: SQL Server refused a statement of this script inside a transaction)</b>' : ' (normally off: with it, a failure leaves earlier batches applied)') + '</label></div>');
      if (p.errors.length) h += box('danger', list(p.errors));
      if (p.warnings.length) h += box('warning', list(p.warnings));
      $('zu-retry-body').innerHTML = h;
      document.querySelectorAll('input[name=zu-rrev]').forEach(function (x) { x.onchange = function () { openRetry(+x.value); }; });
    }).catch(function (e) { $('zu-retry-body').innerHTML = box('danger', esc(e.message)); });
  }
  $('zu-retry-go') && ($('zu-retry-go').onclick = function () {
    var p = S.retry || {}, body = p.resume ? {} : { revisionId: p.useRevision.id, startBatch: $('zu-rstart').value ? +$('zu-rstart').value : null, rerunAcknowledged: $('zu-rack').checked, noTransaction: !!($('zu-rnotran') && $('zu-rnotran').checked) };
    $('zu-retry-msg').textContent = 'Checking…';
    api('POST', '/runs/' + S.runId + '/retry', body).then(function () { modal('zu-retry').hide(); loadRun(S.runId, false); })
      .catch(function (e) { $('zu-retry-msg').innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>' + (e.data && e.data.errors && e.data.errors.length > 1 ? list(e.data.errors.slice(1)) : ''); });
  });

  function openIgnore() {
    $('zu-ignore-msg').textContent = ''; $('zu-ignore-body').innerHTML = '<div class="text-muted small">Loading…</div>'; modal('zu-ignore').show();
    api('GET', '/runs/' + S.runId + '/ignore-check').then(function (c) {
      var h = '<p class="small">Nothing is ignored automatically. Choose exactly what will <b>not</b> be applied, confirm it and give a reason; it is recorded with the SQL, the revision, the error, your name and the time.</p>';
      h += '<div class="small fw-semibold">Step ' + c.stepSeq + ' — ' + esc(c.fileName) + ' (revision ' + c.revisionNo + ')</div><div class="small text-danger mb-2">' + esc(c.error) + '</div>';
      if (c.failedSql) h += '<div class="small text-muted">Failed batch ' + c.failedBatch + (c.failedLine ? ' (starts at line ' + c.failedLine + ')' : '') + ':</div><pre class="zu-sql mb-2">' + esc(c.failedSql) + '</pre>';
      h += '<div class="form-check"><input class="form-check-input" type="radio" name="zu-iscope" id="zu-is-b" value="batch"' + (c.batchAllowed ? ' checked' : ' disabled') + '><label class="form-check-label small" for="zu-is-b">Skip only the failed batch' + (c.failedBatch ? ' (batch ' + c.failedBatch + ')' : '') + ' and continue with the rest of this script</label></div>' +
        (c.batchBlockers.length ? '<div class="small text-danger ms-4 mb-1">Not possible: ' + list(c.batchBlockers) + '</div>' : '') +
        '<div class="form-check"><input class="form-check-input" type="radio" name="zu-iscope" id="zu-is-s" value="script"' + (!c.batchAllowed && c.scriptAllowed ? ' checked' : '') + (c.scriptAllowed ? '' : ' disabled') + '><label class="form-check-label small" for="zu-is-s">Skip the rest of this script and continue with the next script</label></div>' +
        (c.scriptBlockers.length ? '<div class="small text-danger ms-4 mb-1">Not possible: ' + list(c.scriptBlockers) + '</div>' : '');
      if (c.notes.length) h += box('secondary', list(c.notes));
      if (!c.batchAllowed && !c.scriptAllowed) h += box('danger', 'This change cannot be skipped safely. Fix the script (View/Edit Script) and use Retry After Fix, or stop the upgrade.');
      h += '<label class="form-label small mb-0 mt-2" for="zu-ireason">Reason (required)</label><textarea id="zu-ireason" class="form-control form-control-sm" rows="2" maxlength="1000" placeholder="e.g. OmsSavedCart is not used in this 10x project"></textarea>' +
        '<div class="form-check mt-2"><input class="form-check-input" type="checkbox" id="zu-iconfirm"><label class="form-check-label small" for="zu-iconfirm">I confirm this change will not be applied to the database</label></div>';
      $('zu-ignore-body').innerHTML = h;
      $('zu-ignore-go').disabled = !c.batchAllowed && !c.scriptAllowed;
    }).catch(function (e) { $('zu-ignore-body').innerHTML = box('danger', esc(e.message)); });
  }
  $('zu-ignore-go') && ($('zu-ignore-go').onclick = function () {
    var scope = document.querySelector('input[name=zu-iscope]:checked');
    if (!scope) { $('zu-ignore-msg').innerHTML = '<span class="text-danger">Choose what to skip.</span>'; return; }
    api('POST', '/runs/' + S.runId + '/ignore', { scope: scope.value, reason: $('zu-ireason').value, confirm: $('zu-iconfirm').checked })
      .then(function () { modal('zu-ignore').hide(); loadRun(S.runId, false); })
      .catch(function (e) { $('zu-ignore-msg').innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>'; });
  });

  // ================================================================ file view / edit (new revision)
  function openFile(o) {
    $('zu-file-msg').textContent = ''; $('zu-file-body').innerHTML = '<div class="text-muted small">Loading…</div>'; modal('zu-file').show();
    api('GET', o.revisionId ? '/revisions/' + o.revisionId : '/scripts/' + o.scriptId).then(function (f) {
      S.file = f;
      var proj = f.projectId, canEdit = proj ? CAN_RUN : CAN_MANAGE;
      $('zu-file-save').classList.toggle('d-none', !canEdit);
      var cur = f.revision.id === f.currentRevisionId;
      $('zu-file-h').textContent = f.fileName;
      var h = '<div class="d-flex flex-wrap gap-2 align-items-end mb-2"><div><label class="form-label small mb-0" for="zu-f-rev">Revision</label><select id="zu-f-rev" class="form-select form-select-sm">' +
        f.revisions.map(function (r) { return '<option value="' + r.id + '"' + (r.id === f.revision.id ? ' selected' : '') + '>r' + r.revisionNo + (r.id === f.currentRevisionId ? ' (current)' : '') + ' · ' + esc(PF.time(r.createdUtc)) + ' · ' + esc(r.createdBy || '') + (r.comment ? ' · ' + esc(r.comment) : '') + '</option>'; }).join('') + '</select></div>' +
        '<a class="btn btn-sm btn-outline-secondary" href="/api/znode-upgrade/revisions/' + f.revision.id + '/download">Download r' + f.revision.revisionNo + '</a>' +
        '<span class="small text-muted">SHA-256 ' + esc(f.revision.sha256.slice(0, 16)) + '…</span></div>';
      if (!cur) h += box('info', 'You are viewing an older revision. Saving creates a new revision from this text.');
      if (f.problems.length) h += box(f.problems.some(function (p) { return p.blocking; }) ? 'danger' : 'warning', list(f.problems.map(function (p) { return p.text; })));
      if (!proj) h += '<div class="row g-2 mb-2"><div class="col-6 col-md-3"><label class="form-label small mb-0" for="zu-f-from">Starts from version</label><input id="zu-f-from" class="form-control form-control-sm" value="' + esc(f.fromVersion || '') + '"' + (CAN_MANAGE ? '' : ' readonly') + '></div>' +
        '<div class="col-6 col-md-3"><label class="form-label small mb-0" for="zu-f-to">Records version</label><input id="zu-f-to" class="form-control form-control-sm" value="' + esc(f.toVersion || '') + '"' + (CAN_MANAGE ? '' : ' readonly') + '></div>' +
        '<div class="col-12 col-md-6 small text-muted d-flex align-items-end">Detected from this revision\'s checks: ' + esc(f.revision.detectedFrom || '?') + ' → ' + esc(f.revision.detectedTo || '?') + (f.compared.length > 1 ? ' (compares with ' + esc(f.compared.join(', ')) + ')' : '') + (f.versionsManual ? ' · set by hand' : '') + '</div></div>' +
        (CAN_MANAGE ? '<div class="d-flex gap-2 mb-2"><button type="button" class="btn btn-sm btn-outline-primary" id="zu-f-vsave">Save versions</button><button type="button" class="btn btn-sm btn-outline-secondary" id="zu-f-vdet">Use detected</button></div>' : '');
      h += '<details class="mb-2"><summary class="small">Batches (' + f.batches.length + ') and the objects they change</summary><div class="table-responsive"><table class="table table-sm zu-tbl" data-no-sort><thead><tr><th>Batch</th><th>Line</th><th>Objects</th><th>Starts with</th></tr></thead><tbody>' +
        f.batches.map(function (b) { return '<tr><td>' + b.index + (b.repeat > 1 ? ' ×' + b.repeat : '') + '</td><td>' + b.startLine + '</td><td class="small">' + esc(b.creates.concat(b.temp).join(', ')) + (b.writesVersion ? ' ' + badge('info', 'writes version') : '') + '</td><td class="small zu-cond">' + esc(b.preview) + '</td></tr>'; }).join('') + '</tbody></table></div></details>';
      h += '<label class="form-label small mb-0" for="zu-f-text">SQL</label><textarea id="zu-f-text" class="form-control font-monospace zu-src" rows="22" spellcheck="false"' + (canEdit ? '' : ' readonly') + '>' + esc(f.content) + '</textarea>' +
        (canEdit ? '<label class="form-label small mb-0 mt-2" for="zu-f-comment">What changed (saved with the revision)</label><input id="zu-f-comment" class="form-control form-control-sm" maxlength="500">' : '');
      $('zu-file-body').innerHTML = h;
      $('zu-f-rev').onchange = function () { openFile({ revisionId: +this.value }); };
      if (CAN_MANAGE && !proj) $('zu-f-vsave').onclick = function () { saveSettings(f.scriptId, { fromVersion: $('zu-f-from').value, toVersion: $('zu-f-to').value }); };
      if (CAN_MANAGE && !proj) $('zu-f-vdet').onclick = function () { saveSettings(f.scriptId, { useDetected: true }); };
    }).catch(function (e) { $('zu-file-body').innerHTML = box('danger', esc(e.message)); });
  }
  function saveSettings(id, body) {
    return api('PUT', '/scripts/' + id, body).then(function () { $('zu-file-msg').innerHTML = '<span class="text-success">Saved.</span>'; loadLib(); refreshCheck(true); if (S.file) openFile({ revisionId: S.file.revision.id }); })
      .catch(function (e) { $('zu-file-msg').innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>'; });
  }
  $('zu-file-save') && ($('zu-file-save').onclick = function () {
    var f = S.file; if (!f) return;
    api('POST', (f.projectId ? '/projects/' + f.projectId : '') + '/scripts/' + f.scriptId + '/revisions', { content: $('zu-f-text').value, comment: $('zu-f-comment').value }).then(function (r) {
      if (f.projectId) loadProjectScripts();
      $('zu-file-msg').innerHTML = '<span class="text-success">Saved as revision ' + r.revisionNo + '. Runs already started keep their revision; use Retry After Fix to attach it.</span>';
      loadLib(); refreshCheck(true); openFile({ revisionId: r.id });
    }).catch(function (e) { $('zu-file-msg').innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>'; });
  });

  // ================================================================ upgrade page: database, version, review
  if (mode === 'upgrade') {
    var params = new URLSearchParams(location.search);
    var fromUrl = params.get('ref') || params.get('run');
    var startRef = fromUrl ? params.get('ref') : LAST.ref, startDb = fromUrl ? params.get('db') : LAST.db, startRun = fromUrl ? params.get('run') : LAST.run;
    api('GET', '/instances').then(function (items) {
      var groups = {};
      items.forEach(function (i) { (groups[i.group] = groups[i.group] || []).push(i); });
      $('zu-inst').innerHTML = '<option value="">— choose an instance —</option>' + Object.keys(groups).map(function (g) {
        return '<optgroup label="' + esc(g) + '">' + groups[g].map(function (i) { return '<option value="' + esc(i.ref) + '">' + esc(i.name) + (i.host ? ' (' + esc(i.host) + ')' : '') + '</option>'; }).join('') + '</optgroup>';
      }).join('');
      if (startRef && items.some(function (i) { return i.ref === startRef; })) { $('zu-inst').value = startRef; instChanged(startDb); }
    }).catch(function (e) { $('zu-inst').innerHTML = '<option value="">' + esc(e.message) + '</option>'; });
    $('zu-inst').onchange = function () { remember({ ref: this.value, db: '', run: null }); instChanged(); };
    $('zu-db').addEventListener('change', function () { setTimeout(renderStageLine, 0); });
    $('zu-db').onchange = function () { remember({ db: this.value, run: null }); S.brLoadedFor = null; clearTimeout(S.brTimer); $('zu-br').innerHTML = '<div class="text-muted small">Press <b>Check Version</b> to back up or restore this database.</div>'; S.db = this.value; $('zu-check').disabled = !S.db; S.check = null; bar(); $('zu-version').innerHTML = ''; $('zu-review').innerHTML = '<div class="text-muted small">Press Check Version.</div>'; };
    $('zu-check').onclick = function () { S.sel = {}; S.skip = {}; S.excl = {}; refreshCheck(false); };
    if (startRun) loadRun(+startRun);
    steps();
    loadOpen();
    loadLib();
  }

  function instChanged(db) {
    S.ref = $('zu-inst').value; S.db = ''; S.check = null; bar();
    $('zu-db').disabled = true; $('zu-check').disabled = true; $('zu-version').innerHTML = '';
    if (!S.ref) { $('zu-db').innerHTML = '<option value="">Choose an instance first</option>'; return; }
    $('zu-db').innerHTML = '<option value="">Loading…</option>';
    api('GET', '/databases?ref=' + q(S.ref)).then(function (dbs) {
      $('zu-db').innerHTML = '<option value="">— choose a database —</option>' + dbs.map(function (d) { return '<option>' + esc(d) + '</option>'; }).join('');
      $('zu-db').disabled = false;
      if (db && dbs.indexOf(db) >= 0) { $('zu-db').value = db; S.db = db; $('zu-check').disabled = false; bar(); refreshCheck(false); }
    }).catch(function (e) { $('zu-db').innerHTML = '<option value="">Cannot list databases</option>'; $('zu-version').innerHTML = box('danger', esc(e.message)); });
  }

  // where the person is: 1 choose a database, 2 review and start, 3 running (or waiting for a decision), 4 result
  function steps() {
    var el = $('zu-steps'); if (!el) return;
    var r = S.run && S.run.run, mineRun = r && (!S.db || r.databaseName === S.db), st = mineRun ? r.status : null;
    var live = st === 'Queued' || st === 'Running' || st === 'Paused';
    var cur = live ? 3 : st ? 4 : S.check && S.check.version ? 2 : 1;
    el.querySelectorAll('li').forEach(function (li) {
      var n = +li.getAttribute('data-s');
      li.className = n < cur ? 'done' : n === cur ? 'now' + (n === 3 && st === 'Paused' ? ' wait' : '') + (n === 4 && st && !/^Completed/.test(st) ? ' wait' : '') : '';
      if (n === 3) li.querySelector('span').textContent = st === 'Paused' ? 'Waiting for you' : 'Running';
      if (n === cur) li.setAttribute('aria-current', 'step'); else li.removeAttribute('aria-current');
    });
  }

  function bar() {
    steps();
    if (mode === 'upgrade' && typeof renderStageLine === 'function') setTimeout(renderStageLine, 0);
    var c = S.check, v = c && c.version;
    $('zu-bar').innerHTML = !S.db ? '<span class="text-muted small">No database selected.</span>' :
      '<span>Instance: <b>' + esc($('zu-inst').selectedOptions[0] ? $('zu-inst').selectedOptions[0].textContent : S.ref) + '</b></span><span>Database: <b>' + esc(S.db) + '</b></span>' +
      (c ? '<span>Version: ' + (v ? '<b>' + esc(v.versionName) + '</b>' : '<span class="text-danger">unavailable</span>') + '</span>' : '');
  }

  function refreshCheck(keep) {
    if (mode !== 'upgrade' || !S.ref || !S.db) return;
    $('zu-version').innerHTML = '<div class="text-muted small">Reading ZnodeMultifront…</div>';
    api('GET', '/check?ref=' + q(S.ref) + '&db=' + q(S.db) + (S.proj ? '&projectId=' + S.proj : '')).then(function (c) {
      S.check = c; bar();
      var h = c.version ? '<div class="table-responsive"><table class="table table-sm mb-1 zu-latest" data-no-sort id="zu-current-version"><thead><tr><th>VersionName</th><th>Descriptions</th></tr></thead><tbody><tr><td><b>' + esc(c.version.versionName == null ? 'NULL' : c.version.versionName) + '</b></td><td>' + esc(c.version.descriptions == null ? 'NULL' : c.version.descriptions) + '</td></tr></tbody></table></div>'
        : box('danger', '<b>The version could not be read.</b> ' + esc(c.versionError));
      if (c.version) h += '<div class="small text-muted">The latest record of ZnodeMultifront' + (c.orderedBy ? ' (highest ' + esc(c.orderedBy) + ', i.e. inserted last)' : '') + '.</div>';
      if (c.query) h += '<details><summary class="small text-muted">Query used</summary><pre class="zu-sql mb-0">' + esc(c.query) + '</pre></details>';
      $('zu-version').innerHTML = h;
      if (!keep) {
        S.sel = {}; S.post = {};
        if (c.plan) applyPlan(c);
        else {
          c.scripts.forEach(function (s) { if (s.checked) S.sel[s.id] = true; });
          (c.post || []).forEach(function (p) { if (p.enabled && p.validation !== 'Blocked') S.post[p.id] = true; });
        }
      } else {
        var okp = {}; (c.post || []).forEach(function (p) { if (p.enabled) okp[p.id] = true; });
        Object.keys(S.post || {}).forEach(function (k) { if (!okp[k]) delete S.post[k]; });
        var ok = {}; c.scripts.forEach(function (s) { if (s.selectable) ok[s.id] = true; });
        Object.keys(S.sel).forEach(function (k) { if (!ok[k]) delete S.sel[k]; });
      }
      azureIntro();
      // backup & restore first: it must be available even if the script list cannot be shown
      if (!S.brLoadedFor || S.brLoadedFor !== S.ref + '|' + S.db) { S.brLoadedFor = S.ref + '|' + S.db; loadBr(); }
      renderReview();
      if (c.activeRunId && S.runId !== c.activeRunId) loadRun(c.activeRunId);
    }).catch(function (e) { $('zu-version').innerHTML = box('danger', esc(e.message)); $('zu-review').innerHTML = ''; });
  }

  function renderReview() {
    var c = S.check;
    if (!c.version) { $('zu-review').innerHTML = box('secondary', 'Upgrade scripts can be reviewed once the version can be read.'); return; }
    var blocked = !!c.activeRunId || !CAN_RUN;
    var sr = c.stoppedRun;
    var h = (CAN_RUN ? '' : box('secondary', 'Your role can check versions and look at the scripts. Running an upgrade needs the permission "ZnodeUpgrade: run upgrades".')) + box(c.proposal.determined ? 'info' : 'warning', esc(c.proposal.message));
    if (sr) h += '<div class="alert alert-primary py-2 small mb-2" id="zu-stopped-run"><b>Run #' + sr.id + ' on this database was stopped at Step ' + sr.nextSeq + ' of ' + sr.total + '</b> (' + sr.completed + ' completed, ' + sr.left + ' left' + (sr.createdBy ? ', started by ' + esc(sr.createdBy) : '') + '). ' +
      'Resume it to continue from that step with the same counter, or start a new run below (scripts are then chosen again from the current version and numbered from Step 1).' +
      (CAN_RUN ? '<div class="mt-1"><button type="button" class="btn btn-sm btn-primary" id="zu-resume-stopped">▶ Resume run #' + sr.id + ' from Step ' + sr.nextSeq + '</button> <button type="button" class="btn btn-sm btn-link" id="zu-show-stopped">Show run #' + sr.id + '</button><span id="zu-resume-stopped-msg" class="ms-2"></span></div>' : '') + '</div>';
    if (c.plan && S.proj) h += box('info', 'Using the saved plan of <b>' + esc((curProject() || {}).clientName || '') + '</b>' + (c.plan.savedBy ? ' (saved by ' + esc(c.plan.savedBy) + ', ' + esc(PF.time(c.plan.savedUtc)) + ')' : '') + '. Change anything below and save the plan again if needed.' + (c.plan.warnings.length ? list(c.plan.warnings) : ''));
    if (!c.scripts.length && !(c.post || []).length) { $('zu-review').innerHTML = h + '<div class="small">Open <b>Manage Upgrade Scripts</b> below to upload the upgrade files once.</div>'; return; }
    if (CAN_MANAGE) h += '<div class="small text-muted mb-1">Drag a row to change the order; it is saved at once and kept for every later upgrade. <span id="zu-review-order-msg"></span></div>';
    h += '<div class="table-responsive"><table class="table table-sm align-middle zu-tbl zu-lib-tbl mb-2" data-no-sort id="zu-scripts"><thead><tr><th>Order</th><th>Select</th><th>Script Name</th><th>Status</th><th></th></tr></thead><tbody>' +
      c.scripts.map(function (s, idx) {
        var on = !!S.sel[s.id], sk = S.skip[s.id] != null, ex = S.excl[s.id];
        var status = sk ? badge('warning', 'Skipped by User') : on ? badge('light border', 'Pending') : s.selectable ? '<span class="small text-muted">Not selected</span>' : '<span class="small text-muted">' + esc(s.status) + '</span>';
        if (s.ranInRun) status += ' <span class="small text-muted">· ran here in run #' + s.ranInRun + '</span>';
        if (on && s.estimateMs != null) status += ' <span class="small text-muted" title="' + (s.estimateSource === 'measured' ? 'Measured on earlier runs of this script' : 'Estimated from the script size and the speed of earlier scripts') + '">· ' + esc(dur(s.estimateMs)) + (s.estimateSource === 'size' ? ' (est.)' : '') + '</span>';
        if (ex && ex.batches.length) status += ' <span class="small text-warning-emphasis">· excludes batch ' + ex.batches.join(', ') + '</span>';
        return '<tr data-id="' + s.id + '" data-i="' + idx + '" class="' + (on ? 'zu-in-plan' : s.selectable ? '' : 'zu-off') + (CAN_MANAGE ? ' zu-drag' : '') + '"' + (CAN_MANAGE ? ' draggable="true" title="Drag to change the order (saved for everyone)"' : '') + '><td class="text-nowrap">' + (CAN_MANAGE ? '<span class="zu-grip" aria-hidden="true">⠿</span>' : '') + 'Step ' + (idx + 1) + '</td>' +
          '<td><input type="checkbox" class="form-check-input zu-pick" data-id="' + s.id + '" aria-label="Select ' + esc(s.fileName) + '"' + (on ? ' checked' : '') + (s.selectable && !blocked ? '' : ' disabled') + '></td>' +
          '<td>' + esc(s.fileName) + ' <span class="text-muted small">r' + esc(s.revisionNo) + (s.fromVersion || s.toVersion ? ' · ' + esc(s.fromVersion || '?') + ' → ' + esc(s.toVersion || '?') : '') + '</span>' +
          (sk ? '<div><input class="form-control form-control-sm zu-skip-reason mt-1" data-id="' + s.id + '" maxlength="500" placeholder="Why is this script skipped?" value="' + esc(S.skip[s.id]) + '"></div>' : '') + '</td>' +
          '<td>' + status + '</td><td class="text-nowrap"><button type="button" class="btn btn-sm btn-link p-0 me-2 zu-view" data-id="' + s.id + '">View</button>' +
          (on && CAN_RUN ? '<button type="button" class="btn btn-sm btn-link p-0 me-2 zu-exclude" data-id="' + s.id + '">Exclude changes…</button>' : '') +
          (s.selectable && !on && CAN_RUN ? '<button type="button" class="btn btn-sm btn-link p-0 zu-skip" data-id="' + s.id + '">' + (sk ? 'Do not skip' : 'Skip with reason') + '</button>' : '') + '</td></tr>';
      }).join('') + '</tbody></table></div>';
    h += postTable(c);
    h += '<div id="zu-valid" class="mb-2"></div><div id="zu-summary"></div>';
    $('zu-review').innerHTML = h;
    var t = $('zu-scripts');
    t.querySelectorAll('.zu-pick').forEach(function (b) { b.onchange = function () { var id = b.getAttribute('data-id'); if (b.checked) { S.sel[id] = true; delete S.skip[id]; } else { delete S.sel[id]; delete S.excl[id]; } renderReview(); }; });
    t.querySelectorAll('.zu-skip').forEach(function (b) { b.onclick = function () { var id = b.getAttribute('data-id'); if (S.skip[id] != null) delete S.skip[id]; else S.skip[id] = ''; renderReview(); }; });
    t.querySelectorAll('.zu-skip-reason').forEach(function (b) { b.oninput = function () { S.skip[b.getAttribute('data-id')] = b.value; validateSoon(); }; });
    t.querySelectorAll('.zu-view').forEach(function (b) { b.onclick = function () { openFile({ scriptId: +b.getAttribute('data-id') }); }; });
    t.querySelectorAll('.zu-exclude').forEach(function (b) { b.onclick = function () { openExcl(+b.getAttribute('data-id')); }; });
    if (CAN_MANAGE) dragRows(t, moveReview);
    $('zu-review').querySelectorAll('.zu-post-pick').forEach(function (b) { b.onchange = function () { var id = b.getAttribute('data-id'); if (b.checked) S.post[id] = true; else delete S.post[id]; renderReview(); }; });
    $('zu-review').querySelectorAll('.zu-post-view').forEach(function (b) { b.onclick = function () { openFile({ scriptId: +b.getAttribute('data-id') }); }; });
    if ($('zu-after-upload')) $('zu-after-upload').onclick = uploadAfter;
    $('zu-review').querySelectorAll('.zu-after-up,.zu-after-down').forEach(function (b) { b.onclick = function () { var i = +b.getAttribute('data-i'); moveAfter(i, b.classList.contains('zu-after-up') ? i - 1 : i + 1); }; });
    if ($('zu-after-tbl') && CAN_RUN) dragRows($('zu-after-tbl'), moveAfter);
    if (CAN_RUN) validateSoon(0);
  }

  function runBody() {
    var c = S.check;
    return {
      ref: S.ref, database: S.db, expectedVersion: c.version.versionName == null ? '' : c.version.versionName,
      selected: Object.keys(S.sel).map(Number),
      skipped: Object.keys(S.skip).map(function (k) { return { id: +k, reason: S.skip[k] }; }),
      exclusions: Object.keys(S.excl).filter(function (k) { return S.sel[k] && S.excl[k].batches.length; }).map(function (k) { return { id: +k, batches: S.excl[k].batches, reason: S.excl[k].reason }; }),
      projectId: S.proj || null, stage: currentStage(), post: Object.keys(S.post || {}).map(Number)
    };
  }

  var vt;
  function validateSoon(ms) {
    clearTimeout(vt);
    vt = setTimeout(function () {
      var body = runBody();
      renderSummary(null);
      if (!body.selected.length && !body.post.length) { $('zu-valid').innerHTML = box('secondary', 'Select the scripts to run.'); return; }
      api('POST', '/runs/validate', body).then(renderSummary).catch(function (e) { $('zu-valid').innerHTML = box('danger', esc(e.message)); });
    }, ms == null ? 400 : ms);
  }

  function renderSummary(v) {
    var c = S.check, sr = c.stoppedRun, chosen = c.scripts.filter(function (s) { return S.sel[s.id] || S.skip[s.id] != null; })
      .concat((c.post || []).filter(function (p) { return S.post && S.post[p.id]; }).map(function (p) { return Object.assign({ isPost: true }, p); }));
    if (v) $('zu-valid').innerHTML = (v.errors.length ? box('danger', '<b>Fix before starting:</b>' + list(v.errors)) : '') + (v.warnings.length ? box('warning', '<b>Review:</b>' + list(v.warnings)) : '');
    var blocked = !!c.activeRunId || !CAN_RUN;
    $('zu-summary').innerHTML = !chosen.length ? '' : '<div class="border rounded p-2 mb-2"><dl class="zu-kv mb-2"><dt>Instance</dt><dd>' + esc(c.instance) + ' <span class="text-muted">(' + esc(c.server) + ')</span></dd><dt>Database</dt><dd><b>' + esc(c.database) + '</b></dd>' +
      '<dt>Original version</dt><dd>' + ver(c.version.versionName, c.version.descriptions) + '</dd>' + timeAndFacts(c, chosen) + '<dt>Execution order</dt><dd><ol class="mb-0 ps-3" id="zu-order">' + chosen.map(function (s) {
        return '<li>' + esc(s.fileName) + (s.isPost ? ' ' + badge('info', 'post-migration') : '') + (!s.isPost && S.skip[s.id] != null ? ' ' + badge('warning', 'Skipped by User') : '') + (S.excl[s.id] && S.excl[s.id].batches.length ? ' <span class="small text-muted">(excluding batch ' + S.excl[s.id].batches.join(', ') + ')</span>' : '') + '</li>';
      }).join('') + '</ol></dd></dl>' +
      (c.advice && c.advice.length ? c.advice.map(function (a) { return box(a.level === 'warning' ? 'warning' : 'info', esc(a.text)); }).join('') : '') +
      (c.activeRunId ? box('warning', 'Run #' + c.activeRunId + ' is still open on this database. Finish or stop it first.') : '') +
      (CAN_RUN ? '<button type="button" class="btn btn-outline-secondary me-2" id="zu-save-plan" title="Keep these steps for UAT and Production">💾 Save project</button>' : '') +
      '<button type="button" class="btn btn-primary" id="zu-start"' + (!v || v.errors.length || blocked ? ' disabled' : '') + '>Start Upgrade</button> <span class="small text-muted ms-2">Starting authorizes the whole reviewed sequence; scripts run one by one and stop at the first error.</span><div id="zu-start-msg" class="small mt-2"></div></div>';
    if ($('zu-save-plan')) $('zu-save-plan').onclick = function () { saveProjectForm('zu-start-msg'); };
    if ($('zu-resume-stopped')) $('zu-resume-stopped').onclick = function () { resumeRun(sr.id, $('zu-resume-stopped-msg')); };
    if ($('zu-show-stopped')) $('zu-show-stopped').onclick = function () { loadRun(sr.id); };
    if ($('zu-start')) $('zu-start').onclick = function () {
      if (sr && !confirm('Run #' + sr.id + ' on this database stopped at Step ' + sr.nextSeq + ' and can be resumed.\n\nStart a NEW run instead? Its steps are chosen again from the current version and numbered from Step 1; run #' + sr.id + ' can then no longer be resumed.')) return;
      this.disabled = true; $('zu-start-msg').textContent = 'Starting…';
      (function send(typed) {
        var body = runBody(); if (typed) body.confirmText = typed;
        return api('POST', '/runs', body).catch(function (e) {
          var t = !typed && e.data && window.VAGuard && VAGuard.ask(e.data);
          if (t) return send(t);
          throw e;
        });
      })().then(function (r) { $('zu-start-msg').textContent = ''; S.prevStatus = 'Queued'; loadRun(r.id); refreshCheck(true); try { document.dispatchEvent(new CustomEvent('zup:run-started', { detail: { id: r.id } })); } catch (x) { } })
        .catch(function (e) { $('zu-start-msg').innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>' + (e.data && e.data.errors ? list(e.data.errors.slice(1)) : ''); $('zu-start').disabled = false; });
    };
  }

  // estimated time of the chosen scripts plus what is known about the database
  function timeAndFacts(c, chosen) {
    var run = chosen.filter(function (s) { return S.skip[s.id] == null; });
    var known = run.filter(function (s) { return s.estimateMs != null; }), total = known.reduce(function (t, s) { return t + s.estimateMs; }, 0);
    var measured = known.filter(function (s) { return s.estimateSource === 'measured'; }).length;
    var t = !run.length ? '' : !known.length ? 'No estimate yet: nothing has been upgraded with these scripts. This first run is timed, and later upgrades show an estimate.'
      : dur(total) + (known.length < run.length ? ' for ' + known.length + ' of ' + run.length + ' scripts (the others have no estimate yet)' : '') +
        ' <span class="text-muted">(' + (measured ? measured + ' measured on earlier runs' : '') + (measured && known.length > measured ? ', ' : '') + (known.length > measured ? (known.length - measured) + ' estimated from file size' : '') + '; a bigger database takes longer)</span>';
    var f = c.facts || {}, facts = [];
    if (f.sizeMb != null) facts.push('size ' + (f.sizeMb >= 1024 ? (f.sizeMb / 1024).toFixed(1) + ' GB' : f.sizeMb + ' MB'));
    if (f.azure) facts.push('Azure SQL Database (automatic backups)');
    else if (f.lastFullBackupMinutesAgo != null) {
      facts.push('last full backup ' + ago(f.lastFullBackupMinutesAgo));
      if (f.lastDiffBackupMinutesAgo != null) facts.push('differential ' + ago(f.lastDiffBackupMinutesAgo));
      if (f.lastLogBackupMinutesAgo != null) facts.push('log backup ' + ago(f.lastLogBackupMinutesAgo));
    }
    if (f.otherSessions != null) facts.push(f.otherSessions + ' other connection(s)');
    return (t ? '<dt>Estimated time</dt><dd id="zu-estimate">' + t + '</dd>' : '') + (facts.length ? '<dt>Database details</dt><dd class="small">' + esc(facts.join(' · ')) + '</dd>' : '');
  }

  // exclusions of single batches for this run only (for example a change a 10x project does not need)
  function openExcl(id) {
    $('zu-excl-body').innerHTML = '<div class="text-muted small">Loading…</div>'; modal('zu-excl').show();
    api('GET', '/scripts/' + id).then(function (f) {
      var cur = S.excl[id] || { batches: [], reason: '' }, lines = f.content.split(/\r?\n/);
      var text = function (i) { var b = f.batches[i], end = i + 1 < f.batches.length ? f.batches[i + 1].startLine - 1 : lines.length; return lines.slice(b.startLine - 1, end).join('\n'); };
      S.exclFor = id;
      $('zu-excl-h').textContent = 'Exclude changes for this run — ' + f.fileName + ' (r' + f.revision.revisionNo + ')';
      $('zu-excl-body').innerHTML = '<p class="small">Tick the batches that must <b>not</b> run on this database in this run only. The shared script is not changed (to change it for every project, edit the script and save a revision). Check the actual SQL: excluding a batch that later batches need will make them fail.</p>' +
        '<input id="zu-excl-find" class="form-control form-control-sm mb-2" placeholder="Find an object or text, e.g. OmsSavedCart">' +
        '<div class="table-responsive"><table class="table table-sm zu-tbl" data-no-sort><thead><tr><th>Exclude</th><th>Batch</th><th>Objects</th><th>SQL</th></tr></thead><tbody>' +
        f.batches.map(function (b, i) {
          return '<tr class="zu-excl-row" data-text="' + esc(text(i).toLowerCase()) + '"><td><input type="checkbox" class="form-check-input zu-excl-b" value="' + b.index + '" aria-label="Exclude batch ' + b.index + '"' + (cur.batches.indexOf(b.index) >= 0 ? ' checked' : '') + '></td><td>' + b.index + '<div class="small text-muted">line ' + b.startLine + '</div></td>' +
            '<td class="small">' + esc(b.creates.concat(b.temp).join(', ')) + (b.writesVersion ? ' ' + badge('info', 'writes version') : '') + '</td><td><details><summary class="small zu-cond">' + esc(b.preview) + '</summary><pre class="zu-sql">' + esc(text(i)) + '</pre></details></td></tr>';
        }).join('') + '</tbody></table></div>' +
        '<label class="form-label small mb-0" for="zu-excl-reason">Reason (required when excluding)</label><input id="zu-excl-reason" class="form-control form-control-sm" maxlength="500" value="' + esc(cur.reason) + '" placeholder="e.g. OmsSavedCart changes are not needed in this 10x project">';
      $('zu-excl-find').oninput = function () {
        var t = this.value.trim().toLowerCase();
        document.querySelectorAll('.zu-excl-row').forEach(function (r) { r.classList.toggle('table-warning', !!t && r.getAttribute('data-text').indexOf(t) >= 0); });
      };
    }).catch(function (e) { $('zu-excl-body').innerHTML = box('danger', esc(e.message)); });
  }
  $('zu-excl-save') && ($('zu-excl-save').onclick = function () {
    var batches = Array.prototype.map.call(document.querySelectorAll('.zu-excl-b:checked'), function (x) { return +x.value; });
    S.excl[S.exclFor] = { batches: batches, reason: $('zu-excl-reason').value };
    modal('zu-excl').hide(); renderReview();
  });



  // ================================================================ client projects
  S.proj = null; S.projects = []; S.post = {};
  function curProject() { return S.projects.filter(function (p) { return p.id === S.proj; })[0]; }
  function currentStage() { var p = curProject(); if (!p) return null; var e = p.stages.filter(function (x) { return x.ref === S.ref && x.database === S.db; })[0]; return e ? e.stage : null; }
  function applyPlan(c) {
    var ok = {}; c.scripts.forEach(function (s) { if (s.selectable) ok[s.id] = true; });
    (c.plan.selected || []).forEach(function (id) { if (ok[id]) S.sel[id] = true; });
    S.skip = {}; Object.keys(c.plan.skipped || {}).forEach(function (k) { if (ok[k]) S.skip[k] = c.plan.skipped[k]; });
    S.excl = {}; Object.keys(c.plan.exclusions || {}).forEach(function (k) { if (S.sel[k]) S.excl[k] = { batches: c.plan.exclusions[k].batches, reason: c.plan.exclusions[k].reason || '' }; });
    (c.plan.post || []).forEach(function (id) { if ((c.post || []).some(function (p) { return p.id === id && p.enabled; })) S.post[id] = true; });
  }
  function postTable(c) {
    var rows = S.proj ? c.post || [] : [], p = curProject();
    var h = '<div class="zu-after mt-3"><div class="d-flex flex-wrap align-items-center gap-2 mb-1"><span class="fw-semibold">After-upgrade scripts</span>' +
      '<span class="small text-muted">files to run on this database after the upgrade scripts (for example after the 10x upgrade), in the order you set' + (p && !/^Draft /.test(p.clientName) ? ' · project ' + esc(p.clientName) : '') + '</span></div>';
    if (CAN_RUN) h += '<div class="d-flex flex-wrap gap-2 align-items-center mb-2"><input id="zu-after-files" type="file" class="form-control form-control-sm" accept=".sql" multiple style="max-width:340px" aria-label="After-upgrade .sql files">' +
      '<button type="button" class="btn btn-sm btn-outline-primary" id="zu-after-upload">Upload</button><span id="zu-after-msg" class="small"></span></div>';
    if (!rows.length) return h + '<div class="small text-muted mb-2">' + (S.proj ? 'None yet.' : 'None yet. Uploaded files are kept in a draft project until you press <b>Save project</b>.') + '</div></div>';
    h += (CAN_RUN ? '<div class="small text-muted mb-1">Drag a row (or use ▲ ▼) to change the order; it is saved at once.</div>' : '') +
      '<div class="table-responsive"><table class="table table-sm align-middle zu-tbl zu-lib-tbl mb-2" data-no-sort id="zu-after-tbl"><thead><tr><th>Order</th><th>Select</th><th>Script Name</th><th>Status</th><th></th></tr></thead><tbody>' + rows.map(function (r, i) {
        var on = !!S.post[r.id], ok = r.enabled && r.validation !== 'Blocked';
        return '<tr data-i="' + i + '" class="' + (on ? 'zu-in-plan' : ok ? '' : 'zu-off') + (CAN_RUN ? ' zu-drag' : '') + '"' + (CAN_RUN ? ' draggable="true" title="Drag to change the order"' : '') + '><td class="text-nowrap">' + (CAN_RUN ? '<span class="zu-grip" aria-hidden="true">⠿</span>' : '') + 'After ' + (i + 1) +
          (CAN_RUN ? ' <button type="button" class="btn btn-sm btn-link p-0 zu-after-up" data-i="' + i + '"' + (i ? '' : ' disabled') + ' aria-label="Move up">▲</button><button type="button" class="btn btn-sm btn-link p-0 zu-after-down" data-i="' + i + '"' + (i < rows.length - 1 ? '' : ' disabled') + ' aria-label="Move down">▼</button>' : '') + '</td>' +
          '<td><input type="checkbox" class="form-check-input zu-post-pick" data-id="' + r.id + '" aria-label="Select ' + esc(r.fileName) + '"' + (on ? ' checked' : '') + (ok && CAN_RUN ? '' : ' disabled') + '></td>' +
          '<td>' + esc(r.fileName) + ' <span class="text-muted small">r' + esc(r.revisionNo) + '</span></td><td>' + (on ? badge('light border', 'Pending') : '<span class="small text-muted">' + (r.enabled ? r.validation === 'Blocked' ? 'Blocked' : 'Not selected' : 'Disabled') + '</span>') +
          (on && r.estimateMs != null ? ' <span class="small text-muted">· ' + esc(dur(r.estimateMs)) + '</span>' : '') + '</td><td><button type="button" class="btn btn-sm btn-link p-0 zu-post-view" data-id="' + r.id + '">' + (CAN_RUN ? 'View/Edit' : 'View') + '</button></td></tr>';
      }).join('') + '</tbody></table></div></div>';
    return h;
  }
  // a project to keep after-upgrade files in: the selected one, or a draft named after this database until Save project names it
  function ensureProject() {
    if (S.proj) return Promise.resolve(S.proj);
    var d = new Date(), pad = function (n) { return (n < 10 ? '0' : '') + n; };
    var name = 'Draft ' + S.db + ' ' + d.getFullYear() + pad(d.getMonth() + 1) + pad(d.getDate()) + '-' + pad(d.getHours()) + pad(d.getMinutes()) + pad(d.getSeconds());
    return api('POST', '/projects', { clientName: name.slice(0, 100), description: 'Created when after-upgrade scripts were uploaded for ' + S.db + '. Rename it with Save project.' })
      .then(function (r) { return loadProjects(r.id).then(function () { return r.id; }); });
  }
  function uploadAfter() {
    var files = Array.prototype.slice.call($('zu-after-files').files || []).sort(function (a, b) { return naturalCmp(a.name, b.name); });
    if (!files.length) { $('zu-after-msg').innerHTML = '<span class="text-danger">Choose .sql files.</span>'; return; }
    var have = {}; (S.check.post || []).forEach(function (r) { have[r.fileName.toLowerCase()] = true; });
    var dup = files.filter(function (f) { return have[f.name.toLowerCase()]; }).map(function (f) { return f.name; });
    var replace = dup.length ? confirm(dup.length + ' file(s) already exist:\n' + dup.join('\n') + '\n\nOK = replace them, Cancel = keep the saved ones.') : false;
    ensureProject().then(function (pid) {
      var i = 0, added = 0, skipped = [];
      var next = function () {
        if (i >= files.length) {
          $('zu-after-msg').innerHTML = '<span class="text-success">' + added + ' file(s) saved.</span>' + (skipped.length ? ' <span class="text-muted">Not uploaded: ' + esc(skipped.join('; ')) + '</span>' : '');
          loadProjectScripts(); refreshCheck(true); return;
        }
        var f = files[i++]; $('zu-after-msg').textContent = 'Uploading ' + i + ' of ' + files.length + ' — ' + f.name + '…';
        readBase64(f).then(function (b64) { return api('POST', '/projects/' + pid + '/scripts/upload', [{ name: f.name, base64: b64, replace: replace }]); })
          .then(function (r) { added += r.added.length; r.added.forEach(function (a) { S.post[a.id] = true; }); r.skipped.forEach(function (x) { skipped.push(x.name + ': ' + x.reason); }); })
          .catch(function (e) { skipped.push(f.name + ': ' + e.message); }).then(next);
      };
      next();
    }).catch(function (e) { $('zu-after-msg').innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>'; });
  }
  function moveAfter(i, j) {
    var rows = (S.check.post || []).slice(); if (i === j || j < 0 || j >= rows.length) return;
    var item = rows.splice(i, 1)[0]; rows.splice(j, 0, item); S.check.post = rows; renderReview();
    api('POST', '/projects/' + S.proj + '/scripts/order', { ids: rows.map(function (r) { return r.id; }) })
      .then(function () { $('zu-after-msg').innerHTML = '<span class="text-success">Order saved.</span>'; loadProjectScripts(); refreshCheck(true); })
      .catch(function (e) { $('zu-after-msg').innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>'; refreshCheck(true); });
  }

  // Save project: name the client, record this database as a stage and keep the plan (scripts, skips, exclusions, after-upgrade files) for UAT and Production
  function saveProjectForm(where) {
    var p = curProject(), name = p && !/^Draft /.test(p.clientName) ? p.clientName : '', stage = currentStage() || (p && p.stages.length ? '' : 'Dev');
    $(where).innerHTML = '<div class="border rounded p-2 mt-2 zu-saveproj"><div class="fw-semibold small mb-1">Save project</div>' +
      '<div class="small text-muted mb-2">Keeps these steps (chosen scripts, skips and exclusions, after-upgrade files and their order) under the client name, and this database as a stage. On UAT and Production choose the project, press <b>Use</b> on the stage, and the same steps are ready.</div>' +
      '<div class="d-flex flex-wrap gap-2 align-items-end"><div><label class="form-label small mb-0" for="zu-sp-name">Client name</label><input id="zu-sp-name" class="form-control form-control-sm" maxlength="100" placeholder="e.g. UNEC" value="' + esc(name) + '"></div>' +
      '<div><label class="form-label small mb-0" for="zu-sp-stage">This database is the stage</label><input id="zu-sp-stage" class="form-control form-control-sm" list="zu-sp-stages" value="' + esc(stage) + '" style="max-width:150px"><datalist id="zu-sp-stages"><option>Dev</option><option>QA</option><option>Stage</option><option>UAT</option><option>Production</option></datalist></div>' +
      '<button type="button" class="btn btn-sm btn-primary" id="zu-sp-go">Save project</button></div><div id="zu-sp-msg" class="small mt-1"></div></div>';
    $('zu-sp-go').onclick = function () {
      var b = runBody();
      api('POST', '/projects/save', { projectId: S.proj || null, clientName: $('zu-sp-name').value, stage: $('zu-sp-stage').value, ref: S.ref, database: S.db,
        plan: { selected: b.selected, skipped: b.skipped, exclusions: b.exclusions, post: b.post } })
        .then(function (r) { S.proj = r.id; return loadProjects(r.id); })
        .then(function () { $('zu-sp-msg').innerHTML = '<span class="text-success">Saved as project <b>' + esc(curProject().clientName) + '</b>. For UAT and Production: choose it under Project, add the stage, press Use.</span>'; })
        .catch(function (e) { $('zu-sp-msg').innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>'; });
    };
  }
  function loadProjects(selectId) {
    if (mode !== 'upgrade') return Promise.resolve();
    return api('GET', '/projects').then(function (list) {
      S.projects = list;
      if (selectId !== undefined) S.proj = selectId || null;
      if (S.proj && !curProject()) S.proj = null;
      $('zu-proj').innerHTML = $('zu-proj2').innerHTML = '<option value="">No project (one-off upgrade)</option>' + list.map(function (p) { return '<option value="' + p.id + '"' + (p.id === S.proj ? ' selected' : '') + '>' + esc(p.clientName) + ' (' + p.stages.length + ' stage' + (p.stages.length === 1 ? '' : 's') + ')</option>'; }).join('');
      renderProject();
    }).catch(function (e) { $('zu-proj-detail').innerHTML = box('danger', esc(e.message)); });
  }
  function runCell(r) {
    if (!r) return '<span class="small text-muted">not run yet</span>';
    return runBadge(r.status) + ' <span class="small">' + esc(r.startVersion || '?') + ' → ' + esc(r.finalVersion || '?') + '</span><div class="small text-muted">run #' + r.id + ' · ' + esc(PF.time(r.finishedUtc || r.createdUtc)) + '</div>';
  }
  // which stage of the chosen project the selected database is, or a one-click way to add this copy as a new stage
  function renderStageLine() {
    var el = $('zu-proj-stage'); if (!el) return;
    var p = curProject();
    $('zu-proj2').value = S.proj ? String(S.proj) : '';
    if (!p) { el.innerHTML = '<span class="text-muted">Choose a saved project to run its steps (scripts, skips, after-upgrade files) on another database copy.</span>'; return; }
    var stage = currentStage();
    if (stage) { el.innerHTML = '✅ This database is stage <b>' + esc(stage) + '</b> of <b>' + esc(p.clientName) + '</b>. Press Check Version: the saved steps are loaded.'; return; }
    var stages = p.stages.map(function (e) { return esc(e.stage) + ' (' + esc(e.database) + ')'; }).join(', ');
    el.innerHTML = (stages ? '<span class="text-muted">Stages: ' + stages + '.</span> ' : '') + (S.db
      ? 'Save <b>' + esc(S.db) + '</b> as stage <input id="zu-ps-name" class="form-control form-control-sm d-inline-block" style="width:110px" list="zu-ps-list" value="' + esc(['UAT', 'Production', 'Stage', 'QA'].filter(function (n) { return !p.stages.some(function (e) { return e.stage.toLowerCase() === n.toLowerCase(); }); })[0] || '') + '" aria-label="Stage name"><datalist id="zu-ps-list"><option>Dev</option><option>QA</option><option>Stage</option><option>UAT</option><option>Production</option></datalist> ' +
        (CAN_RUN ? '<button type="button" class="btn btn-sm btn-outline-primary" id="zu-ps-save">Save stage</button> ' : '') + '<span class="text-muted">(optional: the saved steps are used on any database you check)</span>'
      : 'Choose the instance and the database copy below, then Check Version.');
    if ($('zu-ps-save')) $('zu-ps-save').onclick = function () {
      api('PUT', '/projects/' + p.id + '/envs', { stage: $('zu-ps-name').value, ref: S.ref, database: S.db }).then(function () { return loadProjects(); })
        .catch(function (e) { el.insertAdjacentHTML('beforeend', ' <span class="text-danger">' + esc(e.message) + '</span>'); });
    };
  }
  function renderProject() {
    renderStageLine();
    var p = curProject(), el = $('zu-proj-detail');
    if ($('zu-proj-sum')) $('zu-proj-sum').textContent = p ? p.clientName + ' · ' + p.stages.length + ' stage' + (p.stages.length === 1 ? '' : 's') + ' · ' + (p.hasPlan ? 'plan saved' : 'no plan saved yet')
      : 'Stages (Dev, UAT, Production), the reviewed plan and post-migration scripts of one client, reused on every stage.';
    if (!p) { el.innerHTML = '<div class="small text-muted">Create one project per client (for example UNEC, TCG, HYG). It keeps the stages (Dev, Stage, Production), the reviewed plan and the client\'s own post-migration scripts, so the next stage does not start from scratch.</div>'; return; }
    var h = (p.description ? '<div class="small text-muted mb-1">' + esc(p.description) + '</div>' : '') +
      '<div class="small mb-2">' + (p.hasPlan ? 'Plan saved by ' + esc(p.planSavedBy || '') + ', ' + esc(PF.time(p.planSavedUtc)) : 'No plan saved yet: review the scripts once and press <b>Save as project plan</b>.') + '</div>';
    h += '<div class="fw-semibold small">Migration cycle</div><div class="table-responsive"><table class="table table-sm align-middle zu-tbl mb-2" data-no-sort><thead><tr><th>Stage</th><th>Instance / database</th><th>Last upgrade</th><th>Azure SQL check</th><th></th></tr></thead><tbody>' +
      (p.stages.length ? p.stages.map(function (e) {
        var sc = e.lastScan ? (e.lastScan.blockers ? badge('danger', e.lastScan.blockers + ' blocker(s)') : badge('success', 'no blockers')) + (e.lastScan.warnings ? ' ' + badge('warning', e.lastScan.warnings + ' warning(s)') : '') + '<div class="small text-muted">' + esc(PF.time(e.lastScan.createdUtc)) + '</div>' : '<span class="small text-muted">not checked</span>';
        return '<tr' + (e.ref === S.ref && e.database === S.db ? ' class="zu-in-plan"' : '') + '><td><b>' + esc(e.stage) + '</b></td><td class="small">' + esc(e.instanceName) + ' / <b>' + esc(e.database) + '</b></td><td>' + runCell(e.lastRun) + '</td><td>' + sc + '</td>' +
          '<td class="text-nowrap"><button type="button" class="btn btn-sm btn-outline-primary zu-env-use" data-ref="' + esc(e.ref) + '" data-db="' + esc(e.database) + '">Use</button>' + (CAN_RUN ? ' <button type="button" class="btn btn-sm btn-outline-danger zu-env-del" data-id="' + e.id + '" aria-label="Remove stage ' + esc(e.stage) + '">✕</button>' : '') + '</td></tr>';
      }).join('') : '<tr><td colspan="5" class="small text-muted">No stages yet. Choose an instance and database below, then save them as a stage.</td></tr>') + '</tbody></table></div>';
    if (CAN_RUN) h += '<div class="d-flex flex-wrap gap-2 align-items-end mb-2"><div><label class="form-label small mb-0" for="zu-env-stage">Stage</label><input id="zu-env-stage" class="form-control form-control-sm" list="zu-stage-list" value="' + esc(['Dev', 'Stage', 'Production'].filter(function (n) { return !p.stages.some(function (e) { return e.stage.toLowerCase() === n.toLowerCase(); }); })[0] || '') + '" style="max-width:160px">' +
      '<datalist id="zu-stage-list"><option>Dev</option><option>QA</option><option>Stage</option><option>UAT</option><option>Production</option></datalist></div>' +
      '<button type="button" class="btn btn-sm btn-outline-secondary" id="zu-env-save">Save the selected instance and database as this stage</button><span id="zu-env-msg" class="small"></span></div>';
    h += '<div class="fw-semibold small mt-2">Post-migration scripts <span class="text-muted fw-normal">(only for ' + esc(p.clientName) + '; run after the upgrade scripts, in this order)</span></div>' +
      (CAN_RUN ? '<div class="d-flex flex-wrap gap-2 align-items-center my-1"><input id="zu-post-files" type="file" class="form-control form-control-sm" accept=".sql" multiple style="max-width:340px" aria-label="Post-migration .sql files"><button type="button" class="btn btn-sm btn-outline-primary" id="zu-post-upload">Upload</button><span id="zu-post-msg" class="small"></span></div>' : '') +
      '<div id="zu-post-list" class="small text-muted">Loading…</div>';
    if (CAN_RUN) h += '<div class="text-end"><button type="button" class="btn btn-sm btn-link text-danger" id="zu-proj-archive">Archive this project</button></div>';
    el.innerHTML = h;
    el.querySelectorAll('.zu-env-use').forEach(function (b) { b.onclick = function () { $('zu-inst').value = b.getAttribute('data-ref'); instChanged(b.getAttribute('data-db')); window.scrollTo({ top: $('zu-h1').getBoundingClientRect().top + window.scrollY - 80, behavior: 'smooth' }); }; });
    el.querySelectorAll('.zu-env-del').forEach(function (b) { b.onclick = function () { if (!confirm('Remove this stage from the project? Its runs stay in the history.')) return; api('DELETE', '/projects/' + p.id + '/envs/' + b.getAttribute('data-id')).then(function () { loadProjects(); }).catch(function (e) { alert(e.message); }); }; });
    if ($('zu-env-save')) $('zu-env-save').onclick = function () {
      if (!S.ref || !S.db) { $('zu-env-msg').innerHTML = '<span class="text-danger">Choose the instance and database in section 1 first.</span>'; return; }
      api('PUT', '/projects/' + p.id + '/envs', { stage: $('zu-env-stage').value, ref: S.ref, database: S.db }).then(function () { loadProjects(); }).catch(function (e) { $('zu-env-msg').innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>'; });
    };
    if ($('zu-proj-archive')) $('zu-proj-archive').onclick = function () { if (!confirm('Archive project ' + p.clientName + '? Its runs and scans stay in the history.')) return; api('DELETE', '/projects/' + p.id).then(function () { loadProjects(null); if (S.check) refreshCheck(false); }).catch(function (e) { alert(e.message); }); };
    if ($('zu-post-upload')) $('zu-post-upload').onclick = uploadPost;
    loadProjectScripts();
  }
  function loadProjectScripts() {
    var p = curProject(); if (!p || !$('zu-post-list')) return;
    api('GET', '/projects/' + p.id + '/scripts').then(function (items) {
      S.postLib = items;
      if (!items.length) { $('zu-post-list').innerHTML = '<span class="text-muted">None yet.</span>'; return; }
      $('zu-post-list').innerHTML = '<table class="table table-sm align-middle zu-tbl mb-0" data-no-sort><thead><tr><th>Order</th><th>File</th><th>Check</th><th>Enabled</th><th></th></tr></thead><tbody>' + items.map(function (s, i) {
        var v = s.validation === 'Ok' ? badge('success', 'OK') : s.validation === 'Warning' ? badge('warning', 'Warning') : badge('danger', 'Blocked');
        return '<tr><td class="text-nowrap">Post ' + (i + 1) + (CAN_RUN ? ' <button type="button" class="btn btn-sm btn-link p-0 zu-pup" data-i="' + i + '"' + (i ? '' : ' disabled') + ' aria-label="Move up">▲</button><button type="button" class="btn btn-sm btn-link p-0 zu-pdown" data-i="' + i + '"' + (i < items.length - 1 ? '' : ' disabled') + ' aria-label="Move down">▼</button>' : '') + '</td>' +
          '<td>' + esc(s.fileName) + ' <span class="text-muted">r' + esc(s.revisionNo) + '</span></td><td>' + v + '</td><td>' + (CAN_RUN ? '<input type="checkbox" class="form-check-input zu-pen" data-id="' + s.id + '"' + (s.enabled ? ' checked' : '') + ' aria-label="Enabled">' : s.enabled ? 'Yes' : 'No') + '</td>' +
          '<td class="text-nowrap"><button type="button" class="btn btn-sm btn-outline-secondary zu-pedit" data-id="' + s.id + '">' + (CAN_RUN ? 'View/Edit' : 'View') + '</button>' + (CAN_RUN ? ' <button type="button" class="btn btn-sm btn-outline-danger zu-pdel" data-id="' + s.id + '" aria-label="Remove">✕</button>' : '') + '</td></tr>';
      }).join('') + '</tbody></table>';
      var el = $('zu-post-list'), base = '/projects/' + p.id + '/scripts';
      var after = function () { loadProjectScripts(); if (S.check) refreshCheck(true); };
      el.querySelectorAll('.zu-pup,.zu-pdown').forEach(function (b) { b.onclick = function () { var i = +b.getAttribute('data-i'), j = b.classList.contains('zu-pup') ? i - 1 : i + 1, ids = items.map(function (x) { return x.id; }), t = ids[i]; ids[i] = ids[j]; ids[j] = t; api('POST', base + '/order', { ids: ids }).then(after).catch(function (e) { alert(e.message); }); }; });
      el.querySelectorAll('.zu-pen').forEach(function (b) { b.onchange = function () { api('PUT', base + '/' + b.getAttribute('data-id'), { enabled: b.checked }).then(after).catch(function (e) { alert(e.message); }); }; });
      el.querySelectorAll('.zu-pedit').forEach(function (b) { b.onclick = function () { openFile({ scriptId: +b.getAttribute('data-id') }); }; });
      el.querySelectorAll('.zu-pdel').forEach(function (b) { b.onclick = function () { if (!confirm('Remove this post-migration script from the project?')) return; api('DELETE', base + '/' + b.getAttribute('data-id')).then(after).catch(function (e) { alert(e.message); }); }; });
    }).catch(function (e) { $('zu-post-list').innerHTML = box('danger', esc(e.message)); });
  }
  function uploadPost() {
    var p = curProject(), files = Array.prototype.slice.call($('zu-post-files').files || []).sort(function (a, b) { return naturalCmp(a.name, b.name); });
    if (!files.length) { $('zu-post-msg').innerHTML = '<span class="text-danger">Choose .sql files.</span>'; return; }
    var have = {}; (S.postLib || []).forEach(function (s) { have[s.fileName.toLowerCase()] = true; });
    var dup = files.filter(function (f) { return have[f.name.toLowerCase()]; }).map(function (f) { return f.name; });
    var replace = dup.length ? confirm(dup.length + ' file(s) already exist in this project:\n' + dup.join('\n') + '\n\nOK = replace them, Cancel = keep the saved ones.') : false;
    var i = 0, added = 0, skipped = [];
    var next = function () {
      if (i >= files.length) { $('zu-post-files').value = ''; $('zu-post-msg').innerHTML = '<span class="text-success">' + added + ' file(s) saved in the project.</span>' + (skipped.length ? ' <span class="text-muted">Not uploaded: ' + esc(skipped.join('; ')) + '</span>' : ''); loadProjectScripts(); loadProjects(); if (S.check) refreshCheck(true); return; }
      var f = files[i++]; $('zu-post-msg').textContent = 'Uploading ' + i + ' of ' + files.length + ' — ' + f.name + '…';
      readBase64(f).then(function (b64) { return api('POST', '/projects/' + p.id + '/scripts/upload', [{ name: f.name, base64: b64, replace: replace }]); })
        .then(function (r) { added += r.added.length; r.skipped.forEach(function (s) { skipped.push(s.name + ': ' + s.reason); }); })
        .catch(function (e) { skipped.push(f.name + ': ' + e.message); }).then(next);
    };
    next();
  }
  if (mode === 'upgrade') {
    if (LAST.proj && !S.proj) S.proj = LAST.proj;
    $('zu-proj').onchange = $('zu-proj2').onchange = function () { remember({ proj: +this.value || null }); S.proj = +this.value || null; $('zu-proj').value = $('zu-proj2').value = this.value; renderProject(); if (S.check) refreshCheck(false); };
    if ($('zu-proj-create')) $('zu-proj-create').onclick = function () {
      var name = $('zu-proj-new').value.trim();
      if (!name) { $('zu-proj-new').focus(); return; }
      api('POST', '/projects', { clientName: name }).then(function (r) { $('zu-proj-new').value = ''; loadProjects(r.id).then(function () { if (S.check) refreshCheck(false); }); }).catch(function (e) { alert(e.message); });
    };
    loadProjects();
  }

  // ================================================================ Azure SQL readiness (read-only scan; cleanup only through a reviewed project script)
  function azureIntro() {
    if (!S.db) return;
    $('zu-az').innerHTML = '<div class="d-flex flex-wrap gap-2 align-items-center"><button type="button" class="btn btn-sm btn-outline-primary" id="zu-az-scan">Check Azure SQL compatibility of ' + esc(S.db) + '</button><span class="small text-muted">Read-only: reads the catalog and object definitions, changes nothing.</span></div><div id="zu-az-out" class="mt-2"></div>';
    $('zu-az-scan').onclick = scanAzure;
  }
  function scanAzure() {
    $('zu-az-out').innerHTML = '<div class="small text-muted">Reading the database catalog…</div>';
    api('POST', '/azure/scan', { ref: S.ref, database: S.db, projectId: S.proj || null, stage: currentStage() }).then(function (r) { S.az = r; renderAzure(); if (S.proj) loadProjects(); })
      .catch(function (e) { $('zu-az-out').innerHTML = box('danger', esc(e.message)); });
  }
  function renderAzure() {
    var r = S.az, f = r.findings;
    var h = (r.blockers ? box('danger', '<b>' + r.blockers + ' blocker(s)</b> and ' + r.warnings + ' warning(s): these objects or features do not work in Azure SQL Database.') : box(r.warnings ? 'warning' : 'success', r.warnings ? 'No blockers; ' + r.warnings + ' warning(s) to review.' : 'Nothing found that Azure SQL Database does not support.'));
    if (f.length) {
      h += '<div class="d-flex flex-wrap gap-2 align-items-center mb-1"><button type="button" class="btn btn-sm btn-link p-0" id="zu-az-all">Tick everything that can be dropped</button><span class="small text-muted">Ticked rows go into the cleanup script; rows without a DROP become comments to fix by hand.</span></div>' +
        '<div class="table-responsive"><table class="table table-sm align-middle zu-tbl mb-2" data-no-sort><thead><tr><th>Remove</th><th>Severity</th><th>Object</th><th>Problem</th><th>Fix</th></tr></thead><tbody>' + f.map(function (x, i) {
          return '<tr><td><input type="checkbox" class="form-check-input zu-az-pick" value="' + i + '" aria-label="Remove ' + esc(x.object) + '"></td><td>' + badge(x.severity === 'Blocker' ? 'danger' : 'warning', x.severity) + '<div class="small text-muted">' + esc(x.category) + '</div></td>' +
            '<td class="small"><b>' + esc(x.object) + '</b><div class="text-muted">' + esc(x.objectType) + '</div></td><td class="small">' + esc(x.issue) + '</td><td class="small">' + esc(x.fix) + (x.dropSql ? '' : ' <span class="text-muted">(manual)</span>') + '</td></tr>';
        }).join('') + '</tbody></table></div>' +
        '<div class="d-flex flex-wrap gap-2"><a class="btn btn-sm btn-outline-secondary disabled" id="zu-az-dl" href="#">Download cleanup script</a>' +
        (S.proj && CAN_RUN ? '<button type="button" class="btn btn-sm btn-primary" id="zu-az-add" disabled>Add cleanup script to ' + esc(curProject().clientName) + ' (post-migration)</button>' : '<span class="small text-muted align-self-center">Choose a project to keep the cleanup script as a post-migration script.</span>') +
        '<span id="zu-az-msg" class="small align-self-center"></span></div>';
    }
    $('zu-az-out').innerHTML = h;
    var pick = function () { return Array.prototype.map.call(document.querySelectorAll('.zu-az-pick:checked'), function (x) { return x.value; }).join(','); };
    var sync = function () {
      var p = pick();
      $('zu-az-dl').classList.toggle('disabled', !p); $('zu-az-dl').href = p ? '/api/znode-upgrade/azure/scans/' + r.id + '/cleanup.sql?pick=' + p : '#';
      if ($('zu-az-add')) $('zu-az-add').disabled = !p;
    };
    document.querySelectorAll('.zu-az-pick').forEach(function (b) { b.onchange = sync; });
    if ($('zu-az-all')) $('zu-az-all').onclick = function () { document.querySelectorAll('.zu-az-pick').forEach(function (b) { b.checked = !!f[+b.value].dropSql; }); sync(); };
    if ($('zu-az-add')) $('zu-az-add').onclick = function () {
      api('POST', '/projects/' + S.proj + '/cleanup', { scanId: r.id, pick: pick() }).then(function () {
        $('zu-az-msg').innerHTML = '<span class="text-success">Saved as a post-migration script of ' + esc(curProject().clientName) + '. Review it (View/Edit) before running.</span>';
        loadProjects(); if (S.check) refreshCheck(true);
      }).catch(function (e) { $('zu-az-msg').innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>'; });
    };
  }

  // ================================================================ optional backup and restore
  function size(b) { return b == null ? '' : b >= 1073741824 ? (b / 1073741824).toFixed(1) + ' GB' : (b / 1048576).toFixed(0) + ' MB'; }
  function loadBr() {
    if (mode !== 'upgrade' || !S.ref || !S.db) return;
    $('zu-br').innerHTML = '<div class="small text-muted">Loading…</div>';
    api('GET', '/dbops?ref=' + q(S.ref) + '&db=' + q(S.db)).then(function (d) {
      S.br = d; renderBr();
      clearTimeout(S.brTimer);
      if (d.ops.some(function (o) { return o.status === 'Queued' || o.status === 'Running'; })) S.brTimer = setTimeout(loadBr, 2000);
      else if (S.brWasBusy) refreshCheck(true);   // a restore or backup just finished: the version and backup age may have changed
      S.brWasBusy = d.ops.some(function (o) { return o.status === 'Queued' || o.status === 'Running'; });
    }).catch(function (e) { $('zu-br').innerHTML = box('danger', esc(e.message)); });
  }
  function renderBr() {
    var d = S.br, h = '';
    if (!d.available) { $('zu-br').innerHTML = box('info', 'Azure SQL Database keeps automatic backups: use point-in-time restore in the Azure portal if you need to go back. Native backup and restore are not available there.'); return; }
    if (CAN_RUN) h += '<div class="border rounded p-2 mb-2"><div class="fw-semibold small mb-1">Back up ' + esc(S.db) + ' now</div>' +
      '<div class="small text-muted mb-1">A copy-only, compressed backup with checksums (it does not disturb your regular backups). Leave the box as it is to use the server\'s backup folder' + (d.managedInstance ? '' : ', or') + ' paste an Azure Blob container URL with a SAS token (write permission).</div>' +
      '<div class="d-flex flex-wrap gap-2"><input id="zu-bk-dest" class="form-control form-control-sm" style="max-width:560px" placeholder="' + esc(d.managedInstance ? 'https://account.blob.core.windows.net/container?sv=…&sig=…' : (d.defaultBackupDir || 'D:\\Backups') + '   or   https://account.blob.core.windows.net/container?sv=…') + '" value="' + esc(d.managedInstance ? '' : d.defaultBackupDir || '') + '">' +
      '<button type="button" class="btn btn-sm btn-outline-primary" id="zu-bk-go">Back up</button></div>' +
      '<div class="small mt-1">' + (d.sizeBytes != null ? 'Database size ' + size(d.sizeBytes) + ' · ' : '') + 'Estimated time: ' + (d.backupEstimateMs != null ? '<b>' + esc(dur(d.backupEstimateMs)) + '</b> <span class="text-muted">(' + esc(d.backupEstimateBasis) + ')</span>' : '<span class="text-muted">' + esc(d.backupEstimateBasis) + '</span>') + '</div><div id="zu-bk-msg" class="small mt-1"></div></div>';
    if (CAN_MANAGE) h += '<div class="border rounded p-2 mb-2"><div class="fw-semibold small mb-1">Restore from a backup</div>' +
      '<div class="small text-muted mb-1">1. Paste the backup file: an Azure Blob URL with a SAS token (read permission) or a path the SQL Server can read. 2. Read it to see what it holds and how long it takes. 3. Choose where to restore and confirm.</div>' +
      '<div class="d-flex flex-wrap gap-2"><input id="zu-rs-src" class="form-control form-control-sm" style="max-width:560px" placeholder="https://account.blob.core.windows.net/container/Shop.bak?sv=…&sig=…   or   D:\\Backups\\Shop.bak">' +
      '<button type="button" class="btn btn-sm btn-outline-primary" id="zu-rs-read">Read backup</button></div><div id="zu-rs-info" class="mt-2"></div></div>';
    if (d.ops.length) h += '<div class="table-responsive"><table class="table table-sm zu-tbl mb-0"><thead><tr><th>#</th><th>What</th><th>Status</th><th>Progress</th><th>Time</th></tr></thead><tbody>' + d.ops.map(function (o) {
      var live = o.status === 'Queued' || o.status === 'Running';
      var b = o.status === 'Completed' ? badge('success', 'Completed') : o.status === 'Failed' ? badge('danger', 'Failed') : badge('primary', o.status);
      var time = live ? (o.status === 'Running' ? 'elapsed ' + dur(o.elapsedMs).replace('about ', '') + ' · ' : '') + (o.remainingMs != null ? dur(o.remainingMs) + ' left' : 'time left unknown yet') : o.durationMs != null ? 'took ' + dur(o.durationMs).replace('about ', '') : '';
      return '<tr><td>' + o.id + '</td><td class="small">' + esc(o.kind) + ' ' + (o.kind === 'Backup' ? 'of <b>' + esc(o.databaseName) + '</b> to ' : 'into <b>' + esc(o.databaseName) + '</b>' + (o.replaceExisting ? ' (replaced)' : ' (new)') + ' from ') + '<span class="zu-cond">' + esc(o.location || '') + '</span>' +
        '<div class="text-muted">' + esc(o.createdBy || '') + ' · ' + esc(PF.time(o.createdUtc)) + '</div>' + (o.error ? '<div class="text-danger">' + esc(o.error) + '</div>' : '') + '</td><td>' + b + '</td>' +
        '<td style="min-width:120px"><div class="progress" role="progressbar" aria-label="Progress" aria-valuenow="' + o.percent + '" aria-valuemin="0" aria-valuemax="100"><div class="progress-bar' + (live ? ' progress-bar-striped progress-bar-animated' : o.status === 'Failed' ? ' bg-danger' : ' bg-success') + '" style="width:' + o.percent + '%">' + o.percent + '%</div></div></td>' +
        '<td class="small">' + esc(time) + '</td></tr>';
    }).join('') + '</tbody></table></div>';
    $('zu-br').innerHTML = h || '<div class="small text-muted">Your role cannot back up or restore.</div>';
    if ($('zu-bk-go')) $('zu-bk-go').onclick = function () {
      this.disabled = true; $('zu-bk-msg').textContent = 'Starting…';
      var btn = this;
      api('POST', '/dbops/backup', { ref: S.ref, database: S.db, destination: $('zu-bk-dest').value }).then(function () { loadBr(); })
        .catch(function (e) { $('zu-bk-msg').innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>'; btn.disabled = false; });
    };
    if ($('zu-rs-read')) $('zu-rs-read').onclick = readBackup;
  }
  function readBackup() {
    var src = $('zu-rs-src').value;
    $('zu-rs-info').innerHTML = '<div class="small text-muted">Reading the backup file…</div>';
    api('POST', '/dbops/restore/read', { ref: S.ref, source: src }).then(function (i) {
      var newName = i.databaseName && i.databaseName.toLowerCase() !== S.db.toLowerCase() ? i.databaseName : S.db + '_restored';
      $('zu-rs-info').innerHTML = '<dl class="zu-kv mb-2"><dt>Backup of</dt><dd><b>' + esc(i.databaseName) + '</b>' + (i.serverName ? ' on ' + esc(i.serverName) : '') + '</dd>' +
        '<dt>Taken</dt><dd>' + esc(i.finished ? PF.time(i.finished) : '?') + '</dd><dt>Size</dt><dd>' + size(i.compressedSize || i.backupSize) + ' backup · ' + size(i.dataSize) + ' once restored</dd>' +
        '<dt>Files</dt><dd class="small">' + esc(i.files.map(function (f) { return f.logicalName + ' (' + (f.type === 'L' ? 'log' : 'data') + ', ' + size(f.sizeBytes) + ')'; }).join(', ')) + '</dd>' +
        '<dt>Estimated time</dt><dd>' + (i.estimateMs != null ? '<b>' + esc(dur(i.estimateMs)) + '</b> <span class="text-muted">(' + esc(i.estimateBasis) + ')</span>' : '<span class="text-muted">' + esc(i.estimateBasis) + '</span>') + '</dd></dl>' +
        (i.managedInstance ? '' : '<div class="form-check"><input class="form-check-input" type="radio" name="zu-rs-mode" id="zu-rs-replace" value="replace"><label class="form-check-label small" for="zu-rs-replace">Replace <b>' + esc(S.db) + '</b> (other connections to it are closed; its current data is overwritten)</label></div>') +
        '<div class="form-check d-flex flex-wrap align-items-center gap-2"><input class="form-check-input" type="radio" name="zu-rs-mode" id="zu-rs-new" value="new" checked><label class="form-check-label small" for="zu-rs-new">Restore as a new database</label><input id="zu-rs-name" class="form-control form-control-sm" style="max-width:260px" value="' + esc(newName) + '" aria-label="New database name"></div>' +
        '<label class="form-label small mb-0 mt-2" for="zu-rs-confirm">Type the database name to confirm</label><div class="d-flex flex-wrap gap-2"><input id="zu-rs-confirm" class="form-control form-control-sm" style="max-width:260px" autocomplete="off">' +
        '<button type="button" class="btn btn-sm btn-danger" id="zu-rs-go">Restore</button></div><div id="zu-rs-msg" class="small mt-1"></div>';
      $('zu-rs-go').onclick = function () {
        var replace = $('zu-rs-replace') && $('zu-rs-replace').checked, target = replace ? S.db : $('zu-rs-name').value.trim();
        if (replace && !confirm('Replace ' + S.db + ' with this backup? Its current data will be overwritten.')) return;
        var btn = this; btn.disabled = true; $('zu-rs-msg').textContent = 'Starting…';
        api('POST', '/dbops/restore', { ref: S.ref, source: src, target: target, replace: !!replace, typedName: $('zu-rs-confirm').value })
          .then(function () { $('zu-rs-info').innerHTML = '<div class="small text-success">Restore started. Progress is shown below.</div>'; $('zu-rs-src').value = ''; loadBr(); })
          .catch(function (e) { $('zu-rs-msg').innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>'; btn.disabled = false; });
      };
    }).catch(function (e) { $('zu-rs-info').innerHTML = box('danger', esc(e.message)); });
  }

  // ================================================================ script library
  function loadLib() {
    if (!$('zu-lib')) return;
    api('GET', '/scripts').then(function (items) {
      S.lib = items; S.orderDirty = false; renderLib();
      if (!items.length && CAN_MANAGE) $('zu-lib-box').open = true;   // first visit: the one-time setup is the next thing to do
    }).catch(function (e) { $('zu-lib').innerHTML = box('danger', esc(e.message)); });
  }
  function renderLib() {
    if (!S.lib.length) { $('zu-lib').innerHTML = '<div class="text-muted small">' + (CAN_MANAGE ? 'No scripts yet. Upload the upgrade .sql files once; they are saved and every project uses them.' : 'No scripts yet. An administrator uploads them once.') + '</div>'; return; }
    $('zu-lib').innerHTML = '<div class="d-flex flex-wrap gap-2 align-items-center mb-1"><span class="small text-muted">' + S.lib.length + ' script(s) saved in the library.' + (CAN_MANAGE ? ' Drag a row to change the order.' : '') + '</span>' +
      '<span class="ms-auto d-flex gap-2"><a class="btn btn-sm btn-outline-secondary no-busy" id="zu-lib-zip" href="/api/znode-upgrade/scripts/download.zip" title="Every script, numbered in step order, with a README, to share with someone">⬇ Download all (.zip)</a>' +
      '<button type="button" class="btn btn-sm btn-outline-secondary no-busy" id="zu-lib-zip-sel" disabled title="Tick scripts in the Share column first">⬇ Download selected (<span id="zu-lib-sel-n">0</span>)</button></span></div>' +
      '<table class="table table-sm align-middle zu-tbl zu-lib-tbl" data-no-sort><thead><tr><th><input type="checkbox" class="form-check-input" id="zu-share-all" aria-label="Select every script to download"> Share</th><th>Step</th><th>File</th><th>From → To</th><th>Check</th><th>Enabled</th><th></th></tr></thead><tbody>' +
      S.lib.map(function (s, i) {
        var v = s.validation === 'Ok' ? badge('success', 'OK') : s.validation === 'Warning' ? badge('warning', 'Warning') : badge('danger', 'Blocked');
        var move = CAN_MANAGE ? ' <button type="button" class="btn btn-sm btn-link p-0 zu-up" data-i="' + i + '" aria-label="Move ' + esc(s.fileName) + ' up"' + (i ? '' : ' disabled') + '>▲</button><button type="button" class="btn btn-sm btn-link p-0 zu-down" data-i="' + i + '" aria-label="Move ' + esc(s.fileName) + ' down"' + (i < S.lib.length - 1 ? '' : ' disabled') + '>▼</button>' : '';
        return '<tr data-i="' + i + '" class="' + (s.enabled ? '' : 'zu-off') + (CAN_MANAGE ? ' zu-drag' : '') + '"' + (CAN_MANAGE ? ' draggable="true" title="Drag to change the order"' : '') + '><td><input type="checkbox" class="form-check-input zu-share" data-id="' + s.id + '" aria-label="Select ' + esc(s.fileName) + ' to download"></td><td class="text-nowrap">' + (CAN_MANAGE ? '<span class="zu-grip" aria-hidden="true">⠿</span>' : '') + 'Step ' + (i + 1) + move + '</td>' +
          '<td>' + esc(s.fileName) + (s.notes ? '<div class="small text-muted">' + esc(s.notes) + '</div>' : '') + '</td>' +
          '<td class="small">' + esc(s.fromVersion || '?') + ' → ' + esc(s.toVersion || '?') + (s.versionsManual ? ' <span class="text-muted">(set by hand)</span>' : s.fromVersion || s.toVersion ? ' <span class="text-muted">(detected)</span>' : '') + '</td>' +
          '<td>' + v + '</td>' +
          '<td>' + (CAN_MANAGE ? '<input type="checkbox" class="form-check-input zu-en" data-id="' + s.id + '" aria-label="Enabled"' + (s.enabled ? ' checked' : '') + '>' : (s.enabled ? 'Yes' : 'No')) + '</td>' +
          '<td class="text-nowrap"><button type="button" class="btn btn-sm btn-outline-secondary zu-edit" data-id="' + s.id + '">' + (CAN_MANAGE ? 'View/Edit' : 'View') + '</button>' +
          ' <a class="btn btn-sm btn-outline-secondary no-busy" href="/api/znode-upgrade/scripts/' + s.id + '/download" title="Download ' + esc(s.fileName) + '" aria-label="Download ' + esc(s.fileName) + '">⬇</a>' +
          (CAN_MANAGE ? ' <button type="button" class="btn btn-sm btn-outline-danger zu-del" data-id="' + s.id + '" aria-label="Remove">✕</button>' : '') + '</td></tr>';
      }).join('') + '</tbody></table>';
    var el = $('zu-lib');
    var picks = function () { return Array.prototype.slice.call(el.querySelectorAll('.zu-share:checked')).map(function (b) { return b.getAttribute('data-id'); }); };
    var syncPicks = function () { var n = picks().length; $('zu-lib-sel-n').textContent = n; $('zu-lib-zip-sel').disabled = !n; $('zu-share-all').checked = n === S.lib.length; $('zu-share-all').indeterminate = n > 0 && n < S.lib.length; };
    el.querySelectorAll('.zu-share').forEach(function (b) { b.onchange = syncPicks; b.addEventListener('mousedown', function (e) { e.stopPropagation(); }); });
    $('zu-share-all').onchange = function () { var on = this.checked; el.querySelectorAll('.zu-share').forEach(function (b) { b.checked = on; }); syncPicks(); };
    $('zu-lib-zip-sel').onclick = function () { var ids = picks(); if (ids.length) location.href = '/api/znode-upgrade/scripts/download.zip?ids=' + ids.join(','); };
    el.querySelectorAll('.zu-up,.zu-down').forEach(function (b) { b.onclick = function () { var i = +b.getAttribute('data-i'); moveLib(i, b.classList.contains('zu-up') ? i - 1 : i + 1); }; });
    el.querySelectorAll('.zu-en').forEach(function (b) { b.onchange = function () { api('PUT', '/scripts/' + b.getAttribute('data-id'), { enabled: b.checked }).then(function () { loadLib(); refreshCheck(true); }).catch(function (e) { alert(e.message); }); }; });
    el.querySelectorAll('.zu-edit').forEach(function (b) { b.onclick = function () { openFile({ scriptId: +b.getAttribute('data-id') }); }; });
    el.querySelectorAll('.zu-del').forEach(function (b) { b.onclick = function () { if (!confirm('Remove this script from the library? Its revisions stay in the history of runs that used them.')) return; api('DELETE', '/scripts/' + b.getAttribute('data-id')).then(function () { loadLib(); refreshCheck(true); }).catch(function (e) { alert(e.message); }); }; });
    if (CAN_MANAGE) dragRows(el, moveLib);
  }

  // drag a row onto another: it lands above or below it depending on which half the pointer is over; saved at once
  function dragRows(el, onMove) {
    var from = null;
    var clear = function () { el.querySelectorAll('.zu-drop-before,.zu-drop-after').forEach(function (r) { r.classList.remove('zu-drop-before', 'zu-drop-after'); }); };
    el.querySelectorAll('tr.zu-drag').forEach(function (row) {
      row.addEventListener('dragstart', function (e) { from = +row.getAttribute('data-i'); row.classList.add('zu-dragging'); e.dataTransfer.effectAllowed = 'move'; try { e.dataTransfer.setData('text/plain', String(from)); } catch (x) { } });
      row.addEventListener('dragend', function () { row.classList.remove('zu-dragging'); clear(); from = null; });
      row.addEventListener('dragover', function (e) {
        if (from === null) return;
        e.preventDefault(); e.dataTransfer.dropEffect = 'move';
        var r = row.getBoundingClientRect(), after = e.clientY > r.top + r.height / 2;
        clear(); row.classList.add(after ? 'zu-drop-after' : 'zu-drop-before');
      });
      row.addEventListener('drop', function (e) {
        e.preventDefault();
        if (from === null) return;
        var r = row.getBoundingClientRect(), to = +row.getAttribute('data-i') + (e.clientY > r.top + r.height / 2 ? 1 : 0);
        if (to > from) to--;
        var f = from; from = null; clear();
        onMove(f, to);
      });
    });
  }

  function moveLib(i, j) {
    if (i === j || j < 0 || j >= S.lib.length) return;
    var item = S.lib.splice(i, 1)[0]; S.lib.splice(j, 0, item);
    renderLib();
    saveOrder(S.lib.map(function (s) { return s.id; }));
  }
  // the order is shared and kept in the database: every move is saved at once and both lists are refreshed from the server
  function saveOrder(ids) {
    var msg = function (h) { ['zu-order-msg', 'zu-review-order-msg'].forEach(function (id) { if ($(id)) $(id).innerHTML = h; }); };
    msg('Saving order…');
    return api('POST', '/scripts/order', { ids: ids })
      .then(function () { msg('<span class="text-success">Order saved.</span>'); loadLib(); refreshCheck(true); })
      .catch(function (e) { msg('<span class="text-danger">Order not saved: ' + esc(e.message) + '</span>'); loadLib(); refreshCheck(true); });
  }
  function moveReview(i, j) {
    var rows = S.check.scripts.slice();
    if (i === j || j < 0 || j >= rows.length) return;
    var item = rows.splice(i, 1)[0]; rows.splice(j, 0, item);
    S.check.scripts = rows; renderReview();
    saveOrder(rows.map(function (s) { return s.id; }));
  }
  $('zu-arrange') && ($('zu-arrange').onclick = function () {
    if (!confirm('Arrange every library script by the version it records (9.0.4, 9.0.5.1, 9.1.0, … numbers compared as numbers)? Scripts without a detected version go to the end. You can still drag to adjust afterwards.')) return;
    $('zu-order-msg').textContent = 'Arranging…';
    api('POST', '/scripts/arrange').then(function () { $('zu-order-msg').innerHTML = '<span class="text-success">Arranged by version and saved.</span>'; loadLib(); refreshCheck(true); })
      .catch(function (e) { $('zu-order-msg').innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>'; });
  });

  // One request per file: any number of files, each within the server's per-file limit; a failure affects only that file.
  function naturalCmp(a, b) { return a.localeCompare(b, undefined, { numeric: true, sensitivity: 'base' }); }
  function readBase64(f) { return new Promise(function (res, rej) { var r = new FileReader(); r.onload = function () { res(String(r.result).split(',')[1] || ''); }; r.onerror = function () { rej(new Error('The file could not be read.')); }; r.readAsDataURL(f); }); }

  // asks once for all files whose name is already in the library: replace them, keep the saved ones, or cancel
  function askReplace(names) {
    return new Promise(function (resolve) {
      if (!names.length) { resolve('none'); return; }
      $('zu-replace-body').innerHTML = '<p class="small mb-2">' + names.length + ' of the selected files already exist in the library:</p>' + list(names) +
        '<p class="small mt-2 mb-0"><b>Replace</b> overwrites the saved file with the new one (it keeps its place in the order). The old text is not kept in the library; it stays only in the history of upgrade runs that already used it.</p>';
      var done = false, m = modal('zu-replace');
      var pick = function (v) { if (done) return; done = true; m.hide(); resolve(v); };
      $('zu-replace-yes').onclick = function () { pick('replace'); };
      $('zu-replace-skip').onclick = function () { pick('skip'); };
      $('zu-replace').addEventListener('hidden.bs.modal', function () { pick('cancel'); }, { once: true });
      m.show();
    });
  }

  $('zu-upload') && ($('zu-upload').onclick = function () {
    var btn = this, files = Array.prototype.slice.call($('zu-files').files || []).sort(function (a, b) { return naturalCmp(a.name, b.name); });
    if (!files.length) { $('zu-upload-msg').innerHTML = '<span class="text-danger">Choose one or more .sql files.</span>'; return; }
    var saved = {}; S.lib.forEach(function (s) { saved[s.fileName.toLowerCase()] = true; });
    var existing = files.filter(function (f) { return saved[f.name.toLowerCase()]; }).map(function (f) { return f.name; });
    askReplace(existing).then(function (choice) {
      if (choice === 'cancel') { $('zu-upload-msg').textContent = 'Upload cancelled.'; return; }
      var replace = choice === 'replace';
      var todo = choice === 'skip' ? files.filter(function (f) { return !saved[f.name.toLowerCase()]; }) : files;
      var added = [], skipped = choice === 'skip' ? existing.map(function (n) { return { name: n, reason: 'already in the library, kept' }; }) : [], i = 0;
      btn.disabled = true;
      var next = function () {
        if (i >= todo.length) {
          btn.disabled = false; $('zu-files').value = '';
          var rep = added.filter(function (a) { return a.replaced; }).length;
          $('zu-upload-msg').innerHTML = '<span class="text-success">' + (added.length - rep) + ' file(s) added' + (rep ? ', ' + rep + ' replaced' : '') + ' and saved for future upgrades.</span>' +
            (added.length ? list(added.map(function (a) { return a.name + (a.note ? ' — ' + a.note : '') + (a.validation !== 'Ok' ? ' (' + a.validation + ')' : ''); })) : '') +
            (skipped.length ? '<div class="text-muted">Not uploaded (' + skipped.length + '):</div>' + list(skipped.map(function (s) { return s.name + ': ' + s.reason; })) : '');
          loadLib(); refreshCheck(true); return;
        }
        var f = todo[i++];
        $('zu-upload-msg').textContent = 'Uploading ' + i + ' of ' + todo.length + ' — ' + f.name + '…';
        readBase64(f).then(function (b64) { return api('POST', '/scripts/upload', [{ name: f.name, base64: b64, replace: replace }]); })
          .then(function (r) { added = added.concat(r.added); skipped = skipped.concat(r.skipped); })
          .catch(function (e) { skipped.push({ name: f.name, reason: e.message }); })
          .then(next);
      };
      next();
    });
  });

  // ================================================================ history page
  if (mode === 'history') {
    var all = [], shown = [];
    var draw = function () {
      var t = ($('zu-h-q').value || '').toLowerCase(), days = +$('zu-h-age').value || 0, st = $('zu-h-st').value;
      var rows = shown = all.filter(function (r) {
        if (t && (r.databaseName + ' ' + r.instanceName + ' ' + (r.createdBy || '')).toLowerCase().indexOf(t) < 0) return false;
        if (days && elapsedMs(r.createdUtc) < days * 86400000) return false;
        if (st === 'open') return r.holdsLock;
        if (st === 'ok') return !r.holdsLock && /^Completed/.test(r.status);
        if (st === 'stopped') return !r.holdsLock && !/^Completed/.test(r.status);
        return true;
      });
      $('zu-history').innerHTML = !rows.length ? '<div class="text-muted small">' + (all.length ? 'No run matches these filters.' : 'No upgrade runs yet.') + '</div>' :
        '<table class="table table-sm align-middle zu-tbl"><thead><tr><th>Run</th><th>Database</th><th>Status</th><th>Previous → current version</th><th>Steps</th><th>Execution time</th><th>Started</th>' + (CAN_MANAGE ? '<th></th>' : '') + '</tr></thead><tbody>' +
        rows.map(function (r) {
          // a run that still holds its database (queued, running, waiting for a decision) cannot be deleted
          var del = !CAN_MANAGE ? '' : '<td class="text-end">' + (r.holdsLock ? '<span class="small text-muted" title="Still open: stop or finish it first">open</span>'
            : '<button type="button" class="btn btn-sm btn-outline-danger zu-h-del" data-id="' + r.id + '" title="Delete run #' + r.id + ' and its logs" aria-label="Delete run #' + r.id + '">🗑️</button>') + '</td>';
          return '<tr><td><a href="#" data-run="' + r.id + '">#' + r.id + '</a></td><td>' + esc(r.instanceName) + ' / <b>' + esc(r.databaseName) + '</b></td><td>' + runBadge(r.status) + '</td><td class="small">' + esc(r.startVersion || '') + ' → ' + esc(r.finalVersion || (r.finalError ? 'unavailable' : '')) + '</td>' +
            '<td>' + r.completedSteps + '/' + r.totalSteps + '</td><td class="small text-nowrap" data-sort="' + (r.execMs || 0) + '">' + (r.execMs ? exact(r.execMs) : '<span class="text-muted">—</span>') + (r.waitingMs >= 60000 ? '<div class="text-muted">' + exact(r.elapsedMs) + ' elapsed</div>' : '') + '</td><td class="small">' + esc(r.createdBy || '') + ' · ' + esc(PF.time(r.createdUtc)) + '</td>' + del + '</tr>';
        }).join('') + '</tbody></table>';
      $('zu-history').querySelectorAll('a[data-run]').forEach(function (a) { a.onclick = function (ev) { ev.preventDefault(); $('zu-run-card').classList.remove('d-none'); loadRun(+a.getAttribute('data-run')); }; });
      $('zu-history').querySelectorAll('.zu-h-del').forEach(function (b) { b.onclick = function () { var id = +b.getAttribute('data-id'); clear([id], 'Delete run #' + id + ' with its steps, logs and failure records?\n\nThis cannot be undone.'); }; });
      if ($('zu-h-clear')) $('zu-h-clear').disabled = !rows.some(function (r) { return !r.holdsLock; });
    };
    var load = function () { return api('GET', '/runs').then(function (r) { all = r; draw(); }).catch(function (e) { $('zu-history').innerHTML = box('danger', esc(e.message)); }); };
    var clear = function (ids, question) {
      if (!ids.length || !confirm(question)) return;
      api('POST', '/history/clear', { runIds: ids }).then(function (r) {
        if (S.runId && ids.indexOf(S.runId) >= 0) { $('zu-run-card').classList.add('d-none'); S.runId = null; }
        $('zu-h-msg').innerHTML = '<span class="text-success">Deleted ' + r.deleted + ' run' + (r.deleted === 1 ? '' : 's') + (r.kept ? '. Kept ' + r.kept + ' that ' + (r.kept === 1 ? 'is' : 'are') + ' still open.' : '.') + '</span>';
        load();
      }).catch(function (e) { $('zu-h-msg').innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>'; });
    };
    if ($('zu-h-clear')) $('zu-h-clear').onclick = function () {
      var done = shown.filter(function (r) { return !r.holdsLock; }), open = shown.length - done.length, q = ($('zu-h-q').value || '').trim(), days = +$('zu-h-age').value || 0;
      clear(done.map(function (r) { return r.id; }), 'Delete ' + done.length + ' finished upgrade run' + (done.length === 1 ? '' : 's') + (q ? ' matching "' + q + '"' : '') + (days ? ' started more than ' + days + ' days ago' : '') + ' with their steps, logs and failure records?' +
        (open ? '\n\n' + open + ' open run' + (open === 1 ? ' is' : 's are') + ' kept (still running or waiting for a decision).' : '') + '\n\nThis cannot be undone. The database itself is not changed.');
    };
    load();
    $('zu-h-q').oninput = draw; $('zu-h-age').onchange = draw; $('zu-h-st').onchange = draw;
  }
})();
