/* VishAi Monitoring: fleet tiles, instance panels, query console, AI tuning, audit. Plain JS, no build step. */
(function () {
  'use strict';

  // ---------------------------------------------------------------- helpers
  var HDR = { 'X-VishAi-Request': '1' };

  function esc(s) {
    return String(s === null || s === undefined ? '' : s).replace(/[&<>"']/g, function (c) {
      return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c];
    });
  }

  async function api(path, body) {
    var opt = body === undefined
      ? { headers: HDR, credentials: 'same-origin' }
      : { method: 'POST', headers: Object.assign({ 'Content-Type': 'application/json' }, HDR), body: JSON.stringify(body), credentials: 'same-origin' };
    var r = await fetch('/api/monitor' + path, opt);
    if (r.redirected && /\/Login/i.test(r.url)) { location.href = '/Login'; throw new Error('Signed out'); }
    var data = null;
    try { data = await r.json(); } catch (e) { /* not json */ }
    if (!r.ok) throw new Error((data && (data.error || data.title)) || r.status + ' ' + r.statusText);
    return data;
  }

  function qs(params) {
    var p = [];
    Object.keys(params).forEach(function (k) {
      if (params[k] !== undefined && params[k] !== null && params[k] !== '') p.push(encodeURIComponent(k) + '=' + encodeURIComponent(params[k]));
    });
    return p.join('&');
  }

  function $(sel, root) { return (root || document).querySelector(sel); }
  function $all(sel, root) { return Array.prototype.slice.call((root || document).querySelectorAll(sel)); }
  function show(el, on) { if (el) el.classList.toggle('d-none', !on); }

  function isIdColumn(c) { return /(^|_)(id|spid|handle|hash)$/i.test(c) || /^session_id$|^blocker_session$|^blocked_session$/i.test(c); }

  function fmtCell(v, col) {
    if (v === null || v === undefined) return '<span class="text-muted">·</span>';
    if (typeof v === 'number') return isIdColumn(col) ? String(v) : (Number.isInteger(v) ? v.toLocaleString() : v.toLocaleString(undefined, { maximumFractionDigits: 2 }));
    if (typeof v === 'boolean') return v ? '✔' : '–';
    var s = String(v);
    if (s.length > 140) return '<span class="cell-clip" data-full="' + esc(s) + '" title="Click to view">' + esc(s.slice(0, 120)) + '… <a href="#" class="small">view</a></span>';
    return esc(s);
  }

  /** Renders {columns, rows} as a responsive table. opts.rowAction(col,row)->html appended as an extra column. */
  function renderTable(set, opts) {
    opts = opts || {};
    if (!set || !set.columns || !set.columns.length) return '<div class="text-muted p-3 small">No rows.</div>';
    var h = '<div class="table-responsive mon-table"><table class="table table-sm mb-0"><thead><tr>';
    set.columns.forEach(function (c) { h += '<th>' + esc(c.replace(/_/g, ' ')) + '</th>'; });
    if (opts.rowAction) h += '<th></th>';
    h += '</tr></thead><tbody>';
    if (!set.rows.length) h += '<tr><td colspan="' + (set.columns.length + 1) + '" class="text-muted p-3">No rows.</td></tr>';
    set.rows.forEach(function (row) {
      h += '<tr>';
      row.forEach(function (v, i) {
        var col = set.columns[i], cls = '';
        if (/^blocking_session_id$|^blocker_session$/i.test(col) && v > 0) cls = ' class="text-danger fw-semibold"';
        h += '<td' + cls + '>' + fmtCell(v, col) + '</td>';
      });
      if (opts.rowAction) h += '<td class="text-end text-nowrap">' + opts.rowAction(set.columns, row) + '</td>';
      h += '</tr>';
    });
    h += '</tbody></table></div>';
    if (set.truncated) h += '<div class="small text-warning px-3 py-2">Only the first ' + set.rows.length.toLocaleString() + ' rows are shown.</div>';
    return h;
  }

  function sparkline(values, w, h) {
    w = w || 90; h = h || 24;
    if (!values || values.length < 2) return '<span class="text-muted small">…</span>';
    var max = Math.max(100, Math.max.apply(null, values)), step = w / (values.length - 1);
    var pts = values.map(function (v, i) { return (i * step).toFixed(1) + ',' + (h - (v / max) * (h - 2) - 1).toFixed(1); }).join(' ');
    return '<svg class="spark" width="' + w + '" height="' + h + '" viewBox="0 0 ' + w + ' ' + h + '"><polyline fill="none" stroke="currentColor" stroke-width="1.6" points="' + pts + '"/></svg>';
  }

  var STATE_LABEL = { ok: 'Healthy', warn: 'Warning', crit: 'Critical', offline: 'Offline', pending: 'Checking…', vpn: 'VPN not connected' };
  function dot(state) { return '<span class="state-dot state-' + esc(state) + '" title="' + esc(STATE_LABEL[state] || state) + '"></span>'; }

  // Click-to-expand for long text cells (queries, plans, XML).
  var modalEl, modal;
  function openText(text, title) {
    if (!window.bootstrap) return;
    if (!modalEl) {
      modalEl = document.createElement('div');
      modalEl.className = 'modal fade'; modalEl.tabIndex = -1;
      modalEl.innerHTML = '<div class="modal-dialog modal-xl modal-dialog-scrollable"><div class="modal-content"><div class="modal-header"><h6 class="modal-title"></h6>' +
        '<button class="btn btn-sm btn-outline-secondary me-2 no-busy" data-copy>Copy for SSMS</button><button type="button" class="btn-close" data-bs-dismiss="modal"></button></div>' +
        '<div class="modal-body"><pre class="sql-view mb-0"></pre></div></div></div>';
      document.body.appendChild(modalEl);
      modal = new bootstrap.Modal(modalEl);
      modalEl.querySelector('[data-copy]').addEventListener('click', function (e) {
        copy(modalEl.querySelector('pre').textContent); e.target.textContent = 'Copied ✔';
        setTimeout(function () { e.target.textContent = 'Copy for SSMS'; }, 1500);
      });
    }
    modalEl.querySelector('.modal-title').textContent = title || 'Statement';
    modalEl.querySelector('pre').textContent = text;
    modal.show();
  }
  function copy(text) {
    if (navigator.clipboard && window.isSecureContext) { navigator.clipboard.writeText(text); return; }
    var ta = document.createElement('textarea'); ta.value = text; document.body.appendChild(ta); ta.select();
    try { document.execCommand('copy'); } catch (e) { /* ignore */ } document.body.removeChild(ta);
  }
  document.addEventListener('click', function (e) {
    var c = e.target.closest('.cell-clip');
    if (c) { e.preventDefault(); openText(c.getAttribute('data-full')); }
    var cp = e.target.closest('[data-copy-text]');
    if (cp) { copy(cp.getAttribute('data-copy-text')); var t = cp.textContent; cp.textContent = 'Copied ✔'; setTimeout(function () { cp.textContent = t; }, 1500); }
  });

  function alertBox(kind, html) { return '<div class="alert alert-' + kind + ' py-2 small mb-2">' + html + '</div>'; }
  function ago(iso) {
    if (!iso) return '';
    var s = Math.max(0, (Date.now() - new Date(iso + (/Z|[+-]\d\d:?\d\d$/.test(iso) ? '' : 'Z')).getTime()) / 1000);
    if (s < 90) return Math.round(s) + 's ago'; if (s < 5400) return Math.round(s / 60) + ' min ago';
    if (s < 172800) return Math.round(s / 3600) + ' h ago'; return Math.round(s / 86400) + ' d ago';
  }
  function num(v) { return v === null || v === undefined ? null : Number(v); }
  function dur(sec) { sec = num(sec) || 0; if (sec < 90) return sec + 's'; if (sec < 5400) return Math.round(sec / 60) + ' min'; return (sec / 3600).toFixed(1) + ' h'; }

  // ---------------------------------------------------------------- instance page
  function instancePage(root) {
    var id = Number(root.getAttribute('data-id'));
    var meta = null, panelKey = null, group = 'Overview', db = '', timer = null, auto = false;
    var special = 'dashboard', activeModule = null;   // special = a tab supplied by another module (dashboard, actions, health, alerts)
    function tabModules() { return (window.VAMon && window.VAMon.instanceTabs) || []; }
    function ctx() { return { id: id, meta: meta, db: db, root: root, reloadPanel: function () { loadPanel(); } }; }

    function currentDef() { return meta.panels.filter(function (p) { return p.key === panelKey; })[0]; }

    function controls(def) {
      var h = '';
      if (def.key === 'topQueries') h += '<select class="form-select form-select-sm w-auto" data-arg="sort"><option value="cpu">Total CPU</option><option value="avgcpu">Avg CPU</option><option value="duration">Total duration</option><option value="reads">Logical reads</option><option value="writes">Writes</option><option value="executions">Executions</option><option value="memory">Memory grant</option></select>' +
        '<select class="form-select form-select-sm w-auto" data-arg="top"><option>25</option><option>50</option><option>100</option></select>';
      if (def.key === 'activity') h += '<div class="form-check form-switch mb-0"><input class="form-check-input" type="checkbox" id="arg-sleeping"><label class="form-check-label small" for="arg-sleeping">Include sleeping sessions</label></div>';
      if (def.key === 'queryStoreTop' || def.key === 'queryStoreRegressed') h += '<select class="form-select form-select-sm w-auto" data-arg="hours"><option value="1">Last hour</option><option value="24" selected>Last 24 h</option><option value="168">Last 7 days</option></select>';
      if (def.key === 'indexFragmentation') h += '<select class="form-select form-select-sm w-auto" data-arg="minPages"><option value="1000">≥ 1,000 pages</option><option value="10000">≥ 10,000 pages</option><option value="100">≥ 100 pages</option></select>';
      if (def.key === 'errorLog') h += '<input class="form-control form-control-sm w-auto" data-arg="search" placeholder="Search text…">';
      return h;
    }

    function collectArgs() {
      var a = {};
      $all('[data-arg]', root).forEach(function (el) { a[el.getAttribute('data-arg')] = el.value; });
      var sl = $('#arg-sleeping', root); if (sl) a.includeSleeping = sl.checked ? 1 : 0;
      return a;
    }

    function killAction(cols, row) {
      var extra = window.VAMon.rowActions ? window.VAMon.rowActions(panelKey, cols, row, meta) : '';
      if (panelKey !== 'activity' || !meta.allowChanges) return extra;
      var sid = row[cols.indexOf('session_id')];
      return '<button class="btn btn-sm btn-outline-danger py-0 no-busy" data-kill="' + sid + '">Kill</button>';
    }

    async function loadPanel() {
      var box = $('#panel-body', root);
      if (special) {
        var mod = tabModules().filter(function (m) { return m.key === special; })[0];
        if (activeModule && activeModule.dispose) activeModule.dispose();
        activeModule = mod || null;
        if (mod) { box.innerHTML = ''; try { mod.render(box, ctx()); } catch (e) { box.innerHTML = '<div class="p-3">' + alertBox('danger', esc(e.message)) + '</div>'; } }
        return;
      }
      var def = currentDef(); if (!def) return;
      box.innerHTML = '<div class="p-3 text-muted"><span class="spinner-border spinner-border-sm me-2"></span>Loading…</div>';
      try {
        var args = collectArgs(); args.targetId = id; args.panel = def.key; if (db) args.database = db;
        var r = await api('/panel?' + qs(args));
        var note = (r.platform ? '<span class="badge bg-secondary-subtle text-secondary-emphasis">' + esc(r.platform) + '</span> ' : '') + '<span class="text-muted small">' + r.elapsedMs + ' ms</span>';
        $('#panel-meta', root).innerHTML = note;
        if (r.notApplicable) box.innerHTML = '<div class="p-4 text-muted">' + esc(r.notApplicable) + '</div>';
        else if (r.error) box.innerHTML = '<div class="p-3">' + alertBox('danger', esc(r.error)) + '</div>';
        else box.innerHTML = renderTable(r.data, { rowAction: killAction });
      } catch (e) { box.innerHTML = '<div class="p-3">' + alertBox('danger', esc(e.message)) + '</div>'; }
    }

    function drawNav() {
      var HIDDEN_GROUPS = ['Agent'];   // shown by the dedicated "Agent jobs" tab instead
      var groups = []; meta.panels.forEach(function (p) { if (groups.indexOf(p.group) < 0 && HIDDEN_GROUPS.indexOf(p.group) < 0) groups.push(p.group); });
      var mods = tabModules().filter(function (m) { return !m.visible || m.visible(meta); }), before = mods.filter(function (m) { return m.before; }), after = mods.filter(function (m) { return !m.before; });
      function specialTab(m) { return '<li class="nav-item"><a href="#" class="nav-link' + (special === m.key ? ' active' : '') + '" data-special="' + esc(m.key) + '">' + esc(m.label) + '</a></li>'; }
      $('#group-tabs', root).innerHTML = before.map(specialTab).join('') + groups.map(function (g) {
        return '<li class="nav-item"><a href="#" class="nav-link' + (!special && g === group ? ' active' : '') + '" data-group="' + esc(g) + '">' + esc(g) + '</a></li>';
      }).join('') + after.map(specialTab).join('');
      var toolbar = $('#panel-toolbar', root); if (toolbar) toolbar.classList.toggle('d-none', !!special);
      var panels = meta.panels.filter(function (p) { return p.group === group; });
      if (!panels.some(function (p) { return p.key === panelKey; })) panelKey = panels[0].key;
      $('#panel-pills', root).innerHTML = panels.map(function (p) {
        return '<button class="btn btn-sm ' + (p.key === panelKey ? 'btn-primary' : 'btn-outline-secondary') + ' no-busy" data-panel="' + p.key + '">' + esc(p.label) + '</button>';
      }).join(' ');
      $('#panel-controls', root).innerHTML = controls(currentDef());
    }

    // The tab, panel and database are part of the address, so Back / Forward / reload return to exactly this view.
    function syncUrl(push) {
      if (!window.VAState) return;
      VAState.set({ tab: special || group, panel: special ? null : panelKey, db: db && db !== (meta.database || '') ? db : null, fix: null }, push);
    }
    function applyUrl() {
      var want = VAState.get('tab');
      if (!want) { special = tabModules().some(function (m) { return m.key === 'dashboard'; }) ? 'dashboard' : null; if (!special) group = 'Overview'; }
      else if (tabModules().some(function (m) { return m.key === want; })) special = want; else { special = null; group = want; }
      panelKey = VAState.get('panel') || null;
      db = VAState.get('db') || meta.database || db;
      var sel = $('#db-pick', root); if (sel && db) sel.value = db;
      drawNav(); loadPanel();
    }
    if (window.VAState) VAState.onPop(function () { if (meta) applyUrl(); });

    function setAuto(on) {
      auto = on; clearInterval(timer);
      if (on) timer = setInterval(loadPanel, 10000);
      var b = $('#btn-auto', root); if (b) { b.classList.toggle('btn-success', on); b.classList.toggle('btn-outline-secondary', !on); b.textContent = on ? 'Live: on (10 s)' : 'Live: off'; }
    }

    root.addEventListener('click', async function (e) {
      var sp = e.target.closest('[data-special]'); if (sp) { e.preventDefault(); special = sp.getAttribute('data-special'); drawNav(); syncUrl(true); loadPanel(); return; }
      var g = e.target.closest('[data-group]'); if (g) { e.preventDefault(); special = null; group = g.getAttribute('data-group'); panelKey = null; drawNav(); syncUrl(true); loadPanel(); return; }
      var p = e.target.closest('[data-panel]'); if (p) { panelKey = p.getAttribute('data-panel'); drawNav(); syncUrl(true); loadPanel(); return; }
      if (e.target.closest('#btn-reload')) { loadPanel(); return; }
      if (e.target.closest('#btn-auto')) { setAuto(!auto); return; }
      var k = e.target.closest('[data-kill]');
      if (k) {
        var sid = Number(k.getAttribute('data-kill'));
        if (!confirm('Kill session ' + sid + ' on ' + meta.name + '?\n\nIts open transaction will be rolled back. This is written to the audit log.')) return;
        k.disabled = true;
        try {
          var r = await api('/kill', { targetId: id, sessionId: sid, database: db });
          if (r.blocked || r.error) alert(r.blocked || r.error); else loadPanel();
        } catch (err) { alert(err.message); }
      }
    });
    root.addEventListener('change', function (e) {
      if (e.target.id === 'db-pick') { db = e.target.value; syncUrl(true); loadPanel(); }
      else if (e.target.closest('#panel-controls')) loadPanel();
    });
    root.addEventListener('keydown', function (e) { if (e.key === 'Enter' && e.target.matches('[data-arg=search]')) loadPanel(); });

    (async function init() {
      try {
        meta = await api('/panels?' + qs({ targetId: id }));
        $('#inst-name', root).textContent = meta.name;
        $('#inst-sub', root).textContent = (meta.platform || 'unknown platform') + ' · ' + meta.server + ' · group ' + meta.group;
        show($('#changes-badge', root), meta.allowChanges);
        if (meta.error) $('#inst-error', root).innerHTML = alertBox('danger', esc(meta.error));
        $('#tune-link', root).href = '/Monitor/Tuning?targetId=' + id;
        $('#console-link', root).href = '/Monitor/Console?targetId=' + id;
        $('#audit-link', root).href = '/Monitor/Changes?targetId=' + id + '&database=' + encodeURIComponent(meta.database || '');
        db = meta.database || '';
        if (window.VAMon.attachInstance) window.VAMon.attachInstance({ id: id, meta: meta, getDb: function () { return db; }, reloadPanel: loadPanel });
        var want = new URLSearchParams(location.search).get('tab');
        if (want) { if (tabModules().some(function (m) { return m.key === want; })) special = want; else { special = null; group = want; } }
        if (new URLSearchParams(location.search).get('panel')) panelKey = new URLSearchParams(location.search).get('panel');
        if (new URLSearchParams(location.search).get('db')) db = new URLSearchParams(location.search).get('db');
        try {
          var dl = await api('/databases?' + qs({ targetId: id }));
          var sel = $('#db-pick', root);
          // Azure SQL connected to master watches the whole logical server. Per-database panels need a real database, so start on the first one.
          if (meta.platform === 'Azure SQL Database' && (meta.database || '').toLowerCase() === 'master') {
            var firstUser = dl.databases.filter(function (n) { return n.toLowerCase() !== 'master'; })[0];
            if (firstUser) db = firstUser;
            $('#inst-error', root).insertAdjacentHTML('beforeend', alertBox('info', '<b>Connected to the server (master).</b> The dashboard and tiles cover <b>all databases</b> of this Azure SQL server. The panels below show one database: pick it in the <b>Database</b> box. See also <a href="/Monitor/Databases?targetId=' + id + '">Database health</a> for every database at once.'));
          }
          sel.innerHTML = dl.databases.map(function (n) { return '<option' + (n.toLowerCase() === (db || '').toLowerCase() ? ' selected' : '') + '>' + esc(n) + '</option>'; }).join('');
        } catch (e) { /* the picker keeps the connection's own database */ }
        drawNav(); loadPanel();
      } catch (e) { $('#inst-error', root).innerHTML = alertBox('danger', esc(e.message)); }
    })();
    window.addEventListener('beforeunload', function () { clearInterval(timer); if (activeModule && activeModule.dispose) activeModule.dispose(); });
  }

  // ---------------------------------------------------------------- console page
  var SNIPPETS = [
    ['Top CPU queries', "SELECT TOP (20) qs.total_worker_time/1000 AS total_cpu_ms, qs.execution_count, qs.total_worker_time/qs.execution_count/1000 AS avg_cpu_ms,\n  SUBSTRING(st.text, 1, 300) AS query_text\nFROM sys.dm_exec_query_stats qs CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) st\nORDER BY qs.total_worker_time DESC;"],
    ['Currently running', "SELECT r.session_id, r.status, r.command, r.wait_type, r.total_elapsed_time/1000 AS elapsed_s, r.cpu_time, r.logical_reads,\n  SUBSTRING(t.text, 1, 300) AS query_text\nFROM sys.dm_exec_requests r CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) t\nWHERE r.session_id <> @@SPID ORDER BY r.total_elapsed_time DESC;"],
    ['Blocking chains', "SELECT r.session_id AS blocked, r.blocking_session_id AS blocker, r.wait_type, r.wait_time/1000 AS wait_s, r.wait_resource\nFROM sys.dm_exec_requests r WHERE r.blocking_session_id > 0 ORDER BY r.wait_time DESC;"],
    ['Missing indexes', "SELECT TOP (20) migs.avg_total_user_cost * migs.avg_user_impact * (migs.user_seeks + migs.user_scans) AS improvement,\n  mid.statement, mid.equality_columns, mid.inequality_columns, mid.included_columns\nFROM sys.dm_db_missing_index_groups mig\nJOIN sys.dm_db_missing_index_group_stats migs ON migs.group_handle = mig.index_group_handle\nJOIN sys.dm_db_missing_index_details mid ON mid.index_handle = mig.index_handle\nORDER BY improvement DESC;"],
    ['Biggest tables', "SELECT TOP (20) s.name AS [schema], t.name AS [table], SUM(ps.row_count) AS row_count, SUM(ps.reserved_page_count)*8/1024 AS reserved_mb\nFROM sys.dm_db_partition_stats ps JOIN sys.tables t ON t.object_id = ps.object_id JOIN sys.schemas s ON s.schema_id = t.schema_id\nWHERE ps.index_id IN (0,1) GROUP BY s.name, t.name ORDER BY reserved_mb DESC;"],
    ['Unused indexes', "SELECT TOP (30) OBJECT_SCHEMA_NAME(i.object_id) AS [schema], OBJECT_NAME(i.object_id) AS [table], i.name AS [index], us.user_updates\nFROM sys.indexes i LEFT JOIN sys.dm_db_index_usage_stats us ON us.object_id = i.object_id AND us.index_id = i.index_id AND us.database_id = DB_ID()\nWHERE OBJECTPROPERTY(i.object_id,'IsUserTable') = 1 AND i.index_id > 1 AND i.is_primary_key = 0 AND i.is_unique = 0\n  AND ISNULL(us.user_seeks,0) + ISNULL(us.user_scans,0) + ISNULL(us.user_lookups,0) = 0\nORDER BY us.user_updates DESC;"],
    ['Estimated plan: statistics IO', "SET STATISTICS IO ON;\n-- put your SELECT here\nSELECT TOP (10) * FROM sys.objects;"]
  ];

  function consolePage(root) {
    var preTarget = Number(new URLSearchParams(location.search).get('targetId'));
    var preDb = new URLSearchParams(location.search).get('db');
    var targets = [], meta = null;
    var sel = $('#c-target', root), dbSel = $('#c-db', root), sql = $('#c-sql', root), out = $('#c-out', root);
    var allow = $('#c-allow', root), allowWrap = $('#c-allow-wrap', root);

    function history() { try { return JSON.parse(localStorage.getItem('vishai-console-history') || '[]'); } catch (e) { return []; } }
    function pushHistory(s) {
      try { var h = history().filter(function (x) { return x !== s; }); h.unshift(s); localStorage.setItem('vishai-console-history', JSON.stringify(h.slice(0, 15))); } catch (e) { /* storage unavailable */ }
      drawHistory();
    }
    function drawHistory() {
      var h = history();
      $('#c-history', root).innerHTML = h.length ? h.map(function (s, i) { return '<option value="' + i + '">' + esc(s.replace(/\s+/g, ' ').slice(0, 90)) + '</option>'; }).join('') : '';
      $('#c-history-wrap', root).classList.toggle('d-none', !h.length);
    }

    async function loadTarget() {
      var id = Number(sel.value);
      meta = await api('/panels?' + qs({ targetId: id }));
      show(allowWrap, meta.allowChanges); if (!meta.allowChanges) allow.checked = false;
      $('#c-note', root).textContent = meta.platform ? meta.platform + ' · ' + meta.server : '';
      dbSel.innerHTML = '<option>' + esc(meta.database || '') + '</option>';
      try {
        var dl = await api('/databases?' + qs({ targetId: id }));
        var wantDb = (preDb || meta.database || '').toLowerCase(); preDb = null;
        dbSel.innerHTML = dl.databases.map(function (n) { return '<option' + (n.toLowerCase() === wantDb ? ' selected' : '') + '>' + esc(n) + '</option>'; }).join('');
      } catch (e) { /* keep own database */ }
    }

    async function run() {
      var text = sql.value.trim(); if (!text) return;
      var wantChanges = allow.checked;
      if (wantChanges && !confirm('Run this statement WITH CHANGES allowed on ' + meta.name + '?\n\n' + text.slice(0, 600) + (text.length > 600 ? '\n…' : '') + '\n\nThis can modify production data and is written to the audit log.')) return;
      var btn = $('#c-run', root); btn.disabled = true; btn.classList.add('is-busy');
      out.innerHTML = '';
      try {
        var body = { targetId: Number(sel.value), database: dbSel.value, sql: text, allowChanges: wantChanges };
        var r = await api('/console', body);
        var typed = window.VAGuard && VAGuard.ask(r);
        if (typed) { body.confirmText = typed; r = await api('/console', body); }
        pushHistory(text);
        var h = '';
        if (r.blocked) h += alertBox('warning', '<b>Not run.</b> ' + esc(r.blocked));
        if (r.error) h += alertBox('danger', esc(r.error));
        if (!r.blocked && !r.error) h += '<div class="small text-muted mb-2">' + r.sets.length + ' result set(s) · ' + r.durationMs + ' ms' + (r.changed ? ' · <b class="text-warning-emphasis">changes were allowed</b>' : ' · read-only (nothing is saved)') + '</div>';
        (r.sets || []).forEach(function (s, i) {
          h += '<div class="card mb-3"><div class="card-header small fw-semibold">Result ' + (i + 1) + ' <span class="text-muted">(' + s.rows.length.toLocaleString() + ' rows)</span></div>' + renderTable(s) + '</div>';
        });
        out.innerHTML = h;
      } catch (e) { out.innerHTML = alertBox('danger', esc(e.message)); }
      btn.disabled = false; btn.classList.remove('is-busy');
    }

    $('#c-snippets', root).innerHTML = '<option value="">Diagnostic queries…</option>' + SNIPPETS.map(function (s, i) { return '<option value="' + i + '">' + esc(s[0]) + '</option>'; }).join('');
    $('#c-snippets', root).addEventListener('change', function (e) { if (e.target.value !== '') { sql.value = SNIPPETS[Number(e.target.value)][1]; e.target.value = ''; sql.focus(); } });
    $('#c-history', root).addEventListener('change', function (e) { sql.value = history()[Number(e.target.value)] || sql.value; });
    sel.addEventListener('change', loadTarget);
    $('#c-run', root).addEventListener('click', run);
    sql.addEventListener('keydown', function (e) { if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') { e.preventDefault(); run(); } });
    $('#c-copy', root).addEventListener('click', function () { copy(sql.value); });
    drawHistory();

    (async function init() {
      try {
        var d = await api('/fleet'); targets = d.items || [];
        sel.innerHTML = targets.map(function (s) { return '<option value="' + s.id + '"' + (s.id === preTarget ? ' selected' : '') + '>' + esc(s.name) + (s.group ? ' (' + esc(s.group) + ')' : '') + '</option>'; }).join('');
        if (!targets.length) { out.innerHTML = alertBox('info', 'No monitored servers yet. Tick <b>Monitor this server</b> on a connection in <a href="/Databases">Databases</a>.'); return; }
        await loadTarget();
        // Handoff from the Insights tools ("Open in console"): only when the server they meant is in this list, so a query never lands on the wrong server.
        var handoff = null;
        try { handoff = sessionStorage.getItem('vishai-console-sql'); sessionStorage.removeItem('vishai-console-sql'); } catch (e) { /* ignore */ }
        if (handoff) {
          if (targets.some(function (s) { return s.id === preTarget; })) { sql.value = handoff; sql.focus(); }
          else out.innerHTML = alertBox('warning', 'That server is not switched on for monitoring, so the query was not loaded here. Tick <b>Monitor this server</b> in Databases, or copy the query from the previous page.');
        }
      } catch (e) { out.innerHTML = alertBox('danger', esc(e.message)); }
    })();
  }

  // ---------------------------------------------------------------- AI tuning page
  function tuningPage(root) {
    var preTarget = Number(new URLSearchParams(location.search).get('targetId'));
    var sel = $('#t-target', root), dbSel = $('#t-db', root), runsBox = $('#t-runs', root), timer = null, targets = {};

    async function loadDbs() {
      var id = Number(sel.value); if (!(id >= 0)) return;
      var go = $('#t-go', root); go.disabled = true;               // never analyze a database whose name has not been chosen yet
      dbSel.innerHTML = '<option value="">Loading…</option>';
      try {
        var d = await api('/databases?' + qs({ targetId: id }));
        dbSel.innerHTML = d.databases.map(function (n) { return '<option' + (n.toLowerCase() === (d.current || '').toLowerCase() ? ' selected' : '') + '>' + esc(n) + '</option>'; }).join('');
      } catch (e) { dbSel.innerHTML = ''; }
      go.disabled = !dbSel.value;
    }

    function priorityBadge(p) { var c = { high: 'danger', medium: 'warning', low: 'secondary' }[p] || 'secondary'; return '<span class="badge bg-' + c + '">' + esc(p || '') + '</span>'; }

    function recHtml(run, r) {
      var tgt = targets[run.targetId]; var canApply = r.applicable && !r.applied;
      var applyBtn = '';
      if (r.applied) applyBtn = '<span class="badge bg-success">Applied</span> <span class="small text-muted">' + esc(r.applyResult || '') + '</span>';
      else if (canApply && tgt && tgt.allowChanges) applyBtn = '<button class="btn btn-sm btn-warning no-busy" data-apply="' + run.id + '|' + esc(r.id) + '">Apply to ' + esc(run.targetName) + '</button>';
      else if (canApply) applyBtn = '<span class="small text-muted">Changes are off for this server (Databases → Allow changes). Copy the script instead.</span>';
      else if (r.script) applyBtn = '<span class="small text-muted" title="' + esc(r.validationNote || '') + '">Advice only: not auto-appliable</span>';
      return '<div class="rec border rounded-3 p-3 mb-2"><div class="d-flex flex-wrap gap-2 align-items-center mb-1">' + priorityBadge(r.priority) +
        '<span class="badge bg-light text-dark border">' + esc(r.category) + '</span><b>' + esc(r.title) + '</b></div>' +
        '<div class="small mb-1">' + esc(r.rationale) + '</div>' +
        (r.evidence ? '<div class="small text-muted mb-1"><b>Evidence:</b> ' + esc(r.evidence) + '</div>' : '') +
        (r.expectedBenefit ? '<div class="small mb-1"><b>Expected benefit:</b> ' + esc(r.expectedBenefit) + '</div>' : '') +
        (r.risk ? '<div class="small mb-1"><b>Risk:</b> ' + esc(r.risk) + '</div>' : '') +
        (r.script ? '<pre class="sql-view small mb-1">' + esc(r.script) + '</pre><div class="d-flex flex-wrap gap-2 align-items-center">' +
          '<button class="btn btn-sm btn-outline-secondary no-busy" data-copy-text="' + esc(r.script) + '">Copy for SSMS</button>' + applyBtn + '</div>' : '') +
        (r.rollback ? '<div class="small text-muted mt-1"><b>Rollback:</b> <code>' + esc(r.rollback) + '</code></div>' : '') + '</div>';
    }

    function runHtml(run) {
      var cls = { Completed: 'Success', Failed: 'Failed', Running: 'Running', Queued: 'Running' }[run.status] || 'Skipped';
      var recs = run.recommendations || [];
      var h = '<div class="card mb-3"><div class="card-header d-flex flex-wrap justify-content-between align-items-center gap-2">' +
        '<div><b>' + esc(run.targetName) + '</b> / ' + esc(run.databaseName || '') + ' <span class="status-badge status-' + cls + '">' + esc(run.status) + '</span></div>' +
        '<div class="small text-muted">' + esc(ago(run.createdUtc)) + (run.model ? ' · ' + esc(run.model) : '') + (run.triggeredBy ? ' · ' + esc(run.triggeredBy) : '') +
        ' <button class="btn btn-sm btn-link text-danger py-0 no-busy" data-delete-run="' + run.id + '" title="Remove this analysis from the list">Delete</button></div></div><div class="card-body">';
      if (run.status === 'Queued' || run.status === 'Running') h += '<div class="text-muted"><span class="spinner-border spinner-border-sm me-2"></span>Collecting evidence and asking Claude… this takes about a minute.</div>';
      if (run.error) h += alertBox('danger', esc(run.error));
      if (run.summary) h += '<p class="mb-3">' + esc(run.summary) + '</p>';
      if (run.status === 'Completed' && !recs.length) h += '<div class="text-muted small">No recommendations. The database looks fine on the evidence available.</div>';
      recs.forEach(function (r) { h += recHtml(run, r); });
      return h + '</div></div>';
    }

    var openRuns = {};
    async function loadRuns() {
      try {
        var args = {}; var tid = Number($('#t-filter', root).value); if (tid >= 0 && $('#t-filter', root).value !== '') args.targetId = tid;
        var runs = await api('/tuning/runs?' + qs(args));
        runsBox.innerHTML = runs.length ? runs.map(runHtml).join('') : '<div class="text-muted p-3">No analyses yet. Pick a server and database, then click <b>Analyze with AI</b>.</div>';
        var busy = runs.some(function (r) { return r.status === 'Queued' || r.status === 'Running'; });
        clearTimeout(timer); timer = setTimeout(loadRuns, busy ? 4000 : 30000);
      } catch (e) { runsBox.innerHTML = alertBox('danger', esc(e.message)); }
    }

    async function analyze(all) {
      if (!all && !dbSel.value) return;
      var b = $(all ? '#t-all' : '#t-go', root);
      if (all && !confirm('Analyze EVERY database on EVERY monitored server?\n\nThis makes one Claude request per database (up to 20 per server) and reads only DMV statistics and redacted query text from your servers.')) return;
      b.disabled = true;
      try {
        var r = await api('/tuning/analyze', { targetId: Number(sel.value), database: dbSel.value, all: all });
        $('#t-msg', root).innerHTML = alertBox('success', 'Queued ' + r.queued.length + ' analysis run(s).');
        loadRuns();
      } catch (e) { $('#t-msg', root).innerHTML = alertBox('danger', esc(e.message)); }
      b.disabled = all ? false : !dbSel.value;
    }

    root.addEventListener('click', async function (e) {
      var del = e.target.closest('[data-delete-run]');
      if (del) {
        if (!confirm('Remove this analysis from the list? (Anything already applied stays in the audit log.)')) return;
        try { await api('/tuning/delete', { runId: Number(del.getAttribute('data-delete-run')) }); } catch (err) { alert(err.message); }
        loadRuns(); return;
      }
      var a = e.target.closest('[data-apply]');
      if (a) {
        var parts = a.getAttribute('data-apply').split('|'); var runId = Number(parts[0]), recId = parts[1];
        var pre = a.closest('.rec').querySelector('pre').textContent;
        if (!confirm('Apply this change to PRODUCTION?\n\n' + pre + '\n\nIt runs immediately, is written to the audit log, and (for index builds) can take locks and grow the log. Continue?')) return;
        a.disabled = true;
        try {
          var r = await api('/tuning/apply', { runId: runId, recId: recId, confirm: true });
          if (!r.ok) alert(r.message);
        } catch (err) { alert(err.message); }
        loadRuns();
      }
    });
    $('#t-go', root).addEventListener('click', function () { analyze(false); });
    $('#t-all', root).addEventListener('click', function () { analyze(true); });
    sel.addEventListener('change', loadDbs);
    $('#t-filter', root).addEventListener('change', loadRuns);

    (async function init() {
      try {
        var st = await api('/ai/status');
        $('#t-ai', root).innerHTML = st.configured
          ? '<span class="badge bg-success">AI ready</span> <span class="small text-muted">model ' + esc(st.model) + ' · query literals ' + (st.redactLiterals ? 'redacted before sending' : '<b class="text-danger">NOT redacted</b>') + ' · <a href="/Monitor/Settings">settings</a></span>'
          : '<span class="badge bg-warning text-dark">API key needed</span> <a class="small" href="/Monitor/Settings">Add the key of your AI service (Claude, Gemini or ChatGPT)</a>';
        var d = await api('/fleet'); (d.items || []).forEach(function (s) { targets[s.id] = s; });
        var opts = (d.items || []).map(function (s) { return '<option value="' + s.id + '"' + (s.id === preTarget ? ' selected' : '') + '>' + esc(s.name) + '</option>'; }).join('');
        sel.innerHTML = opts;
        $('#t-filter', root).innerHTML = '<option value="">All servers</option>' + opts.replace(' selected', '');
        if (!(d.items || []).length) { $('#t-msg', root).innerHTML = alertBox('info', 'No monitored servers yet. Tick <b>Monitor this server</b> on a connection in <a href="/Databases">Databases</a>.'); }
        await loadDbs(); loadRuns();
      } catch (e) { $('#t-msg', root).innerHTML = alertBox('danger', esc(e.message)); }
    })();
  }

  // ---------------------------------------------------------------- audit page
  function auditPage(root) {
    api('/audit?take=300').then(function (rows) {
      var set = {
        columns: ['when_utc', 'user', 'server', 'database', 'action', 'ok', 'ms', 'statement', 'detail'],
        rows: rows.map(function (a) { return [String(a.whenUtc).replace('T', ' ').slice(0, 19), a.userName, a.targetName, a.databaseName, a.action, a.success, a.durationMs, a.statement, a.detail]; })
      };
      $('#audit-body', root).innerHTML = renderTable(set);
    }).catch(function (e) { $('#audit-body', root).innerHTML = '<div class="p-3">' + alertBox('danger', esc(e.message)) + '</div>'; });
  }

  // ---------------------------------------------------------------- settings page (AI key test)
  function settingsPage(root) {
    var b = $('#ai-test', root); if (!b) return;
    var card = $('#ai-card', root);
    function chosen() { var r = card && card.querySelector('input[name="Input.Provider"]:checked'); return r ? r.value : 'anthropic'; }
    // Show only the ticked service's block; the others keep their values and are still saved.
    function show() {
      if (!card) return;
      var p = chosen();
      card.querySelectorAll('.ai-sec').forEach(function (f) { f.hidden = f.getAttribute('data-ai-prov') !== p; });
      card.querySelectorAll('.ai-prov').forEach(function (l) { l.classList.toggle('active', !!l.querySelector('input:checked')); });
      $('#ai-test-out', root).innerHTML = '';
    }
    if (card) {
      card.querySelectorAll('input[name="Input.Provider"]').forEach(function (r) { r.addEventListener('change', show); });
      // A field with a validation error is opened even when another service is ticked.
      var bad = card.querySelector('.ai-sec .field-validation-error, .ai-sec .input-validation-error');
      show();
      if (bad) { var f = bad.closest('.ai-sec'); if (f) f.hidden = false; }
      card.querySelectorAll('[data-ai-models]').forEach(function (btn) {
        btn.addEventListener('click', async function () {
          var p = btn.getAttribute('data-ai-models'), out = card.querySelector('[data-ai-models-out="' + p + '"]'), dl = $('#models-' + p, root);
          btn.disabled = true; out.textContent = 'Asking ' + (p === 'gemini' ? 'Google' : 'OpenAI') + ' which models the saved key may use…';
          try {
            var r = await api('/ai/models?provider=' + encodeURIComponent(p));
            if (!r.ok) { out.innerHTML = '<span class="text-danger">' + esc(r.message) + '</span>'; }
            else {
              dl.innerHTML = r.models.map(function (m) { return '<option>' + esc(m) + '</option>'; }).join('');
              out.textContent = r.models.length + ' models available to this key. Click the Model box to pick one.';
            }
          } catch (e) { out.innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>'; }
          btn.disabled = false;
        });
      });
    }
    b.addEventListener('click', async function () {
      b.disabled = true; $('#ai-test-out', root).innerHTML = '<span class="spinner-border spinner-border-sm"></span>';
      try { var r = await api('/ai/test', { provider: chosen() }); $('#ai-test-out', root).innerHTML = alertBox(r.ok ? 'success' : 'danger', esc(r.message)); }
      catch (e) { $('#ai-test-out', root).innerHTML = alertBox('danger', esc(e.message)); }
      b.disabled = false;
    });
  }

  // ---------------------------------------------------------------- change audit page (who deleted / changed what)
  function changesPage(root) {
    var q = new URLSearchParams(location.search);
    var preTarget = Number(q.get('targetId')), preDb = q.get('database');
    var sel = $('#a-target', root), dbSel = $('#a-db', root), probeBox = $('#a-probe', root), msg = $('#a-msg', root);
    var runsBox = $('#a-runs', root), detail = $('#a-detail', root), runBtn = $('#a-run', root);
    var probe = null, timer = null, openId = null, report = null, tab = 'overview';

    function pad(n) { return (n < 10 ? '0' : '') + n; }
    // Naive date arithmetic in UTC fields so browser time zones and DST never shift the server-time values.
    function parseNaive(s) { var m = /^(\d{4})-(\d\d)-(\d\d)[T ](\d\d):(\d\d)/.exec(s || ''); return m ? new Date(Date.UTC(+m[1], +m[2] - 1, +m[3], +m[4], +m[5])) : new Date(); }
    function toInput(d) { return d.getUTCFullYear() + '-' + pad(d.getUTCMonth() + 1) + '-' + pad(d.getUTCDate()) + 'T' + pad(d.getUTCHours()) + ':' + pad(d.getUTCMinutes()); }
    function fmt(iso) { return iso ? String(iso).replace('T', ' ').slice(0, 19) : ''; }
    function serverNow() { return probe && probe.serverNow ? parseNaive(probe.serverNow) : new Date(Date.now() - new Date().getTimezoneOffset() * 60000); }

    function setRange(spec) {
      var now = serverNow(), from;
      if (spec === 'today') from = new Date(Date.UTC(now.getUTCFullYear(), now.getUTCMonth(), now.getUTCDate()));
      else from = new Date(now.getTime() - Number(spec) * 3600000);
      $('#a-from', root).value = toInput(from);
      $('#a-to', root).value = toInput(new Date(now.getTime() + 60000));
    }

    async function loadDbs() {
      var id = Number(sel.value); if (!(id >= 0)) return;
      dbSel.innerHTML = '<option value="">Loading…</option>'; runBtn.disabled = true;
      try {
        var d = await api('/databases?' + qs({ targetId: id }));
        dbSel.innerHTML = d.databases.map(function (n) {
          var want = (preDb || d.current || '').toLowerCase();
          return '<option' + (n.toLowerCase() === want ? ' selected' : '') + '>' + esc(n) + '</option>';
        }).join('');
      } catch (e) { dbSel.innerHTML = ''; }
      preDb = null; runBtn.disabled = !dbSel.value;
      if (dbSel.value) checkProbe();
    }

    function probeHtml(p) {
      if (p.error) return alertBox('danger', esc(p.error));
      var h = '<div class="d-flex flex-wrap gap-2 align-items-center mb-1"><span class="badge bg-secondary">' + esc(p.platform) + '</span>' +
        '<span class="badge ' + (p.canReadLog ? 'bg-success' : 'bg-warning text-dark') + '">Transaction log: ' + (p.canReadLog ? 'readable' : 'not available') + '</span>' +
        '<span class="badge ' + (p.queryStore ? 'bg-success' : 'bg-secondary') + '">Query Store: ' + (p.queryStore ? 'on' : 'off') + '</span>' +
        (p.platform === 'SQL Server' ? '<span class="badge ' + (p.defaultTrace ? 'bg-success' : 'bg-secondary') + '">Default trace: ' + (p.defaultTrace ? 'on' : 'off') + '</span>' : '') +
        '<span class="small text-muted">server time now ' + esc(fmt(p.serverNow)) + (p.serverOffset ? ' (UTC' + esc(p.serverOffset) + ')' : '') + '</span></div>';
      h += '<div class="small ' + (p.canReadLog ? 'text-muted' : '') + '">' + esc(p.logMessage) + '</div>';
      if (p.coverage && p.canReadLog) h += '<div class="small text-muted">Recovery model <b>' + esc(p.coverage.recoveryModel || '?') + '</b>' +
        (p.coverage.logUsedMb != null ? ' · log in use ' + Number(p.coverage.logUsedMb).toLocaleString(undefined, { maximumFractionDigits: 0 }) + ' MB' : '') +
        (p.coverage.logReuseWait && p.coverage.logReuseWait !== 'NOTHING' ? ' · log waiting on ' + esc(p.coverage.logReuseWait) : '') + '</div>';
      if (p.queryStoreMessage) h += '<div class="small text-muted">' + esc(p.queryStoreMessage) + '</div>';
      return h;
    }

    async function checkProbe() {
      probeBox.innerHTML = '<span class="spinner-border spinner-border-sm me-2"></span><span class="text-muted small">Checking this database…</span>';
      try {
        probe = await api('/changes/probe?' + qs({ targetId: sel.value, database: dbSel.value }));
        probeBox.innerHTML = probeHtml(probe);
        if (!$('#a-from', root).value) setRange('24');
      } catch (e) { probeBox.innerHTML = alertBox('danger', esc(e.message)); }
    }

    // ---------------------------------------------------------------- runs list
    function statusClass(s) { return { Completed: 'Success', Failed: 'Failed', Running: 'Running', Queued: 'Running' }[s] || 'Skipped'; }

    async function loadRuns() {
      try {
        var f = $('#a-filter', root).value, args = {}; if (f !== '') args.targetId = f;
        var runs = await api('/changes/runs?' + qs(args));
        runsBox.innerHTML = runs.length ? runs.map(function (r) {
          return '<div class="card mb-2 ' + (openId === r.id ? 'border-primary' : '') + '"><div class="card-body py-2 d-flex flex-wrap gap-2 align-items-center">' +
            '<span class="status-badge status-' + statusClass(r.status) + '">' + esc(r.status) + '</span>' +
            '<b>' + esc(r.targetName) + '</b> / ' + esc(r.databaseName || '') +
            '<span class="small text-muted">' + esc(fmt(r.fromTime)) + ' → ' + esc(fmt(r.toTime)) + '</span>' +
            '<span class="small flex-grow-1">' + esc(r.summary || r.error || (r.status === 'Running' || r.status === 'Queued' ? 'Reading the log and the other sources…' : '')) + '</span>' +
            '<span class="small text-muted">' + esc(ago(r.createdUtc)) + (r.triggeredBy ? ' · ' + esc(r.triggeredBy) : '') + '</span>' +
            (r.status === 'Completed' ? '<button class="btn btn-sm btn-primary no-busy" data-open="' + r.id + '">Open report</button>' : '') +
            '<button class="btn btn-sm btn-link text-danger py-0 no-busy" data-del="' + r.id + '">Delete</button></div></div>';
        }).join('') : '<div class="text-muted p-3">No audits yet. Pick a database and a date range, then click <b>Run audit</b>.</div>';
        var busy = runs.some(function (r) { return r.status === 'Queued' || r.status === 'Running'; });
        if (busy || openRunBusy(runs)) { clearTimeout(timer); timer = setTimeout(loadRuns, 3000); }
        else { clearTimeout(timer); timer = setTimeout(loadRuns, 30000); }
        // A run that was just opened while still running: open it as soon as it completes.
        var waiting = runs.filter(function (r) { return r.id === pendingOpen && r.status === 'Completed'; })[0];
        if (waiting) { var id = pendingOpen; pendingOpen = null; openRun(id); }
      } catch (e) { runsBox.innerHTML = alertBox('danger', esc(e.message)); }
    }
    var pendingOpen = null;
    function openRunBusy() { return false; }

    // ---------------------------------------------------------------- report view
    function num(n) { return Number(n || 0).toLocaleString(); }
    function card(label, value, cls) { return '<div class="col-6 col-md-3 col-xl-2"><div class="card p-2 text-center"><div class="small text-muted">' + esc(label) + '</div><div class="fs-4 fw-bold ' + (cls || '') + '">' + value + '</div></div></div>'; }
    function section(sec, emptyText) {
      if (!sec) return '';
      var h = '';
      if (sec.message) h += '<div class="small ' + (sec.available ? 'text-muted' : 'text-warning-emphasis') + ' px-3 pt-2">' + esc(sec.message) + '</div>';
      if (!sec.rows || !sec.rows.length) h += '<div class="text-muted p-3 small">' + esc(sec.available ? emptyText : 'Nothing to show.') + '</div>';
      return h;
    }
    function tableFrom(cols, rows) { return renderTable({ columns: cols, rows: rows }); }

    function overview(r, run) {
      var users = {}; r.summary.forEach(function (s) { users[s.user] = 1; });
      var h = '<div class="row g-2 mb-3">' +
        card('Rows deleted', num(r.deletedRowCount), r.deletedRowCount ? 'text-danger' : '') + card('Rows updated', num(r.updatedRowCount)) + card('Rows inserted', num(r.insertedRowCount)) +
        card('Transactions', num(r.transactionCount)) + card('Rolled back', num(r.rolledBackTransactions)) + card('Users', Object.keys(users).length) + '</div>';
      h += '<div class="mb-3 small">' + (r.logAvailable ? '<span class="badge bg-success me-1">Transaction log read</span>' : '<span class="badge bg-warning text-dark me-1">Transaction log not read</span>') + esc(r.logMessage || '') + '</div>';
      if (r.coverage && r.coverage.earliest) h += '<div class="small text-muted mb-2">The log covers ' + esc(fmt(r.coverage.earliest)) + ' to ' + esc(fmt(r.coverage.latest)) + ' (server time).</div>';
      (r.notes || []).forEach(function (n) { h += '<div class="small text-muted mb-1">• ' + esc(n) + '</div>'; });
      h += '<h6 class="mt-3">Who changed what <span class="text-muted small">(committed work, all transactions in the range)</span></h6>';
      if (!r.summary.length) h += '<div class="text-muted small p-2">' + (r.logAvailable ? 'No changes in this range for these filters.' : 'The transaction log was not available. See the Statements, Schema and Row activity tabs for what the other sources found.') + '</div>';
      else {
        var rows = r.summary.map(function (s) { return [s.user, s.table, s.operation, s.rows, s.transactions, fmt(s.first), fmt(s.last)]; });
        h += '<div class="card">' + tableFrom(['user', 'table', 'operation', 'rows', 'transactions', 'first', 'last'], rows) + '</div>';
      }
      return h;
    }

    function deletedTab(r) {
      if (!r.deletedRows.length) return '<div class="text-muted p-3 small">' + (r.logAvailable ? 'No deleted rows in this range for these filters.' : 'Deleted rows can only be read from the transaction log (SQL Server). See the other tabs.') + '</div>';
      var groups = {}; r.deletedRows.forEach(function (d) { (groups[d.table] = groups[d.table] || []).push(d); });
      var h = '';
      if (r.deletedRowsTruncated) h += alertBox('warning', 'Only the first ' + num(r.deletedRows.length) + ' deleted rows are listed in detail; the counts above cover all of them.');
      Object.keys(groups).sort(function (a, b) { return groups[b].length - groups[a].length; }).forEach(function (t, i) {
        var g = groups[t], who = {}, notDeleted = 0;
        g.forEach(function (d) {
          if (d.note && /^(Rolled back|Transaction still open)/.test(d.note)) { notDeleted++; return; }   // not actually deleted: do not count it against anyone
          who[d.user] = (who[d.user] || 0) + 1;
        });
        h += '<details class="card mb-2 del-group" data-table="' + esc(t) + '"><summary class="card-header" style="cursor:pointer"><b>' + esc(t) + '</b> · ' + num(g.length - notDeleted) + ' row(s) deleted' +
          (notDeleted ? ' · <span class="text-warning-emphasis">' + num(notDeleted) + ' rolled back (not deleted)</span>' : '') + ' · by ' +
          (Object.keys(who).map(function (u) { return esc(u) + ' (' + who[u] + ')'; }).join(', ') || 'nobody') + '</summary><div class="del-body"></div></details>';
      });
      return h;
    }

    function fillDeletedGroup(el) {
      var body = el.querySelector('.del-body'); if (body.dataset.done) return; body.dataset.done = '1';
      var t = el.getAttribute('data-table'), g = report.deletedRows.filter(function (d) { return d.table === t; });
      var cols = []; g.forEach(function (d) { d.values.forEach(function (v) { if (cols.indexOf(v.name) < 0) cols.push(v.name); }); });
      var head = ['deleted_at', 'deleted_by', 'transaction'].concat(cols).concat(cols.length ? ['note'] : ['raw', 'note']);
      var rows = g.map(function (d) {
        var map = {}; d.values.forEach(function (v) { map[v.name] = v.value; });
        var base = [fmt(d.time), d.user, d.transactionId].concat(cols.map(function (c) { return map[c] === undefined ? null : map[c]; }));
        return base.concat(cols.length ? [d.note] : [d.raw, d.note]);
      });
      body.innerHTML = tableFrom(head, rows);
    }

    function txTab(r) {
      if (!r.transactions.length) return '<div class="text-muted p-3 small">No transactions.</div>';
      var rows = [];
      r.transactions.forEach(function (t) {
        (t.ops.length ? t.ops : [{ table: '', operation: '', rows: null }]).forEach(function (o) { rows.push([fmt(t.begin), fmt(t.end), t.user, t.status, t.name, t.id, o.table, o.operation, o.rows]); });
      });
      return (r.transactionsTruncated ? alertBox('warning', 'Showing ' + num(r.transactions.length) + ' of ' + num(r.transactionCount) + ' transactions (those with deletes first). The summary covers all.') : '') +
        '<div class="card">' + tableFrom(['begin', 'end', 'user', 'status', 'kind', 'transaction', 'table', 'operation', 'rows'], rows) + '</div>';
    }

    function schemaTab(r) {
      var s = r.schema, h = section(s, 'No schema changes found in this range.');
      if (s.rows && s.rows.length) h += '<div class="card">' + tableFrom(['time', 'source', 'event', 'object_type', 'object', 'user', 'host', 'application'],
        s.rows.map(function (x) { return [fmt(x.time), x.source, x.event, x.objectType, x.objectName, x.user, x.host, x.application]; })) + '</div>';
      return h;
    }

    function stmtRows(rows) {
      return rows.map(function (x) { return [fmt(x.last), x.kind, x.table, x.user, x.host, x.application, x.executions, x.rows, x.succeeded, x.text]; });
    }
    var STMT_COLS = ['last_seen', 'kind', 'table', 'user', 'host', 'application', 'executions', 'rows_affected', 'succeeded', 'statement'];
    function stmtTab(r) {
      var h = '<h6 class="mt-2">Audit file <span class="text-muted small">(names the user)</span></h6><div class="card mb-3">' + section(r.auditFile, 'No matching statements in the audit file for this range.');
      if (r.auditFile.rows && r.auditFile.rows.length) h += tableFrom(STMT_COLS, stmtRows(r.auditFile.rows));
      h += '</div><h6>Query Store <span class="text-muted small">(what ran, no user)</span></h6><div class="card">' + section(r.statements, 'No data-changing statements in Query Store for this range.');
      if (r.statements.rows && r.statements.rows.length) h += tableFrom(STMT_COLS, stmtRows(r.statements.rows));
      return h + '</div>';
    }

    function activityTab(r) {
      var a = r.rowActivity, h = section(a, 'No rows were created or modified in this range.');
      if (a.rows && a.rows.length) h += '<div class="card">' + tableFrom(['table', 'kind', 'by_id', 'by_name', 'rows', 'first', 'last'],
        a.rows.map(function (x) { return [x.table, x.kind, x.byId, x.byName, x.rows, fmt(x.first), fmt(x.last)]; })) + '</div>';
      return h;
    }

    function renderDetail(run, r) {
      report = r;
      var tabs = [['overview', 'Overview'], ['deleted', 'Deleted rows (' + num(r.deletedRows.length) + ')'], ['tx', 'Transactions (' + num(r.transactions.length) + ')'],
        ['schema', 'Schema changes (' + num((r.schema.rows || []).length) + ')'], ['stmts', 'Statements (' + num((r.statements.rows || []).length + (r.auditFile.rows || []).length) + ')'],
        ['activity', 'Znode row activity (' + num((r.rowActivity.rows || []).length) + ')']];
      var h = '<div class="card"><div class="card-header d-flex flex-wrap justify-content-between align-items-center gap-2"><div><b>' + esc(run.targetName) + ' / ' + esc(r.database) + '</b> ' +
        '<span class="text-muted small">' + esc(r.platform) + ' · ' + esc(fmt(r.options.from)) + ' → ' + esc(fmt(r.options.to)) + ' (server time)' +
        (r.options.tableLike ? ' · tables ' + esc(r.options.tableLike) : '') + (r.options.userLike ? ' · users ' + esc(r.options.userLike) : '') + '</span></div>' +
        '<div class="d-flex gap-2"><a class="btn btn-sm btn-success" href="/api/monitor/changes/run/' + run.id + '/export">⬇ Download Excel report</a>' +
        '<button class="btn btn-sm btn-outline-secondary no-busy" data-close>Close</button></div></div>' +
        '<div class="px-3 pt-2"><ul class="nav nav-tabs">' + tabs.map(function (t) { return '<li class="nav-item"><a href="#" class="nav-link' + (tab === t[0] ? ' active' : '') + '" data-tab="' + t[0] + '">' + esc(t[1]) + '</a></li>'; }).join('') + '</ul></div>' +
        '<div class="card-body">';
      h += { overview: overview, deleted: deletedTab, tx: txTab, schema: schemaTab, stmts: stmtTab, activity: activityTab }[tab](r, run);
      h += '</div></div>';
      detail.innerHTML = h;
      $all('.del-group', detail).forEach(function (el) { el.addEventListener('toggle', function () { if (el.open) fillDeletedGroup(el); }); });
      if (tab === 'deleted') { var first = $('.del-group', detail); if (first) { first.open = true; fillDeletedGroup(first); } }
    }

    var openedRun = null;
    async function openRun(id) {
      openId = id; detail.innerHTML = '<div class="p-3 text-muted"><span class="spinner-border spinner-border-sm me-2"></span>Opening the report…</div>';
      try {
        var d = await api('/changes/run/' + id);
        if (d.unreadable) { detail.innerHTML = alertBox('danger', 'This report could not be decrypted (the encryption keys changed). Run the audit again.'); return; }
        if (!d.report) { detail.innerHTML = alertBox('warning', esc(d.run.error || 'There is no report for this audit yet.')); return; }
        openedRun = d.run; tab = 'overview'; renderDetail(d.run, d.report);
        detail.scrollIntoView({ behavior: 'smooth', block: 'start' });
        loadRuns();
      } catch (e) { detail.innerHTML = alertBox('danger', esc(e.message)); }
    }

    async function runAudit() {
      msg.innerHTML = '';
      var body = {
        targetId: Number(sel.value), database: dbSel.value, from: $('#a-from', root).value, to: $('#a-to', root).value,
        tableLike: $('#a-table', root).value.trim() || null, userLike: $('#a-user', root).value.trim() || null,
        includeInserts: $('#a-ins', root).checked, includeUpdates: $('#a-upd', root).checked, decodeValues: $('#a-values', root).checked,
        schemaChanges: $('#a-schema', root).checked, statements: $('#a-stmts', root).checked, rowActivity: $('#a-rows', root).checked,
        auditFilePath: $('#a-file', root).value.trim() || null
      };
      if (!body.from || !body.to) { msg.innerHTML = '<span class="text-danger">Choose a date range.</span>'; return; }
      body.from += ':00'; body.to += ':00';
      if (probe && !probe.canReadLog && !body.auditFilePath && probe.platform !== 'SQL Server' &&
          !confirm('The transaction log is not available on this platform, and no audit file location is given, so the audit will only find schema history, Query Store statements and (if ticked) Znode row activity. It cannot say who deleted rows.\n\nRun it anyway?')) return;
      if (probe && probe.canReadLog && !confirm('This reads the transaction log of ' + dbSel.value + ' on ' + sel.options[sel.selectedIndex].text + '. On a busy production server that adds disk load for a while.\n\nRun the audit now?')) return;
      runBtn.disabled = true;
      try {
        var r = await api('/changes/run', body);
        msg.innerHTML = '<span class="text-success">Audit #' + r.id + ' started.</span>'; pendingOpen = r.id; loadRuns();
      } catch (e) { msg.innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>'; }
      runBtn.disabled = !dbSel.value;
    }

    root.addEventListener('click', async function (e) {
      var rg = e.target.closest('[data-range]'); if (rg) { setRange(rg.getAttribute('data-range')); return; }
      if (e.target.closest('#a-znode')) { $('#a-table', root).value = 'Znode%'; return; }
      if (e.target.closest('#a-probe-btn')) { checkProbe(); return; }
      var o = e.target.closest('[data-open]'); if (o) { openRun(Number(o.getAttribute('data-open'))); return; }
      var tb = e.target.closest('[data-tab]'); if (tb) { e.preventDefault(); tab = tb.getAttribute('data-tab'); if (report) renderDetail(openedRun, report); return; }
      if (e.target.closest('[data-close]')) { detail.innerHTML = ''; report = null; openId = null; loadRuns(); return; }
      var d = e.target.closest('[data-del]');
      if (d) {
        if (!confirm('Delete this audit and its stored report?')) return;
        try { await api('/changes/delete', { runId: Number(d.getAttribute('data-del')) }); if (openId === Number(d.getAttribute('data-del'))) { detail.innerHTML = ''; report = null; openId = null; } } catch (err) { alert(err.message); }
        loadRuns();
      }
    });
    runBtn.addEventListener('click', runAudit);
    sel.addEventListener('change', loadDbs);
    dbSel.addEventListener('change', function () { probe = null; if (dbSel.value) checkProbe(); });
    $('#a-filter', root).addEventListener('change', loadRuns);

    (async function init() {
      try {
        var d = await api('/fleet'); var items = d.items || [];
        var opts = items.map(function (s) { return '<option value="' + s.id + '"' + (s.id === preTarget ? ' selected' : '') + '>' + esc(s.name) + (s.group ? ' (' + esc(s.group) + ')' : '') + '</option>'; }).join('');
        sel.innerHTML = opts;
        $('#a-filter', root).innerHTML = '<option value="">All servers</option>' + opts.replace(' selected', '');
        if (!items.length) { msg.innerHTML = alertBox('info', 'No monitored servers yet. Tick <b>Monitor this server</b> on a connection in <a href="/Databases">Databases</a>.'); }
        setRange('24');
        await loadDbs(); loadRuns();
      } catch (e) { msg.innerHTML = alertBox('danger', esc(e.message)); }
    })();
  }
  // Shared helpers for the command center, alerts and DBA-actions modules.
  window.VAMon = { api: api, esc: esc, qs: qs, $: $, $all: $all, show: show, renderTable: renderTable, fmtCell: fmtCell, alertBox: alertBox, ago: ago, copy: copy, openText: openText, num: num, dur: dur, STATE_LABEL: STATE_LABEL, dot: dot, extra: {} };
  var pages = { changes: changesPage, instance: instancePage, console: consolePage, tuning: tuningPage, audit: auditPage, settings: settingsPage };
  document.addEventListener('DOMContentLoaded', function () {
    var root = $('[data-mon-page]');
    // Pages from the other modules (command center, alerts, actions) register themselves in VAMon.extra before this runs.
    var name = root && root.getAttribute('data-mon-page');
    var fn = name && (pages[name] || (window.VAMon.extra || {})[name]);
    if (fn) fn(root);
  });
})();
