/* Admin › Background jobs: queue sizes and servers, empty one queue, restart the counters, delete old finished job history.
   Every server text is escaped; every change needs a typed confirmation and is audited on the server. */
(function () {
  var root = document.getElementById('bj-root'); if (!root) return;
  var API = '/api/admin/jobs';
  function $(id) { return document.getElementById(id); }
  function esc(s) { return String(s == null ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function num(n) { return Number(n || 0).toLocaleString(); }
  function when(s) { if (!s) return '–'; var d = new Date(/Z$|[+-]\d\d:?\d\d$/.test(s) ? s : s + 'Z'); return isNaN(d) ? '–' : d.toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' }); }
  function api(method, url, body) {
    var init = { method: method, credentials: 'same-origin', headers: { 'X-VishAi-Request': '1' } };
    if (body !== undefined) { init.headers['Content-Type'] = 'application/json'; init.body = JSON.stringify(body); }
    return fetch(API + url, init).then(function (r) {
      return r.text().then(function (t) {
        var j = null; try { j = t ? JSON.parse(t) : {}; } catch (e) { j = { error: t.slice(0, 300) }; }
        if (!r.ok) throw new Error((j && j.error) || ('Request failed (' + r.status + ')'));
        return j;
      });
    });
  }
  function msg(text, kind) { $('bj-msg').innerHTML = text ? '<div class="alert alert-' + (kind || 'info') + ' py-2 small">' + esc(text) + '</div>' : ''; }
  var LABEL = { 'default': 'Shared queue: reports, backups, upgrades, migrations, script jobs, audits', 'storage': 'Azure Storage: inventories and dry runs', 'storage_delete': 'Azure Storage: deleting runs' };

  function draw(d) {
    var c = d.counters;
    function k(v, l, cls) { return '<div class="col-6 col-md-3 col-xl"><div class="card p-2 h-100 ' + (cls || '') + '"><div class="fs-5 fw-semibold">' + num(v) + '</div><div class="small text-muted">' + esc(l) + '</div></div></div>'; }
    $('bj-counters').innerHTML = '<div class="row g-2">' + k(c.enqueued, 'waiting') + k(c.processing, 'running') + k(c.scheduled, 'scheduled') + k(c.succeeded, 'succeeded') +
      k(c.failed, 'failed', c.failed ? 'border-danger' : '') + k(c.deleted, 'deleted') + k(c.recurring, 'recurring') + k(c.servers, 'servers') + '</div>';
    $('bj-queues').innerHTML = '<div class="table-responsive"><table class="table table-sm align-middle mb-0" data-no-sort><thead><tr><th>Queue</th><th class="text-end">Waiting</th><th class="text-end">Running</th><th>Oldest waiting</th><th>What waits</th><th></th></tr></thead><tbody>' +
      d.queues.map(function (q) {
        var what = q.jobs.length ? q.jobs.map(function (j) { return esc(j.job) + ' × ' + num(j.count); }).join('<br>') : '<span class="text-muted">–</span>';
        return '<tr><td><b>' + esc(q.name) + '</b><div class="small text-muted">' + esc(LABEL[q.name] || '') + '</div></td><td class="text-end">' + num(q.waiting) + '</td><td class="text-end">' + num(q.fetched) + '</td><td class="small">' + when(q.oldestUtc) + '</td><td class="small">' + what + '</td>' +
          '<td class="text-end"><button type="button" class="btn btn-sm btn-outline-danger bj-reset" data-q="' + esc(q.name) + '"' + (q.waiting ? '' : ' disabled') + '>Reset queue…</button></td></tr>';
      }).join('') + '</tbody></table></div>';
    $('bj-servers').innerHTML = d.servers.length ? '<div class="table-responsive"><table class="table table-sm mb-0" data-no-sort><thead><tr><th>Server</th><th class="text-end">Workers</th><th>Queues</th><th>Started</th><th>Last heartbeat</th></tr></thead><tbody>' +
      d.servers.map(function (s) { return '<tr><td class="small text-break">' + esc(s.name) + '</td><td class="text-end">' + num(s.workersCount) + '</td><td class="small">' + esc((s.queues || []).join(', ')) + '</td><td class="small">' + when(s.startedAt) + '</td><td class="small">' + when(s.heartbeat) + '</td></tr>'; }).join('') +
      '</tbody></table></div>' : '<div class="text-muted small">No server is running.</div>';
    root.querySelectorAll('.bj-reset').forEach(function (b) { b.onclick = function () { resetQueue(b.getAttribute('data-q')); }; });
  }

  function load() { return api('GET', '').then(draw).catch(function (e) { msg(e.message, 'danger'); }); }

  function resetQueue(q) {
    var typed = prompt('Empty the queue "' + q + '"?\n\nEvery waiting job in it is deleted (running jobs are not touched)' + (q.indexOf('storage') === 0 ? '; the storage runs it held are marked "removed from the queue"' : '; a report, backup or upgrade that was waiting will not run until it is started again') + '.\n\nType RESET to confirm.');
    if (typed === null) return;
    api('POST', '/queue/reset', { queue: q, confirm: typed }).then(function (r) {
      msg('Queue "' + q + '" emptied: ' + num(r.deleted) + ' waiting job(s) deleted' + (r.storageRunsStopped ? ', ' + num(r.storageRunsStopped) + ' storage run(s) removed from the queue' : '') + '.', 'success'); load();
    }).catch(function (e) { msg(e.message, 'danger'); });
  }
  $('bj-counters-reset').onclick = function () {
    if (!confirm('Restart the succeeded and deleted totals and the history graphs from zero? Jobs are not changed.')) return;
    api('POST', '/counters/reset').then(function () { msg('Counters restarted from zero.', 'success'); load(); }).catch(function (e) { msg(e.message, 'danger'); });
  };
  $('bj-history-clear').onclick = function () {
    var days = Number($('bj-days').value), body = { olderThanDays: days, failed: $('bj-st-failed').checked, deleted: $('bj-st-deleted').checked, succeeded: $('bj-st-succeeded').checked };
    var kinds = [body.failed ? 'failed' : '', body.deleted ? 'deleted' : '', body.succeeded ? 'succeeded' : ''].filter(Boolean).join(', ');
    var typed = prompt('Delete ' + (kinds || 'no') + ' jobs older than ' + days + ' day(s), with their state history?\n\nType DELETE to confirm.');
    if (typed === null) return;
    body.confirm = typed;
    api('POST', '/history/clear', body).then(function (r) { msg(num(r.deleted) + ' finished job(s) deleted.', 'success'); load(); }).catch(function (e) { msg(e.message, 'danger'); });
  };
  $('bj-refresh').onclick = load;
  load();
})();
