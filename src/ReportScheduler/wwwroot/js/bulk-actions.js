// One DBA action on many databases: window.VABulk.open({ key, targets: [{ targetId, server, database }], values, title }).
// Every database is previewed, gated, run and audited on its own by the server (/api/monitor/actions/bulk/*); this window only collects
// the inputs, shows each database's SQL and result, and asks for the number of databases to be typed before anything runs.
(function () {
  'use strict';
  var HDR = { 'Content-Type': 'application/json', 'X-VishAi-Request': '1' };
  function esc(s) { return String(s === null || s === undefined ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function j(r) { return r.json().catch(function () { return {}; }).then(function (d) { if (!r.ok) throw new Error(d.error || ('Request failed (' + r.status + ')')); return d; }); }
  function get(p) { return fetch('/api/monitor' + p, { credentials: 'same-origin', headers: { 'X-VishAi-Request': '1' } }).then(j); }
  function post(p, b) { return fetch('/api/monitor' + p, { method: 'POST', credentials: 'same-origin', headers: HDR, body: JSON.stringify(b) }).then(j); }

  var catalog = null, el = null, modal = null, S = null;
  function loadCatalog() { return catalog ? Promise.resolve(catalog) : get('/actions/bulk/catalog').then(function (c) { catalog = c; return c; }); }

  function ensure() {
    if (el) return;
    el = document.createElement('div');
    el.className = 'modal fade'; el.id = 'va-bulk'; el.tabIndex = -1;
    el.innerHTML = '<div class="modal-dialog modal-xl modal-dialog-scrollable"><div class="modal-content"><div class="modal-header"><div><h5 class="modal-title" id="vb-title">Run on many databases</h5>' +
      '<div class="small text-muted" id="vb-sub"></div></div><button type="button" class="btn-close" data-bs-dismiss="modal" aria-label="Close"></button></div>' +
      '<div class="modal-body" id="vb-body"></div><div class="modal-footer" id="vb-foot"></div></div></div>';
    document.body.appendChild(el);
    modal = bootstrap.Modal.getOrCreateInstance(el);
    el.addEventListener('hidden.bs.modal', function () { if (S && S.timer) clearInterval(S.timer); });
    el.addEventListener('change', function (e) { if (e.target.id === 'vb-key') { S.key = e.target.value; S.values = {}; S.preview = null; draw(); } });
    el.addEventListener('click', function (e) {
      var b = e.target.closest('[data-vb]'); if (!b) return;
      var a = b.getAttribute('data-vb');
      if (a === 'preview') preview();
      else if (a === 'run') run();
      else if (a === 'back') { S.preview = null; draw(); }
      else if (a === 'sql') { var pre = b.parentElement.querySelector('pre'); if (pre) pre.hidden = !pre.hidden; }
    });
  }

  function def() { return (catalog || []).filter(function (a) { return a.key === S.key; })[0]; }

  function field(p) {
    var v = S.values[p.key] !== undefined ? S.values[p.key] : (p.default || '');
    var id = 'vb-p-' + p.key, help = p.help ? '<div class="form-text">' + esc(p.help) + '</div>' : '';
    if (p.type === 'bool') return '<div class="form-check mb-2"><input class="form-check-input" type="checkbox" id="' + id + '" data-p="' + esc(p.key) + '"' + (String(v) === 'true' ? ' checked' : '') + '><label class="form-check-label" for="' + id + '">' + esc(p.label) + '</label>' + help + '</div>';
    if (p.type === 'select') return '<div class="mb-2"><label class="form-label small mb-0" for="' + id + '">' + esc(p.label) + '</label><select class="form-select form-select-sm" id="' + id + '" data-p="' + esc(p.key) + '">' +
      (p.options || []).map(function (o) { return '<option' + (o === v ? ' selected' : '') + '>' + esc(o) + '</option>'; }).join('') + '</select>' + help + '</div>';
    if (p.key === 'target' && S.key === 'backup') {
      // A folder or blob container for every database; the file name is added per database.
      var folder = S.folder !== undefined ? S.folder : '';
      return '<div class="mb-2"><label class="form-label small mb-0" for="vb-folder">Backup folder, share or Azure container URL</label><input class="form-control form-control-sm" id="vb-folder" value="' + esc(folder) + '" placeholder="D:\\Backups  ·  \\\\fileserver\\sql  ·  https://account.blob.core.windows.net/backups">' +
        '<div class="form-text">Each database gets its own file: <code>&lt;folder&gt;\\{server}_{database}_{type}_{time}.bak</code>. The SQL Server service account must be able to write there (a URL needs a credential on the server).</div></div>';
    }
    return '<div class="mb-2"><label class="form-label small mb-0" for="' + id + '">' + esc(p.label) + '</label><input class="form-control form-control-sm" id="' + id + '" data-p="' + esc(p.key) + '" value="' + esc(v) + '"' +
      (p.type === 'number' ? ' type="number"' + (p.min !== null && p.min !== undefined ? ' min="' + p.min + '"' : '') + (p.max !== null && p.max !== undefined ? ' max="' + p.max + '"' : '') : '') + '>' + help + '</div>';
  }

  function collect() {
    el.querySelectorAll('[data-p]').forEach(function (i) { S.values[i.getAttribute('data-p')] = i.type === 'checkbox' ? String(i.checked) : i.value; });
    var f = el.querySelector('#vb-folder');
    if (f) {
      S.folder = f.value.trim();
      var url = /^https:\/\//i.test(S.folder), sep = url || S.folder.indexOf('/') >= 0 ? '/' : '\\';
      var type = (S.values.type || 'Full').toUpperCase(), ext = type === 'LOG' ? '.trn' : '.bak';
      S.values.target = S.folder ? S.folder.replace(/[\\/]+$/, '') + sep + '{server}_{database}_' + type + '_{time}' + ext : '';
    }
  }

  function targetsTable() {
    return '<div class="small text-muted mb-1">' + S.targets.length + ' database(s):</div><div class="d-flex flex-wrap gap-1 mb-2" style="max-height:7.5rem;overflow:auto">' +
      S.targets.map(function (t) { return '<span class="badge text-bg-secondary fw-normal">' + esc(t.server) + ' / ' + esc(t.database) + '</span>'; }).join('') + '</div>';
  }

  function draw() {
    var d = def();
    $('vb-title').textContent = S.title || 'Run on many databases';
    $('vb-sub').textContent = 'Every database is previewed, checked against the guardrails, run and audited on its own.';
    var body = '', foot = '';
    if (S.results) {
      body = targetsTable() + resultsHtml();
      foot = '<span class="small text-muted me-auto" id="vb-state"></span><button class="btn btn-secondary" data-bs-dismiss="modal">Close</button>';
    } else if (S.preview) {
      var ok = S.preview.filter(function (p) { return p.ok; }).length;
      body = '<table class="table table-sm align-middle"><thead><tr><th>Server</th><th>Database</th><th>What will run</th><th></th></tr></thead><tbody>' +
        S.preview.map(function (p) {
          return '<tr><td>' + esc(p.server) + '</td><td>' + esc(p.database) + '</td><td>' + (p.ok ? esc(p.summary) + (p.allowChanges || !d.changesData ? '' : ' <span class="badge text-bg-warning">changes are off on this server: it will be refused</span>') +
            ((p.warnings || []).length ? '<div class="small text-warning-emphasis">' + p.warnings.map(esc).join(' ') + '</div>' : '') : '<span class="text-danger">' + esc(p.error) + '</span>') + '</td><td>' +
            (p.sql ? '<button type="button" class="btn btn-sm btn-link p-0" data-vb="sql">SQL</button><pre class="small mt-1 mb-0 p-2 border rounded" hidden>' + esc(p.sql) + '</pre>' : '') + '</td></tr>';
        }).join('') + '</tbody></table>';
      foot = '<label class="small me-2" for="vb-confirm">Type <b>' + S.targets.length + '</b> to run on every database:</label><input id="vb-confirm" class="form-control form-control-sm" style="width:6rem" autocomplete="off">' +
        '<button class="btn btn-outline-secondary" data-vb="back">Back</button><button class="btn btn-danger" data-vb="run"' + (ok ? '' : ' disabled') + '>Run on ' + S.targets.length + ' database(s)</button>' +
        '<div class="w-100 small text-muted text-end">' + ok + ' of ' + S.preview.length + ' can be prepared. The others are refused and nothing runs there.</div>';
    } else {
      var opts = (catalog || []).filter(function (a) { return !S.only || S.only.indexOf(a.key) >= 0; });
      body = targetsTable() + '<div class="mb-2"><label class="form-label small mb-0" for="vb-key">Action</label><select class="form-select form-select-sm" id="vb-key">' +
        opts.map(function (a) { return '<option value="' + esc(a.key) + '"' + (a.key === S.key ? ' selected' : '') + '>' + esc(a.category + ' · ' + a.label) + '</option>'; }).join('') + '</select>' +
        (d ? '<div class="form-text">' + esc(d.description) + '</div>' : '') + '</div>' + (d ? d.params.map(field).join('') : '<div class="text-danger">This action is not available to you.</div>');
      foot = '<span class="small text-danger me-auto" id="vb-msg"></span><button class="btn btn-secondary" data-bs-dismiss="modal">Cancel</button><button class="btn btn-primary" data-vb="preview"' + (d ? '' : ' disabled') + '>Preview the SQL</button>';
    }
    $('vb-body').innerHTML = body; $('vb-foot').innerHTML = foot;
  }
  function $(id) { return document.getElementById(id); }

  function preview() {
    collect();
    var b = $('vb-msg'); if (b) b.textContent = 'Preparing…';
    post('/actions/bulk/preview', { key: S.key, values: S.values, targets: S.targets.map(function (t) { return { targetId: t.targetId, database: t.database }; }) })
      .then(function (r) { S.preview = r.items; draw(); })
      .catch(function (e) { var m = $('vb-msg'); if (m) m.textContent = e.message; });
  }

  function run() {
    var c = $('vb-confirm').value.trim();
    var btn = el.querySelector('[data-vb="run"]'); btn.disabled = true;
    post('/actions/bulk/run', { key: S.key, values: S.values, targets: S.targets.map(function (t) { return { targetId: t.targetId, database: t.database }; }), confirm: true, confirmText: c })
      .then(function (r) { S.results = r.items; S.status = {}; draw(); poll(); S.timer = setInterval(poll, 3000); if (S.onStarted) S.onStarted(r.items); })
      .catch(function (e) { btn.disabled = false; alert(e.message); });
  }

  function poll() {
    var ids = S.results.filter(function (r) { return r.runId; }).map(function (r) { return r.runId; });
    if (!ids.length) { clearInterval(S.timer); return; }
    get('/actions/bulk/status?ids=' + ids.join(',')).then(function (rows) {
      rows.forEach(function (r) { S.status[r.id] = r; });
      var open = rows.filter(function (r) { return r.status === 'Queued' || r.status === 'Running'; }).length;
      $('vb-body').innerHTML = targetsTable() + resultsHtml();
      var st = $('vb-state'); if (st) st.textContent = open ? open + ' still running…' : 'All finished.';
      if (!open) { clearInterval(S.timer); if (S.onDone) S.onDone(); }
    }).catch(function () { /* keep the last state */ });
  }

  function resultsHtml() {
    var cls = { Succeeded: 'success', Failed: 'danger', Running: 'primary', Queued: 'secondary' };
    return '<table class="table table-sm align-middle"><thead><tr><th>Server</th><th>Database</th><th>Result</th></tr></thead><tbody>' + S.results.map(function (r) {
      var st = r.runId ? S.status[r.runId] : null, txt;
      if (!r.runId) txt = '<span class="text-danger">' + esc(r.blocked || r.error || 'Refused') + '</span>';
      else if (!st) txt = '<span class="badge text-bg-secondary">Queued</span>';
      else txt = '<span class="badge text-bg-' + (cls[st.status] || 'secondary') + '">' + esc(st.status) + '</span>' + (st.durationMs ? ' <span class="small text-muted">' + Math.round(st.durationMs / 1000) + ' s</span>' : '') + (st.error ? ' <span class="small text-danger">' + esc(st.error) + '</span>' : '') +
        ' <a class="small" href="/Monitor/Instance?id=' + encodeURIComponent(r.targetId) + '#actions" target="_blank" rel="noopener">run #' + r.runId + '</a>';
      return '<tr><td>' + esc(r.server || ('#' + r.targetId)) + '</td><td>' + esc(r.database) + '</td><td>' + txt + '</td></tr>';
    }).join('') + '</tbody></table>';
  }

  window.VABulk = {
    /** opts: { key, targets: [{targetId, server, database}], values, title, only: [keys], onDone } */
    open: function (opts) {
      ensure();
      var targets = (opts.targets || []).filter(function (t) { return t && t.targetId && t.database; });
      if (!targets.length) { alert('Tick at least one database first.'); return; }
      if (targets.length > 200) { alert('At most 200 databases at once.'); return; }
      S = { key: opts.key || 'backup', targets: targets, values: Object.assign({}, opts.values || {}), title: opts.title, only: opts.only, onDone: opts.onDone, onStarted: opts.onStarted, preview: null, results: null };
      $('vb-body').innerHTML = '<div class="text-muted">Loading…</div>'; $('vb-foot').innerHTML = '';
      modal.show();
      loadCatalog().then(function () { if (!def() && catalog.length) S.key = catalog[0].key; draw(); })
        .catch(function (e) { $('vb-body').innerHTML = '<div class="text-danger">' + esc(e.message) + '</div>'; });
    }
  };
})();
