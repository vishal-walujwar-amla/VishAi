/* Server-tile drill-downs: which database uses the CPU / the memory / the requests, and the SQL Agent jobs of the instance with a Run button.
 * Any element with data-load="cpu|mem|rpm|jobs" data-load-id="<serverId>" data-load-name="<name>" opens the matching dialog. */
(function () {
  'use strict';
  var M = window.VAMon; if (!M) return;
  var esc = M.esc, api = M.api;
  var el = null, modal = null;

  function ensure() {
    if (el) return;
    el = document.createElement('div'); el.className = 'modal fade'; el.tabIndex = -1;
    el.innerHTML = '<div class="modal-dialog modal-xl modal-dialog-scrollable"><div class="modal-content"><div class="modal-header"><div><h5 class="modal-title" id="dl-title"></h5><div class="small text-muted" id="dl-sub"></div></div>' +
      '<button type="button" class="btn-close" data-bs-dismiss="modal"></button></div><div class="modal-body" id="dl-body"></div><div class="modal-footer"><a class="btn btn-outline-primary me-auto" id="dl-open" href="#">Open server</a><button class="btn btn-secondary" data-bs-dismiss="modal">Close</button></div></div></div>';
    document.body.appendChild(el); modal = new bootstrap.Modal(el);
    el.addEventListener('shown.bs.modal', function () { el.focus(); });
    document.addEventListener('keydown', function (e) { if (e.key === 'Escape' && el.classList.contains('show')) modal.hide(); });   // Escape works wherever the focus is
  }
  function num(v) { return v === null || v === undefined || v === '' || isNaN(Number(v)) ? null : Number(v); }
  function fmt(v) { v = num(v); return v === null ? '–' : v.toLocaleString(); }
  function objs(p) { var c = p.data.columns; return p.data.rows.map(function (r) { var o = {}; c.forEach(function (n, i) { o[n] = r[i]; }); return o; }); }
  function bar(pct, cls) { pct = Math.max(0, Math.min(100, num(pct) || 0)); return '<div class="progress" style="height:8px;min-width:90px"><div class="progress-bar ' + (cls || '') + '" style="width:' + pct + '%"></div></div>'; }
  function gb(mb) { mb = num(mb); return mb === null ? '–' : mb >= 1024 ? (mb / 1024).toFixed(1) + ' GB' : Math.round(mb) + ' MB'; }

  var VIEWS = {
    cpu: { title: 'CPU by database', sub: 'Share of the CPU time spent by cached query plans, per database. Plans that left the cache are not counted.', panel: 'dbLoad',
      head: ['Database', 'CPU share', '', 'CPU time', 'Executions', 'Sessions'],
      row: function (o) { return [esc(o.database), (num(o.cpu_pct) || 0).toFixed(1) + '%', bar(o.cpu_pct, num(o.cpu_pct) > 50 ? 'bg-danger' : 'bg-primary'), (num(o.cpu_seconds) || 0).toLocaleString() + ' s', fmt(o.executions), fmt(o.sessions)]; } },
    mem: { title: 'Memory by database', sub: 'Buffer-pool memory (cached data pages) held per database right now.', panel: 'dbLoad', sortBy: 'memory_mb',
      head: ['Database', 'Memory share', '', 'Buffer pool', 'Modified (dirty)', 'Sessions'],
      row: function (o) { return [esc(o.database), (num(o.memory_pct) || 0).toFixed(1) + '%', bar(o.memory_pct, 'bg-info'), gb(o.memory_mb), gb(o.dirty_mb), fmt(o.sessions)]; } },
    rpm: { title: 'Requests per minute by database', sub: 'Transactions per minute measured over a 3 second sample, with what is running right now.', panel: 'dbRequests',
      head: ['Database', 'Requests / min', '', 'Running now', 'Blocked', 'Sessions', 'Longest (s)', 'Sample statement'],
      row: function (o, max) { return [esc(o.database), fmt(o.requests_per_min), bar(100 * (num(o.requests_per_min) || 0) / max, 'bg-success'), fmt(o.active_requests), num(o.blocked_requests) ? '<b class="text-danger">' + fmt(o.blocked_requests) + '</b>' : '0', fmt(o.sessions), fmt(o.longest_sec),
        '<span class="small text-muted" style="max-width:340px;display:inline-block;overflow:hidden;text-overflow:ellipsis;white-space:nowrap" title="' + esc(o.sample_text || '') + '">' + esc(o.sample_text || '') + '</span>']; } }
  };

  async function openLoad(kind, id, name) {
    ensure(); var v = VIEWS[kind];
    el.querySelector('#dl-title').textContent = v.title + ' · ' + name; el.querySelector('#dl-sub').textContent = v.sub;
    el.querySelector('#dl-open').href = '/Monitor/Instance?id=' + id; el.querySelector('#dl-open').style.display = '';
    var b = el.querySelector('#dl-body'); b.innerHTML = '<div class="text-muted"><span class="spinner-border spinner-border-sm me-2"></span>Reading the server' + (kind === 'rpm' ? ' (takes about 3 seconds)' : '') + '…</div>'; modal.show();
    try {
      var p = await api('/panel?' + M.qs({ targetId: id, panel: v.panel })), p0 = null;
      if (kind === 'rpm' && !p.error && !p.notApplicable) {   // cumulative counter: sample again and turn the difference into a per-minute rate
        p0 = p; var t0 = Date.now(); await new Promise(function (r) { setTimeout(r, 3000); }); p = await api('/panel?' + M.qs({ targetId: id, panel: v.panel }));
        var secs = (Date.now() - t0) / 1000, before = {}; objs(p0).forEach(function (o) { before[o.database] = num(o.txn_total) || 0; });
        p.data.columns.push('requests_per_min'); var ti = p.data.columns.indexOf('txn_total');
        p.data.rows.forEach(function (r) { var prev = before[r[p.data.columns.indexOf('database')]]; r.push(prev === undefined ? 0 : Math.round(Math.max(0, (num(r[ti]) || 0) - prev) * 60 / secs)); });
      }
      if (p.error) { b.innerHTML = M.alertBox('danger', esc(p.error)); return; }
      if (p.notApplicable) { b.innerHTML = M.alertBox('info', esc(p.notApplicable) + ' On Azure SQL the per-database load is under the server page: Azure → All databases: 24 h usage.'); return; }
      var rows = objs(p); if (kind === 'rpm') rows.sort(function (a, c) { return (num(c.requests_per_min) || 0) - (num(a.requests_per_min) || 0); }); if (v.sortBy) rows.sort(function (a, c) { return (num(c[v.sortBy]) || 0) - (num(a[v.sortBy]) || 0); });
      if (!rows.length) { b.innerHTML = '<div class="text-muted">Nothing to show yet.</div>'; return; }
      var max = Math.max.apply(null, [1].concat(rows.map(function (o) { return num(o.requests_per_min) || 0; })));
      b.innerHTML = '<div class="table-responsive"><table class="table table-sm align-middle mb-0"><thead><tr>' + v.head.map(function (h) { return '<th>' + h + '</th>'; }).join('') + '</tr></thead><tbody>' +
        rows.map(function (o) { return '<tr>' + v.row(o, max).map(function (c) { return '<td>' + c + '</td>'; }).join('') + '</tr>'; }).join('') + '</tbody></table></div>';
    } catch (e) { b.innerHTML = M.alertBox('danger', esc(e.message)); }
  }

  async function openJobs(id, name) {
    ensure();
    el.querySelector('#dl-title').textContent = 'SQL Agent jobs · ' + name; el.querySelector('#dl-sub').textContent = 'Configured jobs of this instance. Run goes through a T-SQL preview and confirmation, and is audited.';
    el.querySelector('#dl-open').href = '/Monitor/Instance?id=' + id + '&tab=agent';
    var b = el.querySelector('#dl-body'); b.innerHTML = '<div class="text-muted"><span class="spinner-border spinner-border-sm me-2"></span>Reading the jobs…</div>'; modal.show();
    try {
      var p = await api('/panel?' + M.qs({ targetId: id, panel: 'agentJobsFull' }));
      if (p.error) { b.innerHTML = M.alertBox('danger', esc(p.error)); return; }
      if (p.notApplicable) { b.innerHTML = M.alertBox('info', esc(p.notApplicable) + ' Azure SQL Database has no SQL Server Agent.'); return; }
      var jobs = objs(p);
      if (!jobs.length) { b.innerHTML = '<div class="text-muted">This instance has no SQL Agent jobs.</div>'; return; }
      var admin = window.VA && window.VA.role === 'Admin';
      b.innerHTML = '<div class="table-responsive"><table class="table table-sm align-middle mb-0"><thead><tr><th>Job</th><th>Status</th><th>Schedule</th><th>Last run</th><th>Next run</th><th></th></tr></thead><tbody>' + jobs.map(function (j) {
        var on = j.enabled === true || j.enabled === 1 || j.enabled === '1';
        var st = j.status === 'Failed' ? 'text-bg-danger' : j.status === 'Running' ? 'text-bg-primary' : j.status === 'Succeeded' ? 'text-bg-success' : 'text-bg-secondary';
        var fix = encodeURIComponent(JSON.stringify({ key: 'job_start', values: { job: j.job_name } }));
        return '<tr class="' + (on ? '' : 'text-muted') + '"><td><b>' + esc(j.job_name) + '</b>' + (on ? '' : ' <span class="badge text-bg-secondary">disabled</span>') + '<div class="small text-muted">' + esc(j.category || '') + '</div></td>' +
          '<td><span class="badge ' + st + '">' + esc(j.status || '–') + '</span></td><td class="small">' + esc(j.schedules || '–') + '</td><td class="small">' + esc(j.last_run_time || j.last_run || '–') + '</td><td class="small">' + esc(j.next_run_time || j.next_run || '–') + '</td>' +
          '<td class="text-end">' + (admin ? '<a class="btn btn-sm btn-primary py-0" href="/Monitor/Instance?id=' + id + '&fix=' + fix + '">▶ Run</a>' : '') + '</td></tr>';
      }).join('') + '</tbody></table></div>';
    } catch (e) { b.innerHTML = M.alertBox('danger', esc(e.message)); }
  }

  document.addEventListener('click', function (e) {
    var t = e.target.closest('[data-load]'); if (!t) return;
    e.preventDefault(); e.stopPropagation();
    var kind = t.getAttribute('data-load'), id = Number(t.getAttribute('data-load-id')), name = t.getAttribute('data-load-name') || 'server';
    if (kind === 'jobs') openJobs(id, name); else if (VIEWS[kind]) openLoad(kind, id, name);
  }, true);
  document.addEventListener('click', function (e) {
    var a = e.target.closest('a[href^="#load:"]'); if (!a) return;
    e.preventDefault(); e.stopPropagation();
    var p = a.getAttribute('href').split(':'); openLoad(p[1], Number(p[2]), decodeURIComponent(p[3] || 'server'));
  }, true);
  window.VALoad = { open: openLoad, jobs: openJobs };
})();
