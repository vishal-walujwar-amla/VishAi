/* One fix, rendered for the developer (workspace), the reviewer/deployer (review) or the auditor (history). */
(function () {
  var esc = PF.esc;
  var MAIN = ['Detected', 'Investigating', 'Candidate Ready', 'Testing', 'Awaiting Review', 'Approved', 'Applied', 'Verifying', 'Done'];
  var SIDE = ['Manual Fix Required', 'Test Failed', 'Rejected', 'Deployment Failed', 'Verification Failed', 'Rolled Back'];
  var timers = {};

  function steps(state) {
    var i = MAIN.indexOf(state);
    return '<ol class="pf-steps" aria-label="Workflow">' + MAIN.map(function (s, n) {
      var cls = s === state ? 'now' : i >= 0 && n < i ? 'done' : '';
      return '<li class="' + cls + '"' + (s === state ? ' aria-current="step"' : '') + '>' + esc(s) + '</li>';
    }).join('') + (SIDE.indexOf(state) >= 0 ? '<li class="side" aria-current="step">' + esc(state) + '</li>' : '') + '</ol>';
  }

  function metrics(m) {
    if (!m) return '';
    return 'median ' + esc(m.elapsedMedianMs) + ' ms (p95 ' + esc(m.elapsedP95Ms) + ') · CPU ' + esc(m.cpuMedianMs) + ' ms · reads ' + esc(m.readsMedian) + ' · writes ' + esc(m.writesMedian);
  }

  function runView(r) {
    var x = r.result || {};
    var head = '<div class="d-flex flex-wrap gap-2 align-items-center"><b>Test run #' + r.id + '</b> ' + (r.status !== 'Finished' ? '<span class="badge text-bg-primary">' + esc(r.status) + '</span>' : r.passed ? '<span class="badge text-bg-success">Passed</span>' : '<span class="badge text-bg-danger">Failed</span>') +
      '<span class="small text-muted">' + PF.time(r.startedUtc) + ' · ' + esc(r.by || '') + (x.testDatabase ? ' · ' + esc(x.testDatabase) + ' (' + esc(x.environment) + ')' : '') + (x.candidate ? ' · candidate v' + x.candidate : '') + '</span></div>';
    if (r.status !== 'Finished') return '<div class="border rounded p-2 mb-2">' + head + '<div class="small text-muted">Running on the test database…</div></div>';
    return '<div class="border rounded p-2 mb-2">' + head +
      '<div class="small mt-1 ' + (r.passed ? 'text-success' : 'text-danger') + '">' + esc(x.summary || x.error || '') + '</div>' +
      (x.cases ? '<div class="table-responsive"><table class="table table-sm small mt-1 mb-1" data-no-sort><thead><tr><th>Case</th><th>Correct</th><th>Original</th><th>Candidate</th></tr></thead><tbody>' + x.cases.map(function (c) {
        return '<tr><td>' + esc(c.name) + (c.rolledBack ? '' : ' <span class="badge text-bg-warning" title="changes kept in the test database">no rollback</span>') + '</td><td>' + (c.correct ? '✅ identical' : c.deterministic ? '❌ different' : '⚠ non-deterministic') + '</td><td>' + metrics(c.original) + '</td><td>' + metrics(c.candidate) + (c.regressions.length ? '<div class="text-danger">' + esc(c.regressions.join(', ')) + '</div>' : '') + '</td></tr>';
      }).join('') + '</tbody></table></div>' : '') +
      (x.plans ? '<div class="small">' + (x.plans.error ? '<span class="text-muted">' + esc(x.plans.error) + '</span>' : '<b>Plans</b> (' + esc(x.plans.kind) + ', case "' + esc(x.plans.testCase) + '"): original ' + ops(x.plans.original) + ' → candidate ' + ops(x.plans.candidate)) + '</div>' : '') +
      (x.rollbackTested !== undefined ? '<div class="small">' + (x.rollbackTested ? '✅ Rollback script exercised: the original was restored in the test database and its hash verified.' : '❌ ' + esc(x.rollbackError || 'Rollback not exercised')) + '</div>' : '') +
      (x.conditions ? '<details class="small"><summary>Test conditions</summary>' + esc(x.conditions) + ' Thresholds: duration +' + x.thresholds.maxDurationRegressionPct + '%, CPU +' + x.thresholds.maxCpuRegressionPct + '%, reads +' + x.thresholds.maxReadsRegressionPct + '%.</details>' : '') + '</div>';
  }
  function ops(p) { if (!p) return ''; var k = Object.keys(p.operators || {}); return (k.length ? k.map(function (o) { return esc(o) + '×' + p.operators[o]; }).join(', ') : '(no plan)') + (p.warnings && p.warnings.length ? ' <span class="text-danger">⚠ ' + p.warnings.map(esc).join(', ') + '</span>' : ''); }

  function checks(list) {
    if (!list || !list.length) return '';
    return '<ul class="list-unstyled small mb-0">' + list.map(function (c) { return '<li>' + (c.status === 'pass' ? '✅' : c.status === 'warn' ? '⚠️' : '❌') + ' <b>' + esc(c.name) + '</b>: ' + esc(c.detail) + '</li>'; }).join('') + '</ul>';
  }

  /** Copy procedure next to the original (name__fix_vN), live comparison of both, and the files to share. */
  function copyBar(d, f, c) {
    var copies = d.deployments.filter(function (x) { return x.kind === 'copy' && x.outcome === 'Copy created' && x.candidateId === c.id; });
    var dropped = d.deployments.some(function (x) { return x.kind === 'copy-dropped' && copies.length && x.id > copies[copies.length - 1].id; });
    var has = copies.length > 0 && !dropped;
    var name = f.schemaName + '.' + f.procName + '__fix_v' + c.version;
    var canCopy = d.rights['profiler.edit'] && (d.target.environment !== 'Production' || d.rights['profiler.deploy']);
    return '<div class="border rounded p-2 mb-2 small pf-copybar"><div class="d-flex flex-wrap gap-2 align-items-center">' +
      '<b>Copy procedure</b> <code>' + esc(name) + '</code> ' + (has ? '<span class="badge text-bg-success">created in ' + esc(d.target.databaseName) + '</span>' : '<span class="badge text-bg-light border">not created</span>') +
      (canCopy && !has ? '<button type="button" class="btn btn-sm btn-primary" data-act="copy" data-confirm="Create ' + esc(name) + ' in ' + esc(d.target.databaseName) + ' (' + esc(d.target.environment) + ')? The original procedure is not changed.">Create copy in ' + esc(d.target.databaseName) + '</button>' : '') +
      (canCopy && has ? '<button type="button" class="btn btn-sm btn-outline-danger" data-act="drop-copy" data-confirm="Drop ' + esc(name) + '? The original is not touched.">Drop copy</button>' : '') +
      '<button type="button" class="btn btn-sm btn-outline-secondary" data-act="compare">Compare both</button>' +
      '<a class="btn btn-sm btn-outline-secondary" href="/api/profiler/fixes/' + f.id + '/compare.html">⬇ Differences (HTML)</a>' +
      '<a class="btn btn-sm btn-outline-secondary" href="/api/profiler/fixes/' + f.id + '/scripts.sql">⬇ Scripts (.sql)</a></div>' +
      '<div class="text-muted mt-1">The copy is the fixed version as a separate procedure in the same database, so both can be run side by side with the same parameters. The HTML file shows both versions and every difference; the .sql file holds the copy, forward and rollback scripts.</div>' +
      '<div id="pfx-cmp-' + f.id + '" class="mt-2"></div></div>';
  }

  function render(el, id, opt) {
    clearTimeout(timers[el.id]);
    el.innerHTML = '<div class="text-muted small">Loading fix #' + id + '…</div>';
    PF.get('/fixes/' + id).then(function (d) { draw(el, d, opt); if (d.fix.state === 'Testing') timers[el.id] = setTimeout(function () { render(el, id, opt); }, 4000); })
      .catch(function (e) { PF.err(el, e); });
  }

  function draw(el, d, opt) {
    var f = d.fix, c = d.candidate, R = d.rights, mode = opt.mode, can = function (a) { return d.actions.indexOf(a) >= 0; };
    var latestRun = d.runs.find(function (r) { return c && r.candidateId === c.id; });
    var html = '<section class="card p-3 mb-3" aria-labelledby="pfx-h-' + f.id + '">' +
      '<div class="d-flex flex-wrap justify-content-between gap-2"><h2 class="h5 mb-1" id="pfx-h-' + f.id + '">Fix #' + f.id + ' · ' + esc(f.schemaName + '.' + f.procName) + '</h2>' +
      '<div><span data-fix-state="' + esc(f.state) + '">' + PF.state(f.state) + '</span> ' + PF.sev(f.severity) + ' ' + PF.env(d.target.environment) + '</div></div>' +
      '<div class="small text-muted mb-2">' + esc(d.target.server || '') + ' / <b>' + esc(d.target.databaseName) + '</b> · created ' + PF.time(f.createdUtc) + ' by ' + esc(f.createdBy || '') + ' · updated ' + PF.time(f.updatedUtc) + '</div>' +
      steps(f.state) +
      (d.call ? '<div class="border rounded p-2 mb-2 small"><b>From captured call #' + d.call.id + '</b> ' + PF.status(d.call.status) + ' · ' + PF.time(d.call.utc) + ' · ' + PF.ms(d.call.durationUs) + ' ms · reads ' + PF.num(d.call.reads) +
        (d.call.path ? '<div><b>Path:</b> ' + esc(d.call.path) + '</div>' : '') + (d.call.paramsRedacted ? '<div><code>' + esc(d.call.paramsRedacted) + '</code></div>' : '') +
        ' <a href="/Profiler?session=' + d.call.sessionId + '&target=' + d.target.id + '">open the trace</a></div>' : '') +
      '<details class="mb-2"' + (mode === 'review' ? '' : ' open') + '><summary class="fw-semibold small">Findings (' + d.findings.length + ')</summary>' + d.findings.map(function (x) {
        return '<div class="small border-start ps-2 my-1">' + PF.sev(x.severity) + ' <b>' + esc(x.ruleId) + ' v' + x.ruleVersion + '</b> ' + esc(x.title) + ' <span class="badge text-bg-light border">' + esc(x.confidence) + '</span>' + (x.line ? ' line ' + x.line : '') + '<div>' + esc(x.evidence) + '</div><div class="text-muted">Validation: ' + esc(x.validation) + '</div></div>';
      }).join('') + '</details>';

    // ---------------- candidate
    if (!c) {
      html += '<div class="alert alert-secondary small">No candidate yet. ' + (f.state === 'Manual Fix Required' ? 'These findings have no automatic rewrite (automatic fixes exist for SPD001 SET NOCOUNT ON and SPD002 YEAR() on a date column). Edit the procedure below: it is already filled in with TODO notes at the lines to change. It then goes through the same tests and review.' : '') + '</div>';
    } else {
      html += '<h3 class="h6 mt-2">Candidate v' + c.version + ' <span class="badge text-bg-light border">' + esc(c.kind === 'auto' ? 'generated (AST rules)' : 'written by a developer') + '</span> <span class="small text-muted">' + esc(c.author || '') + ' · ' + PF.time(c.createdUtc) + '</span></h3>' +
        (c.liveMatchesOriginal === false && c.liveMatchesProposed !== true ? '<div class="alert alert-warning py-2 small">⚠ The live procedure no longer matches the original this candidate was made from. Applying is blocked; make a new candidate.</div>' : '') +
        '<pre class="pf-pre small">' + esc(c.explanation) + '</pre>' + copyBar(d, f, c) +
        '<ul class="nav nav-tabs small" role="tablist">' +
        ['Diff', 'Checks', 'Forward script', 'Rollback script', 'Expectations'].map(function (t, i) { return '<li class="nav-item" role="presentation"><button class="nav-link' + (i === 0 ? ' active' : '') + ' no-busy" type="button" role="tab" data-bs-toggle="tab" data-bs-target="#pfx-' + f.id + '-t' + i + '" aria-selected="' + (i === 0) + '">' + t + '</button></li>'; }).join('') + '</ul>' +
        '<div class="tab-content border border-top-0 rounded-bottom p-2 mb-2">' +
        '<div class="tab-pane fade show active" id="pfx-' + f.id + '-t0" role="tabpanel">' + PF.diff(c.diff) + '</div>' +
        '<div class="tab-pane fade" id="pfx-' + f.id + '-t1" role="tabpanel">' + checks(c.checks) + '<div class="small text-muted mt-1">Original hash <code>' + esc(c.originalHash.slice(0, 16)) + '…</code> · proposed <code>' + esc(c.proposedHash.slice(0, 16)) + '…</code> · live <code>' + esc((d.liveHash || 'unreadable').slice(0, 16)) + '</code></div></div>' +
        '<div class="tab-pane fade" id="pfx-' + f.id + '-t2" role="tabpanel"><div class="text-end mb-1">' + PF.copyBtn('pfx-fw-' + f.id) + '</div><pre class="pf-pre small" id="pfx-fw-' + f.id + '">' + esc(c.forwardScript) + '</pre></div>' +
        '<div class="tab-pane fade" id="pfx-' + f.id + '-t3" role="tabpanel"><div class="text-end mb-1">' + PF.copyBtn('pfx-rb-' + f.id) + '</div><pre class="pf-pre small" id="pfx-rb-' + f.id + '">' + esc(c.rollbackScript) + '</pre><div class="small text-muted">Limitation: ' + esc(c.rollbackLimits) + '</div></div>' +
        '<div class="tab-pane fade small" id="pfx-' + f.id + '-t4" role="tabpanel"><div><b>Benefits:</b> ' + esc(c.expectations.benefits) + '</div><div><b>Risks:</b> ' + esc(c.expectations.risks) + '</div><div><b>Validation:</b> ' + esc(c.expectations.validation) + '</div><div><b>Required permissions:</b> ' + esc(c.expectations.permissions) + '</div></div>' +
        '</div>';
    }

    // ---------------- workspace: author the candidate and tests
    if (mode === 'workspace') {
      var canEditCand = R['profiler.edit'] && can('candidate');
      if (canEditCand) {
        var hasAuto = d.findings.some(function (x) { return x.fixSupport === 'auto'; });
        html += '<details class="mb-2"' + (!c ? ' open' : '') + '><summary class="fw-semibold small">Write or edit the candidate</summary>' +
          (hasAuto ? '<button type="button" class="btn btn-sm btn-outline-primary my-2" data-act="generate">Generate candidate with the automated rules</button>' : '') +
          '<label class="form-label small mb-1 d-block" for="pfx-def-' + f.id + '">Proposed definition (the whole CREATE/ALTER PROCEDURE; parameters, name and options must stay the same)</label>' +
          '<textarea id="pfx-def-' + f.id + '" class="form-control form-control-sm font-monospace" rows="18" spellcheck="false">' + esc(c ? c.proposedDefinition : (d.draft || '')) + '</textarea>' +
          (!c && d.draft ? '<div class="form-text">The current definition is filled in, with a <code>-- TODO [rule]</code> comment above every line a finding points at. Make the change, then save; the TODO comments may stay or go.</div>' : '') +
          (!c ? '<div class="form-text">Paste the procedure definition and change it. The original appears after the first candidate.</div>' : '') +
          '<label class="form-label small mb-1 mt-2" for="pfx-exp-' + f.id + '">Explanation: what changes, which finding it addresses</label><textarea id="pfx-exp-' + f.id + '" class="form-control form-control-sm" rows="3"></textarea>' +
          '<button type="button" class="btn btn-sm btn-primary mt-2" data-act="save-candidate">Save as new candidate version</button></details>';
      }
      var casesEditable = R['profiler.edit'] && ['Investigating', 'Manual Fix Required', 'Candidate Ready', 'Test Failed', 'Detected'].indexOf(f.state) >= 0;
      html += '<h3 class="h6 mt-3">Test cases <span class="small text-muted">(reviewed inputs; run against a non-production database)</span></h3>' +
        (d.cases.length === 0 ? '<div class="small text-muted">No test case yet. Add representative and edge-case parameter values.</div>' :
          '<div class="table-responsive"><table class="table table-sm small"><thead><tr><th>Name</th><th>Parameters (JSON)</th><th>Check query</th><th>Order</th><th>Rollback</th><th></th></tr></thead><tbody>' +
          d.cases.map(function (t) { return '<tr><td>' + esc(t.name) + '</td><td><code>' + esc(t.paramsJson) + '</code></td><td><code>' + esc(t.checkQuery || '') + '</code></td><td>' + (t.orderSensitive ? 'compared in order' : 'any order') + '</td><td>' + (t.rollbackAfterRun ? 'yes' : '<span class="text-warning">no</span>') + '</td><td>' + (casesEditable ? '<button type="button" class="btn btn-link btn-sm text-danger p-0" data-act="del-case" data-case="' + t.id + '" data-confirm="Remove this test case?">Remove</button>' : '') + '</td></tr>'; }).join('') + '</tbody></table></div>') +
        (casesEditable ? '<details class="mb-2"><summary class="small">Add a test case</summary><div class="row g-2 mt-1">' +
          '<div class="col-md-3"><label class="form-label small mb-0" for="pfx-cn-' + f.id + '">Name</label><input id="pfx-cn-' + f.id + '" class="form-control form-control-sm" placeholder="typical customer" /></div>' +
          '<div class="col-md-5"><label class="form-label small mb-0" for="pfx-cp-' + f.id + '">Parameters JSON</label><input id="pfx-cp-' + f.id + '" class="form-control form-control-sm font-monospace" placeholder=\'{"@CustomerId": 42, "@Year": 2024}\' /></div>' +
          '<div class="col-md-4"><label class="form-label small mb-0" for="pfx-cq-' + f.id + '">Check query (read-only, optional)</label><input id="pfx-cq-' + f.id + '" class="form-control form-control-sm font-monospace" placeholder="SELECT COUNT(*) FROM dbo.Orders" /></div>' +
          '<div class="col-12 d-flex flex-wrap gap-3 align-items-center small"><div class="form-check"><input class="form-check-input" type="checkbox" id="pfx-co-' + f.id + '" /><label class="form-check-label" for="pfx-co-' + f.id + '">Row order is part of the contract</label></div>' +
          '<div class="form-check"><input class="form-check-input" type="checkbox" id="pfx-cr-' + f.id + '" checked /><label class="form-check-label" for="pfx-cr-' + f.id + '">Roll back after each run</label></div>' +
          '<button type="button" class="btn btn-sm btn-outline-primary" data-act="add-case">Add test case</button></div></div>' +
          '<div class="form-text">Rolling back limits changes to the test database; it does not undo external side effects (e-mail, linked servers, sequences, identity values, files). Captured production calls are never replayed automatically.</div></details>' : '');
      if (R['profiler.edit'] && c && can('test-start')) {
        html += '<div class="d-flex flex-wrap gap-2 align-items-end mt-2"><div><label class="form-label small mb-0" for="pfx-tt-' + f.id + '">Test database (non-production only)</label><select id="pfx-tt-' + f.id + '" class="form-select form-select-sm">' +
          '<option value="">Choose…</option>' + d.testTargets.map(function (t) { return '<option value="' + t.id + '">' + esc(t.databaseName) + ' (' + esc(t.environment) + ')' + (t.id === d.target.id ? ' · the fix\'s own database' : '') + '</option>'; }).join('') + '</select></div>' +
          '<button type="button" class="btn btn-sm btn-success" data-act="test"' + (d.cases.length ? '' : ' disabled title="Add a test case first"') + '>Run comparison test</button></div>' +
          (d.testTargets.length === 0 ? '<div class="small text-danger">No non-production database registered. Add a restored copy on the SQL Profiler page with environment Development, Test or Staging.</div>' : '');
      }
      if (f.state === 'Awaiting Review') html += '<div class="alert alert-info small mt-2 mb-0">Test passed. The fix is in the <a href="/Profiler/Review?fix=' + f.id + '">Fix Review</a> queue.</div>';
    }

    // ---------------- tests
    if (d.runs.length) html += '<h3 class="h6 mt-3">Test evidence</h3>' + d.runs.slice(0, mode === 'history' ? 50 : 3).map(runView).join('');

    // ---------------- review / deploy actions
    if (mode === 'review') {
      var acts = [];
      var tested = latestRun && latestRun.passed;
      if (R['profiler.review'] && R['profiler.deploy'] && can('approve')) acts.push('<button type="button" class="btn btn-sm btn-success" data-act="approve-apply"' + (tested ? '' : ' disabled title="No passed test run for this candidate"') + '>✔ Approve and apply</button>');
      if (R['profiler.review'] && can('approve')) acts.push('<button type="button" class="btn btn-sm btn-outline-success" data-act="review" data-review="approve"' + (tested ? '' : ' disabled title="No passed test run for this candidate"') + '>Approve only</button>');
      if (R['profiler.review'] && can('request-changes')) acts.push('<button type="button" class="btn btn-sm btn-outline-warning" data-act="review" data-review="request-changes">Request changes</button>');
      if (R['profiler.review'] && can('reject')) acts.push('<button type="button" class="btn btn-sm btn-outline-danger" data-act="review" data-review="reject">Reject</button>');
      if (R['profiler.deploy'] && can('applied')) acts.push('<button type="button" class="btn btn-sm btn-danger" data-act="apply">Apply to ' + esc(d.target.databaseName) + '…</button>');
      if ((R['profiler.deploy'] || R['profiler.review']) && ['Applied', 'Verifying', 'Verification Failed'].indexOf(f.state) >= 0) acts.push('<button type="button" class="btn btn-sm btn-outline-primary" data-act="verify">Run post-deployment checks</button>');
      if (R['profiler.review'] && can('accept')) acts.push('<button type="button" class="btn btn-sm btn-success" data-act="accept">Accept: mark Done</button>');
      if (R['profiler.review'] && can('verify-reject')) acts.push('<button type="button" class="btn btn-sm btn-outline-danger" data-act="verify-reject">Reject verification</button>');
      if (R['profiler.rollback'] && can('rolled-back')) acts.push('<button type="button" class="btn btn-sm btn-outline-dark" data-act="rollback">Roll back…</button>');
      if (R['profiler.edit'] && can('reopen')) acts.push('<button type="button" class="btn btn-sm btn-outline-secondary" data-act="reopen">Reopen</button>');
      html += '<h3 class="h6 mt-3">Decision</h3>' +
        '<label class="form-label small mb-1" for="pfx-note-' + f.id + '">Reviewer note</label><textarea id="pfx-note-' + f.id + '" class="form-control form-control-sm mb-2" rows="2" placeholder="Required for reject, request changes and rejecting a verification"></textarea>' +
        (acts.length ? '<div class="d-flex flex-wrap gap-2">' + acts.join('') + '</div>' : '<div class="small text-muted">No action available to you in this state.</div>') +
        '<div class="small text-muted mt-1">Applying is automatic: a backup copy of the current procedure is created in the same database (<code>' + esc(f.procName) + '__bak_&lt;time&gt;</code>), the change is applied in one transaction, and post-deployment checks run. The live definition must still match the tested original. Done needs a reviewer\'s acceptance.</div>' +
        '<div id="pfx-apply-' + f.id + '" class="border border-danger rounded p-2 mt-2 d-none"><div class="small mb-1">Apply to <b>' + esc(d.target.server || '') + ' / ' + esc(d.target.databaseName) + '</b> ' + PF.env(d.target.environment) + ': backup procedure first, then the change, then checks.' + (d.target.environment === 'Production' ? ' Production: type the database name to confirm.' : '') + '</div>' +
        '<div class="row g-2">' + (d.target.environment === 'Production' ? '<div class="col-md-6"><label class="form-label small mb-0" for="pfx-cdb-' + f.id + '">Database name</label><input id="pfx-cdb-' + f.id + '" class="form-control form-control-sm" autocomplete="off" /></div>' : '') +
        '<div class="col-md-4 d-flex align-items-end"><button type="button" class="btn btn-sm btn-danger w-100" data-act="apply-go">Apply now</button></div></div></div>' +
        '<div id="pfx-rb-box-' + f.id + '" class="border border-dark rounded p-2 mt-2 d-none"><div class="small mb-1">Rollback restores the stored original definition on <b>' + esc(d.target.databaseName) + '</b>, only if the live procedure is still the applied candidate. Type the database name.</div>' +
        '<div class="d-flex gap-2"><label class="visually-hidden" for="pfx-rdb-' + f.id + '">Database name</label><input id="pfx-rdb-' + f.id + '" class="form-control form-control-sm" autocomplete="off" placeholder="database name" /><button type="button" class="btn btn-sm btn-dark" data-act="rollback-go">Roll back now</button></div></div>';
    }

    // ---------------- deployments and history
    if (d.deployments.length) html += '<h3 class="h6 mt-3">Deployments</h3><div class="table-responsive"><table class="table table-sm small"><thead><tr><th>When</th><th>Kind</th><th>Database</th><th>By</th><th>Outcome</th><th>Backup procedure</th><th>Hash before → after</th><th>Checks</th></tr></thead><tbody>' +
      d.deployments.map(function (x) {
        var ch = null; try { ch = x.checks ? JSON.parse(x.checks) : null; } catch (e) { }
        return '<tr><td>' + PF.time(x.utc) + '</td><td>' + esc(x.kind) + '</td><td>' + esc(x.databaseName) + ' ' + PF.env(x.environment) + '</td><td>' + esc(x.by || '') + '</td><td>' + esc(x.outcome) + (x.error ? '<div class="text-danger">' + esc(x.error) + '</div>' : '') + '</td><td>' + (x.backupName ? '<code>' + esc(x.backupName) + '</code>' : '') + '</td><td><code>' + esc((x.hashBefore || '').slice(0, 10)) + '</code> → <code>' + esc((x.hashAfter || '').slice(0, 10)) + '</code></td><td>' + (ch && ch.checks ? checks(ch.checks) : '') + '</td></tr>';
      }).join('') + '</tbody></table></div>';
    html += '<details class="mt-2"' + (mode === 'history' ? ' open' : '') + '><summary class="fw-semibold small">History (' + d.events.length + ' entries)</summary><ul class="pf-timeline small mt-2">' + d.events.slice().reverse().map(function (e) {
      return '<li><div><b>' + esc(e.action) + '</b> ' + (e.fromState !== e.toState ? esc(e.fromState || '') + ' → ' + PF.state(e.toState) : '') + '</div><div class="text-muted">' + PF.time(e.utc) + ' · ' + esc(e.userName || 'system') + (e.environment ? ' · ' + esc(e.environment) : '') + (e.candidateId ? ' · candidate #' + e.candidateId : '') + '</div>' + (e.note ? '<div>' + esc(e.note) + '</div>' : '') + '</li>';
    }).join('') + '</ul></details>';
    if (d.versions.length > 1) html += '<details class="small"><summary>Candidate versions (' + d.versions.length + ')</summary><ul>' + d.versions.map(function (v) { return '<li>v' + v.version + ' · ' + esc(v.kind) + ' · ' + esc(v.author || '') + ' · ' + PF.time(v.createdUtc) + ' · <code>' + esc(v.proposedHash.slice(0, 12)) + '</code></li>'; }).join('') + '</ul></details>';
    html += '</section>';
    el.innerHTML = html;
    el.onclick = function (e) { act(e, el, d, opt); };
  }

  function act(e, el, d, opt) {
    var b = e.target.closest('[data-act]'); if (!b) return;
    var f = d.fix, id = f.id, a = b.getAttribute('data-act'), v = function (x) { var n = document.getElementById(x + '-' + id); return n ? n.value : ''; };
    var done = function (msg) { if (msg) PF.toast(msg); render(el, id, opt); if (opt.onChange) opt.onChange(); };
    var fail = function (err) { PF.toast(err.message, 'danger'); if (a === 'apply-go') render(el, id, opt); };   // "approve and apply" may have approved before the apply was refused
    var p;
    switch (a) {
      case 'generate': p = PF.post('/fixes/' + id + '/generate').then(function (r) { done('Candidate v' + r.version + ' generated.'); }); break;
      case 'save-candidate': p = PF.post('/fixes/' + id + '/candidate', { definition: v('pfx-def'), explanation: v('pfx-exp') }).then(function (r) { done('Candidate v' + r.version + ' saved.'); }); break;
      case 'add-case':
        var params; try { params = JSON.parse(v('pfx-cp') || '{}'); } catch (x) { return PF.toast('Parameters must be JSON, for example {"@Id": 5}.', 'danger'); }
        p = PF.post('/fixes/' + id + '/cases', { name: v('pfx-cn'), params: params, checkQuery: v('pfx-cq'), orderSensitive: document.getElementById('pfx-co-' + id).checked, rollbackAfterRun: document.getElementById('pfx-cr-' + id).checked }).then(function () { done('Test case added.'); }); break;
      case 'del-case': p = PF.api('DELETE', '/fixes/' + id + '/cases/' + b.getAttribute('data-case')).then(function () { done(); }); break;
      case 'test': p = PF.post('/fixes/' + id + '/test', { testTargetId: +v('pfx-tt') }).then(function () { done('Test queued.'); }); break;
      case 'review':
        var r = b.getAttribute('data-review');
        if (r === 'approve' && !confirm('Approve candidate v' + d.candidate.version + '? Approval does not change the database.')) return;
        p = PF.post('/fixes/' + id + '/review', { action: r, note: v('pfx-note') }).then(function () { done('Recorded.'); }); break;
      case 'apply': case 'approve-apply':
        var box = document.getElementById('pfx-apply-' + id); box.dataset.mode = a; box.classList.remove('d-none');
        var inp = document.getElementById('pfx-cdb-' + id); if (inp) inp.focus(); return;
      case 'apply-go':
        var mode2 = document.getElementById('pfx-apply-' + id).dataset.mode;
        p = PF.post('/fixes/' + id + (mode2 === 'approve-apply' ? '/approve-apply' : '/apply'), { database: v('pfx-cdb'), note: v('pfx-note') }).then(function (r) { done(r.message); }); break;
      case 'verify': p = PF.post('/fixes/' + id + '/verify').then(function (r) { done(r.message); }); break;
      case 'accept': if (!confirm('Accept the deployment for ' + d.target.environment + ' and mark the fix Done?')) return; p = PF.post('/fixes/' + id + '/accept', { note: v('pfx-note') }).then(function () { done('Done.'); }); break;
      case 'verify-reject': p = PF.post('/fixes/' + id + '/reject-verification', { note: v('pfx-note') }).then(function () { done('Verification rejected.'); }); break;
      case 'rollback': document.getElementById('pfx-rb-box-' + id).classList.toggle('d-none'); document.getElementById('pfx-rdb-' + id).focus(); return;
      case 'rollback-go': p = PF.post('/fixes/' + id + '/rollback', { database: v('pfx-rdb') }).then(function (r) { done(r.message); }); break;
      case 'copy': p = PF.post('/fixes/' + id + '/copy').then(function (r) { done(r.message); }); break;
      case 'drop-copy': p = PF.api('DELETE', '/fixes/' + id + '/copy').then(function (r) { done(r.message); }); break;
      case 'compare':
        var box2 = document.getElementById('pfx-cmp-' + id); box2.innerHTML = '<span class="text-muted">Reading both procedures…</span>';
        p = PF.get('/fixes/' + id + '/compare').then(function (r) {
          box2.innerHTML = '<div class="mb-1"><b>' + esc(r.original) + '</b> (' + (r.live ? 'live' : 'stored text') + ') vs <b>' + esc(r.copy) + '</b> (' + (r.copyExists ? 'live copy' : 'candidate text: create the copy to compare live') + ') · ' + r.changed + ' changed line(s)</div>' +
            PF.diff(r.diff) + '<details class="mt-1"><summary>Unified diff</summary><div class="text-end">' + PF.copyBtn('pfx-uni-' + id) + '</div><pre class="pf-pre" id="pfx-uni-' + id + '">' + esc(r.unified) + '</pre></details>';
        }); break;
      case 'reopen': p = PF.post('/fixes/' + id + '/reopen', { note: v('pfx-note') }).then(function () { done('Reopened.'); }); break;
      default: return;
    }
    PF.busy(b, p.catch(fail));
  }

  window.PFX = { render: render };
})();
