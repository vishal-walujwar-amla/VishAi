/* Azure Storage maintenance (administrators, Storage jobs and Bulk cleanup pages): queue sizes, queue reset, counters reset, run history cleanup.
   It lives in its own section after the page, so the page's own re-rendering never removes it. The storage audit trail is never deleted. */
(function () {
  var A = window.AZS; if (!A || !A.CAN.admin) return;
  var mode = A.root.dataset.mode; if (mode !== 'jobs' && mode !== 'cleanup') return;
  var esc = A.esc, num = A.num;
  var sec = document.createElement('section');
  sec.id = 'azs-maint'; sec.className = 'azs-card mt-3'; sec.setAttribute('aria-labelledby', 'azm-title');
  A.root.parentNode.insertBefore(sec, A.root.nextSibling);

  function q(name, x) {
    return '<div class="bc-kpi"><div class="text-muted small">' + esc(name) + '</div><div class="fw-semibold">' + num(x.queued) + ' queued · ' + num(x.running) + ' running</div>' +
      '<div class="azs-note">' + (x.oldestQueuedUtc ? 'oldest waiting since ' + esc(A.ago(x.oldestQueuedUtc)) : 'nothing waiting') + '</div></div>';
  }
  function draw(d) {
    var h = d.history;
    sec.innerHTML = '<div class="d-flex flex-wrap align-items-center gap-2 mb-2"><h5 class="mb-0 me-auto" id="azm-title">🛠 Maintenance</h5><button type="button" class="btn btn-sm btn-outline-secondary" id="azm-refresh">↻ Refresh</button></div>' +
      '<div id="azm-msg" role="status" aria-live="polite"></div>' +
      '<div class="bc-kpis mb-3">' + q('Scan queue (inventories, dry runs)', d.scan) + q('Delete queue', d['delete']) +
      '<div class="bc-kpi"><div class="text-muted small">Run history</div><div class="fw-semibold">' + num(h.finishedRuns) + ' finished runs · ' + num(h.items) + ' file rows</div><div class="azs-note">' + (h.oldestUtc ? 'oldest ' + esc(A.when(h.oldestUtc)) : 'empty') + ' · ' + num(h.failed) + ' failed</div></div>' +
      '<div class="bc-kpi"><div class="text-muted small">Overview counters</div><div class="fw-semibold">' + (d.countersSinceUtc ? 'since ' + esc(A.when(d.countersSinceUtc)) : 'last 7 days') + '</div><div class="azs-note">failed runs, reclaimed space, deleted files</div></div></div>' +
      '<div class="row g-3">' +
      '<div class="col-lg-4"><h6>Queue reset</h6><p class="azs-note mb-2">Stops the runs that are waiting, before they start. Running ones keep going unless ticked (they stop between files).</p>' +
      '<div class="d-flex flex-wrap gap-2 align-items-center mb-2"><select id="azm-scope" class="form-select form-select-sm w-auto" aria-label="Queue"><option value="all">Both queues</option><option value="scan">Scan queue</option><option value="delete">Delete queue</option></select>' +
      '<label class="form-check-label small"><input type="checkbox" class="form-check-input" id="azm-running"> also stop running runs</label></div>' +
      '<button type="button" class="btn btn-sm btn-outline-danger" id="azm-reset">Reset queue…</button></div>' +
      '<div class="col-lg-4"><h6>Counters reset</h6><p class="azs-note mb-2">The overview counters (failed runs, reclaimed space) start again from now. Runs and history are not changed.</p>' +
      '<button type="button" class="btn btn-sm btn-outline-warning" id="azm-counters">Reset counters</button></div>' +
      '<div class="col-lg-4"><h6>History cleanup</h6><p class="azs-note mb-2">Deletes finished runs and their file lists. The audit trail is always kept; runs younger than a day and dry runs a running delete uses are kept.</p>' +
      '<div class="d-flex flex-wrap gap-2 align-items-center mb-2"><label class="small" for="azm-days">Older than</label><input id="azm-days" type="number" min="1" max="3650" value="30" class="form-control form-control-sm" style="width:6rem"><span class="small">days</span>' +
      '<select id="azm-kind" class="form-select form-select-sm w-auto" aria-label="Kind of run"><option value="all">All kinds</option><option value="Preview">Dry runs</option><option value="Execute">Deletes</option><option value="Inventory">Inventories</option><option value="Cleanup">Scheduled cleanups</option><option value="Skipped">Skipped runs</option></select></div>' +
      '<button type="button" class="btn btn-sm btn-outline-danger" id="azm-clear">Delete history…</button></div></div>';
    wire();
  }
  function say(t, kind) { var m = document.getElementById('azm-msg'); if (m) m.innerHTML = t ? '<div class="alert alert-' + (kind || 'info') + ' py-1 small">' + esc(t) + '</div>' : ''; }
  function load() { return A.api('GET', '/maintenance').then(draw).catch(function (e) { sec.innerHTML = '<div class="text-danger small">' + esc(e.message) + '</div>'; }); }
  function wire() {
    document.getElementById('azm-refresh').onclick = load;
    document.getElementById('azm-reset').onclick = function () {
      var scope = document.getElementById('azm-scope').value, running = document.getElementById('azm-running').checked;
      var typed = prompt('Reset the ' + (scope === 'all' ? 'scan and delete queues' : scope + ' queue') + '?\n\nWaiting runs are stopped before they start' + (running ? ' and running runs are asked to stop' : '') + '.\n\nType RESET to confirm.');
      if (typed === null) return;
      A.api('POST', '/maintenance/queue/reset', { scope: scope, includeRunning: running, confirm: typed }).then(function (r) {
        load().then(function () { say(num(r.stopped) + ' waiting run(s) removed from the queue' + (r.stopping ? ', ' + num(r.stopping) + ' running run(s) stopping' : '') + '.', 'success'); });
      }).catch(function (e) { say(e.message, 'danger'); });
    };
    document.getElementById('azm-counters').onclick = function () {
      if (!confirm('Start the overview counters again from now? Runs and their history are not changed.')) return;
      A.api('POST', '/maintenance/counters/reset').then(function () { load().then(function () { say('Counters restarted from now.', 'success'); }); }).catch(function (e) { say(e.message, 'danger'); });
    };
    document.getElementById('azm-clear').onclick = function () {
      var days = Number(document.getElementById('azm-days').value), kind = document.getElementById('azm-kind').value;
      var typed = prompt('Delete finished ' + (kind === 'all' ? '' : kind + ' ') + 'runs older than ' + days + ' day(s) and their file lists?\nThe audit trail is kept.\n\nType DELETE to confirm.');
      if (typed === null) return;
      A.api('POST', '/maintenance/history/clear', { olderThanDays: days, kind: kind, confirm: typed }).then(function (r) {
        load().then(function () { say(num(r.runs) + ' run(s) and ' + num(r.items) + ' file row(s) deleted.', 'success'); });
      }).catch(function (e) { say(e.message, 'danger'); });
    };
  }
  load();
})();
