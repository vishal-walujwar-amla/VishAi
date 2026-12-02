/* Storage jobs: scheduled inventory scans and cleanups (dry run until approved), approval by an administrator, run now, pause/resume,
   run history and the run detail (live counts, per-file decisions and results, CSV report, delete-the-preview for administrators). */
(function () {
  var A = window.AZS; if (!A || A.root.dataset.mode !== 'jobs') return;
  var esc = A.esc, size = A.size, root = A.root, CAN = A.CAN;
  var S = { jobs: [], accounts: [], runId: Number(new URLSearchParams(location.search).get('run')) || null, itemsFilter: '', skip: 0, timer: null };

  function shell() {
    root.innerHTML = '<div id="jb-run"></div><div class="d-flex flex-wrap gap-2 mb-2"><h5 class="mb-0 me-auto">Jobs</h5>' + (CAN.manage ? '<button type="button" class="btn btn-sm btn-primary" id="jb-new">➕ New job</button>' : '') + '</div>' +
      '<div id="jb-list" class="mb-3"></div><div class="azs-card"><h5>Run history</h5><div id="jb-runs"></div></div>';
    var n = document.getElementById('jb-new'); if (n) n.onclick = function () { editor(null); };
  }

  function load() {
    return Promise.all([A.api('GET', '/jobs'), A.api('GET', '/runs?take=40'), S.accounts.length ? null : A.api('GET', '/accounts')]).then(function (x) {
      S.jobs = x[0]; if (x[2]) S.accounts = x[2];
      drawJobs(); drawRuns(x[1]);
    }).catch(A.fail);
  }

  function drawJobs() {
    var el = document.getElementById('jb-list');
    if (!S.jobs.length) { el.innerHTML = '<div class="azs-card text-muted small">No storage job yet. ' + (CAN.manage ? 'Create one: an inventory scan every night keeps the overview current; a cleanup removes old backups by your retention policies.' : '') + '</div>'; return; }
    el.innerHTML = '<div class="azs-grid2">' + S.jobs.map(function (j) {
      var del = j.kind === 'Cleanup' && j.mode === 'Delete';
      var state = !j.enabled ? '<span class="badge text-bg-dark">⏸ Paused</span>' : del && !j.approved ? '<span class="badge text-bg-warning">⏳ Waiting for approval</span>' : del ? '<span class="badge text-bg-danger">🗑 Deletes (approved)</span>' : j.kind === 'Inventory' ? '<span class="badge text-bg-info">🔎 Inventory</span>' : '<span class="badge text-bg-success">🧪 Dry run</span>';
      var c = j.criteria || {};
      return '<div class="azs-card"><div class="d-flex gap-2 align-items-start"><div class="me-auto"><h6 class="mb-0">' + esc(j.name) + '</h6><div class="small text-muted">' + esc(j.account + (j.container ? ' / ' + j.container + (j.prefix ? '/' + j.prefix : '') : ' (whole account)')) + '</div></div>' + state + '</div>' +
        (j.description ? '<div class="small mt-1">' + esc(j.description) + '</div>' : '') +
        (j.kind === 'Cleanup' ? '<div class="small mt-1">Selects: ' + esc([c.backupsOnly ? 'backup files' : 'all files', c.extensions ? '.' + c.extensions : null, c.namePattern, c.olderThanDays ? 'older than ' + c.olderThanDays + ' days' : null, c.usePolicies ? 'that the retention policies let go' : null].filter(Boolean).join(', ')) +
          (del ? '<div class="azs-note">At most ' + A.num(j.maxDeletes) + ' deletions per run' + (j.graceHours ? ', grace ' + j.graceHours + ' h' : '') + '.</div>' : '') + '</div>' : '') +
        '<div class="small mt-1">🕒 ' + esc(j.schedule) + (j.cron ? ' (' + esc(j.timeZoneId) + ')' : '') + (j.next ? ' · next ' + esc(A.when(j.next)) : '') + '</div>' +
        (j.lastRun ? '<div class="small mt-1">Last run <a href="?run=' + j.lastRun.id + '">#' + j.lastRun.id + '</a> ' + A.status(j.lastRun.status) + ' ' + esc(A.ago(j.lastRun.createdUtc)) + (j.lastRun.deleted ? ' · ' + A.num(j.lastRun.deleted) + ' deleted (' + size(j.lastRun.bytesReclaimed) + ')' : j.kind === 'Cleanup' ? ' · ' + A.num(j.lastRun.eligible) + ' eligible' : '') + '</div>' : '') +
        (del && !j.approved && j.wasApproved ? '<div class="small text-warning-emphasis mt-1">Changed after ' + esc(j.approvedBy) + ' approved it ' + esc(A.ago(j.approvedUtc)) + ': needs a new approval.</div>' : del && j.approved ? '<div class="azs-note">Approved by ' + esc(j.approvedBy) + ' ' + esc(A.ago(j.approvedUtc)) + '</div>' : '') +
        '<div class="d-flex flex-wrap gap-1 mt-2">' + (CAN.manage ? '<button type="button" class="btn btn-sm btn-outline-primary" data-run="' + j.id + '"' + (del && !j.approved ? ' disabled' : '') + '>▶ Run now</button><button type="button" class="btn btn-sm btn-outline-secondary" data-edit="' + j.id + '">Edit</button>' +
          '<button type="button" class="btn btn-sm btn-outline-secondary" data-pause="' + j.id + '">' + (j.enabled ? '⏸ Pause' : '▶ Resume') + '</button>' : '') +
        (CAN.admin && del && !j.approved ? '<button type="button" class="btn btn-sm btn-warning" data-approve="' + j.id + '">✔ Review & approve</button>' : '') +
        '<a class="btn btn-sm btn-outline-secondary" href="#" data-hist="' + j.id + '">History</a>' + (CAN.manage ? '<button type="button" class="btn btn-sm btn-outline-danger ms-auto" data-rm="' + j.id + '">Remove</button>' : '') + '</div></div>';
    }).join('') + '</div>';
    function job(id) { return S.jobs.filter(function (j) { return j.id === Number(id); })[0]; }
    el.querySelectorAll('[data-run]').forEach(function (b) { b.onclick = function () { b.disabled = true; A.api('POST', '/jobs/' + b.dataset.run + '/run').then(function (r) { openRun(r.id); load(); }).catch(A.fail).then(function () { b.disabled = false; }); }; });
    el.querySelectorAll('[data-edit]').forEach(function (b) { b.onclick = function () { editor(job(b.dataset.edit)); }; });
    el.querySelectorAll('[data-pause]').forEach(function (b) { b.onclick = function () { var j = job(b.dataset.pause); A.api('POST', '/jobs/' + j.id + '/enabled', { enabled: !j.enabled }).then(load).catch(A.fail); }; });
    el.querySelectorAll('[data-approve]').forEach(function (b) { b.onclick = function () { approve(job(b.dataset.approve)); }; });
    el.querySelectorAll('[data-hist]').forEach(function (b) { b.onclick = function (e) { e.preventDefault(); A.api('GET', '/runs?take=50&job=' + b.dataset.hist).then(drawRuns).catch(A.fail); document.getElementById('jb-runs').scrollIntoView({ behavior: 'smooth' }); }; });
    el.querySelectorAll('[data-rm]').forEach(function (b) { b.onclick = function () { var j = job(b.dataset.rm); if (confirm('Remove the job "' + j.name + '"? Its run history stays.')) A.api('POST', '/jobs/' + j.id + '/remove').then(load).catch(A.fail); }; });
  }

  function drawRuns(l) {
    var el = document.getElementById('jb-runs');
    el.innerHTML = !l.length ? '<div class="text-muted small">No runs yet.</div>' : '<div class="table-responsive"><table class="table table-sm azs-table mb-0"><thead><tr><th>Run</th><th>What</th><th>Status</th><th class="text-end">Scanned</th><th class="text-end">Eligible</th><th class="text-end">Deleted</th><th>Started</th><th class="azs-adv">By</th></tr></thead><tbody>' + l.map(function (r) {
      return '<tr><td><a href="?run=' + r.id + '" data-open="' + r.id + '">#' + r.id + '</a></td><td>' + esc(label(r)) + '</td><td>' + A.status(r.status) + (r.error ? '<div class="azs-note text-danger">' + esc(r.error) + '</div>' : '') + '</td><td class="text-end">' + A.num(r.scanned) + '</td>' +
        '<td class="text-end">' + (r.kind === 'Inventory' ? '–' : A.num(r.eligible)) + '</td><td class="text-end">' + A.num(r.deleted) + (r.bytesReclaimed ? '<div class="azs-note">' + size(r.bytesReclaimed) + '</div>' : '') + '</td><td class="text-nowrap small">' + esc(A.ago(r.createdUtc)) + '</td><td class="azs-adv small">' + esc(r.trigger === 'Schedule' ? 'schedule' : r.createdBy) + '</td></tr>';
    }).join('') + '</tbody></table></div>';
    el.querySelectorAll('[data-open]').forEach(function (a) { a.onclick = function (e) { e.preventDefault(); openRun(Number(a.dataset.open)); }; });
  }
  function label(r) {
    var w = { Inventory: '🔎 Inventory scan', Preview: '🧪 Dry run', Cleanup: r.mode === 'Delete' ? '🧹 Cleanup (deleting)' : '🧹 Cleanup (dry run)', Execute: '🗑 Delete files of dry run #' + r.sourceRunId }[r.kind] || r.kind;
    return w + ' · ' + (r.accountName || '') + (r.container ? ' / ' + r.container + (r.prefix ? '/' + r.prefix : '') : '');
  }

  // ---------------------------------------------------------------- run detail
  function openRun(id) { S.runId = id; S.skip = 0; S.itemsFilter = ''; history.replaceState(null, '', '?run=' + id); run(); window.scrollTo({ top: 0, behavior: 'smooth' }); }
  function run() {
    clearTimeout(S.timer);
    var el = document.getElementById('jb-run'); if (!S.runId) { el.innerHTML = ''; return; }
    A.api('GET', '/runs/' + S.runId).then(function (d) {
      var r = d.run, sum = d.summary || {};
      S.runActive = !!r.active;   // while it runs, the newest files come first; the page the person is on is kept across the refresh
      var canExec = CAN.del && (r.kind === 'Preview' || (r.kind === 'Cleanup' && r.mode === 'DryRun')) && r.status === 'Succeeded' && !r.truncated && r.eligible > 0 && !d.executedBy;
      var k = function (v, l, cls) { return '<div class="azs-kpi ' + (cls || '') + '"><div class="v">' + v + '</div><div class="l">' + esc(l) + '</div></div>'; };
      var kp = k(A.num(r.scanned), 'files scanned (' + size(r.bytesScanned) + ')') + (r.kind === 'Inventory' ? '' : k(A.num(r.matched), 'matched the selection') + k(A.num(r.eligible), (r.mode === 'Delete' ? 'eligible' : 'would be deleted') + ' (' + size(r.bytesEligible) + ')', r.eligible ? 'warn' : '') + k(A.num(r.protected), 'protected')) +
        (r.mode === 'Delete' ? k(A.num(r.deleted), 'deleted (' + size(r.bytesReclaimed) + ')') + k(A.num(r.skipped), 'skipped') + k(A.num(r.failed), 'failed', r.failed ? 'bad' : '') : '');
      el.innerHTML = '<div class="azs-card mb-3 border-primary"><div class="d-flex flex-wrap gap-2 align-items-start"><div class="me-auto"><h5 class="mb-0">Run #' + r.id + ': ' + esc(label(r)) + '</h5><div class="small text-muted">' + esc((r.trigger === 'Schedule' ? 'by the schedule' : 'by ' + r.createdBy) + ' · ' + A.when(r.createdUtc)) +
        (r.finishedUtc ? ' · finished ' + esc(A.when(r.finishedUtc)) : '') + '</div></div>' + A.status(r.status) + '<button type="button" class="btn-close" id="rn-x" aria-label="Close run"></button></div>' +
        (r.mode === 'DryRun' && r.kind !== 'Inventory' ? '<div class="alert alert-info small py-1 my-2">Dry run: nothing was deleted.</div>' : '') +
        (r.error ? '<div class="alert alert-' + (r.status === 'Succeeded' ? 'info' : 'danger') + ' small py-1 my-2">' + esc(r.error) + '</div>' : '') + (r.truncated ? '<div class="alert alert-warning small py-1 my-2">The scan stopped at the configured limit; the result is partial and cannot be used for deleting.</div>' : '') +
        ((sum.conflicts || []).length ? '<details class="small my-2"><summary>' + sum.conflicts.length + ' policy conflict(s), kept</summary><ul>' + sum.conflicts.slice(0, 30).map(function (c) { return '<li>' + esc(c) + '</li>'; }).join('') + '</ul></details>' : '') +
        (r.kind !== 'Inventory' && sum.softDelete === false ? '<div class="small text-warning-emphasis my-1">▲ Blob soft delete is off on this account: deletions are permanent.</div>' : '') +
        '<div class="azs-kpis my-2">' + kp + '</div>' +
        (r.active ? '<div class="progress azs-progress mb-2" role="progressbar" aria-label="Working"><div class="progress-bar progress-bar-striped progress-bar-animated" style="width:100%"></div></div>' : '') +
        '<div class="d-flex flex-wrap gap-2">' + (r.active && CAN.preview ? '<button type="button" class="btn btn-sm btn-outline-danger" id="rn-stop">■ Stop</button>' : '') +
        (r.kind !== 'Inventory' && !r.active ? '<a class="btn btn-sm btn-outline-secondary" href="' + A.API + '/runs/' + r.id + '/report.csv">⬇ Report (CSV)</a>' : '') +
        (r.kind === 'Inventory' && r.status === 'Succeeded' ? '<a class="btn btn-sm btn-outline-primary" href="/Storage">Open the overview</a>' : '') +
        (canExec ? '<button type="button" class="btn btn-sm btn-danger" id="rn-exec">🗑 Delete these ' + A.num(r.eligible) + ' files…</button>' : '') +
        (d.executedBy ? '<a class="btn btn-sm btn-outline-secondary" href="?run=' + d.executedBy + '">Deleted by run #' + d.executedBy + '</a>' : '') + '</div>' +
        (r.kind === 'Inventory' ? '' : '<div class="d-flex flex-wrap gap-2 align-items-center mt-3"><h6 class="mb-0 me-auto">Files</h6><select id="rn-f" class="form-select form-select-sm w-auto" aria-label="Show"><option value="">All stored</option><option value="Delete">Delete / eligible</option><option value="Keep">Kept</option><option value="Protected">Protected</option><option value="Marked">In grace period</option><option value="Deleted">Deleted</option><option value="Skipped">Skipped</option><option value="Failed">Failed</option></select></div><div id="rn-items" class="mt-1"></div>') + '</div>';
      document.getElementById('rn-x').onclick = function () { S.runId = null; history.replaceState(null, '', location.pathname); run(); };
      var st = document.getElementById('rn-stop'); if (st) st.onclick = function () { A.api('POST', '/runs/' + r.id + '/stop').then(run).catch(A.fail); };
      var ex = document.getElementById('rn-exec'); if (ex) ex.onclick = function () { execute(r); };
      var f = document.getElementById('rn-f'); if (f) { f.value = S.itemsFilter; f.onchange = function () { S.itemsFilter = f.value; S.skip = 0; items(); }; items(); }
      if (r.active) S.timer = setTimeout(function () { run(); load(); }, 3000);
    }).catch(function (e) { el.innerHTML = '<div class="azs-card text-danger mb-3">' + esc(e.message) + '</div>'; });
  }
  function items() {
    var el = document.getElementById('rn-items'); if (!el) return;
    A.api('GET', '/runs/' + S.runId + '/items' + A.qs({ decision: S.itemsFilter, skip: S.skip, take: 200, newest: S.runActive ? 'true' : null })).then(function (d) {
      el.innerHTML = !d.items.length ? '<div class="text-muted small">Nothing here.</div>' : '<div class="table-responsive"><table class="table table-sm azs-table mb-1"><thead><tr><th>File</th><th>Type</th><th class="text-end">Size</th><th>Modified</th><th>Decision</th><th class="azs-adv">Why</th><th>Result</th></tr></thead><tbody>' + d.items.map(function (i) {
        return '<tr><td class="name">' + esc(i.blobName) + '</td><td class="small">' + A.cat(i.category) + '</td><td class="text-end text-nowrap">' + size(i.size) + '</td><td class="small text-nowrap">' + esc(A.when(i.lastModifiedUtc)) + '</td><td>' + A.decision(i.decision) + '</td><td class="small azs-adv">' + esc(i.reason) + '</td>' +
          '<td class="small">' + (i.result ? '<b class="' + (i.result === 'Deleted' ? 'text-success' : i.result === 'Failed' ? 'text-danger' : 'text-warning-emphasis') + '">' + esc(i.result) + '</b> ' + esc(i.resultNote || '') : '–') + '</td></tr>';
      }).join('') + '</tbody></table></div><div class="d-flex gap-2 align-items-center small">' + (S.skip > 0 ? '<button type="button" class="btn btn-sm btn-outline-secondary" id="rn-prev">‹ Previous</button>' : '') +
        '<span class="text-muted">' + (S.skip + 1) + '–' + (S.skip + d.items.length) + ' of ' + A.num(d.total) + '</span>' + (S.skip + d.items.length < d.total ? '<button type="button" class="btn btn-sm btn-outline-secondary" id="rn-next">Next ›</button>' : '') + '</div>';
      var p = document.getElementById('rn-prev'); if (p) p.onclick = function () { S.skip = Math.max(0, S.skip - 200); items(); };
      var n = document.getElementById('rn-next'); if (n) n.onclick = function () { S.skip += 200; items(); };
    }).catch(A.fail);
  }
  function execute(r) {
    var acc = S.accounts.filter(function (a) { return a.id === r.accountId; })[0] || {};
    A.dialog('Delete the files of dry run #' + r.id + '?', '<dl class="azs-kv"><dt>Account</dt><dd>' + esc(r.accountName) + '</dd><dt>Container</dt><dd>' + esc(r.container + (r.prefix ? '/' + r.prefix : '')) + '</dd>' +
      '<dt>Files</dt><dd><b>' + A.num(r.eligible) + '</b> (' + size(r.bytesEligible) + ')</dd><dt>Recovery</dt><dd>' + (acc.softDeleteEnabled ? 'Soft delete on: recoverable in Azure for ' + esc(acc.softDeleteDays) + ' days.' : acc.softDeleteEnabled === false ? '<b class="text-danger">Soft delete off: permanent.</b>' : 'Unknown soft-delete setting.') + '</dd>' +
      '<dt>Permission</dt><dd>Administrator</dd></dl><ul class="small mt-2"><li>Only the files this dry run listed as "Delete" are touched.</li><li>A file that changed since the dry run (different ETag) is skipped.</li><li>Leased, immutable and legal-hold files are skipped; Azure protections are never bypassed.</li><li>Every deletion is audited.</li></ul>' +
      '<label class="form-label small" for="ex-c">Type the container name <b>' + esc(r.container) + '</b> to confirm</label><input id="ex-c" class="form-control form-control-sm" autocomplete="off">',
      [{ label: 'Cancel' }, { label: 'Delete ' + A.num(r.eligible) + ' files', cls: 'btn-danger', onClick: function (close) { return A.api('POST', '/runs/' + r.id + '/execute', { confirm: A.val('ex-c') }).then(function (x) { close(); openRun(x.id); }); } }]);
  }

  // ---------------------------------------------------------------- job editor / approval
  function editor(j) {
    var c = (j && j.criteria) || { usePolicies: true, backupsOnly: true };
    var accs = S.accounts.filter(function (a) { return a.enabled || (j && a.id === j.accountId); });
    if (!accs.length) { A.msg('Connect a storage account first.', 'warning'); return; }
    var zone = (j && j.timeZoneId) || (Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC');
    var html = '<div class="row g-2"><div class="col-sm-8"><label class="form-label small" for="jb-name">Job name</label><input id="jb-name" class="form-control form-control-sm" value="' + esc(j ? j.name : '') + '"></div>' +
      '<div class="col-sm-4"><label class="form-label small" for="jb-kind">Kind</label><select id="jb-kind" class="form-select form-select-sm"><option value="Cleanup">🧹 Cleanup</option><option value="Inventory"' + (j && j.kind === 'Inventory' ? ' selected' : '') + '>🔎 Inventory scan</option></select></div>' +
      '<div class="col-12"><label class="form-label small" for="jb-desc">Description</label><input id="jb-desc" class="form-control form-control-sm" value="' + esc(j ? j.description || '' : '') + '"></div>' +
      '<div class="col-sm-6"><label class="form-label small" for="jb-acc">Storage account</label><select id="jb-acc" class="form-select form-select-sm">' + A.accountOptions(accs, j ? j.accountId : accs[0].id) + '</select></div>' +
      '<div class="col-sm-6" data-k="Cleanup"><label class="form-label small" for="jb-c">Container</label><input id="jb-c" class="form-control form-control-sm" value="' + esc(j ? j.container || '' : '') + '" list="jb-cl"><datalist id="jb-cl"></datalist></div>' +
      '<div class="col-12" data-k="Cleanup"><hr class="my-2">' + A.criteriaForm(c, j ? j.prefix : '') + '</div>' +
      '<div class="col-12" data-k="Cleanup"><div class="form-label small fw-semibold">Mode</div><div class="azs-choice"><label><input type="radio" name="jb-mode" value="DryRun"' + (!j || j.mode !== 'Delete' ? ' checked' : '') + '><b>🧪 Dry run</b><div class="azs-note">Reports what would be deleted. Safe default.</div></label>' +
      '<label><input type="radio" name="jb-mode" value="Delete"' + (j && j.mode === 'Delete' ? ' checked' : '') + '><b>🗑 Delete</b><div class="azs-note">Deletes, but only after an administrator approves this exact job.</div></label></div></div>' +
      '<div class="col-sm-6" data-k="Cleanup"><label class="form-label small" for="jb-max">Stop if more than N files would be deleted</label><input id="jb-max" type="number" min="1" max="100000" class="form-control form-control-sm" value="' + (j ? j.maxDeletes : 500) + '"></div>' +
      '<div class="col-sm-6" data-k="Cleanup"><label class="form-label small" for="jb-grace">Grace period (hours, 0 = none)</label><input id="jb-grace" type="number" min="0" max="2160" class="form-control form-control-sm" value="' + (j ? j.graceHours : 24) + '"><div class="azs-note">A file is deleted only once it has been eligible, unchanged, for this long.</div></div>' +
      '<div class="col-12"><hr class="my-2"><div class="form-label small fw-semibold">Schedule</div></div>' +
      '<div class="col-sm-6"><label class="form-label small" for="jb-cron">When (cron: minute hour day month weekday; empty = on demand)</label><input id="jb-cron" class="form-control form-control-sm font-monospace" value="' + esc(j ? j.cron || '' : '0 2 * * *') + '">' +
      '<div class="d-flex flex-wrap gap-1 mt-1">' + [['0 2 * * *', 'Daily 02:00'], ['0 3 * * 0', 'Sundays 03:00'], ['0 4 1 * *', 'Monthly, 1st'], ['', 'On demand']].map(function (p) { return '<button type="button" class="btn btn-sm btn-outline-secondary py-0" data-cron="' + p[0] + '">' + p[1] + '</button>'; }).join('') + '</div></div>' +
      '<div class="col-sm-6"><label class="form-label small" for="jb-tz">Time zone</label><input id="jb-tz" class="form-control form-control-sm" value="' + esc(zone) + '"></div>' +
      '<div class="col-sm-4"><label class="form-label small" for="jb-non">E-mail</label><select id="jb-non" class="form-select form-select-sm">' + [['failure', 'on failure'], ['always', 'after every run'], ['never', 'never']].map(function (o) { return '<option value="' + o[0] + '"' + (j && j.notifyOn === o[0] ? ' selected' : '') + '>' + o[1] + '</option>'; }).join('') + '</select></div>' +
      '<div class="col-sm-8"><label class="form-label small" for="jb-em">Recipients</label><input id="jb-em" class="form-control form-control-sm" value="' + esc(j ? j.notifyEmails || '' : '') + '" placeholder="dba@example.com; ops@example.com"></div>' +
      '<div class="col-12"><label class="form-check small"><input type="checkbox" class="form-check-input" id="jb-on"' + (!j || j.enabled ? ' checked' : '') + '> Enabled</label></div></div>' +
      (j && j.mode === 'Delete' && j.approved ? '<div class="alert alert-warning small py-1 mt-2">Changing the target, selection, mode, limits, schedule or recipients withdraws the approval.</div>' : '');
    var d = A.dialog(j ? 'Edit "' + j.name + '"' : 'New storage job', html, [{ label: 'Cancel' }, { label: 'Save job', cls: 'btn-primary', onClick: function (close) {
      var kind = A.val('jb-kind'), m = document.querySelector('input[name=jb-mode]:checked');
      return A.api('POST', j ? '/jobs/' + j.id : '/jobs', { name: A.val('jb-name'), description: A.val('jb-desc'), kind: kind, accountId: Number(A.val('jb-acc')), container: A.val('jb-c'), prefix: A.val('cr-prefix'), criteria: A.readCriteria(),
        mode: m ? m.value : 'DryRun', maxDeletes: Number(A.val('jb-max') || 500), graceHours: Number(A.val('jb-grace') || 0), enabled: !!A.val('jb-on'), cron: A.val('jb-cron'), timeZoneId: A.val('jb-tz') || 'UTC', notifyOn: A.val('jb-non'), notifyEmails: A.val('jb-em') })
        .then(function () { close(); A.msg(m && m.value === 'Delete' && kind === 'Cleanup' ? 'Saved. An administrator must approve it before it deletes anything.' : 'Saved.', 'success'); load(); });
    } }], true);
    function kindNow() { d.body.querySelectorAll('[data-k]').forEach(function (el) { el.hidden = A.val('jb-kind') !== el.dataset.k; }); }
    document.getElementById('jb-kind').onchange = kindNow; kindNow(); A.criteriaWire();
    d.body.querySelectorAll('[data-cron]').forEach(function (b) { b.onclick = function () { document.getElementById('jb-cron').value = b.dataset.cron; }; });
    function conts() { A.api('GET', '/containers' + A.qs({ account: A.val('jb-acc') })).then(function (r) { document.getElementById('jb-cl').innerHTML = r.items.map(function (c) { return '<option value="' + esc(c.name) + '">'; }).join(''); }).catch(function () { }); }
    document.getElementById('jb-acc').onchange = conts; conts();
  }

  function approve(j) {
    A.api('GET', '/jobs/' + j.id).then(function (cur) {
      var c = cur.criteria || {};
      A.dialog('Approve "' + cur.name + '" for deleting', '<p class="small">After approval this job deletes files on its schedule (and with Run now) without asking again, until someone changes it.</p><dl class="azs-kv">' +
        '<dt>Account / container</dt><dd>' + esc(cur.account + ' / ' + cur.container + (cur.prefix ? '/' + cur.prefix : '')) + '</dd>' +
        '<dt>Selects</dt><dd>' + esc([c.backupsOnly ? 'backup files only' : 'all files', c.extensions ? 'extensions ' + c.extensions : null, c.namePattern ? 'name ' + c.namePattern : null, c.pathPattern ? 'path ' + c.pathPattern : null, c.olderThanDays ? 'older than ' + c.olderThanDays + ' days' : null].filter(Boolean).join(', ')) + '</dd>' +
        '<dt>Decided by</dt><dd>' + (c.usePolicies ? 'the retention policies (they must allow the delete)' : '<b>age only</b> (newest full backup per set kept)') + '</dd>' +
        '<dt>Limits</dt><dd>stops without deleting if more than ' + A.num(cur.maxDeletes) + ' files are eligible; ' + (cur.graceHours ? 'grace period ' + cur.graceHours + ' h' : '<b>no grace period</b>') + '</dd>' +
        '<dt>Schedule</dt><dd>' + esc(cur.schedule + (cur.cron ? ' (' + cur.timeZoneId + ')' : '')) + '</dd><dt>E-mail</dt><dd>' + esc(cur.notifyOn + (cur.notifyEmails ? ': ' + cur.notifyEmails : '')) + '</dd></dl>' +
        (cur.lastRun && cur.lastRun.mode === 'DryRun' ? '<div class="small mt-2">Last dry run: <a href="?run=' + cur.lastRun.id + '">#' + cur.lastRun.id + '</a>, ' + A.num(cur.lastRun.eligible) + ' file(s) eligible.</div>' : '<div class="small mt-2 text-warning-emphasis">Tip: switch it to dry run first and check the report before approving deletion.</div>') +
        '<label class="form-label small mt-2" for="ap-c">Type the job name <b>' + esc(cur.name) + '</b> to approve</label><input id="ap-c" class="form-control form-control-sm" autocomplete="off">',
        [{ label: 'Cancel' }, { label: 'Approve', cls: 'btn-warning', onClick: function (close) { return A.api('POST', '/jobs/' + cur.id + '/approve', { confirm: A.val('ap-c'), hash: cur.hash }).then(function () { close(); A.msg('Approved.', 'success'); load(); }); } }], true);
    }).catch(A.fail);
  }

  shell(); load().then(run);
})();
