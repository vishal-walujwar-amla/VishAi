/* SP Diagnostics: run an analysis, read findings next to the definition, prepare a fix and work on it (candidate, test cases, test runs). */
(function () {
  var $ = function (id) { return document.getElementById(id); };
  var esc = PF.esc, rights = {};

  function loadTargets() {
    return PF.get('/targets').then(function (list) {
      $('pd-target').innerHTML = '<option value="">Choose…</option>' + list.map(function (t) { return '<option value="' + t.id + '">' + esc(t.databaseName) + ' · ' + esc(t.server) + ' · ' + esc(t.environment) + '</option>'; }).join('');
    });
  }
  $('pd-target').addEventListener('change', onTarget);
  function onTarget() {
    var t = $('pd-target').value; $('pd-proc-list').innerHTML = ''; $('pd-session').innerHTML = '<option value="">None</option>';
    if (!t) return Promise.resolve();
    PF.get('/targets/' + t + '/procedures').then(function (l) { $('pd-proc-list').innerHTML = l.map(function (p) { return '<option value="' + esc(p.name) + '"></option>'; }).join(''); }).catch(function () { });
    loadHistory(t);
    return PF.get('/sessions?targetId=' + t).then(function (l) {
      $('pd-session').innerHTML = '<option value="">None</option>' + l.filter(function (s) { return s.eventsKept > 0; }).map(function (s) { return '<option value="' + s.id + '">' + esc(s.name) + ' · ' + s.eventsKept + ' events</option>'; }).join('');
    });
  }
  function loadHistory(t) {
    PF.get('/analyses?targetId=' + t).then(function (l) {
      $('pd-history').innerHTML = l.length === 0 ? '<span class="text-muted">None yet.</span>' : '<ul class="mb-0">' + l.map(function (a) {
        return '<li><a href="?analysis=' + a.id + '" data-analysis="' + a.id + '">#' + a.id + ' ' + esc(a.procedure) + '</a> · ' + PF.time(a.utc) + ' · ' + esc(a.by || '') + ' · ' + a.findings + ' finding(s)' + (a.sessionId ? ' · with capture #' + a.sessionId : '') + '</li>';
      }).join('') + '</ul>';
    });
  }
  $('pd-history').addEventListener('click', function (e) { var a = e.target.closest('[data-analysis]'); if (a) { e.preventDefault(); show(+a.getAttribute('data-analysis')); } });

  $('pd-run').addEventListener('click', function () {
    var b = this;
    if (!rights['profiler.analyze']) return PF.toast('Running an analysis needs the profiler analyze permission.', 'warning');
    $('pd-out').innerHTML = '<div class="text-muted small">Reading the definition, metadata, plan cache, Query Store and captured evidence…</div>';
    PF.busy(b, PF.post('/analyze', { targetId: +$('pd-target').value, procedure: $('pd-proc').value, sessionId: $('pd-session').value ? +$('pd-session').value : null })
      .then(function (r) { setUrl('analysis', r.id); show(r.id); loadHistory($('pd-target').value); }).catch(function (e) { PF.err($('pd-out'), e); }));
  });

  function setUrl(k, v) { var u = new URL(location.href); u.searchParams.delete('analysis'); u.searchParams.delete('fix'); if (v) u.searchParams.set(k, v); window.history.replaceState(null, '', u); }

  /** The captured call this analysis is about (opened with ?session=&call= from SQL Profiler). */
  function callPanel() {
    var sid = PF.qs('session'), cid = PF.qs('call');
    if (!sid || !cid) return Promise.resolve('');
    return PF.get('/sessions/' + sid + '/calls/' + cid).then(function (d) {
      var c = d.call;
      return '<div class="border rounded p-2 mb-2 small" aria-label="Captured call"><b>Captured call #' + c.id + '</b> ' + PF.status(c.status) + ' · ' + PF.time(c.utc) + ' · ' + PF.ms(c.durationUs) + ' ms · CPU ' + PF.ms(c.cpuUs) + ' ms · reads ' + PF.num(c.reads) +
        (c.path ? '<div><b>Path:</b> ' + esc(c.path) + '</div>' : '') + (c.paramsRedacted ? '<div><b>Call:</b> <code>' + esc(c.paramsRedacted) + '</code></div>' : '') +
        (c.errorSummary ? '<div class="text-danger">' + esc(c.errorSummary) + '</div>' : '') +
        '<div class="text-muted">A fix prepared here uses this call\'s parameter values as its first test case (if you may see raw values) and is tested automatically on a non-production copy when one is registered.</div></div>';
    }).catch(function () { return ''; });
  }

  function show(id) {
    $('pd-fix').innerHTML = '';
    Promise.all([PF.get('/analyses/' + id), callPanel()]).then(function (all) {
      var d = all[0], cp = all[1];
      var a = d.analysis, s = d.summary, f = d.findings;
      var hl = {}; f.forEach(function (x) { if (x.line) hl[x.line] = (hl[x.line] ? hl[x.line] + ', ' : '') + x.ruleId; });
      $('pd-out').innerHTML =
        '<section class="card p-3 mb-3" aria-labelledby="pd-a-h"><div class="d-flex flex-wrap justify-content-between gap-2"><h2 class="h5 mb-1" id="pd-a-h">' + esc(a.schemaName + '.' + a.procName) + ' <span class="small text-muted">analysis #' + a.id + '</span></h2>' +
        '<div class="small text-muted">' + esc(a.engineVersion) + ' · ' + PF.time(a.utc) + ' · ' + esc(a.by || '') + '</div></div>' +
        cp + (a.unsupported ? '<div class="alert alert-warning py-2 small mb-2">' + esc(a.unsupported) + ' Findings stay actionable as manual work.</div>' : '') +
        '<div class="small mb-2">Evidence used: ' + s.executions + ' captured execution(s), ' + s.statements + ' captured statement(s), ' + s.cachedStatements + ' plan-cache statement(s) <span class="text-muted">(aggregated)</span>, ' + s.queryStorePlans + ' Query Store plan(s) <span class="text-muted">(aggregated history)</span>; tables: ' + esc((s.referencedTables || []).join(', ') || 'none') + '.</div>' +
        (s.notEvaluated && s.notEvaluated.length ? '<details class="small mb-2"><summary>Not evaluated (' + s.notEvaluated.length + ')</summary><ul class="mb-0">' + s.notEvaluated.map(function (x) { return '<li>' + esc(x) + '</li>'; }).join('') + '</ul></details>' : '') +
        (d.fixes.length ? '<div class="small mb-2">Fixes from this analysis: ' + d.fixes.map(function (x) { return '<a href="?fix=' + x.id + '" data-openfix="' + x.id + '">#' + x.id + '</a> ' + PF.state(x.state); }).join(' · ') + '</div>' : '') +
        '<div class="row g-3"><div class="col-xl-6">' +
        (f.length === 0 ? '<div class="alert alert-success small">No rule matched. That is not a guarantee of good performance; it means none of the catalogued conditions was found with the available evidence.</div>' :
          '<div class="d-flex justify-content-between align-items-center mb-1"><span class="small fw-semibold">' + f.length + ' finding(s)</span>' +
          (rights['profiler.edit'] || rights['profiler.analyze'] ? '<button type="button" class="btn btn-sm btn-primary" id="pd-mkfix" data-analysis="' + a.id + '" disabled>Prepare fix from selected</button>' : '') + '</div>' +
          f.map(function (x) {
            return '<div class="card pf-finding ' + esc(x.severity) + ' p-2 mb-2"><div class="d-flex gap-2 align-items-start"><input class="form-check-input mt-1" type="checkbox" data-finding="' + x.id + '" aria-label="Select finding ' + esc(x.ruleId) + '" />' +
              '<div class="flex-grow-1"><div>' + PF.sev(x.severity) + ' <span class="badge ' + (x.confidence === 'Confirmed' ? 'text-bg-dark' : 'text-bg-light border') + '">' + esc(x.confidence) + '</span> <b>' + esc(x.title) + '</b> <span class="small text-muted">' + esc(x.ruleId) + ' v' + x.ruleVersion + '</span>' +
              (x.line ? ' <a href="#pf-l' + x.line + '" class="small">line ' + x.line + '</a>' : '') + '</div>' +
              '<div class="small mt-1">' + esc(x.evidence) + '</div><div class="small text-muted">Evidence: ' + esc(x.evidenceKind) + ' · Fix: <b>' + (x.fixSupport === 'auto' ? 'automated candidate supported' : x.fixSupport === 'manual' ? 'manual fix required' : 'information only') + '</b></div>' +
              '<details class="small mt-1"><summary>Recommendation, trade-offs, validation</summary><div><b>Recommendation:</b> ' + esc(x.recommendation) + '</div>' + (x.tradeoffs ? '<div><b>Trade-offs:</b> ' + esc(x.tradeoffs) + '</div>' : '') + '<div><b>Validation:</b> ' + esc(x.validation) + '</div></details></div></div></div>';
          }).join('')) +
        '</div><div class="col-xl-6"><div class="small fw-semibold mb-1">Definition' + (d.definitionNote ? ' <span class="text-warning">· ' + esc(d.definitionNote) + '</span>' : '') + '</div>' + (d.definition ? PF.code(d.definition, hl) : '<div class="text-muted small">Not available.</div>') + '</div></div></section>';
    }).catch(function (e) { PF.err($('pd-out'), e); });
  }

  $('pd-out').addEventListener('change', function (e) {
    if (!e.target.closest('[data-finding]')) return;
    var b = $('pd-mkfix'); if (b) b.disabled = document.querySelectorAll('[data-finding]:checked').length === 0;
  });
  $('pd-out').addEventListener('click', function (e) {
    var o = e.target.closest('[data-openfix]'); if (o) { e.preventDefault(); openFix(+o.getAttribute('data-openfix')); return; }
    var b = e.target.closest('#pd-mkfix'); if (!b) return;
    var ids = Array.prototype.map.call(document.querySelectorAll('[data-finding]:checked'), function (c) { return +c.getAttribute('data-finding'); });
    var callId = PF.qs('call') ? +PF.qs('call') : null;
    PF.busy(b, PF.post('/fixes', { analysisId: +b.getAttribute('data-analysis'), findingIds: ids, callId: callId }).then(function (r) {
      PF.toast('Fix #' + r.id + ': ' + r.state + (r.testRun ? ' (test with the captured call\'s values started automatically)' : ''));
      openFix(r.id);
    }).catch(function (e) { PF.toast(e.message, 'danger'); }));
  });

  function openFix(id) {
    setUrl('fix', id);
    PFX.render($('pd-fix'), id, { mode: 'workspace', onChange: function () { } });
    setTimeout(function () { $('pd-fix').scrollIntoView({ behavior: 'smooth', block: 'start' }); }, 300);
  }

  $('pd-rules-link').addEventListener('click', function (e) {
    e.preventDefault(); var el = $('pd-rules'); el.classList.toggle('d-none'); if (el.dataset.loaded) return;
    PF.get('/rules').then(function (r) {
      el.dataset.loaded = '1';
      el.innerHTML = '<h2 class="h6">Rule catalog <span class="small text-muted">' + esc(r.engine) + ' · fixes ' + esc(r.fixEngine) + '</span></h2><div class="table-responsive"><table class="table table-sm small"><thead><tr><th>Rule</th><th>Category</th><th>Title</th><th>Detects</th><th>Evidence</th><th>Fix</th></tr></thead><tbody>' +
        r.rules.map(function (x) { return '<tr><td>' + esc(x.id) + ' v' + x.version + '</td><td>' + esc(x.category) + '</td><td>' + esc(x.title) + '</td><td>' + esc(x.detects) + '</td><td>' + esc(x.evidence) + '</td><td>' + (x.fix === 'auto' ? '<b>automated</b>' : x.fix === 'manual' ? 'manual' : 'info') + '</td></tr>'; }).join('') + '</tbody></table></div>';
    });
  });

  PF.get('/me').then(function (r) {
    rights = r;
    return loadTargets();
  }).then(function () {
    var t = PF.qs('target'), p = PF.qs('proc'), s = PF.qs('session'), a = PF.qs('analysis'), f = PF.qs('fix');
    if (t) { $('pd-target').value = t; onTarget().then(function () { if (s) $('pd-session').value = s; }); }
    if (p) $('pd-proc').value = p;
    if (a) show(+a);
    else if (t && p && PF.qs('call') && rights['profiler.analyze']) setTimeout(function () { $('pd-run').click(); }, 600);
    if (f) openFix(+f);
  });
})();
