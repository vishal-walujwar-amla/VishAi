/* VishAi DBA toolbox: the Actions tab, the Health check tab, one-click buttons on panel rows, and the action dialog (preview -> confirm -> run -> live result). */
(function () {
  'use strict';
  var M = window.VAMon, VAC = window.VAC;
  if (!M) return;
  var esc = M.esc, api = M.api, $ = M.$, $all = M.$all;

  var inst = null;   // the server page this toolbox is attached to: {id, meta, db(), reloadPanel()}

  // ====================================================================================================================
  // Action dialog
  // ====================================================================================================================
  var modalEl = null, modal = null, catalog = null, catalogFor = null;

  async function loadCatalog(id) {
    if (catalog && catalogFor === id) return catalog;
    catalog = await api('/actions?' + M.qs({ targetId: id })); catalogFor = id; return catalog;
  }
  function find(key) { return (catalog.actions || []).filter(function (a) { return a.key === key; })[0]; }

  function ensureModal() {
    if (modalEl) return;
    modalEl = document.createElement('div'); modalEl.className = 'modal fade'; modalEl.tabIndex = -1;
    modalEl.innerHTML = '<div class="modal-dialog modal-lg modal-dialog-scrollable"><div class="modal-content"><div class="modal-header"><div><h5 class="modal-title" id="am-title"></h5><div class="small text-muted" id="am-desc"></div></div>' +
      '<button type="button" class="btn-close" data-bs-dismiss="modal"></button></div><div class="modal-body" id="am-body"></div><div class="modal-footer" id="am-foot"></div></div></div>';
    document.body.appendChild(modalEl);
    modal = new bootstrap.Modal(modalEl);
  }

  function field(p, value, dbs) {
    var id = 'af-' + p.key, req = p.required ? ' <span class="text-danger">*</span>' : '';
    var label = '<label class="form-label small mb-1" for="' + id + '">' + esc(p.label) + req + '</label>';
    var help = p.help ? '<div class="form-text">' + esc(p.help) + '</div>' : '';
    if (p.type === 'bool') return '<div class="col-12"><div class="form-check"><input class="form-check-input" type="checkbox" id="' + id + '" data-p="' + p.key + '"' + (value === 'true' || value === true ? ' checked' : '') + '><label class="form-check-label small" for="' + id + '">' + esc(p.label) + '</label></div>' + help + '</div>';
    if (p.type === 'select') return '<div class="col-md-6">' + label + '<select class="form-select form-select-sm" id="' + id + '" data-p="' + p.key + '">' + (p.options || []).map(function (o) { return '<option' + (String(o) === String(value) ? ' selected' : '') + '>' + esc(o) + '</option>'; }).join('') + '</select>' + help + '</div>';
    if (p.key === 'database') return '<div class="col-md-6">' + label + '<input class="form-control form-control-sm" id="' + id + '" data-p="database" list="af-dbs" value="' + esc(value || '') + '" autocomplete="off"><datalist id="af-dbs">' + (dbs || []).map(function (d) { return '<option value="' + esc(d) + '">'; }).join('') + '</datalist>' + help + '</div>';
    if (p.type === 'secret') return '<div class="col-md-6">' + label + '<div class="input-group input-group-sm"><input class="form-control" id="' + id + '" data-p="' + p.key + '" type="password" autocomplete="new-password" spellcheck="false" value="">' +
      '<button class="btn btn-outline-secondary no-busy" type="button" data-pw-show="' + id + '" aria-label="Show the password">👁</button><button class="btn btn-outline-secondary no-busy" type="button" data-pw-gen="' + id + '" title="Generate a strong password">🎲</button></div>' + help + '</div>';
    if (p.type === 'sql') return '<div class="col-12">' + label + '<textarea class="form-control form-control-sm" style="font-family:Consolas,monospace" rows="6" id="' + id + '" data-p="' + p.key + '" spellcheck="false">' + esc(value === undefined || value === null ? '' : value) + '</textarea>' + help + '</div>';
    var wide = p.type === 'path' ? 'col-12' : 'col-md-6';
    return '<div class="' + wide + '">' + label + '<input class="form-control form-control-sm" id="' + id + '" data-p="' + p.key + '" type="' + (p.type === 'number' ? 'number' : 'text') + '"' + (p.min !== null && p.min !== undefined ? ' min="' + p.min + '"' : '') + (p.max !== null && p.max !== undefined ? ' max="' + p.max + '"' : '') + ' value="' + esc(value === undefined || value === null ? '' : value) + '" autocomplete="off">' + help + '</div>';
  }

  /** targetId: run the action on that server even when no server page is open (the alert drawer opens fixes on any page). */
  // A strong random password (20 characters, every class), made in the browser with the crypto API.
  function strongPassword() {
    var sets = ['ABCDEFGHJKLMNPQRSTUVWXYZ', 'abcdefghijkmnopqrstuvwxyz', '23456789', '!#%*+-=?@_'], all = sets.join(''), r = new Uint32Array(20), out = [];
    crypto.getRandomValues(r);
    for (var i = 0; i < 20; i++) out.push((i < 4 ? sets[i] : all)[r[i] % (i < 4 ? sets[i].length : all.length)]);
    for (var j = out.length - 1; j > 0; j--) { var k = r[j] % (j + 1), t = out[j]; out[j] = out[k]; out[k] = t; }
    return out.join('');
  }
  document.addEventListener('click', function (e) {
    var sh = e.target.closest('[data-pw-show]'), gen = e.target.closest('[data-pw-gen]');
    if (sh) { var f = document.getElementById(sh.getAttribute('data-pw-show')); f.type = f.type === 'password' ? 'text' : 'password'; }
    if (gen) { var g = document.getElementById(gen.getAttribute('data-pw-gen')); g.value = strongPassword(); g.type = 'text'; g.dispatchEvent(new Event('input', { bubbles: true })); g.select(); }
  });

  async function openAction(key, prefill, targetId) {
    var cx = inst;
    if (targetId && (!inst || Number(inst.id) !== Number(targetId))) cx = { id: Number(targetId), db: function () { return (prefill && prefill.database) || ''; } };
    if (!cx) return;
    ensureModal();
    var cat = await loadCatalog(cx.id), def = find(key);
    if (!def) { alert('That action is not available on ' + (cat.platform || 'this server') + '.'); return; }
    var dbs = []; try { dbs = (await api('/databases?' + M.qs({ targetId: cx.id }))).databases || []; } catch (e) { /* the box still accepts typing */ }
    prefill = prefill || {};
    var values = {};
    def.params.forEach(function (p) {
      var v = prefill[p.key];
      if (v === undefined || v === null) v = p.key === 'database' ? (cx.db() || '') : p.default;
      values[p.key] = v;
    });

    $('#am-title', modalEl).textContent = def.label; $('#am-desc', modalEl).textContent = def.description;
    var disrupt = def.destructive;
    $('#am-body', modalEl).innerHTML = '<div class="row g-2" id="am-form">' + def.params.map(function (p) { return field(p, values[p.key], dbs); }).join('') + '</div>' +
      '<div class="mt-3"><div class="small text-muted mb-1">T-SQL that will run on <b>' + esc(cat.serverName) + '</b></div><pre class="sql-view mb-1" id="am-sql">…</pre>' +
      '<div class="d-flex gap-2 mb-2"><button class="btn btn-sm btn-outline-secondary no-busy" type="button" id="am-copy">Copy for SSMS</button></div><div id="am-warn"></div></div>' +
      '<div id="am-gate"></div>';
    $('#am-foot', modalEl).innerHTML = '<div class="me-auto small" id="am-status"></div><button class="btn btn-outline-secondary no-busy" data-bs-dismiss="modal" type="button">Close</button><button class="btn btn-warning no-busy" id="am-run" type="button" disabled>Run now</button>';

    var gate = $('#am-gate', modalEl);
    // Backups and verifying a backup change no data: they run on every server, Allow changes or not.
    var canRun = cat.allowChanges || def.changesData === false;
    if (!canRun) gate.innerHTML = M.alertBox('warning', '<b>Changes are off for this server.</b> You can still preview and copy the SQL. To run it from here, an administrator turns on <b>Allow changes</b> for this server on <a href="/Admin/Guardrails">Admin › Guardrails</a>.');
    else gate.innerHTML = '<div class="form-check mb-2"><input class="form-check-input" type="checkbox" id="am-reviewed"><label class="form-check-label small" for="am-reviewed">I reviewed the SQL above and want to run it on <b>' + esc(cat.serverName) + '</b></label></div>' +
      (disrupt ? '<div class="mb-2"><label class="form-label small mb-1">This action is disruptive. Type the server name to confirm: <code>' + esc(cat.serverName) + '</code></label><input class="form-control form-control-sm" id="am-typed" autocomplete="off"></div>' : '');

    var timer = null, lastPreview = null, running = false;
    function collect() {
      var v = {}; $all('[data-p]', modalEl).forEach(function (el) { v[el.getAttribute('data-p')] = el.type === 'checkbox' ? (el.checked ? 'true' : 'false') : el.value; });
      return v;
    }
    function updateRun() {
      var run = $('#am-run', modalEl); if (!run) return;
      var ok = lastPreview && !lastPreview.error && canRun && !running;
      if (ok && !$('#am-reviewed', modalEl).checked) ok = false;
      if (ok && disrupt && ($('#am-typed', modalEl).value || '').trim() !== cat.serverName) ok = false;
      run.disabled = !ok;
    }
    async function preview() {
      var v = collect();
      try {
        lastPreview = await api('/actions/preview', { targetId: cx.id, key: key, values: v, database: v.database || cx.db() || null, confirm: false, confirmName: null });
      } catch (e) { lastPreview = { error: e.message }; }
      $('#am-sql', modalEl).textContent = lastPreview.error ? '— ' + lastPreview.error + ' —' : lastPreview.sql;
      $('#am-sql', modalEl).classList.toggle('text-danger', !!lastPreview.error);
      $('#am-warn', modalEl).innerHTML = (lastPreview.warnings || []).map(function (w) { return M.alertBox('warning', esc(w)); }).join('');
      updateRun();
    }
    modalEl.oninput = modalEl.onchange = function (e) {
      if (running) return;
      if (e.target.id === 'am-reviewed' || e.target.id === 'am-typed') { updateRun(); return; }
      clearTimeout(timer); timer = setTimeout(preview, 300);
    };
    $('#am-copy', modalEl).onclick = function (e) { if (lastPreview && lastPreview.sql) { M.copy(lastPreview.sql); e.target.textContent = 'Copied ✔'; setTimeout(function () { e.target.textContent = 'Copy for SSMS'; }, 1500); } };

    $('#am-run', modalEl).onclick = async function () {
      var v = collect(); running = true; updateRun();
      $('#am-run', modalEl).classList.add('is-busy');
      try {
        var r = await api('/actions/run', { targetId: cx.id, key: key, values: v, database: v.database || cx.db() || null, confirm: true, confirmName: ($('#am-typed', modalEl) || {}).value || null });
        if (r.error || r.blocked) { running = false; $('#am-run', modalEl).classList.remove('is-busy'); updateRun(); $('#am-status', modalEl).innerHTML = '<span class="text-danger">' + esc(r.error || r.blocked) + '</span>'; return; }
        $('#am-form', modalEl).classList.add('d-none'); gate.innerHTML = '';
        // the folder of a backup is remembered in this browser: the next one-click backup (database warnings) offers a file there
        if (key === 'backup' && v.target) { var fold = String(v.target).replace(/[\\/][^\\/]*$/, ''); if (fold && fold !== v.target) { try { localStorage.setItem('va-backup-folder', fold); } catch (x) { /* ignore */ } } }
        await follow(r.runId);
      } catch (e) { $('#am-status', modalEl).innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>'; }
      running = false; $('#am-run', modalEl).classList.remove('is-busy'); $('#am-run', modalEl).classList.add('d-none');
      modalEl.focus();   // the Run button just disappeared, taking the focus with it: keep Escape working
    };
    modal.show();
    preview();
  }

  /** Shows a run live until it finishes: status, the server's messages as they arrive, then the result sets. */
  async function follow(runId) {
    var out = $('#am-warn', modalEl);
    for (var i = 0; i < 4000; i++) {
      var r = await api('/actions/run/' + runId);
      var done = r.status === 'Succeeded' || r.status === 'Failed';
      var h = '<div class="d-flex align-items-center gap-2 mb-2"><span class="status-badge status-' + (r.status === 'Succeeded' ? 'Success' : r.status === 'Failed' ? 'Failed' : 'Running') + '">' + esc(r.status) + '</span>' +
        (done ? '<span class="small text-muted">' + (r.durationMs / 1000).toFixed(1) + ' s</span>' : '<span class="spinner-border spinner-border-sm"></span><span class="small text-muted">running on the server… you can close this window: it keeps running</span>') + '</div>';
      if (r.error) h += M.alertBox('danger', esc(r.error));
      if (r.messages) h += '<div class="small text-muted mb-1">Server messages</div><pre class="sql-view" style="max-height:220px">' + esc(r.messages) + '</pre>';
      if (done && r.sets && r.sets.length) r.sets.forEach(function (s) { h += '<div class="card mb-2">' + M.renderTable(s) + '</div>'; });
      if (done && r.status === 'Succeeded' && !r.messages && !(r.sets && r.sets.length)) h += M.alertBox('success', 'Done. ' + esc(r.summary));
      out.innerHTML = h;
      $('#am-status', modalEl).textContent = done ? '' : 'Run #' + runId;
      if (done) { if (inst && inst.reloadPanel) inst.reloadPanel(); window.dispatchEvent(new Event('va-actions-changed')); return; }
      await new Promise(function (res) { setTimeout(res, 1500); });
    }
  }

  // ====================================================================================================================
  // Actions tab
  // ====================================================================================================================
  var CAT_ICON = { 'Integrity': '🩺', 'Indexes & statistics': '🧩', 'Backup & restore': '💾', 'Files & space': '📦', 'Database settings': '⚙️', 'Server settings': '🖥️', 'SQL Server Agent': '⏱️', 'Security': '🔐', 'Azure SQL': '☁️' };
  var histTimer = null;

  function actionsTab(box, ctx) {
    box.innerHTML = '<div class="p-3"><div id="at-head" class="mb-3"></div><div class="d-flex flex-wrap gap-2 align-items-center mb-3"><input class="form-control form-control-sm" style="max-width:260px" id="ac-q" placeholder="Search actions… (backup, index, job…)"><div id="ac-cats" class="d-flex flex-wrap gap-1"></div></div>' +
      '<div id="ac-grid" class="row g-2 mb-4"></div><div class="d-flex justify-content-between align-items-center mb-2"><h6 class="mb-0">Recent runs on this server</h6><button class="btn btn-sm btn-outline-secondary no-busy" id="ac-reload" type="button">↻</button></div><div class="card" id="ac-hist"></div></div>';
    var cat = null, q = '', current = '';
    function draw() {
      var acts = (cat.actions || []).filter(function (a) { return (!current || a.category === current) && (!q || (a.label + ' ' + a.description + ' ' + a.category).toLowerCase().indexOf(q) >= 0); });
      var cats = {}; (cat.actions || []).forEach(function (a) { cats[a.category] = (cats[a.category] || 0) + 1; });
      $('#ac-cats', box).innerHTML = '<button class="cc-pill ' + (!current ? 'active' : '') + '" data-cat="">All (' + cat.actions.length + ')</button>' + Object.keys(cats).map(function (c) { return '<button class="cc-pill ' + (current === c ? 'active' : '') + '" data-cat="' + esc(c) + '">' + (CAT_ICON[c] || '') + ' ' + esc(c) + ' (' + cats[c] + ')</button>'; }).join('');
      $('#ac-grid', box).innerHTML = acts.map(function (a) {
        return '<div class="col-md-6 col-xl-4"><div class="card p-3 h-100" style="cursor:pointer" data-act="' + esc(a.key) + '"><div class="d-flex justify-content-between"><div class="fw-semibold">' + (CAT_ICON[a.category] || '') + ' ' + esc(a.label) + '</div>' + (a.destructive ? '<span class="badge bg-warning text-dark" title="Disruptive: asks you to type the server name">careful</span>' : '') + '</div>' +
          '<div class="small text-muted mt-1">' + esc(a.description) + '</div><div class="small mt-2"><span class="text-primary">Open →</span></div></div></div>';
      }).join('') || '<div class="col-12 text-muted">No action matches.</div>';
      var na = (cat.unavailable || []).length;
      if (na && !q && !current) $('#ac-grid', box).insertAdjacentHTML('beforeend', '<div class="col-12 small text-muted">' + na + ' more action(s) exist but do not apply to ' + esc(cat.platform) + ': ' + cat.unavailable.map(function (u) { return esc(u.label); }).join(', ') + '.</div>');
    }
    async function history() {
      try {
        var runs = await api('/actions/runs?' + M.qs({ targetId: ctx.id, take: 15 })), h = $('#ac-hist', box); if (!h) return;
        h.innerHTML = runs.length ? '<div class="table-responsive"><table class="table table-sm mb-0"><thead><tr><th>Status</th><th>What</th><th>When (UTC)</th><th>Took</th><th>By</th><th></th></tr></thead><tbody>' + runs.map(function (r) {
          return '<tr><td><span class="status-badge status-' + (r.status === 'Succeeded' ? 'Success' : r.status === 'Failed' ? 'Failed' : 'Running') + '">' + esc(r.status) + '</span></td><td>' + esc(r.summary) + (r.error ? '<div class="small text-danger">' + esc(String(r.error).slice(0, 160)) + '</div>' : '') + '</td><td class="small text-nowrap">' + esc(String(r.createdUtc).replace('T', ' ').slice(0, 19)) + '</td><td class="small">' + (r.durationMs ? (r.durationMs / 1000).toFixed(1) + ' s' : '') + '</td><td class="small">' + esc(r.triggeredBy || '') + '</td><td><button class="btn btn-sm btn-link py-0 no-busy" data-run="' + r.id + '">Details</button></td></tr>'; }).join('') + '</tbody></table></div>'
          : '<div class="p-3 text-muted small">Nothing has been run from here yet.</div>';
        if (runs.some(function (r) { return r.status === 'Queued' || r.status === 'Running'; })) { clearTimeout(histTimer); histTimer = setTimeout(history, 3000); }
      } catch (e) { /* the tab still works */ }
    }
    (async function init() {
      try {
        cat = await loadCatalog(ctx.id);
        if (cat.error) { $('#at-head', box).innerHTML = M.alertBox('danger', esc(cat.error)); return; }
        $('#at-head', box).innerHTML = cat.allowChanges
          ? '<div class="alert alert-warning py-2 small mb-0"><b>Changes are allowed on ' + esc(cat.serverName) + '.</b> Every action shows its T-SQL first, needs your confirmation, runs in the background (closing the browser does not stop it) and is written to the audit log.</div>'
          : '<div class="alert alert-info py-2 small mb-0"><b>Changes are off for ' + esc(cat.serverName) + '.</b> <b>Backups</b> and <b>backup checks</b> can still be run (they change no data). Other actions can be previewed and copied; to run them here, an administrator turns on <b>Allow changes</b> for this server on <a href="/Admin/Guardrails">Admin › Guardrails</a>.</div>';
        draw(); history();
      } catch (e) { $('#at-head', box).innerHTML = M.alertBox('danger', esc(e.message)); }
    })();
    box.addEventListener('input', function (e) { if (e.target.id === 'ac-q') { q = e.target.value.toLowerCase().trim(); if (cat) draw(); } });
    box.addEventListener('click', function (e) {
      var c = e.target.closest('[data-cat]'); if (c) { current = c.getAttribute('data-cat'); draw(); return; }
      var a = e.target.closest('[data-act]'); if (a) { openAction(a.getAttribute('data-act')); return; }
      if (e.target.closest('#ac-reload')) { history(); return; }
      var r = e.target.closest('[data-run]'); if (r) showRun(Number(r.getAttribute('data-run')));
    });
    window.addEventListener('va-actions-changed', history);
  }

  async function showRun(id) {
    ensureModal();
    $('#am-title', modalEl).textContent = 'Run #' + id; $('#am-desc', modalEl).textContent = '';
    $('#am-body', modalEl).innerHTML = '<div id="am-warn"></div><div class="small text-muted mt-3">T-SQL</div><pre class="sql-view" id="am-sql"></pre>';
    $('#am-foot', modalEl).innerHTML = '<button class="btn btn-outline-secondary no-busy" data-bs-dismiss="modal" type="button">Close</button>';
    modalEl.oninput = modalEl.onchange = null;
    modal.show();
    var r = await api('/actions/run/' + id); $('#am-sql', modalEl).textContent = r.sql; $('#am-desc', modalEl).textContent = r.summary + ' · by ' + (r.triggeredBy || '?');
    await follow(id);
  }

  // ====================================================================================================================
  // Health check tab
  // ====================================================================================================================
  var SEV = { 3: ['crit', 'CRITICAL', 'bg-danger'], 2: ['warn', 'WARNING', 'bg-warning text-dark'], 1: ['info', 'INFO', 'bg-secondary'] };
  function healthTab(box, ctx) {
    box.innerHTML = '<div class="p-3"><div class="d-flex justify-content-between align-items-center mb-3"><div><div class="fw-semibold">Best-practice health check</div><div class="small text-muted">The checks a senior DBA runs by hand: settings, backups, integrity, files, security. Each finding has a one-click fix where one exists.</div></div><button class="btn btn-primary btn-sm no-busy" id="hc-run" type="button">↻ Run again</button></div><div id="hc-out"><div class="p-3 text-muted"><span class="spinner-border spinner-border-sm me-2"></span>Checking…</div></div></div>';
    async function run() {
      var out = $('#hc-out', box); out.innerHTML = '<div class="p-3 text-muted"><span class="spinner-border spinner-border-sm me-2"></span>Checking…</div>';
      try {
        var r = await api('/health?' + M.qs({ targetId: ctx.id, database: ctx.db }));
        if (r.error) { out.innerHTML = M.alertBox('danger', esc(r.error)); return; }
        var n = { 3: 0, 2: 0, 1: 0 }; r.findings.forEach(function (f) { n[f.severity]++; });
        var score = Math.max(0, 100 - n[3] * 15 - n[2] * 5 - n[1]);
        var h = '<div class="row g-3 mb-3"><div class="col-md-4 col-xl-3"><div class="card p-3 text-center h-100">' + VAC.gauge(score, { size: 150, label: 'Health score', warn: 85, crit: 60, invert: true }) +
          '<div class="small text-muted mt-2">' + esc(r.platform) + ' · ' + r.checksRun + ' checks</div></div></div>' +
          '<div class="col-md-8 col-xl-9"><div class="card p-3 h-100"><div class="d-flex flex-wrap gap-4">' +
          [[3, 'Critical'], [2, 'Warnings'], [1, 'Suggestions']].map(function (x) { return '<div><div class="fs-2 fw-bold ' + (x[0] === 3 && n[3] ? 'text-danger' : x[0] === 2 && n[2] ? 'text-warning-emphasis' : '') + '">' + n[x[0]] + '</div><div class="small text-muted">' + x[1] + '</div></div>'; }).join('') + '</div>' +
          (r.skipped.length ? '<div class="small text-muted mt-3"><b>Skipped checks</b> (usually a missing permission): ' + r.skipped.map(esc).join(' · ') + '</div>' : '') +
          (!r.findings.length ? '<div class="mt-3 text-success">Nothing found. Everything the checks look at is in good shape. 🎉</div>' : '') + '</div></div></div>';
        var byArea = {}; r.findings.forEach(function (f) { (byArea[f.area] = byArea[f.area] || []).push(f); });
        Object.keys(byArea).sort(function (a, b) { return Math.max.apply(null, byArea[b].map(function (f) { return f.severity; })) - Math.max.apply(null, byArea[a].map(function (f) { return f.severity; })); }).forEach(function (area) {
          h += '<h6 class="mt-3">' + esc(area) + '</h6>' + byArea[area].map(function (f, i) {
            var s = SEV[f.severity] || SEV[1];
            return '<div class="card mb-2" style="border-left:5px solid ' + (f.severity === 3 ? '#ef4444' : f.severity === 2 ? '#f59e0b' : '#94a3b8') + '"><div class="card-body py-2 d-flex flex-wrap gap-2 align-items-start"><span class="badge ' + s[2] + '">' + s[1] + '</span>' +
              '<div class="flex-grow-1" style="min-width:240px"><div class="fw-semibold">' + esc(f.title) + '</div><div class="small text-muted">' + esc(f.detail || '') + '</div></div>' +
              (f.fixKey ? '<button class="btn btn-sm btn-outline-primary no-busy" data-fix=\'' + esc(JSON.stringify({ k: f.fixKey, p: f.fixParams })) + '\'>Fix…</button>' : '<span class="small text-muted">advice only</span>') + '</div></div>';
          }).join('');
        });
        out.innerHTML = h;
      } catch (e) { out.innerHTML = M.alertBox('danger', esc(e.message)); }
    }
    box.addEventListener('click', function (e) {
      if (e.target.closest('#hc-run')) { run(); return; }
      var f = e.target.closest('[data-fix]'); if (f) { var d = JSON.parse(f.getAttribute('data-fix')); openAction(d.k, d.p); }
    });
    window.addEventListener('va-actions-changed', function once() { if (!box.isConnected) { window.removeEventListener('va-actions-changed', once); return; } run(); });
    run();
  }

  // ====================================================================================================================
  // One-click buttons on panel rows
  // ====================================================================================================================
  function btn(key, label, prefill, cls) { return '<button class="btn btn-sm ' + (cls || 'btn-outline-primary') + ' py-0 no-busy" data-act="' + esc(key) + '" data-prefill=\'' + esc(JSON.stringify(prefill || {})) + '\'>' + esc(label) + '</button> '; }
  function splitName(text) {
    var out = [], i = 0, t = String(text);
    while (i < t.length) {
      if (t[i] === '.') { i++; continue; }
      if (t[i] !== '[') return [];
      var j = i + 1, name = '';
      while (j < t.length) { if (t[j] === ']') { if (t[j + 1] === ']') { name += ']'; j += 2; continue; } break; } name += t[j++]; }
      if (j >= t.length) return [];
      out.push(name); i = j + 1;
    }
    return out;
  }
  function rowActions(panel, cols, row, meta) {
    function v(c) { var i = cols.indexOf(c); return i < 0 ? null : row[i]; }
    switch (panel) {
      case 'indexFragmentation': return btn('index_rebuild', 'Rebuild', { schema: v('schema_name'), table: v('table_name'), index: v('index_name') }) + btn('index_reorganize', 'Reorganize', { schema: v('schema_name'), table: v('table_name'), index: v('index_name') }, 'btn-outline-secondary');
      case 'missingIndexes': {
        // table_name is "[db].[schema].[table]" (']' inside a name is doubled). Key = equality then inequality columns, as SQL Server advises.
        var parts = splitName(v('table_name') || ''); if (parts.length < 2) return '';
        var key = [v('equality_columns'), v('inequality_columns')].filter(function (x) { return x; }).join(', ');
        return key ? btn('index_create', 'Create index', { database: v('database_name') || (parts.length === 3 ? parts[0] : undefined), schema: parts[parts.length - 2], table: parts[parts.length - 1], columns: key, include: v('included_columns') || '' }) : '';
      }
      case 'statistics': case 'tableSizes': return btn('update_statistics', 'Update stats', { schema: v('schema_name'), table: v('table_name'), stats: v('stats_name') });
      case 'databases': case 'databaseOptions': case 'backupHistory': { var dn = v('database_name') || v('name'); return dn ? btn('backup', 'Backup', { database: dn }) + btn('checkdb', 'CheckDB', { database: dn }, 'btn-outline-secondary') : ''; }
      case 'databaseFiles': return btn('grow_file', 'Grow', { file: v('logical_name') }) + btn('autogrowth', 'Autogrowth', { file: v('logical_name') }, 'btn-outline-secondary') + btn('shrink_file', 'Shrink', { file: v('logical_name') }, 'btn-outline-warning');
      case 'agentJobs': case 'agentJobsFull': return btn('job_start', 'Start', { job: v('job_name') }) + btn('job_stop', 'Stop', { job: v('job_name') }, 'btn-outline-warning') +
        (v('enabled') ? btn('job_disable', 'Disable', { job: v('job_name') }, 'btn-outline-secondary') : btn('job_enable', 'Enable', { job: v('job_name') }, 'btn-outline-success'));
      case 'logins': return v('is_disabled') ? btn('login_state', 'Enable', { login: v('name'), state: 'ENABLE' }, 'btn-outline-success') : btn('login_state', 'Disable', { login: v('name'), state: 'DISABLE' }, 'btn-outline-warning');
      case 'dbUsers': return v('orphaned') ? btn('fix_orphan', 'Fix orphan', { user: v('name') }) : '';
      case 'queryStoreRegressed': return v('best_plan_id') ? btn('qs_force_plan', 'Force best plan', { query_id: v('query_id'), plan_id: v('best_plan_id'), mode: 'Force' }) : '';
      default: return '';
    }
  }

  document.addEventListener('click', function (e) {
    var a = e.target.closest('[data-prefill]'); if (!a || !inst) return;
    var d = {}; try { d = JSON.parse(a.getAttribute('data-prefill')); } catch (err) { /* none */ }
    openAction(a.getAttribute('data-act'), d);
  });

  // The server page tells us which server and database are open.
  M.attachInstance = function (c) {
    inst = { id: c.id, meta: c.meta, db: function () { return c.getDb(); }, reloadPanel: c.reloadPanel }; catalog = null;
    // Arrived from an alert's "Fix" button: open the pre-filled action dialog straight away.
    var fx = new URLSearchParams(location.search).get('fix');
    if (fx) { try { var f = JSON.parse(fx); setTimeout(function () { openAction(f.key, f.values || {}); if (window.VAState) VAState.set({ fix: null }, false); }, 400); } catch (e) { /* ignore a malformed link */ } }
  };
  M.openAction = openAction;
  M.currentInstanceId = function () { return inst ? Number(inst.id) : null; };
  M.rowActions = rowActions;
  M.instanceTabs = M.instanceTabs || [];
  // Order after the panel groups: Actions, Health check (the Alerts tab is added by alerts-page.js).
  M.instanceTabs.push({ key: 'actions', label: '🛠️ Actions', render: actionsTab, dispose: function () { clearTimeout(histTimer); } });
  M.instanceTabs.push({ key: 'health', label: '🩺 Health check', render: healthTab });
})();
