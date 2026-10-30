/* SQL Profiler page: choose a database, scope the workload, start/stop an Extended Events capture, browse the calls. */
(function () {
  var $ = function (id) { return document.getElementById(id); };
  var esc = PF.esc;
  // the drawer must sit directly under <body>: inside the shell's main column a fixed element is laid out against that column and widens the page on phones
  document.body.appendChild($('pf-detail'));
  var st = { target: null, targets: [], rights: {}, selected: [], maps: [], session: null, page: 1, sort: 'utc', dir: 'desc', paused: false, since: null, timer: null, view: 'calls', procs: [] };

  function selTarget() { return st.targets.find(function (t) { return String(t.id) === String(st.target); }); }

  // ------------------------------------------------------------------ targets and connections
  function loadTargets(select) {
    return PF.get('/targets').then(function (list) {
      st.targets = list;
      $('pf-target').innerHTML = '<option value="">Choose…</option>' + list.map(function (t) {
        return '<option value="' + t.id + '">' + esc(t.databaseName) + ' · ' + esc(t.server) + ' · ' + esc(t.environment) + '</option>';
      }).join('');
      if (select) { $('pf-target').value = String(select); onTarget(); }
    });
  }
  function loadConnections() {
    PF.get('/connections').then(function (list) {
      var groups = {};
      list.forEach(function (c) { (groups[c.group] = groups[c.group] || []).push(c); });
      $('pf-conn').innerHTML = '<option value="">Choose…</option>' + Object.keys(groups).map(function (g) {
        return '<optgroup label="' + esc(g) + '">' + groups[g].map(function (c) { return '<option value="' + esc(c.ref) + '">' + esc(c.name) + ' (' + esc(c.host) + ')</option>'; }).join('') + '</optgroup>';
      }).join('');
    }).catch(function (e) { $('pf-conn').innerHTML = '<option value="">' + esc(e.message) + '</option>'; });
  }
  $('pf-conn').addEventListener('change', function () {
    var r = this.value; $('pf-db').value = ''; $('pf-db-list').innerHTML = '';
    if (!r) return;
    $('pf-db').placeholder = 'Loading databases…';
    PF.get('/databases?ref=' + encodeURIComponent(r)).then(function (list) {
      $('pf-db-list').innerHTML = list.map(function (d) { return '<option value="' + esc(d) + '"></option>'; }).join('');
      $('pf-db').placeholder = list.length + ' database(s): type to search';
    }).catch(function (e) { $('pf-db').placeholder = e.message; });
  });
  $('pf-add-btn').addEventListener('click', function () {
    var b = this;
    PF.busy(b, PF.post('/targets', { ref: $('pf-conn').value, database: $('pf-db').value, environment: $('pf-env').value }).then(function (r) {
      PF.toast('Database ready.'); $('pf-add').open = false; return loadTargets(r.id);
    }).catch(function (e) { PF.toast(e.message, 'danger'); }));
  });
  $('pf-target').addEventListener('change', onTarget);

  function onTarget() {
    st.target = $('pf-target').value || null; st.selected = []; renderSelected();
    var on = !!st.target;
    ['pf-check', 'pf-cleanup', 'pf-proc-q'].forEach(function (id) { $(id).disabled = !on; });
    $('pf-cap').innerHTML = ''; $('pf-proc-list').innerHTML = '';
    if (!on) { $('pf-maps').innerHTML = ''; updateButtons(); return; }
    try { localStorage.setItem('pf-target', st.target); } catch (e) { }
    loadMaps(); loadSessions(); searchProcs(''); updateButtons(); readiness();
  }

  /** Checked as soon as a database is chosen: platform, session scope, permissions, and the exact GRANT script when something is missing. */
  function readiness() {
    var box = $('pf-ready'); if (!box || !st.target) return;
    box.innerHTML = '<span class="text-muted"><span class="spinner-border spinner-border-sm me-1"></span>Checking the database…</span>';
    PF.post('/targets/' + st.target + '/check').then(function (c) {
      var plat = '<span class="badge text-bg-dark">' + esc(c.platform) + '</span> <span class="badge text-bg-light border">' + (c.scope === 'database' ? 'database-scoped trace' : 'server trace, this database only') + '</span>' + (selTarget() ? ' ' + PF.env(selTarget().environment) : '');
      box.innerHTML = c.ok
        ? plat + ' <span class="badge text-bg-success">ready to trace</span> <span class="small text-muted">' + esc(c.version || '') + ' · login ' + esc(c.login || '') + '</span>' + (c.notes.length ? '<div class="small text-muted mt-1">' + c.notes.map(esc).join(' ') + '</div>' : '')
        : plat + ' <span class="badge text-bg-danger">not ready</span><ul class="small text-danger mb-1 mt-1">' + c.problems.map(function (x) { return '<li>' + esc(x) + '</li>'; }).join('') + '</ul>' +
          (c.grantScript ? '<div class="small">Ask an administrator to run this (for login <b>' + esc(c.login || '') + '</b>):</div><div class="text-end">' + PF.copyBtn('pf-grant') + '</div><pre class="pf-pre small" id="pf-grant">' + esc(c.grantScript) + '</pre>' : '');
    }).catch(function (e) { box.innerHTML = '<span class="text-danger small">' + esc(e.message) + '</span>'; });
  }

  $('pf-check').addEventListener('click', function () {
    var b = this; $('pf-cap').innerHTML = '<span class="text-muted">Checking…</span>';
    PF.busy(b, PF.post('/targets/' + st.target + '/check').then(function (c) {
      $('pf-cap').innerHTML =
        '<div class="alert ' + (c.ok ? 'alert-success' : 'alert-warning') + ' py-2 mb-1"><b>' + esc(c.platform) + '</b> ' + esc(c.version || '') + ' · ' + esc(c.databaseName) + ' (compat ' + esc(c.compatibility) + ') · ' + c.ms + ' ms<br>' +
        'Session scope: <b>' + esc(c.scope) + '</b> · create session: ' + yes(c.canCreateSession) + ' · read capture: ' + yes(c.canReadState) + ' · view definitions: ' + yes(c.canViewDefinition) + ' · Query Store: ' + esc(c.queryStore || 'off/unknown') + '</div>' +
        (c.problems.length ? '<ul class="text-danger mb-1">' + c.problems.map(function (p) { return '<li>' + esc(p) + '</li>'; }).join('') + '</ul>' : '') +
        (c.notes.length ? '<ul class="text-muted mb-1">' + c.notes.map(function (p) { return '<li>' + esc(p) + '</li>'; }).join('') + '</ul>' : '') +
        '<details><summary>Events and actions offered</summary><div class="text-muted">' + esc(c.events.join(', ')) + '<br>' + esc(c.actions.join(', ')) + '</div></details>';
    }).catch(function (e) { PF.err($('pf-cap'), e); }));
  });
  function yes(b) { return b ? '<span class="text-success">yes</span>' : '<span class="text-danger fw-semibold">no</span>'; }

  $('pf-cleanup').addEventListener('click', function () {
    var b = this;
    PF.busy(b, PF.post('/targets/' + st.target + '/cleanup').then(function (r) { PF.toast(r.dropped.length ? 'Removed: ' + r.dropped.join(', ') : 'Nothing to clean up.'); }).catch(function (e) { PF.toast(e.message, 'danger'); }));
  });

  // ------------------------------------------------------------------ procedures (searchable, multi-select)
  var procTimer;
  $('pf-proc-q').addEventListener('input', function () { clearTimeout(procTimer); var v = this.value; procTimer = setTimeout(function () { searchProcs(v); }, 250); });
  function searchProcs(q) {
    if (!st.target) return;
    $('pf-proc-list').innerHTML = '<div class="text-muted p-1">Searching…</div>';
    PF.get('/targets/' + st.target + '/procedures?q=' + encodeURIComponent(q)).then(function (list) {
      st.procs = list;
      $('pf-proc-list').innerHTML = list.length === 0 ? '<div class="text-muted p-1">No procedure matches.</div>' : list.map(function (p, i) {
        var on = st.selected.indexOf(p.name) >= 0;
        return '<div class="form-check" role="option" aria-selected="' + on + '"><input class="form-check-input" type="checkbox" id="pf-p' + i + '" data-proc="' + esc(p.name) + '"' + (on ? ' checked' : '') + ' />' +
          '<label class="form-check-label" for="pf-p' + i + '">' + esc(p.name) + (p.noDefinition ? ' <span class="badge text-bg-light border" title="Encrypted or not visible: capture works, diagnostics cannot read the code">no definition</span>' : '') + (p.clr ? ' <span class="badge text-bg-light border">CLR</span>' : '') + '</label></div>';
      }).join('') + (list.length >= 200 ? '<div class="text-muted p-1">First 200 shown; refine the search.</div>' : '');
    }).catch(function (e) { PF.err($('pf-proc-list'), e); });
  }
  $('pf-proc-list').addEventListener('change', function (e) {
    var cb = e.target.closest('[data-proc]'); if (!cb) return;
    var n = cb.getAttribute('data-proc');
    if (cb.checked) { if (st.selected.indexOf(n) < 0) st.selected.push(n); } else st.selected = st.selected.filter(function (x) { return x !== n; });
    cb.closest('[role=option]').setAttribute('aria-selected', cb.checked);
    renderSelected();
  });
  function renderSelected() {
    $('pf-proc-sel').innerHTML = st.selected.length === 0 ? '<span class="small text-muted">No procedure selected.</span>' :
      st.selected.map(function (n) { return '<span class="badge text-bg-primary me-1 mb-1">' + esc(n) + ' <button type="button" class="btn-close btn-close-white ms-1" style="font-size:.5rem" aria-label="Remove ' + esc(n) + '" data-unsel="' + esc(n) + '"></button></span>'; }).join('');
    updateButtons();
  }
  $('pf-proc-sel').addEventListener('click', function (e) {
    var b = e.target.closest('[data-unsel]'); if (!b) return;
    var n = b.getAttribute('data-unsel'); st.selected = st.selected.filter(function (x) { return x !== n; });
    var cb = document.querySelector('[data-proc="' + CSS.escape(n) + '"]'); if (cb) cb.checked = false;
    renderSelected();
  });

  // ------------------------------------------------------------------ entity mappings
  function loadMaps() {
    PF.get('/targets/' + st.target + '/maps').then(function (list) {
      st.maps = list;
      $('pf-maps').innerHTML = list.length === 0 ? '<span class="text-muted">No entity mapping for this database.</span>' : list.map(function (m) {
        return '<div class="form-check d-flex gap-1 align-items-start"><input class="form-check-input mt-1" type="checkbox" id="pf-map' + m.id + '" data-map="' + m.id + '" />' +
          '<label class="form-check-label flex-grow-1" for="pf-map' + m.id + '"><b>' + esc(m.entity) + '.' + esc(m.operation) + '</b> <span class="text-muted">' + esc(m.kind) + ': <code>' + esc(m.pattern) + '</code></span></label>' +
          (st.rights['profiler.capture'] ? '<button type="button" class="btn btn-link btn-sm p-0 text-danger" data-delmap="' + m.id + '" aria-label="Delete mapping ' + esc(m.entity + '.' + m.operation) + '" data-confirm="Delete this mapping?">✕</button>' : '') + '</div>';
      }).join('');
    });
  }
  $('pf-maps').addEventListener('change', updateButtons);
  $('pf-maps').addEventListener('click', function (e) {
    var b = e.target.closest('[data-delmap]'); if (!b) return;
    PF.api('DELETE', '/maps/' + b.getAttribute('data-delmap')).then(loadMaps);
  });
  $('pf-map-toggle').addEventListener('click', function () { var f = $('pf-map-form'); f.classList.toggle('d-none'); this.setAttribute('aria-expanded', !f.classList.contains('d-none')); });
  $('pf-m-add').addEventListener('click', function () {
    var b = this;
    PF.busy(b, PF.post('/targets/' + st.target + '/maps', { entity: $('pf-m-e').value, operation: $('pf-m-o').value, kind: $('pf-m-k').value, pattern: $('pf-m-p').value })
      .then(function () { $('pf-m-p').value = ''; PF.toast('Mapping saved.'); loadMaps(); }).catch(function (e) { PF.toast(e.message, 'danger'); }));
  });
  $('pf-tags').addEventListener('change', updateButtons);
  $('pf-sql').addEventListener('change', updateButtons);

  function mapIds() { return Array.prototype.map.call(document.querySelectorAll('[data-map]:checked'), function (c) { return +c.getAttribute('data-map'); }); }

  Array.prototype.forEach.call(document.querySelectorAll('input[name=pf-mode]'), function (r) {
    r.addEventListener('change', function () {
      var foc = $('pf-mode-foc').checked; $('pf-plans').disabled = !foc; if (!foc) $('pf-plans').checked = false;
      if (foc && +$('pf-min').value > 10) $('pf-min').value = 5;
    });
  });

  // ------------------------------------------------------------------ sessions
  function loadSessions() {
    PF.get('/sessions?targetId=' + st.target).then(function (list) {
      $('pf-open').innerHTML = '<option value="">Open Session…</option>' + list.map(function (s) {
        return '<option value="' + s.id + '">' + (s.saved ? '★ ' : '') + esc(s.name) + ' · ' + esc(s.state) + ' · ' + s.eventsKept + ' events</option>';
      }).join('');
      var running = list.find(function (s) { return s.state === 'Running' || s.state === 'Stopping'; });
      if (running && !st.session) openSession(running.id);
    });
  }
  $('pf-open').addEventListener('change', function () { if (this.value) openSession(+this.value); });

  function openSession(id) {
    st.page = 1; st.since = null;
    return PF.get('/sessions/' + id).then(function (r) { st.session = r.session; st.scope = r.scope; status(); load(); schedule(); });
  }

  function updateButtons() {
    var s = st.session, running = s && (s.state === 'Running' || s.state === 'Starting' || s.state === 'Stopping');
    $('pf-start').disabled = !st.target || !!running || !st.rights['profiler.capture'];
    $('pf-start').title = !st.rights['profiler.capture'] ? 'Needs the profiler capture permission' : !st.target ? 'Choose a database first' : '';
    var narrow = st.selected.length > 0 ? 'Traces only the ' + st.selected.length + ' selected procedure(s)' : 'Traces every stored procedure of the selected database';
    var extra = [];
    if ($('pf-sql').checked) extra.push('ad-hoc SQL');
    if (mapIds().length) extra.push(mapIds().length + ' entity mapping(s)');
    if ($('pf-tags').checked) extra.push('instrumented calls');
    $('pf-scope-note').textContent = narrow + (extra.length ? ' plus ' + extra.join(', ') : '') + '. Change it under Options (optional).';
    $('pf-stop').disabled = !running || !st.rights['profiler.capture'];
    ['pf-pause', 'pf-clear', 'pf-csv', 'pf-json'].forEach(function (x) { $(x).disabled = !s; });
    $('pf-save').disabled = !s || !st.rights['profiler.capture'];
  }

  $('pf-start').addEventListener('click', function () {
    var b = this;
    var body = {
      targetId: +st.target, name: $('pf-name').value, mode: $('pf-mode-foc').checked ? 'focused' : 'standard', procedures: st.selected, focusProcedures: st.selected,
      entityMapIds: mapIds(), entityTags: $('pf-tags').checked, appName: $('pf-app').value, login: $('pf-login').value, sessionId: $('pf-spid').value ? +$('pf-spid').value : null,
      correlation: $('pf-corr').value, minutes: +$('pf-min').value, maxEvents: +$('pf-max').value, minDurationMs: +$('pf-thr').value || 0, collectPlans: $('pf-plans').checked,
      includeSql: $('pf-sql').checked
    };
    if (body.mode === 'focused' && st.selected.length === 0) { PF.toast('Statement detail needs the procedures to look inside: select them under Options.', 'warning'); return; }
    PF.busy(b, PF.post('/sessions', body).then(function (r) {
      PF.toast('Capture started on the server.');
      if (r.notes && r.notes.length) $('pf-status').dataset.notes = r.notes.join(' ');
      st.session = r.session; st.scope = body; st.page = 1; st.since = null; status(); load(); schedule(); loadSessions();
    }).catch(function (e) { $('pf-status').innerHTML = '<div class="alert alert-danger py-2 mb-0" role="alert">' + esc(e.message) + '</div>'; }));
  });
  $('pf-stop').addEventListener('click', function () {
    var b = this;
    PF.busy(b, PF.post('/sessions/' + st.session.id + '/stop').then(function (s) { st.session = s; status(); load(); loadSessions(); PF.toast('Capture stopped and removed from the server.'); }).catch(function (e) { PF.toast(e.message, 'danger'); }));
  });
  $('pf-pause').addEventListener('click', function () {
    st.paused = !st.paused; this.setAttribute('aria-pressed', st.paused);
    this.textContent = st.paused ? '▶ Resume Display' : '⏸ Pause Display';
    status(); if (!st.paused) load();
  });
  $('pf-clear').addEventListener('click', function () { st.since = new Date().toISOString(); st.page = 1; load(); PF.toast('View cleared. Stored calls are kept; reopen the session to see them again.'); });
  $('pf-save').addEventListener('click', function () {
    var name = prompt('Name for this saved capture:', st.session.name); if (name === null) return;
    var b = this;
    PF.busy(b, PF.post('/sessions/' + st.session.id + '/save', { name: name }).then(function (s) { st.session = s; status(); loadSessions(); PF.toast('Saved (kept beyond the retention period).'); }));
  });
  $('pf-csv').addEventListener('click', function () { PF.download('/api/profiler/sessions/' + st.session.id + '/export?format=csv'); });
  $('pf-json').addEventListener('click', function () { PF.download('/api/profiler/sessions/' + st.session.id + '/export?format=json'); });

  function schedule() {
    clearTimeout(st.timer);
    var s = st.session; if (!s) return;
    var live = s.state === 'Running' || s.state === 'Starting' || s.state === 'Stopping';
    if (!live) return;
    st.timer = setTimeout(function () {
      if (document.hidden) return schedule();
      PF.get('/sessions/' + s.id).then(function (r) { st.session = r.session; status(); if (!st.paused) load(); schedule(); }).catch(schedule);
    }, 5000);
  }

  function status() {
    var s = st.session; updateButtons(); if (!s) { $('pf-status').innerHTML = ''; return; }
    var live = s.state === 'Running';
    var warn = [];
    if (s.dropped > 0) warn.push(s.dropped.toLocaleString() + ' event(s) dropped by the engine (buffer full)');
    if (s.lost > 0) warn.push(s.lost.toLocaleString() + ' event(s) lost before they were read (ring buffer overwritten)');
    if (s.truncated) warn.push('capture truncated (ring buffer output or the event limit)');
    $('pf-status').innerHTML =
      '<div class="d-flex flex-wrap gap-3 align-items-center"><span><b>' + esc(s.name) + '</b> ' + PF.state(s.state) + (s.saved ? ' <span class="badge text-bg-light border">saved</span>' : '') + '</span>' +
      '<span>' + esc(s.platform || '') + ' · ' + esc(s.xeScope || '') + ' session <code>' + esc(s.xeName) + '</code> · ' + esc(s.mode) + '</span>' +
      (s.endsUtc && live ? '<span>ends ' + PF.time(s.endsUtc) + '</span>' : '') + '</div>' +
      '<div class="text-muted">Events read ' + s.eventsRead.toLocaleString() + ' · stored ' + s.eventsKept.toLocaleString() + ' / ' + s.maxEvents.toLocaleString() + ' · excluded (unmapped, self or over limit) ' + s.eventsExcluded.toLocaleString() +
      (s.lastPollUtc ? ' · last read ' + PF.time(s.lastPollUtc) : '') + (s.stopReason ? ' · ' + esc(s.stopReason) : '') + '</div>' +
      (warn.length ? '<div class="text-danger fw-semibold">⚠ ' + esc(warn.join('; ')) + '</div>' : '') +
      (s.error ? '<div class="text-danger">' + esc(s.error) + '</div>' : '') +
      (st.paused ? '<div class="alert alert-info py-1 px-2 mt-1 mb-0">Display paused. ' + (live ? 'The capture <b>keeps running on the server</b>; use Stop Capture to end it.' : '') + '</div>' : '') +
      ($('pf-status').dataset.notes ? '<div class="text-muted">' + esc($('pf-status').dataset.notes) + '</div>' : '');
  }

  // ------------------------------------------------------------------ calls table (server-side paging and sorting)
  ['pf-q', 'pf-fs', 'pf-fsrc'].forEach(function (id) { $(id).addEventListener(id === 'pf-q' ? 'input' : 'change', function () { st.page = 1; clearTimeout(st.qt); st.qt = setTimeout(load, 250); }); });
  $('pf-v-calls').addEventListener('change', function () { st.view = 'calls'; load(); });
  $('pf-v-groups').addEventListener('change', function () { st.view = 'groups'; load(); });

  var COLS = [['utc', 'Time'], ['proc', 'Procedure / entity operation'], ['duration', 'Duration (ms)'], ['cpu', 'CPU (ms)'], [null, 'Wait (ms)'], ['reads', 'Logical reads'], ['writes', 'Writes'], ['rows', 'Rows'], [null, 'App · session'], ['status', 'Status']];

  /** Busiest, slowest and failing procedures of this trace at a glance. */
  function summary() {
    var box = $('pf-summary'); if (!box || !st.session) return;
    PF.get('/sessions/' + st.session.id + '/groups').then(function (g) {
      if (!g.length) { box.innerHTML = ''; return; }
      var total = g.reduce(function (a, x) { return a + x.calls; }, 0), failed = g.reduce(function (a, x) { return a + x.failed; }, 0), canc = g.reduce(function (a, x) { return a + x.cancelled; }, 0);
      function top(list, f, fmt) { return list.slice().sort(function (a, b) { return (f(b) || 0) - (f(a) || 0); }).filter(function (x) { return f(x); }).slice(0, 3).map(function (x) { return '<div class="text-truncate" title="' + esc(x.key) + '"><code>' + esc(x.key) + '</code> ' + fmt(x) + '</div>'; }).join('') || '<div class="text-muted">–</div>'; }
      function card(t, b) { return '<div class="col-6 col-lg"><div class="border rounded p-2 h-100"><div class="small text-muted">' + t + '</div><div class="small">' + b + '</div></div></div>'; }
      box.innerHTML = '<div class="row g-2 mb-2">' +
        card('Calls', '<span class="fs-5 fw-bold">' + total.toLocaleString() + '</span> in ' + g.length + ' procedure(s) / operation(s)' + (failed ? '<div class="text-danger">' + failed + ' failed</div>' : '') + (canc ? '<div class="text-warning-emphasis">' + canc + ' cancelled / timed out</div>' : '')) +
        card('Slowest (median)', top(g, function (x) { return x.medianUs; }, function (x) { return PF.ms(x.medianUs) + ' ms'; })) +
        card('Slowest single call', top(g, function (x) { return x.maxUs; }, function (x) { return PF.ms(x.maxUs) + ' ms'; })) +
        card('Most CPU (total)', top(g, function (x) { return x.cpuUs; }, function (x) { return PF.ms(x.cpuUs) + ' ms'; })) +
        card('Most called', top(g, function (x) { return x.calls; }, function (x) { return '×' + x.calls; })) + '</div>';
    }).catch(function () { box.innerHTML = ''; });
  }

  function load() {
    var s = st.session; if (!s) return;
    summary();
    if (st.view === 'groups') return loadGroups();
    var q = '?page=' + st.page + '&size=50&sort=' + st.sort + '&dir=' + st.dir + '&q=' + encodeURIComponent($('pf-q').value) + '&status=' + encodeURIComponent($('pf-fs').value) + '&source=' + encodeURIComponent($('pf-fsrc').value) +
      '&correlation=' + encodeURIComponent($('pf-corr').value) + (st.since ? '&since=' + encodeURIComponent(st.since) : '') + ($('pf-thr').value !== '' ? '&minMs=' + (+$('pf-thr').value || 0) : '');
    PF.get('/sessions/' + s.id + '/calls' + q).then(function (r) {
      $('pf-counts').innerHTML = r.counts.map(function (c) { return PF.status(c.status) + ' ' + c.n; }).join(' &nbsp; ') +
        (r.hidden ? ' &nbsp; <span class="text-muted">' + r.hidden + ' fast successful call(s) hidden by the threshold (not discarded)</span>' : '');
      if (r.rows.length === 0) { $('pf-table').innerHTML = '<div class="text-muted small p-2">' + (s.state === 'Running' ? 'Waiting for calls of the selected workload…' : 'No calls in this view.') + '</div>'; $('pf-pager').innerHTML = ''; return; }
      $('pf-table').innerHTML = '<table class="table table-sm table-hover align-middle pf-calls" data-no-sort><caption class="visually-hidden">Captured calls, ' + r.total + ' in total</caption><thead><tr>' +
        COLS.map(function (c) {
          if (!c[0]) return '<th scope="col">' + c[1] + '</th>';
          var on = st.sort === c[0];
          return '<th scope="col" aria-sort="' + (on ? (st.dir === 'asc' ? 'ascending' : 'descending') : 'none') + '"><button type="button" class="btn btn-link btn-sm p-0 text-reset fw-semibold no-busy" data-sort="' + c[0] + '">' + c[1] + (on ? (st.dir === 'asc' ? ' ▲' : ' ▼') : '') + '</button></th>';
        }).join('') + '</tr></thead><tbody>' +
        r.rows.map(function (c) {
          var name = c.source === 'procedure' ? esc(c.schemaName + '.' + c.procName) + (c.nestedCalls ? '<div class="small pf-path" title="Execution path">↳ ' + esc(c.path || '') + '</div>' : '') + (c.entity ? '<div class="small text-muted">' + esc(c.entity + '.' + c.operation) + ' · ' + esc(c.entityBasis) + '</div>' : '')
            : c.source === 'sql' ? '<span class="badge text-bg-light border">SQL</span> ' + esc(c.path || 'SQL') + '<div class="small text-muted text-truncate" style="max-width:420px" title="' + esc(c.paramsRedacted || '') + '">' + esc(c.paramsRedacted || '') + '</div>'
            : '<span class="badge text-bg-light border">entity</span> ' + esc(c.entity + '.' + c.operation) + '<div class="small text-muted">' + esc(c.entityBasis) + ' · fp ' + esc(c.fingerprint || '') + '</div>';
          return '<tr tabindex="0" data-call="' + c.id + '" role="button" aria-label="Open call details">' +
            '<td class="text-nowrap small">' + PF.time(c.utc) + '</td><td>' + name + (c.nestedCalls ? ' <span class="badge text-bg-light border" title="nested selected procedures">+' + c.nestedCalls + ' nested</span>' : '') + (c.statements ? ' <span class="badge text-bg-light border">' + c.statements + ' stmt</span>' : '') + '</td>' +
            '<td class="text-end" title="' + esc(c.metricBasis) + '">' + PF.ms(c.durationUs) + '</td><td class="text-end" title="' + esc(c.metricBasis) + '">' + PF.ms(c.cpuUs) + '</td><td class="text-end" title="duration minus CPU: time spent waiting (locks, I/O, network)">' + (c.durationUs != null && c.cpuUs != null ? PF.ms(Math.max(0, c.durationUs - c.cpuUs)) : PF.ms(null)) + '</td><td class="text-end">' + PF.num(c.reads) + '</td><td class="text-end">' + PF.num(c.writes) + '</td><td class="text-end">' + PF.num(c.rows) + '</td>' +
            '<td class="small">' + esc(c.app || '') + '<div class="text-muted">spid ' + c.spid + (c.correlation ? ' · corr ' + esc(c.correlation) : '') + '</div></td>' +
            '<td>' + PF.status(c.status) + (c.errorSummary ? '<div class="small text-danger text-truncate" style="max-width:220px" title="' + esc(c.errorSummary) + '">' + esc(c.errorSummary) + '</div>' : '') + '</td></tr>';
        }).join('') + '</tbody></table>';
      var pages = Math.max(1, Math.ceil(r.total / r.size));
      $('pf-pager').innerHTML = '<span>' + r.total.toLocaleString() + ' call(s) · page ' + r.page + ' of ' + pages + '</span><span>' +
        '<button type="button" class="btn btn-sm btn-outline-secondary no-busy" data-page="' + (r.page - 1) + '"' + (r.page <= 1 ? ' disabled' : '') + '>‹ Previous</button> ' +
        '<button type="button" class="btn btn-sm btn-outline-secondary no-busy" data-page="' + (r.page + 1) + '"' + (r.page >= pages ? ' disabled' : '') + '>Next ›</button></span>';
    }).catch(function (e) { PF.err($('pf-table'), e); });
  }
  function loadGroups() {
    PF.get('/sessions/' + st.session.id + '/groups').then(function (list) {
      $('pf-pager').innerHTML = ''; $('pf-counts').innerHTML = '';
      $('pf-table').innerHTML = list.length === 0 ? '<div class="text-muted small p-2">No calls yet.</div>' : '<table class="table table-sm align-middle"><thead><tr><th scope="col">Procedure / entity operation</th><th scope="col" class="text-end">Calls</th><th scope="col" class="text-end">Failed</th><th scope="col" class="text-end">Cancelled / timed out</th><th scope="col" class="text-end">Incomplete</th><th scope="col" class="text-end">Median (ms)</th><th scope="col" class="text-end">Max (ms)</th><th scope="col" class="text-end">CPU total (ms)</th><th scope="col" class="text-end">Reads total</th><th scope="col"></th></tr></thead><tbody>' +
        list.map(function (g) {
          return '<tr><td>' + (g.source === 'procedure' ? '' : '<span class="badge text-bg-light border">entity</span> ') + esc(g.key) + '</td><td class="text-end">' + g.calls + '</td><td class="text-end">' + g.failed + '</td><td class="text-end">' + g.cancelled + '</td><td class="text-end">' + g.incomplete + '</td>' +
            '<td class="text-end">' + PF.ms(g.medianUs) + '</td><td class="text-end">' + PF.ms(g.maxUs) + '</td><td class="text-end">' + PF.ms(g.cpuUs) + '</td><td class="text-end">' + PF.num(g.reads) + '</td>' +
            '<td>' + (g.source === 'procedure' ? '<a class="btn btn-sm btn-outline-primary" href="/Profiler/Diagnostics?target=' + st.target + '&proc=' + encodeURIComponent(g.key) + '&session=' + st.session.id + '">Analyze</a>' : '') + '</td></tr>';
        }).join('') + '</tbody></table>';
    }).catch(function (e) { PF.err($('pf-table'), e); });
  }
  $('pf-table').addEventListener('click', function (e) {
    var s = e.target.closest('[data-sort]');
    if (s) { var k = s.getAttribute('data-sort'); st.dir = st.sort === k && st.dir === 'desc' ? 'asc' : 'desc'; st.sort = k; st.page = 1; return load(); }
    var tr = e.target.closest('[data-call]'); if (tr) detail(+tr.getAttribute('data-call'));
  });
  $('pf-table').addEventListener('keydown', function (e) { var tr = e.target.closest('[data-call]'); if (tr && (e.key === 'Enter' || e.key === ' ')) { e.preventDefault(); detail(+tr.getAttribute('data-call')); } });
  $('pf-pager').addEventListener('click', function (e) { var b = e.target.closest('[data-page]'); if (b) { st.page = +b.getAttribute('data-page'); load(); } });

  // ------------------------------------------------------------------ call detail
  function detail(id, raw) {
    var body = $('pf-detail-body'); body.innerHTML = '<div class="text-muted">Loading…</div>';
    var oc = bootstrap.Offcanvas.getOrCreateInstance($('pf-detail')); oc.show();
    PF.get('/sessions/' + st.session.id + '/calls/' + id + (raw ? '?raw=true' : '')).then(function (d) {
      var c = d.call, x = d.detail || {};
      var title = c.source === 'procedure' ? c.schemaName + '.' + c.procName : c.entity + '.' + c.operation;
      $('pf-detail-h').textContent = title;
      var stmts = d.events.filter(function (e) { return e.kind === 'sp_statement_completed'; });
      var errs = (x.errors || []);
      body.innerHTML =
        '<div class="mb-2">' + PF.status(c.status) + ' <span class="small text-muted">' + PF.time(c.utc) + ' · spid ' + c.spid + ' · ' + esc(c.app || '') + ' · ' + esc(c.login || '') + '</span></div>' +
        (c.errorSummary ? '<div class="alert alert-' + (c.status === 'Completed' ? 'warning' : 'danger') + ' py-2 small">' + esc(c.errorSummary) + '</div>' : '') +
        '<table class="table table-sm small" data-no-sort><tbody>' +
        '<tr><th scope="row">Duration</th><td>' + PF.ms(c.durationUs) + ' ms</td></tr><tr><th scope="row">CPU</th><td>' + PF.ms(c.cpuUs) + ' ms</td></tr>' +
        '<tr><th scope="row">Logical reads / writes</th><td>' + PF.num(c.reads) + ' / ' + PF.num(c.writes) + '</td></tr><tr><th scope="row">Rows</th><td>' + PF.num(c.rows) + '</td></tr>' +
        '<tr><th scope="row">Evidence</th><td><span class="badge text-bg-light border">directly captured</span> ' + esc(c.metricBasis) + '</td></tr>' +
        (c.entity ? '<tr><th scope="row">Entity</th><td>' + esc(c.entity + '.' + c.operation) + ' <span class="badge text-bg-light border">' + esc(c.entityBasis) + '</span>' + (c.correlation ? ' · correlation ' + esc(c.correlation) : '') + '</td></tr>' : '') +
        (c.fingerprint ? '<tr><th scope="row">Fingerprint</th><td><code>' + esc(c.fingerprint) + '</code></td></tr>' : '') +
        '</tbody></table>' +
        '<h3 class="h6">SQL and parameters</h3>' +
        '<pre class="pf-pre small" id="pf-sqltext">' + esc(d.values.raw || d.values.redacted || '(no statement text captured for this call)') + '</pre>' +
        '<div class="small text-muted mb-1">' + esc(d.values.raw ? 'Raw values as sent by the client (shown because you asked; not stored in exports).' : d.values.note) + '</div>' +
        (st.rights['profiler.capture'] && !raw && d.values.redacted ? '<button type="button" class="btn btn-sm btn-outline-warning mb-2" id="pf-raw">Show raw parameter values</button>' : '') +
        (d.parameters ? '<div class="small mb-2"><b>Parameter types and direction</b> <span class="text-muted">(' + esc(d.parameters.source) + ')</span>' + (d.parameters.list ? '<table class="table table-sm small mb-0" data-no-sort><thead><tr><th>Name</th><th>Type</th><th>Direction</th><th>Default</th></tr></thead><tbody>' +
          d.parameters.list.map(function (p) { return '<tr><td>' + esc(p.name) + '</td><td>' + esc(p.type) + '</td><td>' + esc(p.direction) + '</td><td>' + (p.hasDefault ? 'yes' : '') + '</td></tr>'; }).join('') + '</tbody></table>' : '<div class="text-danger">' + esc(d.parameters.error || '') + '</div>') + '</div>' : '') +
        '<h3 class="h6">Timeline</h3>' +
        (c.source === 'procedure' ? '<div class="small mb-1"><b>Execution path</b> (nested calls are part of this invocation, not counted separately)</div>' + tree(c, x) : '') +
        (stmts.length ? '<table class="table table-sm small" data-no-sort><thead><tr><th>Line</th><th>Statement</th><th class="text-end">ms</th><th class="text-end">CPU ms</th><th class="text-end">Reads</th><th>Plan</th></tr></thead><tbody>' +
          stmts.map(function (e) { return '<tr><td>' + (e.line || '') + '</td><td><code class="small">' + esc(e.statement || '') + '</code></td><td class="text-end">' + PF.ms(e.durationUs) + '</td><td class="text-end">' + PF.ms(e.cpuUs) + '</td><td class="text-end">' + PF.num(e.reads) + '</td><td>' + (e.planHandle ? '<button type="button" class="btn btn-link btn-sm p-0" data-plan="' + esc(e.planHandle) + '">cached plan</button>' + (e.queryHash ? '<div class="text-muted">qh ' + esc(e.queryHash) + '</div>' : '') : '') + '</td></tr>'; }).join('') + '</tbody></table>'
          : '<div class="small text-muted mb-2">' + (st.session.mode === 'focused' ? 'No statements captured for this call.' : 'Statements are captured only in focused mode.') + '</div>') +
        (errs.length ? '<h3 class="h6">Errors</h3><ul class="small">' + errs.map(function (e) { return '<li>' + (e.number ? 'Msg ' + e.number + ', severity ' + e.severity + (e.line ? ', line ' + e.line : '') + ': ' : '') + esc(e.message || '') + '</li>'; }).join('') + '</ul>' : '') +
        ((x.notes || []).length ? '<div class="small text-muted">' + x.notes.map(esc).join('<br>') + '</div>' : '') +
        '<div id="pf-plan" class="small"></div>' +
        '<details class="small mt-2"><summary>Raw events (' + d.events.length + ')</summary><table class="table table-sm small" data-no-sort><tbody>' + d.events.map(function (e) { return '<tr><td>' + e.activitySeq + '</td><td>' + esc(e.kind) + '</td><td>' + esc(e.objectName || '') + '</td><td>' + PF.ms(e.durationUs) + '</td><td>' + esc(e.result || '') + '</td></tr>'; }).join('') + '</tbody></table></details>' +
        (c.source === 'procedure' && st.rights['profiler.analyze'] ? '<a class="btn btn-primary mt-3" href="/Profiler/Diagnostics?target=' + st.target + '&proc=' + encodeURIComponent(c.schemaName + '.' + c.procName) + '&session=' + st.session.id + '&call=' + c.id + '">Analyze this call →</a>' : '');
      var rb = $('pf-raw'); if (rb) rb.addEventListener('click', function () { detail(id, true); });
    }).catch(function (e) { PF.err(body, e); });
  }
  $('pf-detail-body').addEventListener('click', function (e) {
    var b = e.target.closest('[data-plan]'); if (!b) return;
    $('pf-plan').innerHTML = 'Loading plan…';
    PF.get('/sessions/' + st.session.id + '/plan?handle=' + encodeURIComponent(b.getAttribute('data-plan'))).then(function (p) {
      $('pf-plan').innerHTML = !p.found ? '<div class="text-muted">' + esc(p.note) + '</div>' :
        '<div class="border rounded p-2 mt-2"><b>' + esc(p.kind) + '</b><div>Operators: ' + Object.keys(p.summary.operators).map(function (k) { return esc(k) + ' ×' + p.summary.operators[k]; }).join(', ') + '</div>' +
        (p.summary.warnings.length ? '<div class="text-danger">Warnings: ' + p.summary.warnings.map(esc).join(', ') + '</div>' : '') + '</div>';
    }).catch(function (e) { PF.err($('pf-plan'), e); });
  });

  /** The execution path as a tree: the call, what it called (recursively), with duration and status of each nested call. */
  function tree(c, x) {
    function node(n) {
      return '<li><span class="pf-node">' + esc(n.proc) + '</span> <span class="text-muted">' + PF.ms(n.durationUs) + ' ms</span> ' + PF.status(n.status) + (n.statements && n.statements.length ? ' <span class="badge text-bg-light border">' + n.statements.length + ' stmt</span>' : '') +
        ((n.children || []).length ? '<ul>' + n.children.map(node).join('') + '</ul>' : '') + '</li>';
    }
    return '<ul class="pf-tree small mb-2"><li><span class="pf-node fw-semibold">' + esc(c.schemaName + '.' + c.procName) + '</span> <span class="text-muted">' + PF.ms(c.durationUs) + ' ms</span> ' + PF.status(c.status) +
      ((x.nested || []).length ? '<ul>' + x.nested.map(node).join('') + '</ul>' : '') + '</li></ul>';
  }

  /** Opened from a database tab (?ref=m:5&db=Shop&start=1): register the database if needed and start tracing at once. */
  function quickOpen() {
    var ref = PF.qs('ref'), db = PF.qs('db');
    if (!ref || !db) return null;
    return PF.post('/quick', { ref: ref, database: db }).then(function (t) {
      return loadTargets(t.id).then(function () {
        if (PF.qs('start') !== '1' || !st.rights['profiler.capture']) return;
        return PF.get('/sessions?targetId=' + t.id).then(function (list) {
          var running = list.find(function (x) { return x.state === 'Running' || x.state === 'Starting'; });
          if (running) return openSession(running.id);
          PF.toast('Tracing ' + db + ' started (every stored procedure, 15 minutes).');
          $('pf-start').click();
        });
      });
    }).catch(function (e) { $('pf-status').innerHTML = '<div class="alert alert-danger py-2 mb-0" role="alert">' + esc(e.message) + '</div>'; });
  }

  // ------------------------------------------------------------------ start
  PF.get('/me').then(function (r) {
    st.rights = r;
    loadConnections();
    var want = PF.qs('target'); var last = null; try { last = localStorage.getItem('pf-target'); } catch (e) { }
    (quickOpen() || loadTargets(want || last).then(function () { var sid = PF.qs('session'); if (sid) openSession(+sid); }));
    if (!r['profiler.capture']) $('pf-status').innerHTML = '<div class="alert alert-secondary py-2 mb-0">You can open saved captures. Starting a capture needs the profiler capture permission.</div>';
  });
  document.addEventListener('visibilitychange', function () { if (!document.hidden) schedule(); });
})();
