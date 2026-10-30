/* VishAi SQL Agent jobs: every job of a server with status, schedule, last and next run, and Run / Stop / Enable / Disable buttons.
 * The buttons use the DBA action dialog in dba.js (preview the T-SQL, confirm, run, live result), which enforces the server's "Allow changes"
 * gate and writes the audit log. Used by the "Agent jobs" tab of a server page and by /Monitor/Agents. */
(function () {
  'use strict';
  var M = window.VAMon; if (!M) return;
  var esc = M.esc, api = M.api, $ = M.$;
  var STATUS = { Running: ['Running', 'text-bg-primary'], Failed: ['Failed', 'text-bg-danger'], Succeeded: ['Succeeded', 'text-bg-success'], Retry: ['Retry', 'text-bg-warning'], Canceled: ['Canceled', 'text-bg-warning'], 'In progress': ['In progress', 'text-bg-primary'], 'Never run': ['Never run', 'text-bg-secondary'] };

  function num(v) { return v === null || v === undefined || v === '' || isNaN(Number(v)) ? null : Number(v); }
  function dur(s) { s = num(s); if (s === null) return '–'; if (s < 90) return s + ' s'; if (s < 5400) return Math.round(s / 60) + ' min'; return (s / 3600).toFixed(1) + ' h'; }
  function when(v) { return v ? M.ago(String(v).replace(' ', 'T')) : '–'; }
  function inFuture(v) {
    if (!v) return '–'; var t = Date.parse(String(v).replace(' ', 'T')); if (isNaN(t)) return esc(v);
    var s = (t - Date.now()) / 1000; if (s < 0) return esc(String(v).slice(0, 16));
    return s < 5400 ? 'in ' + Math.max(1, Math.round(s / 60)) + ' min' : s < 172800 ? 'in ' + (s / 3600).toFixed(1) + ' h' : String(v).slice(0, 16);
  }
  function btn(key, label, prefill, cls) { return '<button class="btn btn-sm ' + cls + ' py-0 no-busy" data-act="' + key + '" data-prefill=\'' + esc(JSON.stringify(prefill)) + '\'>' + label + '</button> '; }

  function view(box, ctx) {
    var data = null, f = { q: '', show: '' }, timer = null, openHist = {}, loadedAt = null, failures = 0;
    box.innerHTML = '<div class="p-3"><div id="ag-banner"></div><div id="ag-banner2"></div><div id="ag-sum" class="mb-3"></div><div class="d-flex flex-wrap gap-2 align-items-center mb-2" id="ag-bar"></div><div id="ag-body"><div class="text-muted"><span class="spinner-border spinner-border-sm me-2"></span>Loading Agent jobs…</div></div></div>';

    function rows() { return data.jobs.filter(function (j) {
      var st = j.status; var q = f.q.toLowerCase();
      if (f.show === 'failed' && st !== 'Failed') return false;
      if (f.show === 'running' && st !== 'Running') return false;
      if (f.show === 'disabled' && j.enabled) return false;
      return !q || (j.job_name + ' ' + (j.category || '') + ' ' + (j.schedules || '')).toLowerCase().indexOf(q) >= 0;
    }); }

    function banner() {
      var h = '';
      if (data.statusError) h += M.alertBox('warning', 'Could not read the Agent service state: ' + esc(data.statusError));
      var svc = (data.services || []).filter(function (s) { return /Agent/i.test(s.service); })[0];
      if (svc && String(svc.status).toLowerCase() !== 'running')
        h += M.alertBox('danger', '<b>SQL Server Agent is ' + esc(String(svc.status).toLowerCase()) + '.</b> No job will run on its schedule and "Run now" will fail until the service is started. Start <b>SQL Server Agent (' + esc((svc.service || '').replace(/^.*\(|\)$/g, '')) + ')</b> in Windows Services (or SQL Server Configuration Manager) on the host: this tool cannot start Windows services.');
      else if (svc) h += '<div class="small text-muted mb-2">Agent service: <b class="text-success">running</b> · account ' + esc(svc.service_account || '–') + ' · started ' + esc(svc.last_startup_time ? M.ago(String(svc.last_startup_time).replace(' ', 'T')) : '–') + '</div>';
      if (!ctx.meta.allowChanges) h += M.alertBox('secondary', 'Changes are switched off for this server, so the buttons will explain how an admin can allow them (<b>Allow changes from the DBA tools</b> on the Databases page).');
      $('#ag-banner', box).innerHTML = h;
    }

    function summary() {
      var j = data.jobs, c = { total: j.length, enabled: j.filter(function (x) { return x.enabled; }).length, running: j.filter(function (x) { return x.status === 'Running'; }).length, failed: j.filter(function (x) { return x.status === 'Failed'; }).length };
      var card = function (l, v, cls) { return '<div class="col-6 col-md-3"><div class="card p-2 px-3"><div class="small text-muted">' + l + '</div><div class="fs-5 fw-bold ' + (cls || '') + '">' + v + '</div></div></div>'; };
      $('#ag-sum', box).innerHTML = '<div class="row g-2">' + card('Jobs', c.total) + card('Enabled', c.enabled) + card('Running now', c.running, c.running ? 'text-primary' : '') + card('Last run failed', c.failed, c.failed ? 'text-danger' : 'text-success') + '</div>';
    }

    function bar() {
      $('#ag-bar', box).innerHTML = '<input class="form-control form-control-sm" style="width:200px" id="ag-q" placeholder="Search jobs…" value="' + esc(f.q) + '">' +
        [['', 'All'], ['failed', 'Failed'], ['running', 'Running'], ['disabled', 'Disabled']].map(function (x) { return '<span class="chip' + (f.show === x[0] ? ' on' : '') + '" data-show="' + x[0] + '">' + x[1] + '</span>'; }).join('') +
        '<button class="btn btn-sm btn-success ms-auto no-busy" id="ag-new" title="Create a new SQL Agent job on this server">+ New job</button><button class="btn btn-sm btn-outline-secondary no-busy" id="ag-refresh">↻ Refresh</button>';
    }

    function table() {
      var list = rows();
      if (!data.jobs.length) { $('#ag-body', box).innerHTML = '<div class="text-muted p-3">This server has no SQL Agent jobs.</div>'; return; }
      if (!list.length) { $('#ag-body', box).innerHTML = '<div class="text-muted p-3">No jobs match these filters.</div>'; return; }
      var h = '<div class="card"><div class="table-responsive"><table class="table table-sm align-middle mb-0"><thead><tr><th>Job</th><th>Status</th><th>Schedule</th><th>Last run</th><th>Next run</th><th class="text-end">Actions</th></tr></thead><tbody>';
      list.forEach(function (j) {
        var st = STATUS[j.status] || [j.status, 'text-bg-secondary'], p = { job: j.job_name };
        h += '<tr class="' + (j.enabled ? '' : 'text-muted') + '"><td style="min-width:220px"><div class="fw-semibold">' + esc(j.job_name) + (j.enabled ? '' : ' <span class="badge text-bg-secondary">disabled</span>') + '</div>' +
          '<div class="small text-muted">' + esc(j.category || '') + (j.steps ? ' · ' + j.steps + ' step' + (j.steps === 1 ? '' : 's') : '') + (j.owner ? ' · ' + esc(j.owner) : '') + '</div>' + (j.description ? '<div class="small text-muted" style="max-width:420px">' + esc(j.description) + '</div>' : '') + '</td>' +
          '<td><span class="badge ' + st[1] + '">' + esc(st[0]) + '</span>' + (j.status === 'Running' && j.running_since ? '<div class="small text-muted">since ' + when(j.running_since) + '</div>' : '') + (j.status === 'Failed' && j.last_message ? '<div class="small text-danger" style="max-width:260px" title="' + esc(j.last_message) + '">' + esc(String(j.last_message).slice(0, 90)) + '</div>' : '') + '</td>' +
          '<td class="small">' + (j.schedules ? esc(j.schedules) : '<span class="text-muted">not scheduled</span>') + '</td>' +
          '<td class="small">' + (j.last_run ? when(j.last_run) + '<div class="text-muted">took ' + dur(j.last_duration_sec) + '</div>' : 'never') + '</td>' +
          '<td class="small">' + (j.enabled ? inFuture(j.next_run) : '–') + '</td>' +
          '<td class="text-end text-nowrap">' + (j.status === 'Running' ? btn('job_stop', '■ Stop', p, 'btn-outline-warning') : btn('job_start', '▶ Run now', p, 'btn-primary')) +
          (j.enabled ? btn('job_disable', 'Disable', p, 'btn-outline-secondary') : btn('job_enable', 'Enable', p, 'btn-outline-success')) + btn('job_delete', 'Delete', p, 'btn-outline-danger') +
          '<button class="btn btn-sm btn-outline-secondary py-0 no-busy" data-hist="' + esc(j.job_name) + '">History</button></td></tr>' +
          '<tr class="' + (openHist[j.job_name] ? '' : 'd-none') + '" data-histrow="' + esc(j.job_name) + '"><td colspan="6" class="bg-body-tertiary">' + (openHist[j.job_name] || '') + '</td></tr>';
      });
      $('#ag-body', box).innerHTML = h + '</tbody></table></div></div>';
    }

    function staleNote(msg) {
      var el = $('#ag-banner2', box); if (!el) return;
      el.innerHTML = msg ? M.alertBox('warning', 'Could not refresh the Agent jobs (' + esc(msg) + '). Showing the data from ' + (loadedAt ? loadedAt.toLocaleTimeString() : 'earlier') + '. Retrying automatically. <button class="btn btn-sm btn-outline-secondary py-0 ms-2 no-busy" id="ag-retry">Retry now</button>') : '';
    }

    async function load() {
      try {
        var q = function (panel, extra) { return api('/panel?' + M.qs(Object.assign({ targetId: ctx.id, panel: panel }, extra || {}))); };
        var res = await Promise.all([q('agentJobsFull'), q('agentStatus')]);
        if (!box.isConnected) return;
        var jobsP = res[0], stP = res[1];
        if (jobsP.error) { if (data) { staleNote(jobsP.error); return; } $('#ag-body', box).innerHTML = M.alertBox('danger', esc(jobsP.error) + ' <button class="btn btn-sm btn-outline-secondary py-0 ms-2 no-busy" id="ag-retry">Retry</button>'); return; }
        if (jobsP.notApplicable) { $('#ag-body', box).innerHTML = '<div class="p-3 text-muted">' + esc(jobsP.notApplicable) + ' Azure SQL Database has no SQL Server Agent: use elastic jobs, Azure Automation or Logic Apps.</div>'; return; }
        var cols = jobsP.data.columns;
        var jobs = jobsP.data.rows.map(function (r) { var o = {}; cols.forEach(function (c, i) { o[c] = r[i]; }); o.enabled = o.enabled === true || o.enabled === 1 || o.enabled === '1'; return o; });
        var services = (stP.data && stP.data.rows || []).map(function (r) { var o = {}; stP.data.columns.forEach(function (c, i) { o[c] = r[i]; }); return o; });
        data = { jobs: jobs, services: services, statusError: stP.error || null };
        loadedAt = new Date(); failures = 0; staleNote(''); banner(); summary(); bar(); table();
      } catch (e) {
        failures++;
        if (data) staleNote(e.message);                         // keep what the person was looking at
        else $('#ag-body', box).innerHTML = M.alertBox('danger', esc(e.message) + ' <button class="btn btn-sm btn-outline-secondary py-0 ms-2 no-busy" id="ag-retry">Retry</button>');
      }
    }

    box.addEventListener('click', async function (e) {
      var s = e.target.closest('[data-show]'); if (s) { f.show = s.getAttribute('data-show'); bar(); table(); return; }
      if (e.target.closest('#ag-refresh') || e.target.closest('#ag-retry')) { load(); return; }
      if (e.target.closest('#ag-new')) { if (M.openAction) M.openAction('job_create', { schedule: 'None (run manually)', step_database: 'master' }); return; }
      var h = e.target.closest('[data-hist]');
      if (h) {
        var name = h.getAttribute('data-hist'), row = box.querySelector('[data-histrow="' + CSS.escape(name) + '"]'), cell = row.firstElementChild;
        if (!row.classList.contains('d-none')) { row.classList.add('d-none'); delete openHist[name]; return; }
        row.classList.remove('d-none'); cell.innerHTML = '<span class="spinner-border spinner-border-sm"></span>';
        try {
          var r = await api('/panel?' + M.qs({ targetId: ctx.id, panel: 'jobHistory', search: name }));
          var set = r.data; var idx = set.columns.indexOf('job_name');
          var mine = { columns: set.columns, rows: set.rows.filter(function (x) { return x[idx] === name; }).slice(0, 15) };
          cell.innerHTML = mine.rows.length ? M.renderTable(mine) : '<div class="small text-muted p-2">No history recorded for this job (the server keeps a limited history, and it is empty until the job has run).</div>';
          openHist[name] = cell.innerHTML;                      // survives the automatic refresh
        } catch (err) { cell.innerHTML = M.alertBox('danger', esc(err.message)); }
      }
    });
    box.addEventListener('input', function (e) { if (e.target.id === 'ag-q') { f.q = e.target.value; table(); } });
    var onChanged = function () { if (!box.isConnected) { window.removeEventListener('va-actions-changed', onChanged); return; } setTimeout(load, 1500); };
    window.addEventListener('va-actions-changed', onChanged);
    load();
    timer = setInterval(function () { if (!box.isConnected) clearInterval(timer); else if (!document.hidden && !document.querySelector('.modal.show')) load(); }, 20000);
    return { dispose: function () { clearInterval(timer); window.removeEventListener('va-actions-changed', onChanged); } };
  }

  // ---------------------------------------------------------------- server page tab (administrators, SQL Server and Managed Instance)
  var live = null;
  M.instanceTabs = M.instanceTabs || [];
  M.instanceTabs.push({
    key: 'agent', label: '🗓 Agent jobs', before: true,
    visible: function (meta) { return (window.VA || {}).role === 'Admin' && meta.platform !== 'Azure SQL Database'; },
    render: function (box, ctx) { if (live) live.dispose(); live = view(box, { id: ctx.id, meta: ctx.meta }); },
    dispose: function () { if (live) live.dispose(); live = null; }
  });

  // ---------------------------------------------------------------- stand-alone page
  M.extra.agents = function (root) {
    var sel = $('#ag-target', root), box = $('#ag-view', root), v = null;
    async function start() {
      if (v) v.dispose();
      var id = Number(sel.value);
      var meta;
      try { meta = await api('/panels?' + M.qs({ targetId: id })); }
      catch (e) { box.innerHTML = '<div class="p-3">' + M.alertBox('danger', esc(e.message) + ' <button class="btn btn-sm btn-outline-secondary py-0 ms-2 no-busy" id="ag-start-retry">Retry</button>') + '</div>'; var rb = box.querySelector('#ag-start-retry'); if (rb) rb.onclick = start; return; }
      if (M.attachInstance) M.attachInstance({ id: id, meta: meta, getDb: function () { return 'master'; }, reloadPanel: function () { /* the view reloads itself on va-actions-changed */ } });
      v = view(box, { id: id, meta: meta });
    }
    (async function () {
      try {
        var d = await api('/fleet'); var items = (d.items || []).filter(function (s) { return s.platform !== 'Azure SQL Database'; });
        if (!items.length) { box.innerHTML = '<div class="p-3">' + M.alertBox('info', 'No SQL Server or Managed Instance is monitored yet. Tick <b>Monitor this server</b> on a connection in <a href="/Databases">Databases</a>.') + '</div>'; sel.disabled = true; return; }
        var pre = new URLSearchParams(location.search).get('targetId');
        items.sort(function (a, b) { return (a.state === 'offline') - (b.state === 'offline') || a.name.localeCompare(b.name); });   // reachable servers first
        sel.innerHTML = items.map(function (s) { return '<option value="' + s.id + '"' + (String(s.id) === pre ? ' selected' : '') + '>' + esc(s.name) + (s.group ? ' (' + esc(s.group) + ')' : '') + (s.state === 'offline' ? ' - unreachable' : '') + '</option>'; }).join('');
        sel.addEventListener('change', start); start();
      } catch (e) { box.innerHTML = '<div class="p-3">' + M.alertBox('danger', esc(e.message)) + '</div>'; }
    })();
  };
})();
