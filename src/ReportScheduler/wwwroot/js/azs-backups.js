/* Backup center: live backup inventory with the retention decision per file, backup sets (latest full / differential / log), retention policies,
   classification rules, and dry-run previews (run in the background; deleting their files is a separate, administrator-only step). */
(function () {
  var A = window.AZS; if (!A || A.root.dataset.mode !== 'backups') return;
  var esc = A.esc, size = A.size, root = A.root, CAN = A.CAN;
  var params = new URLSearchParams(location.search);
  var S = { accounts: [], account: params.get('account') || A.remember('bk-account') || '', container: params.get('container') || A.remember('bk-container') || '', prefix: params.get('prefix') || '', inv: null, filter: '', policies: [], rules: [] };
  var CATS = ['Full', 'Differential', 'TransactionLog', 'DatabaseExport', 'ApplicationBackup', 'Custom'];

  function shell() {
    root.innerHTML = '<div class="azs-card mb-3"><div class="d-flex flex-wrap gap-2 align-items-end">' +
      '<div><label class="form-label small mb-0" for="bk-acc">Account</label><select id="bk-acc" class="form-select form-select-sm"></select></div>' +
      '<div><label class="form-label small mb-0" for="bk-c">Container</label><select id="bk-c" class="form-select form-select-sm" style="min-width:180px"></select></div>' +
      '<div><label class="form-label small mb-0" for="bk-p">Folder prefix (optional)</label><input id="bk-p" class="form-control form-control-sm" placeholder="SERVER/" value="' + esc(S.prefix) + '"></div>' +
      '<button type="button" class="btn btn-sm btn-primary" id="bk-load">📋 Show backups</button></div>' +
      '<div class="azs-note mt-1">Backups are recognised by extension (.bak, .dif, .trn, .bacpac, archives, .sql), FULL/DIFF/LOG in the name, and your classification rules.</div></div>' +
      // ---- the everyday task, in three steps: keep what the policy says, check, delete
      '<section class="azs-card azs-flow mb-3" aria-labelledby="fl-h"><div class="d-flex flex-wrap align-items-center gap-2 mb-2"><h5 class="mb-0 me-auto" id="fl-h">🧹 Clean up old backups <span class="text-muted fw-normal" id="fl-where"></span></h5></div>' +
      '<ol class="azs-steps">' +
      '<li class="azs-step" id="fl-1"><div class="azs-step-h"><span class="azs-step-n">1</span>Retention policy<span class="azs-step-s" id="fl-1s"></span></div><div id="fl-1b" class="small text-muted">Loading…</div></li>' +
      '<li class="azs-step" id="fl-2"><div class="azs-step-h"><span class="azs-step-n">2</span>Dry run<span class="azs-step-s" id="fl-2s"></span></div><div id="fl-2b"></div></li>' +
      '<li class="azs-step" id="fl-3"><div class="azs-step-h"><span class="azs-step-n">3</span>Delete<span class="azs-step-s" id="fl-3s"></span></div><div id="fl-3b"></div></li></ol>' +
      '<div id="fl-list" class="mt-2"></div></section>' +
      '<div id="bk-out"></div><div class="azs-grid2 mt-3"><div class="azs-card"><div class="d-flex align-items-center mb-1"><h5 class="mb-0 me-auto">📏 All retention policies</h5>' + (CAN.manage ? '<button type="button" class="btn btn-sm btn-outline-primary azs-adv" id="pol-new">➕ Advanced policy</button>' : '') + '</div><div id="bk-pol"></div></div>' +
      '<div class="azs-card"><h5>🧪 Recent dry runs and cleanups</h5><div id="bk-runs"></div></div>' +
      '<div class="azs-card azs-adv"><div class="d-flex align-items-center mb-1"><h5 class="mb-0 me-auto">🏷 Classification rules</h5>' + (CAN.manage ? '<button type="button" class="btn btn-sm btn-outline-primary" id="rule-new">➕ Rule</button>' : '') + '</div><div id="bk-rules"></div></div></div>';
    document.getElementById('bk-acc').onchange = function (e) { S.account = e.target.value; A.remember('bk-account', S.account); loadContainers(); runs(); };
    document.getElementById('bk-c').onchange = function (e) { S.container = e.target.value; A.remember('bk-container', S.container); flow(); };
    document.getElementById('bk-load').onclick = inventory;
    var pn = document.getElementById('pol-new'); if (pn) pn.onclick = function () { policyEditor(null); };
    var rn = document.getElementById('rule-new'); if (rn) rn.onclick = function () { ruleEditor(null); };
  }

  function start() {
    shell();
    A.api('GET', '/accounts').then(function (l) {
      S.accounts = l.filter(function (a) { return a.enabled; });
      if (!S.accounts.length) { document.getElementById('bk-out').innerHTML = '<div class="azs-card text-muted">No storage account is available.</div>'; return; }
      if (!S.accounts.some(function (a) { return String(a.id) === String(S.account); })) S.account = String(S.accounts[0].id);
      document.getElementById('bk-acc').innerHTML = A.accountOptions(S.accounts, S.account);
      loadContainers(); runs();
    }).catch(A.fail);
    policies(); rules();
  }

  function loadContainers() {
    var sel = document.getElementById('bk-c'); sel.innerHTML = '<option>Loading…</option>';
    A.api('GET', '/containers' + A.qs({ account: S.account })).then(function (r) {
      if (!r.items.some(function (c) { return c.name === S.container; })) S.container = (r.items.filter(function (c) { return /backup|bak|sql/i.test(c.name); })[0] || r.items[0] || {}).name || '';
      sel.innerHTML = r.items.map(function (c) { return '<option' + (c.name === S.container ? ' selected' : '') + '>' + esc(c.name) + '</option>'; }).join('') || '<option value="">(no containers)</option>';
      flow();
      if (S.container && params.get('container')) inventory();
    }).catch(function (e) { sel.innerHTML = '<option value="">(error)</option>'; A.fail(e); });
  }

  function kpi(v, l, cls) { return '<div class="azs-kpi ' + (cls || '') + '"><div class="v">' + v + '</div><div class="l">' + esc(l) + '</div></div>'; }
  function age(s, warnDays) {
    if (!s) return '<span class="text-muted">none</span>';
    var d = (Date.now() - A.utc(s).getTime()) / 864e5, txt = d < 1 ? Math.round(d * 24) + ' h' : Math.round(d) + ' d';
    return '<span class="' + (warnDays && d > warnDays ? 'text-danger fw-semibold' : '') + '" title="' + esc(A.when(s)) + '">' + (warnDays && d > warnDays ? '▲ ' : '') + txt + ' ago</span>';
  }

  function inventory() {
    S.prefix = A.val('bk-p') || ''; if (!S.container) { A.msg('Choose a container.', 'warning'); return; }
    var out = document.getElementById('bk-out'); out.innerHTML = '<div class="azs-card text-muted small">Listing the container in Azure and classifying the files…</div>';
    A.api('GET', '/backups' + A.qs({ account: S.account, container: S.container, prefix: S.prefix })).then(function (r) { S.inv = r; drawInventory(); }).catch(function (e) { out.innerHTML = '<div class="azs-card text-danger">' + esc(e.message) + '</div>'; });
  }

  function drawInventory() {
    var r = S.inv, out = document.getElementById('bk-out');
    var k = kpi(A.num(r.backups), 'backup files') + kpi(size(r.bytes), 'in backups') + kpi(A.num(r.eligible), 'a cleanup would delete', r.eligible ? 'warn' : '') + kpi(size(r.eligibleBytes), 'would be reclaimed') +
      kpi(A.num(r.protectedCount), 'protected') + kpi(A.num(r.uncoveredSets), 'backup sets without a policy', r.uncoveredSets ? 'warn' : '') + kpi(r.policies, 'retention policies');
    var sets = r.sets.map(function (s) {
      return '<tr><td class="name"><b>' + esc(s.database) + '</b><div class="azs-note">' + esc(s.set) + '</div></td><td>' + age(s.lastFull, 8) + '</td><td>' + age(s.lastDiff) + '</td><td>' + age(s.lastLog, s.lastLog ? 1 : 0) + '</td>' +
        '<td class="text-end">' + A.num(s.count) + '</td><td class="text-end text-nowrap">' + size(s.bytes) + '</td><td class="text-end">' + (s.eligible ? '<span class="text-danger">' + A.num(s.eligible) + '</span>' : '0') + '</td></tr>';
    }).join('');
    out.innerHTML = '<div class="azs-kpis mb-2">' + k + '</div>' +
      (r.truncated ? '<div class="alert alert-warning small py-2">This view lists the first ' + A.num(r.limit) + ' files only. Use a folder prefix, or a cleanup dry run (no limit up to the scan cap) for the full container.</div>' : '') +
      (r.conflicts.length ? '<details class="alert alert-warning small py-2"><summary>' + r.conflicts.length + ' policy conflict(s): the file is kept</summary><ul class="mb-0">' + r.conflicts.slice(0, 50).map(function (c) { return '<li>' + esc(c) + '</li>'; }).join('') + '</ul></details>' : '') +
      '<div class="azs-grid2 mb-3"><div class="azs-card"><h6>By backup type</h6>' + A.bars(r.categories.map(function (c) { return { label: A.CAT[c.category] || c.category, value: c.bytes, sub: A.num(c.count) + ' files, newest ' + A.ago(c.newest) }; }), size, { empty: 'No backup files found here.' }) + '</div>' +
      '<div class="azs-card"><h6>Recovery view</h6><p class="small mb-1">For each backup set: how old the newest full, differential and log backups are. <span class="text-danger">▲</span> marks a full backup older than 8 days or a log backup older than a day.</p>' +
      '<p class="azs-note mb-0">Based on file names and dates only: VishAi has not read the backup headers, so a restore chain is <b>unverified</b> until a restore test proves it.</p></div></div>' +
      (sets ? '<div class="azs-card mb-3"><h6>Backup sets</h6><div class="table-responsive"><table class="table table-sm azs-table"><thead><tr><th>Database / set</th><th>Last full</th><th>Last differential</th><th>Last log</th><th class="text-end">Files</th><th class="text-end">Size</th><th class="text-end">Would delete</th></tr></thead><tbody>' + sets + '</tbody></table></div></div>' : '') +
      '<div class="azs-card"><div class="d-flex flex-wrap align-items-center gap-2 mb-1"><h6 class="mb-0 me-auto">Backup files and what the policies decide</h6><select id="bk-f" class="form-select form-select-sm w-auto" aria-label="Show"><option value="">All</option><option value="Delete">Would delete</option><option value="Keep">Kept</option><option value="Protected">Protected</option></select></div><div id="bk-files"></div></div>';
    var f = document.getElementById('bk-f'); f.value = S.filter; f.onchange = function () { S.filter = f.value; files(); };
    files();
  }
  function files() {
    var items = S.inv.items.filter(function (i) { return !S.filter || i.decision === S.filter; });
    document.getElementById('bk-files').innerHTML = !items.length ? '<div class="text-muted small">Nothing.</div>' : '<div class="table-responsive"><table class="table table-sm azs-table"><thead><tr><th>File</th><th>Type</th><th class="text-end">Size</th><th class="text-end">Age</th><th>Decision</th><th class="azs-adv">Why</th></tr></thead><tbody>' +
      items.slice(0, 1000).map(function (i) {
        return '<tr><td class="name">' + esc(i.name) + '<div class="azs-note">' + esc(i.database) + '</div></td><td class="small">' + A.cat(i.category) + '</td><td class="text-end text-nowrap">' + size(i.size) + '</td><td class="text-end text-nowrap">' + i.ageDays + ' d</td><td>' + A.decision(i.decision) + '</td><td class="small azs-adv">' + esc(i.reason) + '</td></tr>';
      }).join('') + '</tbody></table></div>' + (items.length > 1000 ? '<div class="azs-note">First 1000 of ' + A.num(items.length) + ' shown.</div>' : '');
  }

  // ---------------------------------------------------------------- the three steps: retention policy, dry run, delete
  var VALID_H = 24, F = { preview: null, exec: null, timer: null, token: 0 };
  function like(pat, v) {   // the same * and ? wildcards as the server (case-insensitive)
    var rx = '^' + String(pat).trim().replace(/[.+^${}()|[\]\\]/g, '\\$&').replace(/\*/g, '.*').replace(/\?/g, '.') + '$';
    try { return new RegExp(rx, 'i').test(v); } catch (e) { return false; }
  }
  function covering() {
    return S.policies.filter(function (p) { return p.enabled && (!p.accountId || String(p.accountId) === String(S.account)) && (!p.containerPattern || like(p.containerPattern, S.container)); });
  }
  function own() { return S.policies.filter(function (p) { return String(p.accountId) === String(S.account) && p.containerPattern === S.container && p.name === 'Retention: ' + S.container; })[0]; }
  function stepState(n, txt, cls) { var s = document.getElementById('fl-' + n + 's'); if (s) { s.textContent = txt || ''; s.className = 'azs-step-s ' + (cls || ''); } var li = document.getElementById('fl-' + n); if (li) li.dataset.state = cls || ''; }

  function flow() {
    var where = document.getElementById('fl-where'); if (!where) return;
    where.textContent = S.container ? 'in ' + S.container : '';
    clearTimeout(F.timer); F.preview = null; F.exec = null; var token = ++F.token;
    document.getElementById('fl-list').innerHTML = '';
    if (!S.container) { document.getElementById('fl-1b').innerHTML = '<span class="text-muted">Choose an account and a container above.</span>'; return; }
    A.api('GET', '/policies').then(function (l) { if (token !== F.token) return; S.policies = l; step1(); });
    // the latest dry run of this container that can still be used (or is still running)
    A.api('GET', '/runs' + A.qs({ account: S.account, kind: 'Preview', take: 30 })).then(function (l) {
      if (token !== F.token) return;
      var p = l.filter(function (r) { return r.container === S.container; })[0];
      if (p && (p.active || (p.finishedUtc && Date.now() - A.utc(p.finishedUtc).getTime() < VALID_H * 3600e3))) { F.preview = p; watchPreview(p.id, token); } else step2();
    }).catch(function (e) { document.getElementById('fl-2b').innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>'; });
  }

  function step1() {
    var el = document.getElementById('fl-1b'), mine = own(), cov = covering();
    var list = cov.length ? '<ul class="azs-pol-list">' + cov.map(function (p) {
      return '<li><b>' + esc(p.name) + '</b>' + (p.categories || p.pathPattern || p.extensions ? ' <span class="text-muted">(some files)</span>' : '') + ': ' + esc(explain(p)) + '</li>'; }).join('') + '</ul>'
      : '<div class="text-warning-emphasis mb-1">No retention policy covers this container yet, so a cleanup deletes nothing.</div>';
    stepState(1, cov.length ? '✔ set' : 'not set', cov.length ? 'ok' : 'warn');
    if (!CAN.manage) { el.innerHTML = list + '<div class="azs-note">Only a storage administrator can change retention.</div>'; return; }
    var p = mine || { keepDays: 7, keepWeeks: 4, keepMonths: 12, keepLatest: 1 };
    function n(id, label, v, max, help) { return '<label class="azs-keep"><span>' + label + '</span><input id="' + id + '" type="number" min="0" max="' + max + '" class="form-control form-control-sm" value="' + esc(v) + '"><span class="azs-note">' + help + '</span></label>'; }
    el.innerHTML = list + '<details class="azs-quick"' + (cov.length ? '' : ' open') + '><summary>' + (mine ? 'Change the retention of ' : 'Set retention for ') + esc(S.container) + '</summary>' +
      '<div class="azs-keeps">' + n('q-d', 'Keep every backup for', p.keepDays, 36500, 'days') + n('q-w', 'then one per week for', p.keepWeeks, 520, 'weeks') +
      n('q-m', 'and one per month for', p.keepMonths, 1200, 'months') + n('q-l', 'Always keep the newest', p.keepLatest || 1, 1000, 'per database') + '</div>' +
      '<div class="azs-note mb-2">Applies to every backup type in this container (full, differential, log, .bacpac). Log and differential backups that a kept full backup still needs are always kept. Set 0 to skip weekly or monthly copies.</div>' +
      '<button type="button" class="btn btn-sm btn-primary" id="q-save">💾 Save retention</button>' + (mine ? ' <button type="button" class="btn btn-sm btn-link" id="q-del">Remove</button>' : '') + '</details>';
    document.getElementById('q-save').onclick = function () {
      var b = this; b.disabled = true;
      A.api('POST', '/policies', { id: mine ? mine.id : 0, name: 'Retention: ' + S.container, enabled: true, priority: mine ? mine.priority : 50, accountId: Number(S.account), containerPattern: S.container,
        keepDays: Number(A.val('q-d') || 0), keepWeeks: Number(A.val('q-w') || 0), keepMonths: Number(A.val('q-m') || 0), keepYears: mine ? mine.keepYears : 0, keepLatest: Number(A.val('q-l') || 1), protect: false, categories: '' })
        .then(function () { A.msg('Retention saved. Run a dry run to see what it would delete.', 'success'); policies(); flow(); if (S.inv) inventory(); })
        .catch(function (e) { b.disabled = false; A.fail(e); });
    };
    var del = document.getElementById('q-del'); if (del) del.onclick = function () { if (confirm('Remove the retention of ' + S.container + '? Without a policy a cleanup deletes nothing.')) A.api('POST', '/policies/' + mine.id + '/delete').then(function () { policies(); flow(); }).catch(A.fail); };
  }

  function step2() {
    var el = document.getElementById('fl-2b'), p = F.preview;
    var startBtn = CAN.preview ? '<button type="button" class="btn btn-sm btn-primary" id="fl-run">🧪 ' + (p ? 'Run the dry run again' : 'Check what would be deleted') + '</button>' +
      ' <button type="button" class="btn btn-sm btn-link azs-adv" id="fl-adv">Other criteria…</button>' : '<div class="azs-note">You can see results, but starting a dry run needs "Azure Storage: manage" or "delete backups".</div>';
    if (!p) { stepState(2, ''); el.innerHTML = '<div class="small mb-2">Lists exactly what the retention policy would delete. Nothing is deleted.</div>' + startBtn; step3(); wire2(); return; }
    if (p.active) {
      stepState(2, 'running…', 'run');
      el.innerHTML = '<div class="small"><span class="spinner-border spinner-border-sm me-1" aria-hidden="true"></span>Checking ' + A.num(p.scanned) + ' file(s) so far…</div>' +
        (CAN.preview ? '<button type="button" class="btn btn-sm btn-outline-secondary mt-1" id="fl-stop">Stop</button>' : '');
      var st = document.getElementById('fl-stop'); if (st) st.onclick = function () { A.api('POST', '/runs/' + p.id + '/stop').catch(A.fail); };
      step3(); return;
    }
    if (p.status !== 'Succeeded') { stepState(2, 'failed', 'bad'); el.innerHTML = '<div class="text-danger small mb-2">' + esc(p.error || ('The dry run ended as ' + p.status + '.')) + '</div>' + startBtn; step3(); wire2(); return; }
    stepState(2, '✔ done', 'ok');
    el.innerHTML = '<div class="azs-big">' + A.num(p.eligible) + ' <span>backup(s) would be deleted · ' + size(p.bytesEligible) + '</span></div>' +
      '<div class="azs-note mb-2">Checked ' + A.num(p.scanned) + ' file(s) ' + esc(A.ago(p.finishedUtc)) + (p.protected ? ' · ' + A.num(p.protected) + ' protected' : '') + ' · <a href="' + A.API + '/runs/' + p.id + '/report.csv">CSV of every decision</a> · <a href="/Storage/Jobs?run=' + p.id + '">details</a></div>' +
      (p.truncated ? '<div class="alert alert-warning small py-1">It stopped at the scan limit, so it cannot be used to delete. Narrow it with a folder prefix (Other criteria).</div>' : '') + startBtn;
    wire2(); step3(); list(p);
  }
  function wire2() {
    var r = document.getElementById('fl-run'); if (r) r.onclick = function () { startPreview({ usePolicies: true, backupsOnly: true }, null); };
    var adv = document.getElementById('fl-adv'); if (adv) adv.onclick = advancedPreview;
  }
  function startPreview(criteria, prefix) {
    if (!covering().length && criteria.usePolicies) { A.msg('Set a retention policy first (step 1): without one nothing would be deleted.', 'warning'); return Promise.resolve(); }
    var token = F.token;
    return A.api('POST', '/preview', { accountId: Number(S.account), container: S.container, prefix: prefix, criteria: criteria }).then(function (r) { F.preview = r; F.exec = null; document.getElementById('fl-list').innerHTML = ''; watchPreview(r.id, token); }).catch(A.fail);
  }
  function advancedPreview() {
    A.dialog('Dry run with other criteria: ' + S.container, A.criteriaForm({ usePolicies: true, backupsOnly: true }, A.val('bk-p')) + '<p class="azs-note mt-2">Nothing is deleted. The result appears in step 2.</p>',
      [{ label: 'Cancel' }, { label: 'Start dry run', cls: 'btn-primary', onClick: function (close) { var c = A.readCriteria(), px = A.val('cr-prefix'); close(); return startPreview(c, px); } }]);
    A.criteriaWire();
  }
  function watchPreview(id, token) {
    A.api('GET', '/runs/' + id).then(function (d) {
      if (token !== F.token) return;
      F.preview = d.run;
      if (d.executedBy) { F.exec = { id: d.executedBy }; }
      step2();
      if (d.run.active) F.timer = setTimeout(function () { watchPreview(id, token); }, 2000);
      else if (F.exec) watchExec(F.exec.id, token);
    }).catch(A.fail);
  }

  function list(p) {
    var el = document.getElementById('fl-list'); if (!p.eligible) { el.innerHTML = ''; return; }
    A.api('GET', '/runs/' + p.id + '/items' + A.qs({ decision: 'Delete', take: 200 })).then(function (r) {
      el.innerHTML = '<details' + (r.total <= 20 ? ' open' : '') + '><summary class="small">The ' + A.num(r.total) + ' backup(s) the dry run would delete' + (r.total > 200 ? ' (first 200 shown; the CSV has all)' : '') + '</summary>' +
        '<div class="table-responsive"><table class="table table-sm azs-table mb-0"><thead><tr><th>File</th><th>Type</th><th class="text-end">Size</th><th class="text-end">Modified</th><th class="azs-adv">Why</th>' + (F.exec ? '<th>Result</th>' : '') + '</tr></thead><tbody>' +
        r.items.map(function (i) { return '<tr><td class="name">' + esc(i.blobName) + '</td><td class="small">' + A.cat(i.category) + '</td><td class="text-end text-nowrap">' + size(i.size) + '</td><td class="text-end text-nowrap small">' + esc(A.ago(i.lastModifiedUtc)) + '</td><td class="small azs-adv">' + esc(i.reason) + '</td>' + (F.exec ? '<td class="small">' + esc(i.result || '') + '</td>' : '') + '</tr>'; }).join('') +
        '</tbody></table></div></details>';
    }).catch(function () { /* the summary above is enough */ });
  }

  function step3() {
    var el = document.getElementById('fl-3b'), p = F.preview;
    if (F.exec) return;   // watchExec draws this step
    var usable = p && !p.active && p.status === 'Succeeded' && !p.truncated && p.eligible > 0 && p.finishedUtc && Date.now() - A.utc(p.finishedUtc).getTime() < VALID_H * 3600e3;
    if (!usable) {
      stepState(3, '');
      el.innerHTML = '<div class="small text-muted">' + (!p ? 'Run the dry run first.' : p.active ? 'Waiting for the dry run.' : p.status === 'Succeeded' && !p.eligible ? 'Nothing to delete: every backup is kept by the policy.' : 'Needs a complete dry run from the last ' + VALID_H + ' hours.') + '</div>';
      return;
    }
    if (!CAN.del) { stepState(3, ''); el.innerHTML = '<div class="small">Deleting needs the permission <b>Azure Storage: delete backups</b>. Ask an administrator to give it to your role, or send them this dry run (#' + p.id + ').</div>'; return; }
    var left = Math.max(0, VALID_H * 3600e3 - (Date.now() - A.utc(p.finishedUtc).getTime())), h = Math.floor(left / 3600e3);
    stepState(3, 'ready', 'warn');
    el.innerHTML = '<div class="small mb-2">Deletes exactly the ' + A.num(p.eligible) + ' backup(s) listed in step 2, nothing else. A file that changed since the dry run, or is leased or locked in Azure, is skipped.</div>' +
      '<button type="button" class="btn btn-sm btn-danger" id="fl-del">🗑 Delete ' + A.num(p.eligible) + ' backup(s) · ' + size(p.bytesEligible) + '</button><div class="azs-note mt-1">This dry run can be used for about ' + h + ' more hour(s).</div>';
    document.getElementById('fl-del').onclick = function () { confirmDelete(p); };
  }
  function confirmDelete(p) {
    A.dialog('Delete ' + A.num(p.eligible) + ' backup(s)?', '<p class="mb-2">This permanently deletes <b>' + A.num(p.eligible) + '</b> backup file(s) (<b>' + size(p.bytesEligible) + '</b>) from <b>' + esc(p.accountName) + ' › ' + esc(p.container) + '</b>, exactly as listed by dry run #' + p.id + '.</p>' +
      '<p class="azs-note">If the storage account has soft delete switched on, Azure can still restore them for its retention period; otherwise they are gone. Every delete is written to the storage audit.</p>' +
      '<label class="form-label small" for="fl-confirm">Type the container name <code>' + esc(p.container) + '</code> to confirm</label><input id="fl-confirm" class="form-control form-control-sm" autocomplete="off" spellcheck="false">',
      [{ label: 'Cancel' }, { label: 'Delete backups', cls: 'btn-danger', onClick: function (close, setErr) {
        var typed = A.val('fl-confirm') || '';
        if (typed !== p.container) { setErr('Type the container name exactly: ' + p.container); return; }
        return A.api('POST', '/runs/' + p.id + '/execute', { confirm: typed }).then(function (r) { close(); F.exec = r; watchExec(r.id, F.token); });
      } }]);
  }
  function watchExec(id, token) {
    A.api('GET', '/runs/' + id).then(function (d) {
      if (token !== F.token) return;
      var r = d.run, el = document.getElementById('fl-3b'); F.exec = r;
      if (r.active) {
        stepState(3, 'deleting…', 'run');
        el.innerHTML = '<div class="small"><span class="spinner-border spinner-border-sm me-1" aria-hidden="true"></span>Deleted ' + A.num(r.deleted) + ' of ' + A.num(F.preview ? F.preview.eligible : 0) + '…</div>';
        F.timer = setTimeout(function () { watchExec(id, token); }, 2000); return;
      }
      var ok = r.status === 'Succeeded';
      stepState(3, ok ? '✔ done' : r.status, ok ? 'ok' : 'bad');
      el.innerHTML = '<div class="azs-big">' + A.num(r.deleted) + ' <span>deleted · ' + size(r.bytesReclaimed) + ' freed</span></div>' +
        (r.skipped || r.failed ? '<div class="small text-warning-emphasis">' + A.num(r.skipped) + ' skipped (changed, leased or protected), ' + A.num(r.failed) + ' failed.</div>' : '') +
        (r.error ? '<div class="small text-danger">' + esc(r.error) + '</div>' : '') +
        '<div class="azs-note">' + esc(A.ago(r.finishedUtc)) + ' by ' + esc(r.createdBy || '') + ' · <a href="/Storage/Jobs?run=' + r.id + '">details</a> · <a href="/Storage/Audit">audit</a></div>';
      if (F.preview) list(F.preview);
      runs(); if (S.inv) inventory();
    }).catch(A.fail);
  }
  function runs() {
    var el = document.getElementById('bk-runs'); if (!el || !S.account) return;
    Promise.all([A.api('GET', '/runs' + A.qs({ account: S.account, kind: 'Preview', take: 10 })), A.api('GET', '/runs' + A.qs({ account: S.account, kind: 'Execute', take: 10 }))]).then(function (x) {
      var l = x[0].concat(x[1]).sort(function (a, b) { return b.id - a.id; }).slice(0, 12);
      el.innerHTML = !l.length ? '<div class="text-muted small">No dry run yet on this account.</div>' : '<table class="table table-sm azs-table mb-0"><tbody>' + l.map(function (r) {
        return '<tr><td><a href="/Storage/Jobs?run=' + r.id + '">#' + r.id + '</a></td><td>' + esc((r.kind === 'Execute' ? '🗑 Delete of #' + r.sourceRunId : '🧪 Dry run') + ' · ' + r.container + (r.prefix ? '/' + r.prefix : '')) + '</td><td>' + A.status(r.status) + '</td><td class="text-end small">' +
          (r.kind === 'Execute' ? A.num(r.deleted) + ' deleted' : A.num(r.eligible) + ' eligible (' + size(r.bytesEligible) + ')') + '</td><td class="small text-nowrap">' + esc(A.ago(r.createdUtc)) + '</td></tr>';
      }).join('') + '</tbody></table>';
    }).catch(function (e) { el.innerHTML = '<span class="text-danger small">' + esc(e.message) + '</span>'; });
  }

  // ---------------------------------------------------------------- policies
  function policies() {
    return A.api('GET', '/policies').then(function (l) {
      S.policies = l; var el = document.getElementById('bk-pol');
      if (S.container && document.getElementById('fl-1b')) step1();   // step 1 shows the same policies
      el.innerHTML = (l.length ? '<table class="table table-sm azs-table"><thead><tr><th>#</th><th>Policy</th><th>Keeps</th><th></th></tr></thead><tbody>' + l.map(function (p) {
        var scope = [p.accountId ? 'account ' + ((S.accounts.filter(function (a) { return a.id === p.accountId; })[0] || {}).name || p.accountId) : 'all accounts', p.containerPattern ? 'container ' + p.containerPattern : null, p.pathPattern ? 'path ' + p.pathPattern : null,
          p.extensions ? '.' + p.extensions : null, p.categories ? p.categories.split(',').map(function (c) { return A.CAT[c.trim()] || c; }).join(', ') : 'all backup types'].filter(Boolean).join(' · ');
        return '<tr class="' + (p.enabled ? '' : 'text-muted') + '"><td>' + p.priority + '</td><td><b>' + esc(p.name) + '</b>' + (p.enabled ? '' : ' (off)') + '<div class="azs-note">' + esc(scope) + '</div></td><td class="small">' + esc(explain(p)) + '</td><td class="text-nowrap">' +
          (CAN.manage ? '<button type="button" class="btn btn-sm btn-outline-secondary" data-pe="' + p.id + '">Edit</button> <button type="button" class="btn btn-sm btn-outline-danger" data-pd="' + p.id + '">✕</button>' : '') + '</td></tr>';
      }).join('') + '</tbody></table>' : '<div class="small text-muted mb-2">No retention policy yet, so nothing is eligible for cleanup by policy.</div>') +
        (CAN.manage && !l.length ? '<button type="button" class="btn btn-sm btn-outline-primary" id="pol-std">Add the standard policies (daily 7 days, weekly 4 weeks, monthly 12 months; logs 7 days)</button>' : '') +
        '<div class="azs-note">When several policies cover a file, protection wins, then keeping. Differential and log backups newer than the oldest kept full backup are always kept. ' +
        'Changing a policy or a classification rule withdraws the approval of every deleting storage job until an administrator approves it again.</div>';
      el.querySelectorAll('[data-pe]').forEach(function (b) { b.onclick = function () { policyEditor(S.policies.filter(function (p) { return p.id === Number(b.dataset.pe); })[0]); }; });
      el.querySelectorAll('[data-pd]').forEach(function (b) { b.onclick = function () { if (confirm('Remove this policy?')) A.api('POST', '/policies/' + b.dataset.pd + '/delete').then(policies).catch(A.fail); }; });
      var std = document.getElementById('pol-std'); if (std) std.onclick = function () {
        std.disabled = true;
        A.api('POST', '/policies', { name: 'Full and differential backups', enabled: true, priority: 100, categories: 'Full,Differential,DatabaseExport', keepDays: 7, keepWeeks: 4, keepMonths: 12, keepYears: 0, keepLatest: 1 })
          .then(function () { return A.api('POST', '/policies', { name: 'Transaction log backups', enabled: true, priority: 110, categories: 'TransactionLog', keepDays: 7, keepWeeks: 0, keepMonths: 0, keepYears: 0, keepLatest: 1 }); })
          .then(policies).catch(A.fail);
      };
    }).catch(A.fail);
  }
  function explain(p) {
    if (p.protect) return 'Never deletes these files.';
    var parts = []; if (p.keepDays) parts.push('everything from the last ' + p.keepDays + ' days'); if (p.keepWeeks) parts.push('one per week for ' + p.keepWeeks + ' weeks');
    if (p.keepMonths) parts.push('one per month for ' + p.keepMonths + ' months'); if (p.keepYears) parts.push('one per year for ' + p.keepYears + ' years');
    parts.push('always the newest ' + p.keepLatest); return 'Keeps ' + parts.join(', ') + ' (per backup set).';
  }
  function policyEditor(p) {
    p = p || { id: 0, name: '', enabled: true, priority: 100, keepDays: 7, keepWeeks: 4, keepMonths: 12, keepYears: 0, keepLatest: 1, protect: false };
    var cats = (p.categories || '').split(',').map(function (s) { return s.trim(); });
    function n(id, l, v, max) { return '<div class="col-6 col-sm-4"><label class="form-label small" for="' + id + '">' + l + '</label><input id="' + id + '" type="number" min="0" max="' + max + '" class="form-control form-control-sm" value="' + esc(v) + '"></div>'; }
    A.dialog(p.id ? 'Edit policy' : 'New retention policy', '<div class="row g-2"><div class="col-sm-8"><label class="form-label small" for="po-name">Name</label><input id="po-name" class="form-control form-control-sm" value="' + esc(p.name) + '"></div>' +
      '<div class="col-sm-4"><label class="form-label small" for="po-pri">Priority (low first)</label><input id="po-pri" type="number" class="form-control form-control-sm" value="' + p.priority + '"></div>' +
      '<div class="col-12 small fw-semibold mt-2">Which files</div><div class="col-sm-6"><label class="form-label small" for="po-acc">Account</label><select id="po-acc" class="form-select form-select-sm"><option value="">All accounts</option>' +
      S.accounts.map(function (a) { return '<option value="' + a.id + '"' + (a.id === p.accountId ? ' selected' : '') + '>' + esc(a.name) + '</option>'; }).join('') + '</select></div>' +
      '<div class="col-sm-6"><label class="form-label small" for="po-c">Container (wildcards * ?)</label><input id="po-c" class="form-control form-control-sm" value="' + esc(p.containerPattern || '') + '" placeholder="any"></div>' +
      '<div class="col-sm-6"><label class="form-label small" for="po-path">Path pattern</label><input id="po-path" class="form-control form-control-sm" value="' + esc(p.pathPattern || '') + '" placeholder="any"></div>' +
      '<div class="col-sm-6"><label class="form-label small" for="po-ext">Extensions</label><input id="po-ext" class="form-control form-control-sm" value="' + esc(p.extensions || '') + '" placeholder="any"></div>' +
      '<div class="col-12"><div class="small">Backup types (none ticked = all)</div>' + CATS.map(function (c) { return '<label class="form-check form-check-inline small"><input type="checkbox" class="form-check-input" data-cat value="' + c + '"' + (cats.indexOf(c) >= 0 ? ' checked' : '') + '> ' + esc(A.CAT[c]) + '</label>'; }).join('') + '</div>' +
      '<div class="col-12 small fw-semibold mt-2">What to keep</div>' + n('po-d', 'Days (keep all)', p.keepDays, 36500) + n('po-w', 'Weekly copies', p.keepWeeks, 520) + n('po-m', 'Monthly copies', p.keepMonths, 1200) + n('po-y', 'Yearly copies', p.keepYears, 100) + n('po-l', 'Always keep newest', p.keepLatest, 1000) +
      '<div class="col-12"><label class="form-check small"><input type="checkbox" class="form-check-input" id="po-prot"' + (p.protect ? ' checked' : '') + '> <b>Protect</b>: never delete files this policy covers (legal, audit, golden copies)</label>' +
      '<label class="form-check small"><input type="checkbox" class="form-check-input" id="po-on"' + (p.enabled ? ' checked' : '') + '> Enabled</label></div></div>',
      [{ label: 'Cancel' }, { label: 'Save policy', cls: 'btn-primary', onClick: function (close) {
        var c = []; document.querySelectorAll('[data-cat]:checked').forEach(function (x) { c.push(x.value); });
        return A.api('POST', '/policies', { id: p.id, name: A.val('po-name'), priority: Number(A.val('po-pri') || 100), accountId: A.val('po-acc') ? Number(A.val('po-acc')) : null, containerPattern: A.val('po-c'), pathPattern: A.val('po-path'),
          extensions: A.val('po-ext'), categories: c.join(','), keepDays: Number(A.val('po-d') || 0), keepWeeks: Number(A.val('po-w') || 0), keepMonths: Number(A.val('po-m') || 0), keepYears: Number(A.val('po-y') || 0),
          keepLatest: Number(A.val('po-l') || 1), protect: !!A.val('po-prot'), enabled: !!A.val('po-on') }).then(function () { close(); policies(); if (S.inv) inventory(); });
      } }], true);
  }

  // ---------------------------------------------------------------- classification rules
  function rules() {
    return A.api('GET', '/rules').then(function (l) {
      S.rules = l; var el = document.getElementById('bk-rules');
      el.innerHTML = '<p class="azs-note">Checked before the built-in recognition, in order. Use them for your naming conventions, or to mark files that are not backups.</p>' + (l.length ? '<table class="table table-sm azs-table"><tbody>' + l.map(function (r) {
        return '<tr><td>' + r.seq + '</td><td><b>' + esc(r.name) + '</b><div class="azs-note">' + esc([r.containerPattern && 'container ' + r.containerPattern, r.pathPattern && 'path ' + r.pathPattern, r.extensions && '.' + r.extensions].filter(Boolean).join(' · ')) + '</div></td><td>' + (r.category === 'NotBackup' ? 'not a backup' : A.cat(r.category)) + '</td><td class="text-nowrap">' +
          (CAN.manage ? '<button type="button" class="btn btn-sm btn-outline-secondary" data-re="' + r.id + '">Edit</button> <button type="button" class="btn btn-sm btn-outline-danger" data-rd="' + r.id + '">✕</button>' : '') + '</td></tr>';
      }).join('') + '</tbody></table>' : '<div class="small text-muted">No rules: the built-in recognition applies.</div>');
      el.querySelectorAll('[data-re]').forEach(function (b) { b.onclick = function () { ruleEditor(S.rules.filter(function (r) { return r.id === Number(b.dataset.re); })[0]); }; });
      el.querySelectorAll('[data-rd]').forEach(function (b) { b.onclick = function () { if (confirm('Remove this rule?')) A.api('POST', '/rules/' + b.dataset.rd + '/delete').then(rules).catch(A.fail); }; });
    }).catch(A.fail);
  }
  function ruleEditor(r) {
    r = r || { id: 0, seq: (S.rules.length + 1) * 10, name: '', enabled: true, category: 'Full' };
    A.dialog(r.id ? 'Edit rule' : 'New classification rule', '<div class="row g-2"><div class="col-sm-8"><label class="form-label small" for="ru-n">Name</label><input id="ru-n" class="form-control form-control-sm" value="' + esc(r.name) + '"></div>' +
      '<div class="col-sm-4"><label class="form-label small" for="ru-s">Order</label><input id="ru-s" type="number" class="form-control form-control-sm" value="' + r.seq + '"></div>' +
      '<div class="col-sm-4"><label class="form-label small" for="ru-c">Container</label><input id="ru-c" class="form-control form-control-sm" value="' + esc(r.containerPattern || '') + '" placeholder="*"></div>' +
      '<div class="col-sm-4"><label class="form-label small" for="ru-p">Path</label><input id="ru-p" class="form-control form-control-sm" value="' + esc(r.pathPattern || '') + '" placeholder="*/weekly/*"></div>' +
      '<div class="col-sm-4"><label class="form-label small" for="ru-e">Extensions</label><input id="ru-e" class="form-control form-control-sm" value="' + esc(r.extensions || '') + '" placeholder="bak"></div>' +
      '<div class="col-sm-6"><label class="form-label small" for="ru-cat">Is a</label><select id="ru-cat" class="form-select form-select-sm">' + CATS.concat(['NotBackup']).map(function (c) { return '<option value="' + c + '"' + (c === r.category ? ' selected' : '') + '>' + esc(c === 'NotBackup' ? 'Not a backup' : A.CAT[c]) + '</option>'; }).join('') + '</select></div>' +
      '<div class="col-sm-6 align-self-end"><label class="form-check small"><input type="checkbox" class="form-check-input" id="ru-on"' + (r.enabled ? ' checked' : '') + '> Enabled</label></div></div>',
      [{ label: 'Cancel' }, { label: 'Save rule', cls: 'btn-primary', onClick: function (close) {
        return A.api('POST', '/rules', { id: r.id, seq: Number(A.val('ru-s') || 10), name: A.val('ru-n') || '', containerPattern: A.val('ru-c'), pathPattern: A.val('ru-p'), extensions: A.val('ru-e'), category: A.val('ru-cat'), enabled: !!A.val('ru-on') })
          .then(function () { close(); rules(); });
      } }]);
  }

  start();
})();
