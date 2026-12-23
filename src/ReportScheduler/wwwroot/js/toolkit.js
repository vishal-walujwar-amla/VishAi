/* Query Toolkit page: query window (one server or many), query library, Server vault (9x / 10x sheets) and access grants.
 * All data comes from /api/toolkit; every value is escaped before it is put in the page. */
(function () {
  'use strict';
  var root = document.getElementById('tk-root');
  if (!root) return;
  var HDR = { 'X-VishAi-Request': '1', 'Content-Type': 'application/json' };
  var $ = function (id) { return document.getElementById(id); };
  var access = null, servers = [], queries = [], tabs = [], curTab = null, vault = [], sheet = null, selected = {}, cat = 'All', lastRows = null, modalEditId = null, toolkitModal = null, entryModal = null, importModal = null, importFile = null;

  var dbSel = {}, dbList = {}, dbOpen = {}, lastResults = null;   // per server: ticked databases, the loaded list, whether the list is open
  function esc(s) { return String(s === null || s === undefined ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function api(method, path, body, extra) {
    return fetch('/api/toolkit' + path, Object.assign({ method: method, credentials: 'same-origin', headers: HDR, body: body ? JSON.stringify(body) : undefined }, extra || {})).then(function (r) {
      if (r.redirected && /\/Login/i.test(r.url)) { location.href = '/Login'; throw new Error('Signed out'); }
      return r.json().catch(function () { return {}; }).then(function (j) { if (!r.ok) { var e = new Error(j.error || ('Request failed (' + r.status + ')')); e.status = r.status; throw e; } return j; });
    });
  }
  function toast(msg) { if (window.VA_toast) return window.VA_toast(msg); var t = document.createElement('div'); t.className = 'alert alert-dark position-fixed bottom-0 end-0 m-3 py-2 px-3 small'; t.style.zIndex = 2000; t.textContent = msg; document.body.appendChild(t); setTimeout(function () { t.remove(); }, 2200); }
  function copy(text, done) { var f = function () { toast(done || 'Copied'); }; if (navigator.clipboard && navigator.clipboard.writeText) navigator.clipboard.writeText(text).then(f, function () { toast('Copy failed'); }); else { var a = document.createElement('textarea'); a.value = text; document.body.appendChild(a); a.select(); try { document.execCommand('copy'); f(); } catch (e) { toast('Copy failed'); } a.remove(); } }

  // ------------------------------------------------------------------ start
  api('GET', '/access').then(function (a) {
    access = a;
    if (!a.allowed) { $('tk-denied').classList.remove('d-none'); return; }
    $('tk-main').classList.remove('d-none');
    if (a.admin) { $('tk-access-li').classList.remove('d-none'); $('tk-v-add').classList.remove('d-none'); }
    if (!a.canRun) { $('tk-tab-win').parentNode.classList.add('d-none'); document.querySelector('#tk-tabs .nav-link').classList.remove('active'); $('tk-win').classList.remove('show', 'active'); bootstrap.Tab.getOrCreateInstance($('tk-tab-vault')).show(); }
    if (a.admin) { $('tk-lib-admin').classList.remove('d-none'); }
    return Promise.all([loadLibrary(), loadVault(), a.canRun ? loadServers() : null, a.admin ? loadGrants() : null]);
  }).catch(function (e) { $('tk-denied').textContent = e.message; $('tk-denied').classList.remove('d-none'); });

  function preload() {
    var q = new URLSearchParams(location.search).get('q'); if (!q) return;
    var f = queries.filter(function (x) { return x.id === q; })[0]; if (f && f.sql) { $('tk-sql').value = f.sql; updateNote(); }
  }

  // ------------------------------------------------------------------ query window
  function loadServers() {
    return api('GET', '/servers').then(function (s) { servers = s; drawServers(); }).catch(function (e) { $('tk-srv-list').innerHTML = '<div class="text-danger small">' + esc(e.message) + '</div>'; });
  }
  function drawServers() {
    var f = ($('tk-srv-filter').value || '').toLowerCase(), groups = {}, html = '';
    servers.forEach(function (s) { if (f && (s.name + ' ' + s.host + ' ' + s.group).toLowerCase().indexOf(f) < 0) return; (groups[s.group] = groups[s.group] || []).push(s); });
    Object.keys(groups).forEach(function (g) {
      html += '<div class="tk-grp"><label class="tk-grp-h"><input type="checkbox" data-grp="' + esc(g) + '"> ' + esc(g) + ' <span class="text-muted">(' + groups[g].length + ')</span></label>';
      groups[g].forEach(function (s) {
        var n = dbCount(s.ref);
        // one row: checkbox | name over host | small chips on the right (never on top of the name)
        html += '<div class="tk-srv-row' + (selected[s.ref] ? ' is-on' : '') + '"><input class="form-check-input" type="checkbox" id="tk-s-' + esc(s.ref.replace(':', '-')) + '" data-ref="' + esc(s.ref) + '"' + (selected[s.ref] ? ' checked' : '') + '>' +
          '<label class="tk-srv-name" for="tk-s-' + esc(s.ref.replace(':', '-')) + '" title="' + esc(s.name + ' — ' + s.host) + '"><span class="tk-srv-title">' + esc(s.name) + '</span><span class="tk-srv-host">' + esc(s.host) + '</span></label>' +
          '<span class="tk-srv-side">' + (s.allowChanges ? '<span class="tk-chip tk-chip-warn" title="Changes are allowed on this server">writes</span>' : '') +
          '<button type="button" class="tk-chip tk-db-toggle no-busy" data-dbtoggle="' + esc(s.ref) + '" aria-expanded="' + (dbOpen[s.ref] ? 'true' : 'false') + '" title="Choose databases of ' + esc(s.name) + '">' + (dbOpen[s.ref] ? '▾' : '▸') + ' DBs' + (n ? ' <b>' + n + '</b>' : '') + '</button></span></div>';
        if (dbOpen[s.ref]) html += dbPanel(s);
      });
      html += '</div>';
    });
    $('tk-srv-list').innerHTML = html || '<div class="text-muted small">No servers yet. Add some on the Server vault tab.</div>';
    updateNote();
  }
  function chosen() { return Object.keys(selected).filter(function (k) { return selected[k]; }); }
  function dbCount(ref) { return Object.keys(dbSel[ref] || {}).filter(function (d) { return dbSel[ref][d]; }).length; }
  function dbPanel(s) {
    var l = dbList[s.ref];
    if (!l) return '<div class="tk-dbs small text-muted">Loading databases…</div>';
    if (l.error) return '<div class="tk-dbs small text-danger">' + esc(l.error) + '</div>';
    var f = (l.filter || '').toLowerCase(), sel = dbSel[s.ref] || {};
    var items = l.databases.filter(function (d) { return !f || d.toLowerCase().indexOf(f) >= 0; });
    return '<div class="tk-dbs">' + (l.databases.length > 8 ? '<input type="search" class="form-control form-control-sm mb-1" data-dbfilter="' + esc(s.ref) + '" placeholder="Filter databases…" value="' + esc(l.filter || '') + '" aria-label="Filter databases of ' + esc(s.name) + '">' : '') +
      '<div class="d-flex gap-2 mb-1"><button type="button" class="btn btn-sm btn-link p-0 no-busy" data-dball="' + esc(s.ref) + '">All</button><button type="button" class="btn btn-sm btn-link p-0 no-busy" data-dbnone="' + esc(s.ref) + '">None</button><span class="text-muted">' + dbCount(s.ref) + ' of ' + l.databases.length + ' ticked</span></div>' +
      items.map(function (d) { return '<label class="tk-db"><input type="checkbox" data-dbref="' + esc(s.ref) + '" data-db="' + esc(d) + '"' + (sel[d] ? ' checked' : '') + '> ' + esc(d) + (l.default === d ? ' <small class="text-muted">(default)</small>' : '') + '</label>'; }).join('') +
      (items.length ? '' : '<div class="text-muted">No database matches.</div>') + '</div>';
  }
  function loadDbs(ref) {
    if (dbList[ref] && !dbList[ref].error) return;
    dbList[ref] = null;
    api('GET', '/servers/databases?ref=' + encodeURIComponent(ref)).then(function (r) { dbList[ref] = { databases: r.databases, default: r.default, filter: '' }; drawServers(); })
      .catch(function (e) { dbList[ref] = { error: e.message }; drawServers(); });
  }
  // what will run: every ticked database of every ticked server; a server without ticked databases runs on the box value or its default
  function targets() {
    var box = $('tk-db').value.trim(), out = [];
    chosen().forEach(function (ref) {
      var dbs = Object.keys(dbSel[ref] || {}).filter(function (d) { return dbSel[ref][d]; });
      if (dbs.length) dbs.forEach(function (d) { out.push({ ref: ref, database: d }); });
      else out.push({ ref: ref, database: box || null });
    });
    return out;
  }
  function updateNote() {
    var n = chosen().length, t = targets().length;
    $('tk-sel-count').textContent = n + ' server' + (n === 1 ? '' : 's') + (t > n ? ' · ' + t + ' databases' : '');
    $('tk-allow-wrap').classList.toggle('d-none', t !== 1);
    if (t !== 1) $('tk-allow').checked = false;
    $('tk-mode-note').textContent = t > 1 ? 'Running on ' + t + ' database(s) on ' + n + ' server(s) at once: read-only (changes are rolled back), results are combined below. Pick one database to allow changes.'
      : t === 1 ? 'One database: read-only unless you tick Allow changes (and the server allows it). GO separators work; SHUTDOWN, xp_cmdshell and DROP DATABASE are never allowed.'
      : 'Tick one or more servers on the left; open Databases under a server to pick its databases.';
  }
  $('tk-srv-list').addEventListener('click', function (e) {
    var b = e.target.closest('[data-dbtoggle],[data-dball],[data-dbnone]'); if (!b) return;
    var ref = b.getAttribute('data-dbtoggle') || b.getAttribute('data-dball') || b.getAttribute('data-dbnone');
    if (b.hasAttribute('data-dbtoggle')) { dbOpen[ref] = !dbOpen[ref]; if (dbOpen[ref]) loadDbs(ref); }
    else {
      var l = dbList[ref], on = b.hasAttribute('data-dball'), f = ((l && l.filter) || '').toLowerCase();
      dbSel[ref] = dbSel[ref] || {};
      (l ? l.databases : []).forEach(function (d) { if (!f || d.toLowerCase().indexOf(f) >= 0) dbSel[ref][d] = on; });
      if (on) selected[ref] = true;
    }
    drawServers();
  });
  $('tk-srv-list').addEventListener('input', function (e) {
    var ref = e.target.getAttribute('data-dbfilter'); if (!ref || !dbList[ref]) return;
    dbList[ref].filter = e.target.value; drawServers();
    var box = document.querySelector('[data-dbfilter="' + ref.replace(/"/g, '\\"') + '"]'); if (box) { box.focus(); box.setSelectionRange(box.value.length, box.value.length); }
  });
  $('tk-srv-list').addEventListener('change', function (e) {
    var t = e.target, g = t.getAttribute('data-grp');
    if (t.getAttribute('data-dbref')) {
      var ref = t.getAttribute('data-dbref'); dbSel[ref] = dbSel[ref] || {}; dbSel[ref][t.getAttribute('data-db')] = t.checked;
      if (t.checked && !selected[ref]) { selected[ref] = true; drawServers(); } else updateNote();
      var badge = document.querySelector('[data-dbtoggle="' + ref.replace(/"/g, '\\"') + '"]'); if (badge) badge.innerHTML = '▾ DBs' + (dbCount(ref) ? ' <b>' + dbCount(ref) + '</b>' : '');
      return;
    }
    if (g) { servers.forEach(function (s) { if (s.group === g) selected[s.ref] = t.checked; }); drawServers(); return; }
    if (t.getAttribute('data-ref')) { selected[t.getAttribute('data-ref')] = t.checked; var row = t.closest('.tk-srv-row'); if (row) row.classList.toggle('is-on', t.checked); updateNote(); }
    if (t.id === 'tk-db') updateNote();
  });
  $('tk-srv-filter').addEventListener('input', drawServers);
  $('tk-sel-all').addEventListener('click', function () { var f = ($('tk-srv-filter').value || '').toLowerCase(); servers.forEach(function (s) { if (!f || (s.name + ' ' + s.host + ' ' + s.group).toLowerCase().indexOf(f) >= 0) selected[s.ref] = true; }); drawServers(); });
  $('tk-sel-none').addEventListener('click', function () { selected = {}; dbSel = {}; drawServers(); });
  $('tk-db').addEventListener('input', updateNote);
  $('tk-copy').addEventListener('click', function () { copy($('tk-sql').value, 'SQL copied'); });
  $('tk-sql').addEventListener('keydown', function (e) { if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) { e.preventDefault(); run(); } });
  $('tk-run').addEventListener('click', run);

  function fillPicker() {
    var h = '<option value="">Choose a script from the library…</option>', last = '';
    queries.filter(function (q) { return q.sql; }).sort(function (x, y) { return tabOrder(x.tabId) - tabOrder(y.tabId); }).forEach(function (q) {
      var g = tabName(q.tabId) + ' · ' + q.category;
      if (g !== last) { if (last) h += '</optgroup>'; h += '<optgroup label="' + esc(g) + '">'; last = g; }
      h += '<option value="' + esc(q.id) + '">' + esc(q.title) + (q.changes ? '  ⚠ changes data' : '') + '</option>';
    });
    $('tk-pick').innerHTML = h + '</optgroup>';
  }
  $('tk-pick').addEventListener('change', function () { var q = queries.filter(function (x) { return x.id === $('tk-pick').value; })[0]; if (q) { $('tk-sql').value = q.sql; if (q.changes) toast('This script changes data. Pick ONE server and tick Allow changes to run it.'); } });

  function run() {
    var tg = targets(), sql = $('tk-sql').value.trim();
    if (!tg.length) return toast('Tick at least one server');
    if (!sql) return toast('Enter a statement to run');
    var out = $('tk-out'); out.innerHTML = '<div class="card p-3 text-muted">Running on ' + tg.length + ' database' + (tg.length > 1 ? 's' : '') + '…</div>';
    $('tk-run').disabled = true;
    var one = tg[0];
    var p = tg.length === 1
      ? (function send(confirmText) {
          var body = { ref: one.ref, database: one.database, sql: sql, allowChanges: $('tk-allow').checked, confirmText: confirmText || null };
          return api('POST', '/run', body, { vaLabel: 'Running your statement on ' + ((serverOf(one.ref) || {}).name || 'the server'), vaKey: 'toolkit-run:' + one.ref })
            .then(function (r) { var typed = !confirmText && window.VAGuard && VAGuard.ask(r); return typed ? send(typed) : r; });
        })().then(function (r) { var s = serverOf(one.ref); return [{ ref: one.ref, name: s ? s.name : one.ref, group: s ? s.group : '', database: one.database, ok: !r.error && !r.blocked, error: r.error, blocked: r.blocked, ms: r.durationMs, sets: r.sets || [] }]; })
      : api('POST', '/run-many', { targets: tg, sql: sql }, { vaLabel: 'Running one statement on ' + tg.length + ' databases', vaKey: 'toolkit-many:' + tg.length });
    p.then(draw).catch(function (e) { out.innerHTML = '<div class="alert alert-danger">' + esc(e.message) + '</div>'; }).then(function () { $('tk-run').disabled = false; });
  }
  function serverOf(ref) { return servers.filter(function (s) { return s.ref === ref; })[0]; }

  function cell(v) { if (v === null || v === undefined) return '<span class="text-muted">NULL</span>'; return esc(typeof v === 'object' ? JSON.stringify(v) : v); }
  function table(set) {
    var h = '<div class="table-responsive tk-res"><table class="table table-sm table-striped mb-0"><thead><tr>' + set.columns.map(function (c) { return '<th>' + esc(c) + '</th>'; }).join('') + '</tr></thead><tbody>';
    set.rows.forEach(function (r) { h += '<tr>' + r.map(function (v) { return '<td>' + cell(v) + '</td>'; }).join('') + '</tr>'; });
    return h + '</tbody></table></div>' + (set.truncated ? '<div class="small text-warning p-2">Only the first rows are shown (row limit).</div>' : '');
  }
  function draw(results) {
    var h = '', ok = results.filter(function (r) { return r.ok; }), merged = null;
    // combined view: the first result set of every server that returned one, when they share the same columns
    var withSet = ok.filter(function (r) { return r.sets.length; });
    if (results.length > 1 && withSet.length) {
      var cols = withSet[0].sets[0].columns, same = withSet.filter(function (r) { return r.sets[0].columns.join('|') === cols.join('|'); });
      merged = { columns: ['Server', 'Database'].concat(cols), rows: [] };
      same.forEach(function (r) { r.sets[0].rows.forEach(function (row) { merged.rows.push([r.name, r.database || '(default)'].concat(row)); }); });
      h += '<div class="card mb-3"><div class="card-header d-flex flex-wrap align-items-center gap-2"><b>Combined</b><span class="text-muted small">' + merged.rows.length + ' row(s) from ' + same.length + ' of ' + results.length + ' database(s)' + (same.length < withSet.length ? ' (' + (withSet.length - same.length) + ' returned different columns, see below)' : '') + '</span>' +
        '<span class="ms-auto d-flex gap-2"><button class="btn btn-sm btn-outline-secondary no-busy" id="tk-csv" type="button">Download CSV</button><button class="btn btn-sm btn-outline-success no-busy" id="tk-xlsx" type="button">Download Excel</button></span></div>' + table(merged) + '</div>';
    } else if (withSet.length) {
      h += '<div class="d-flex justify-content-end gap-2 mb-2"><button class="btn btn-sm btn-outline-secondary no-busy" id="tk-csv" type="button">Download CSV</button><button class="btn btn-sm btn-outline-success no-busy" id="tk-xlsx" type="button">Download Excel</button></div>';
    }
    lastRows = merged || (withSet.length ? withSet[0].sets[0] : null); lastResults = results;
    results.forEach(function (r) {
      var badge = r.ok ? '<span class="badge text-bg-success">OK</span>' : r.blocked ? '<span class="badge text-bg-warning">Refused</span>' : '<span class="badge text-bg-danger">Failed</span>';
      h += '<div class="card mb-2"><div class="card-header d-flex align-items-center gap-2"><b>' + esc(r.name) + '</b>' + (r.database ? '<span class="badge text-bg-light border">' + esc(r.database) + '</span>' : '') + '<span class="text-muted small">' + esc(r.group) + '</span>' + badge + '<span class="text-muted small ms-auto">' + (r.ms || 0) + ' ms</span></div>';
      if (r.error || r.blocked) h += '<div class="p-2 text-' + (r.blocked ? 'warning-emphasis' : 'danger') + ' small" style="white-space:pre-wrap">' + esc(r.blocked || r.error) + '</div>';
      else if (!r.sets.length) h += '<div class="p-2 text-muted small">Done. No result set was returned.</div>';
      else r.sets.forEach(function (s) { h += table(s); });
      h += '</div>';
    });
    $('tk-out').innerHTML = h;
  }
  $('tk-out').addEventListener('click', function (e) {
    if (e.target.closest('#tk-xlsx') && lastResults) { downloadExcel(); return; }
    if (!e.target.closest('#tk-csv') || !lastRows) return;
    var q = function (v) { var t = v === null || v === undefined ? '' : String(v); t = /^[=+\-@\t\r]/.test(t) ? "'" + t : t; return '"' + t.replace(/"/g, '""') + '"'; };   // a leading = + - @ would run as a formula in Excel
    var csv = [lastRows.columns.map(q).join(',')].concat(lastRows.rows.map(function (r) { return r.map(q).join(','); })).join('\r\n');
    var a = document.createElement('a'); a.href = URL.createObjectURL(new Blob(['﻿' + csv], { type: 'text/csv' })); a.download = 'toolkit-results.csv'; document.body.appendChild(a); a.click(); a.remove();
  });

  // Excel: the combined table first (when there is one), then every result set of every server and database on its own sheet
  function downloadExcel() {
    var sheets = [];
    if (lastRows && lastRows.columns[0] === 'Server' && lastRows.columns[1] === 'Database') sheets.push({ name: 'Combined', columns: lastRows.columns, rows: lastRows.rows });
    lastResults.forEach(function (r) { (r.sets || []).forEach(function (s, i) { sheets.push({ name: r.name + (r.database ? ' ' + r.database : '') + (r.sets.length > 1 ? ' #' + (i + 1) : ''), columns: s.columns, rows: s.rows }); }); });
    if (!sheets.length) return toast('There is nothing to export.');
    var btn = $('tk-xlsx'); if (btn) btn.disabled = true;
    fetch('/api/toolkit/export.xlsx', { method: 'POST', credentials: 'same-origin', headers: HDR, body: JSON.stringify({ sheets: sheets }) }).then(function (r) {
      if (!r.ok) return r.json().catch(function () { return {}; }).then(function (j) { throw new Error(j.error || 'Export failed (' + r.status + ')'); });
      return r.blob();
    }).then(function (b) {
      var a = document.createElement('a'); a.href = URL.createObjectURL(b); a.download = 'toolkit-results.xlsx'; document.body.appendChild(a); a.click(); a.remove();
    }).catch(function (e) { toast(e.message); }).then(function () { if (btn) btn.disabled = false; });
  }

  // ------------------------------------------------------------------ library (built-in queries plus the tabs an administrator keeps or imports)
  function tabName(id) { var t = tabs.filter(function (x) { return x.id === id; })[0]; return t ? t.name : 'Library'; }
  function tabOrder(id) { for (var i = 0; i < tabs.length; i++) if (tabs[i].id === id) return i; return 99; }
  function raw(path, file, extra) {
    return fetch('/api/toolkit' + path, { method: 'POST', credentials: 'same-origin', headers: { 'X-VishAi-Request': '1', 'Content-Type': 'application/octet-stream' }, body: file }).then(function (r) {
      return r.json().catch(function () { return {}; }).then(function (j) { if (!r.ok) throw new Error(j.error || ('Request failed (' + r.status + ')')); return j; });
    });
  }

  function loadLibrary() {
    return Promise.all([api('GET', '/tabs'), api('GET', '/queries')]).then(function (r) {
      tabs = r[0]; queries = r[1];
      if (!curTab || !tabs.some(function (t) { return t.id === curTab; })) curTab = tabs[0].id;
      drawNav(); drawLibrary(); fillPicker(); preload();
    });
  }

  function drawNav() {
    var anchor = $('tk-libtabs-anchor');
    Array.prototype.slice.call(document.querySelectorAll('#tk-tabs .tk-libtab')).forEach(function (n) { n.remove(); });
    tabs.forEach(function (t) {
      var li = document.createElement('li'); li.className = 'nav-item tk-libtab';
      var b = document.createElement('button'); b.type = 'button'; b.className = 'nav-link'; b.id = t.kind === 'library' ? 'tk-tab-lib' : 'tk-tab-t' + t.id; b.setAttribute('data-libtab', t.id);
      b.innerHTML = esc(t.name) + ' <span class="badge text-bg-light text-dark">' + t.count + '</span>';
      li.appendChild(b); anchor.parentNode.insertBefore(li, anchor);
    });
    markNav();
  }
  function markNav() {
    var onLib = $('tk-lib').classList.contains('active');
    Array.prototype.slice.call(document.querySelectorAll('#tk-tabs .tk-libtab .nav-link')).forEach(function (b) { b.classList.toggle('active', onLib && Number(b.getAttribute('data-libtab')) === curTab); });
  }
  // library tabs share one pane: switch it by hand so a click on any of them shows the pane filtered to that tab
  $('tk-tabs').addEventListener('click', function (e) {
    var b = e.target.closest('[data-libtab]'); if (!b) return;
    curTab = Number(b.getAttribute('data-libtab')); cat = 'All'; $('tk-lib-filter').value = '';
    Array.prototype.slice.call(document.querySelectorAll('#tk-tabs .nav-link:not([data-libtab])')).forEach(function (x) { x.classList.remove('active'); });
    document.querySelectorAll('.tab-content > .tab-pane').forEach(function (p) { p.classList.remove('show', 'active'); });
    $('tk-lib').classList.add('show', 'active'); markNav(); drawLibrary();
  });
  document.addEventListener('shown.bs.tab', function (e) { if (e.target && !e.target.hasAttribute('data-libtab')) { document.querySelectorAll('#tk-tabs .tk-libtab .nav-link').forEach(function (n) { n.classList.remove('active'); }); } });

  function drawLibrary() {
    var mine = queries.filter(function (q) { return q.tabId === curTab; }), tab = tabs.filter(function (t) { return t.id === curTab; })[0];
    $('tk-lib-title').textContent = tab ? tab.name : '';
    var cats = ['All'].concat(mine.map(function (q) { return q.category; }).filter(function (c, i, a) { return a.indexOf(c) === i; }));
    $('tk-lib-cats').innerHTML = cats.length > 2 ? cats.map(function (c) { return '<button type="button" class="btn btn-sm ' + (c === cat ? 'btn-primary' : 'btn-outline-secondary') + ' no-busy" data-cat="' + esc(c) + '">' + esc(c) + '</button>'; }).join('') : '';
    if (cat !== 'All' && cats.indexOf(cat) < 0) cat = 'All';
    $('tk-tab-del').classList.toggle('d-none', !tab || tab.kind === 'library');
    var f = ($('tk-lib-filter').value || '').toLowerCase();
    var scope = { any: 'Any SQL', server: 'SQL Server / MI', database: 'Current database' };
    var shown = mine.filter(function (q) { return (cat === 'All' || q.category === cat) && (!f || (q.title + ' ' + q.description + ' ' + q.category).toLowerCase().indexOf(f) >= 0); });
    $('tk-lib-list').innerHTML = shown.map(function (q) {
      var link = !q.sql && q.url;
      return '<div class="col-md-6 col-xl-4"><div class="card p-3 h-100"><div class="d-flex gap-2 align-items-start"><b class="flex-grow-1">' + esc(q.title) + '</b>' +
        (link ? '<span class="badge text-bg-info">Link</span>' : q.changes ? '<span class="badge text-bg-warning" title="Contains INSERT, UPDATE, DELETE, DDL or EXEC: it will only run with Allow changes on one server that allows changes">⚠ changes data</span>' : '<span class="badge text-bg-light border">' + esc(scope[q.scope] || q.scope) + '</span>') + '</div>' +
        '<div class="small text-muted my-2">' + esc(q.description) + '</div>' +
        (q.source ? '<div class="small text-muted mb-1">from ' + esc(q.source) + '</div>' : '') +
        '<div class="mt-auto d-flex flex-wrap gap-2">' +
        (link ? '<a class="btn btn-sm btn-primary" href="' + esc(q.url) + '" target="_blank" rel="noopener noreferrer">Open link ↗</a><button class="btn btn-sm btn-outline-secondary no-busy" type="button" data-copyurl="' + esc(q.id) + '">Copy link</button>' :
          (access.canRun ? '<button class="btn btn-sm btn-primary no-busy" type="button" data-use="' + esc(q.id) + '">Use in query window</button>' : '') + '<button class="btn btn-sm btn-outline-secondary no-busy" type="button" data-copy="' + esc(q.id) + '">Copy</button>') +
        (access.admin && q.custom ? '<button class="btn btn-sm btn-outline-secondary no-busy" type="button" data-edit="' + esc(q.id) + '">Edit</button><button class="btn btn-sm btn-outline-danger no-busy" type="button" data-del="' + esc(q.id) + '">Delete</button>' : '') +
        '</div></div></div>';
    }).join('') || '<div class="text-muted">' + (mine.length ? 'Nothing matches.' : 'This tab is empty.' + (access.admin ? ' Use “+ Add entry” or “⬆ Import spreadsheet”.' : '')) + '</div>';
  }
  $('tk-lib-filter').addEventListener('input', drawLibrary);
  $('tk-lib').addEventListener('click', function (e) {
    var c = e.target.closest('[data-cat]'); if (c) { cat = c.getAttribute('data-cat'); return drawLibrary(); }
    var pick = function (attr) { var el = e.target.closest('[' + attr + ']'); return el ? queries.filter(function (x) { return x.id === el.getAttribute(attr); })[0] : null; };
    var u = pick('data-use'); if (u) { $('tk-sql').value = u.sql; updateNote(); if (u.changes) toast('This script changes data. Pick ONE server and tick Allow changes to run it.'); bootstrap.Tab.getOrCreateInstance($('tk-tab-win')).show(); return $('tk-sql').focus(); }
    var k = pick('data-copy'); if (k) return copy(k.sql, 'SQL copied');
    var cu = pick('data-copyurl'); if (cu) return copy(cu.url, 'Link copied');
    var ed = pick('data-edit'); if (ed) return openEntry(ed);
    var del = pick('data-del'); if (del) { if (!confirm('Delete "' + del.title + '" from the library?')) return; api('DELETE', '/queries/' + del.id.replace(/^c/, '')).then(function () { toast('Deleted'); return loadLibrary(); }).catch(function (x) { toast(x.message); }); }
  });

  // ---- tabs: add, rename, remove
  $('tk-tab-new').addEventListener('click', function () {
    var n = prompt('Name of the new tab (for example "Znode scripts" or a project name):'); if (!n) return;
    api('POST', '/tabs', { name: n }).then(function (r) { curTab = r.id; toast('Tab added'); return loadLibrary(); }).then(function () { document.getElementById('tk-tab-t' + curTab) && document.getElementById('tk-tab-t' + curTab).click(); }).catch(function (e) { toast(e.message); });
  });
  $('tk-tab-rename').addEventListener('click', function () {
    var n = prompt('New name for this tab:', tabName(curTab)); if (!n) return;
    api('PUT', '/tabs/' + curTab, { name: n }).then(function () { toast('Renamed'); return loadLibrary(); }).catch(function (e) { toast(e.message); });
  });
  $('tk-tab-del').addEventListener('click', function () {
    var t = tabs.filter(function (x) { return x.id === curTab; })[0]; if (!t || t.kind === 'library') return;
    if (!confirm('Remove the tab "' + t.name + '" and all ' + t.count + ' entries in it?')) return;
    api('DELETE', '/tabs/' + curTab).then(function () { curTab = null; toast('Tab removed'); return loadLibrary(); }).catch(function (e) { toast(e.message); });
  });
  // a double-click on a tab name renames it too
  $('tk-tabs').addEventListener('dblclick', function (e) { var b = e.target.closest('[data-libtab]'); if (b && access && access.admin) { curTab = Number(b.getAttribute('data-libtab')); $('tk-tab-rename').click(); } });

  // ---- add / edit an entry
  function openEntry(q) {
    entryModal = entryModal || bootstrap.Modal.getOrCreateInstance($('tk-entry-modal'));
    $('tk-entry-title').textContent = q ? 'Edit entry' : 'Add entry';
    $('e-tab').innerHTML = tabs.map(function (t) { return '<option value="' + t.id + '">' + esc(t.name) + '</option>'; }).join(''); $('e-tab').value = q ? q.tabId : curTab;
    $('e-cat').value = q ? q.category : ''; $('e-title').value = q ? q.title : ''; $('e-desc').value = q ? q.description : ''; $('e-sql').value = q && q.sql ? q.sql : ''; $('e-url').value = q && q.url ? q.url : '';
    $('e-save').setAttribute('data-id', q ? q.id.replace(/^c/, '') : ''); $('e-err').classList.add('d-none'); entryModal.show();
  }
  $('tk-add-entry').addEventListener('click', function () { openEntry(null); });
  $('e-save').addEventListener('click', function () {
    var id = $('e-save').getAttribute('data-id');
    api('POST', '/queries', { id: id ? Number(id) : null, tabId: Number($('e-tab').value), category: $('e-cat').value, title: $('e-title').value, description: $('e-desc').value, sql: $('e-sql').value, url: $('e-url').value })
      .then(function () { entryModal.hide(); curTab = Number($('e-tab').value); toast('Saved'); return loadLibrary(); })
      .catch(function (e) { $('e-err').textContent = e.message; $('e-err').classList.remove('d-none'); });
  });

  // ---- import a spreadsheet
  $('tk-import').addEventListener('click', function () {
    importModal = importModal || bootstrap.Modal.getOrCreateInstance($('tk-import-modal'));
    $('i-file').value = ''; importFile = null; $('i-preview').innerHTML = ''; $('i-go').disabled = true; $('i-err').classList.add('d-none'); importModal.show();
  });
  $('i-file').addEventListener('change', function () {
    importFile = $('i-file').files[0] || null; $('i-go').disabled = true; $('i-err').classList.add('d-none');
    if (!importFile) return;
    $('i-preview').innerHTML = '<span class="spinner-border spinner-border-sm me-2"></span>Reading the file…';
    raw('/import/preview?name=' + encodeURIComponent(importFile.name), importFile).then(drawPreview).catch(function (e) { $('i-preview').innerHTML = ''; $('i-err').textContent = e.message; $('i-err').classList.remove('d-none'); });
  });
  function drawPreview(p) {
    var h = '<div class="mb-2"><b>' + p.items + '</b> entr' + (p.items === 1 ? 'y' : 'ies') + ' will be imported' + (p.changes ? ', <b>' + p.changes + '</b> of them change data (they stay locked behind Allow changes)' : '') + '. ' +
      (p.redactions ? '<span class="text-warning-emphasis"><b>' + p.redactions + '</b> secret value(s) will be removed from the scripts.</span> ' : '') + '<b>' + p.skippedCount + '</b> row(s) are skipped.</div>';
    h += '<div class="table-responsive"><table class="table table-sm align-middle"><thead><tr><th>Sheet in the file</th><th>Becomes the tab</th><th>Scripts</th><th>Links</th><th>Skipped</th></tr></thead><tbody>' +
      p.sheets.map(function (s) { return '<tr><td>' + esc(s.sheet) + '</td><td><input class="form-control form-control-sm i-tab" data-sheet="' + esc(s.sheet) + '" value="' + esc(s.tab) + '" maxlength="60" aria-label="Tab name for ' + esc(s.sheet) + '"></td><td>' + s.queries + '</td><td>' + s.links + '</td><td>' + s.skipped + '</td></tr>'; }).join('') + '</tbody></table></div>';
    if (p.skipped.length) h += '<details><summary class="small">Why rows were skipped</summary><ul class="small mb-0">' + p.skipped.map(function (s) { return '<li><b>' + esc(s.title || '(no title)') + '</b> <span class="text-muted">(' + esc(s.sheet) + ')</span>: ' + esc(s.reason) + '</li>'; }).join('') + '</ul></details>';
    $('i-preview').innerHTML = h; $('i-go').disabled = p.items === 0;
  }
  $('i-go').addEventListener('click', function () {
    if (!importFile) return; var map = {};
    Array.prototype.forEach.call(document.querySelectorAll('.i-tab'), function (i) { map[i.getAttribute('data-sheet')] = i.value; });
    $('i-go').disabled = true;
    raw('/import/commit?name=' + encodeURIComponent(importFile.name) + '&map=' + encodeURIComponent(JSON.stringify(map)), importFile).then(function (r) {
      importModal.hide(); toast('Imported: ' + r.created + ' added, ' + r.updated + ' updated' + (r.redactions ? ', ' + r.redactions + ' secret value(s) removed' : '')); return loadLibrary();
    }).catch(function (e) { $('i-err').textContent = e.message; $('i-err').classList.remove('d-none'); $('i-go').disabled = false; });
  });

  // ------------------------------------------------------------------ vault
  function loadVault() { return api('GET', '/vault').then(function (v) { vault = v; drawVault(); }); }
  function sheetNames() {
    var s = (access.defaultSheets || []).slice(); vault.forEach(function (v) { if (s.map(function (x) { return x.toLowerCase(); }).indexOf(v.sheet.toLowerCase()) < 0) s.push(v.sheet); });
    return access.admin || !(access.sheets && access.sheets.length) ? s : s.filter(function (x) { return access.sheets.map(function (y) { return y.toLowerCase(); }).indexOf(x.toLowerCase()) >= 0; });
  }
  function drawVault() {
    var names = sheetNames(); if (!sheet || names.indexOf(sheet) < 0) sheet = names[0] || null;
    $('tk-sheets').innerHTML = names.map(function (n) { return '<li class="nav-item"><button type="button" class="nav-link py-1 ' + (n === sheet ? 'active' : '') + ' no-busy" data-sheet="' + esc(n) + '">' + esc(n) + ' <span class="badge text-bg-light text-dark">' + vault.filter(function (v) { return v.sheet.toLowerCase() === n.toLowerCase(); }).length + '</span></button></li>'; }).join('');
    var f = ($('tk-v-filter').value || '').toLowerCase();
    var rows = vault.filter(function (v) { return sheet && v.sheet.toLowerCase() === sheet.toLowerCase() && (!f || (v.name + ' ' + v.host + ' ' + (v.environment || '') + ' ' + (v.database || '')).toLowerCase().indexOf(f) >= 0); });
    $('tk-v-table').querySelector('tbody').innerHTML = rows.map(function (v) {
      return '<tr data-id="' + v.id + '"><td><b>' + esc(v.name) + '</b>' + (v.notes ? '<div class="small text-muted">' + esc(v.notes) + '</div>' : '') + '</td><td><code>' + esc(v.host) + '</code> <button class="btn btn-link btn-sm p-0 no-busy" type="button" data-act="host" title="Copy host">⧉</button></td><td>' + esc(v.database || '') + '</td>' +
        '<td>' + esc(v.userName || '') + ' <button class="btn btn-link btn-sm p-0 no-busy" type="button" data-act="user" title="Copy login">⧉</button></td><td>' + esc(v.environment || '') + '</td><td class="text-end text-nowrap">' +
        '<span class="tk-pw small me-1"></span>' + (access.canReveal ? '<button class="btn btn-sm btn-outline-secondary no-busy" type="button" data-act="reveal" title="Show password">👁</button> ' : '') +
        (access.canRun ? '<button class="btn btn-sm btn-outline-secondary no-busy" type="button" data-act="test">Test</button> <button class="btn btn-sm btn-outline-primary no-busy" type="button" data-act="query">Query</button> ' : '') +
        (access.admin ? '<button class="btn btn-sm btn-outline-secondary no-busy" type="button" data-act="edit">Edit</button> <button class="btn btn-sm btn-outline-danger no-busy" type="button" data-act="del">Delete</button>' : '') + '</td></tr>';
    }).join('') || '<tr><td colspan="6" class="text-muted p-3">No servers on this sheet yet.' + (access.admin ? ' Press “+ Add server”.' : '') + '</td></tr>';
  }
  $('tk-v-filter').addEventListener('input', drawVault);
  $('tk-sheets').addEventListener('click', function (e) { var b = e.target.closest('[data-sheet]'); if (b) { sheet = b.getAttribute('data-sheet'); drawVault(); } });
  $('tk-v-table').addEventListener('click', function (e) {
    var b = e.target.closest('[data-act]'); if (!b) return;
    var tr = b.closest('tr'), id = +tr.getAttribute('data-id'), v = vault.filter(function (x) { return x.id === id; })[0], act = b.getAttribute('data-act'); if (!v) return;
    if (act === 'host') return copy(v.host, 'Host copied');
    if (act === 'user') return copy(v.userName || '', 'Login copied');
    if (act === 'reveal') return api('POST', '/vault/' + id + '/reveal').then(function (r) {
      var span = tr.querySelector('.tk-pw'); span.innerHTML = '<code>' + esc(r.password === null ? '(none saved)' : r.password) + '</code> <button class="btn btn-link btn-sm p-0 no-busy" type="button" data-act="pw">⧉</button>';
      span.setAttribute('data-pw', r.password || ''); setTimeout(function () { span.innerHTML = ''; span.removeAttribute('data-pw'); }, 15000);   // hides itself
    }).catch(function (x) { toast(x.message); });
    if (act === 'pw') return copy(tr.querySelector('.tk-pw').getAttribute('data-pw') || '', 'Password copied');
    if (act === 'test') { b.disabled = true; return api('POST', '/vault/' + id + '/test').then(function (r) { toast((r.ok ? '✔ ' : '✖ ') + v.name + ': ' + r.message + (r.ok ? ' (' + r.ms + ' ms)' : '')); }).catch(function (x) { toast(x.message); }).then(function () { b.disabled = false; }); }
    if (act === 'query') { selected = {}; selected['v:' + id] = true; drawServers(); bootstrap.Tab.getOrCreateInstance($('tk-tab-win')).show(); return $('tk-sql').focus(); }
    if (act === 'edit') return openModal(v);
    if (act === 'del') { if (!confirm('Remove "' + v.name + '" from the vault? Its saved password is deleted.')) return; api('DELETE', '/vault/' + id).then(function () { toast('Removed'); return Promise.all([loadVault(), loadServers()]); }).catch(function (x) { toast(x.message); }); }
  });

  function openModal(v) {
    modalEditId = v ? v.id : null; $('tk-modal-title').textContent = v ? 'Edit server' : 'Add server';
    $('m-sheet').value = v ? v.sheet : (sheet || ''); $('m-name').value = v ? v.name : ''; $('m-host').value = v ? v.host : ''; $('m-db').value = v ? (v.database || '') : '';
    $('m-user').value = v ? (v.userName || '') : ''; $('m-pass').value = ''; $('m-pass-hint').textContent = v && v.hasPassword ? '(blank keeps the saved one)' : '';
    $('m-env').value = v ? (v.environment || '') : ''; $('m-notes').value = v ? (v.notes || '') : ''; $('m-allow').checked = !!(v && v.allowChanges); $('m-trust').checked = v ? v.trustCert : true;
    $('m-sheet-list').innerHTML = sheetNames().map(function (n) { return '<option value="' + esc(n) + '">'; }).join(''); $('m-err').classList.add('d-none');
    toolkitModal = toolkitModal || bootstrap.Modal.getOrCreateInstance($('tk-modal')); toolkitModal.show();
  }
  $('tk-v-add').addEventListener('click', function () { openModal(null); });
  $('m-save').addEventListener('click', function () {
    api('POST', '/vault', { id: modalEditId, sheet: $('m-sheet').value, name: $('m-name').value, host: $('m-host').value, database: $('m-db').value, userName: $('m-user').value, password: $('m-pass').value, environment: $('m-env').value, notes: $('m-notes').value, allowChanges: $('m-allow').checked, trustCert: $('m-trust').checked })
      .then(function () { $('m-pass').value = ''; toolkitModal.hide(); sheet = $('m-sheet').value.trim(); toast('Saved'); return Promise.all([loadVault(), loadServers()]); })
      .catch(function (e) { $('m-err').textContent = e.message; $('m-err').classList.remove('d-none'); });
  });

  // ------------------------------------------------------------------ access (administrators)
  function loadGrants() {
    return api('GET', '/grants').then(function (r) {
      $('tk-g-user').innerHTML = r.users.map(function (u) { return '<option value="' + esc(u.userName) + '">' + esc(u.displayName || u.userName) + ' (' + esc(u.userName) + ' · ' + esc(u.role) + ')</option>'; }).join('') || '<option value="">No other users yet</option>';
      $('tk-g-table').querySelector('tbody').innerHTML = r.grants.map(function (g) {
        return '<tr data-u="' + esc(g.userName) + '" data-sheets="' + esc(g.sheets || '') + '" data-run="' + g.canRun + '" data-reveal="' + g.canReveal + '"><td>' + esc(g.userName) + '</td><td>' + esc(g.sheets || 'All sheets') + '</td><td>' + (g.canRun ? 'Yes' : 'No') + '</td><td>' + (g.canReveal ? 'Yes' : 'No') + '</td><td class="text-muted small">' + esc(g.grantedBy || '') + '</td><td class="text-end"><button class="btn btn-sm btn-outline-secondary no-busy" type="button" data-g="edit">Edit</button> <button class="btn btn-sm btn-outline-danger no-busy" type="button" data-g="del">Remove</button></td></tr>';
      }).join('') || '<tr><td colspan="6" class="text-muted p-3">Nobody except administrators has access yet.</td></tr>';
    }).catch(function (e) { toast(e.message); });
  }
  $('tk-g-save').addEventListener('click', function () {
    api('PUT', '/grants', { userName: $('tk-g-user').value, sheets: $('tk-g-sheets').value, canRun: $('tk-g-run').checked, canReveal: $('tk-g-reveal').checked }).then(function () { toast('Access saved'); return loadGrants(); }).catch(function (e) { toast(e.message); });
  });
  $('tk-g-table').addEventListener('click', function (e) {
    var b = e.target.closest('[data-g]'); if (!b) return; var tr = b.closest('tr'), u = tr.getAttribute('data-u');
    if (b.getAttribute('data-g') === 'edit') { $('tk-g-user').value = u; $('tk-g-sheets').value = tr.getAttribute('data-sheets'); $('tk-g-run').checked = tr.getAttribute('data-run') === 'true'; $('tk-g-reveal').checked = tr.getAttribute('data-reveal') === 'true'; return; }
    if (!confirm('Remove all Query Toolkit access for ' + u + '?')) return;
    api('DELETE', '/grants/' + encodeURIComponent(u)).then(function () { toast('Access removed'); return loadGrants(); }).catch(function (x) { toast(x.message); });
  });
})();
