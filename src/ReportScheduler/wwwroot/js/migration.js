/* Data Migration page: records by business key, schema and procedures, row counts with clean-up scripts, module diagrams, module editor.
 * Everything comes from /api/migration (administrators only). Every value is escaped before it goes into the page; scripts are shown, never run. */
(function () {
  'use strict';
  var root = document.getElementById('mg-root');
  if (!root) return;
  var HDR = { 'X-VishAi-Request': '1', 'Content-Type': 'application/json' };
  var $ = function (id) { return document.getElementById(id); };
  var servers = [], dbCache = {}, mods = { saved: [], presets: [] }, current = null, lastCompare = null, schemaRows = [], diaModel = null, modal = {};

  function esc(s) { return String(s === null || s === undefined ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function n(x) { return Number(x || 0).toLocaleString(); }
  function api(method, path, body) {
    return fetch('/api/migration' + path, { method: method, credentials: 'same-origin', headers: HDR, body: body ? JSON.stringify(body) : undefined }).then(function (r) {
      if (r.redirected && /\/Login/i.test(r.url)) { location.href = '/Login'; throw new Error('Signed out'); }
      return r.json().catch(function () { return {}; }).then(function (j) { if (!r.ok) throw new Error(j.error || ('Request failed (' + r.status + ')')); return j; });
    });
  }
  function toast(msg) { if (window.VA_toast) return window.VA_toast(msg); var t = document.createElement('div'); t.className = 'alert alert-dark position-fixed bottom-0 end-0 m-3 py-2 px-3 small'; t.style.zIndex = 2000; t.textContent = msg; document.body.appendChild(t); setTimeout(function () { t.remove(); }, 2200); }
  function err(box, e) { box.innerHTML = '<div class="alert alert-danger small">' + esc(e.message || e) + '</div>'; }
  function busy(btn, on) { btn.disabled = on; }
  function modalOf(id) { return modal[id] || (modal[id] = new bootstrap.Modal($(id))); }

  // ------------------------------------------------------------------ the two sides
  function ep(side) { return { ref: $('mg-' + side + '-srv').value, database: $('mg-' + side + '-db').value }; }
  function bothChosen(box) {
    var s = ep('s'), d = ep('d');
    if (!s.ref || !s.database || !d.ref || !d.database) { err(box, 'Choose the source and the destination server and database first.'); return null; }
    return { source: s, destination: d };
  }
  function fillServers() {
    ['s', 'd'].forEach(function (side) {
      var groups = {}; servers.forEach(function (x) { (groups[x.group] = groups[x.group] || []).push(x); });
      var html = '<option value="">Choose a server…</option>';
      Object.keys(groups).forEach(function (g) { html += '<optgroup label="' + esc(g) + '">' + groups[g].map(function (x) { return '<option value="' + esc(x.ref) + '">' + esc(x.name) + '</option>'; }).join('') + '</optgroup>'; });
      $('mg-' + side + '-srv').innerHTML = html;
    });
  }
  function loadDbs(side) {
    var ref = $('mg-' + side + '-srv').value, sel = $('mg-' + side + '-db');
    if (!ref) { sel.innerHTML = '<option value="">Database…</option>'; return; }
    sel.innerHTML = '<option value="">Loading…</option>';
    (dbCache[ref] ? Promise.resolve(dbCache[ref]) : api('GET', '/databases?ref=' + encodeURIComponent(ref)).then(function (l) { dbCache[ref] = l; return l; }))
      .then(function (l) { sel.innerHTML = '<option value="">Database…</option>' + l.map(function (d) { return '<option>' + esc(d) + '</option>'; }).join(''); })
      .catch(function (e) { sel.innerHTML = '<option value="">' + esc(e.message) + '</option>'; });
  }
  ['s', 'd'].forEach(function (side) { $('mg-' + side + '-srv').addEventListener('change', function () { loadDbs(side); }); });

  // ------------------------------------------------------------------ script viewer
  var lastScriptName = 'script.sql';
  function showScript(title, text, name) {
    $('mg-script-title').textContent = title; $('mg-script-text').value = text; lastScriptName = name || 'script.sql'; modalOf('mg-script-modal').show();
  }
  $('mg-script-copy').addEventListener('click', function () { var t = $('mg-script-text'); t.select(); if (navigator.clipboard) navigator.clipboard.writeText(t.value).then(function () { toast('Copied'); }); else { document.execCommand('copy'); toast('Copied'); } });
  $('mg-script-dl').addEventListener('click', function () { download(lastScriptName, $('mg-script-text').value, 'text/plain'); });
  function download(name, text, type) {
    var a = document.createElement('a'); a.href = URL.createObjectURL(new Blob([text], { type: type + ';charset=utf-8' })); a.download = name; document.body.appendChild(a); a.click(); setTimeout(function () { URL.revokeObjectURL(a.href); a.remove(); }, 500);
  }

  // ------------------------------------------------------------------ modules
  function allModules() {
    var l = []; mods.presets.forEach(function (m, i) { l.push({ key: 'p' + i, label: m.name, group: 'Znode starting points', def: m }); });
    mods.saved.forEach(function (m) { l.push({ key: 's' + m.id, label: m.module.name, group: 'Saved modules', def: m.module, id: m.id }); });
    return l;
  }
  function fillModules(select) {
    var all = allModules(), groups = {}, html = '';
    all.forEach(function (m) { (groups[m.group] = groups[m.group] || []).push(m); });
    Object.keys(groups).forEach(function (g) { html += '<optgroup label="' + esc(g) + '">' + groups[g].map(function (m) { return '<option value="' + m.key + '">' + esc(m.label) + '</option>'; }).join('') + '</optgroup>'; });
    if (current && current.key === 'edited') html = '<option value="edited">' + esc(current.def.name) + ' (edited, not saved)</option>' + html;
    $('mg-mod').innerHTML = html;
    if (current) $('mg-mod').value = current.key;
    pickModule();
  }
  function pickModule() {
    var key = $('mg-mod').value; var m = (current && current.key === key) ? current : allModules().filter(function (x) { return x.key === key; })[0];
    current = m || null;
    $('mg-mod-desc').textContent = m ? ((m.def.description || '') + ' ' + m.def.entities.length + ' table(s).') : '';
  }
  $('mg-mod').addEventListener('change', pickModule);
  function loadModules() { return api('GET', '/modules').then(function (m) { mods = m; fillModules(); drawModuleList(); }); }
  function drawModuleList() {
    var html = '', all = allModules();
    if (!all.length) html = '<div class="text-muted small">No modules.</div>';
    html += '<div class="table-responsive"><table class="table table-sm align-middle"><thead><tr><th>Module</th><th>Tables</th><th>Kind</th><th></th></tr></thead><tbody>';
    all.forEach(function (m) {
      html += '<tr><td><b>' + esc(m.label) + '</b><div class="text-muted small">' + esc(m.def.description || '') + '</div></td><td>' + m.def.entities.map(function (e) { return esc(e.table); }).join(', ') + '</td><td>' + (m.id ? 'Saved' : 'Starting point') + '</td>' +
        '<td class="text-end text-nowrap"><button class="btn btn-sm btn-outline-primary no-busy" data-mod-edit="' + m.key + '" type="button">Edit</button> ' + (m.id ? '<button class="btn btn-sm btn-outline-danger no-busy" data-mod-del="' + m.id + '" type="button">Delete</button>' : '') + '</td></tr>';
    });
    html += '</tbody></table></div><button class="btn btn-sm btn-outline-secondary no-busy" id="mg-mod-new" type="button">+ New module</button>';
    $('mg-mod-list').innerHTML = html;
  }
  $('mg-mod-list').addEventListener('click', function (e) {
    var b = e.target.closest('button'); if (!b) return;
    if (b.id === 'mg-mod-new') return openEditor({ name: '', description: '', entities: [{ name: '', table: '', key: [] }] }, null);
    if (b.dataset.modEdit) { var m = allModules().filter(function (x) { return x.key === b.dataset.modEdit; })[0]; openEditor(JSON.parse(JSON.stringify(m.def)), m.id || null); }
    if (b.dataset.modDel && confirm('Delete this module? The tables and data are not touched.')) api('DELETE', '/modules/' + b.dataset.modDel).then(function () { current = null; return loadModules(); }).catch(function (x) { toast(x.message); });
  });
  $('mg-edit-mod').addEventListener('click', function () { if (!current) return; openEditor(JSON.parse(JSON.stringify(current.def)), current.id || null); });

  var editId = null;
  function csv(a) { return (a || []).join(', '); }
  function splitCsv(s) { return String(s || '').split(',').map(function (x) { return x.trim(); }).filter(Boolean); }
  function editorRow(e) {
    var p = e.parent || {};
    return '<tr><td><input class="form-control form-control-sm" data-f="name" value="' + esc(e.name) + '" aria-label="Name"></td>' +
      '<td><input class="form-control form-control-sm" data-f="table" list="mg-tables" value="' + esc(e.table) + '" aria-label="Table"></td>' +
      '<td><input class="form-control form-control-sm" data-f="key" value="' + esc(csv(e.key)) + '" aria-label="Business key"></td>' +
      '<td><input class="form-control form-control-sm" data-f="ptable" list="mg-tables" value="' + esc(p.table || '') + '" aria-label="Parent table"></td>' +
      '<td><input class="form-control form-control-sm" data-f="pcol" value="' + esc(p.column || '') + '" aria-label="Column pointing at the parent"></td>' +
      '<td><input class="form-control form-control-sm" data-f="pkey" value="' + esc(csv(p.key)) + '" aria-label="Parent business key"></td>' +
      '<td><input class="form-control form-control-sm" data-f="ignore" value="' + esc(csv(e.ignore)) + '" aria-label="Ignored columns"></td>' +
      '<td><button class="btn btn-sm btn-outline-danger no-busy" data-rm type="button" aria-label="Remove this table">✕</button></td></tr>';
  }
  function openEditor(def, id) {
    editId = id; $('mg-edit-title').textContent = def.name ? 'Module: ' + def.name : 'New module'; $('mg-e-name').value = def.name || ''; $('mg-e-desc').value = def.description || '';
    $('mg-e-err').classList.add('d-none');
    $('mg-e-table').querySelector('tbody').innerHTML = (def.entities || []).map(editorRow).join('');
    modalOf('mg-edit-modal').show();
    var s = ep('s'); if (s.ref && s.database) api('POST', '/tables', s).then(function (t) { $('mg-tables').innerHTML = t.map(function (x) { return '<option value="' + esc(x.name.replace(/^dbo\./, '')) + '">'; }).join(''); }).catch(function () { });
  }
  $('mg-e-add').addEventListener('click', function () { $('mg-e-table').querySelector('tbody').insertAdjacentHTML('beforeend', editorRow({ name: '', table: '', key: [] })); });
  $('mg-e-table').addEventListener('click', function (e) { var b = e.target.closest('[data-rm]'); if (b) b.closest('tr').remove(); });
  function readEditor() {
    var ents = [];
    $('mg-e-table').querySelectorAll('tbody tr').forEach(function (tr) {
      var g = function (f) { return tr.querySelector('[data-f="' + f + '"]').value.trim(); };
      if (!g('table')) return;
      var e = { name: g('name') || g('table'), table: g('table'), key: splitCsv(g('key')), ignore: splitCsv(g('ignore')) };
      if (g('ptable') || g('pcol') || g('pkey')) e.parent = { table: g('ptable'), column: g('pcol'), key: splitCsv(g('pkey')) };
      ents.push(e);
    });
    return { name: $('mg-e-name').value.trim(), description: $('mg-e-desc').value.trim(), entities: ents };
  }
  $('mg-e-save').addEventListener('click', function () {
    var def = readEditor();
    api('PUT', '/modules', { id: editId, module: def }).then(function (r) { modalOf('mg-edit-modal').hide(); toast('Module saved'); return loadModules().then(function () { current = allModules().filter(function (x) { return x.id === r.id; })[0]; $('mg-mod').value = current.key; pickModule(); }); })
      .catch(function (e) { var b = $('mg-e-err'); b.textContent = e.message; b.classList.remove('d-none'); });
  });
  $('mg-e-use').addEventListener('click', function () {
    var def = readEditor(); if (!def.name) def.name = 'Edited module'; if (!def.entities.length) { var b = $('mg-e-err'); b.textContent = 'Add at least one table.'; b.classList.remove('d-none'); return; }
    current = { key: 'edited', def: def }; fillModules(); modalOf('mg-edit-modal').hide();
  });

  // ------------------------------------------------------------------ records
  $('mg-run').addEventListener('click', function () {
    var out = $('mg-rec-out'), sides = bothChosen(out); if (!sides) return; if (!current) { err(out, 'Choose a module.'); return; }
    busy(this, true); var btn = this; out.innerHTML = '<div class="text-muted small">Comparing… large tables take a while; the progress card shows where it is.</div>';
    api('POST', '/compare', { source: sides.source, destination: sides.destination, module: current.def })
      .then(function (r) { lastCompare = { res: r, def: current.def, sides: sides }; drawRecords(r, out); })
      .catch(function (e) { err(out, e); }).then(function () { busy(btn, false); });
  });
  function keyText(k) { return k.map(function (x) { return x === '~null~' ? '(empty)' : x; }).join(' · '); }
  function sampleTable(rows, title, cls) {
    if (!rows.length) return '';
    return '<details class="mb-2"><summary class="small"><span class="mg-stat ' + cls + '">' + esc(title) + '</span> show ' + Math.min(rows.length, 200) + '</summary><div class="mg-tbl"><table class="table table-sm small mb-0"><tbody>' +
      rows.map(function (k) { return '<tr><td>' + esc(keyText(k)) + '</td></tr>'; }).join('') + '</tbody></table></div></details>';
  }
  function drawRecords(r, out) {
    var t = { nw: 0, df: 0, gone: 0, same: 0 };
    r.results.forEach(function (e) { t.nw += e.onlyInSource; t.df += e.changed; t.gone += e.onlyInDestination; t.same += e.same; });
    var html = '<div class="card p-3 mb-3"><div class="fw-semibold mb-1">' + esc(r.module) + '</div><div>' +
      '<span class="mg-stat mg-new">' + n(t.nw) + ' new in the source (to migrate)</span><span class="mg-stat mg-diff">' + n(t.df) + ' different</span><span class="mg-stat mg-gone">' + n(t.gone) + ' only in the destination</span><span class="mg-stat mg-same">' + n(t.same) + ' identical</span></div>' +
      '<div><button class="btn btn-sm btn-outline-secondary no-busy" id="mg-rec-csv" type="button">Download summary (CSV)</button></div></div>';
    r.results.forEach(function (e, i) {
      var cls = e.status !== 'ok' ? 'is-bad' : e.onlyInSource ? 'has-new' : e.changed ? 'has-diff' : '';
      html += '<div class="card p-3 mb-2 mg-ent ' + cls + '"><div class="d-flex flex-wrap gap-2 align-items-baseline"><b>' + esc(e.name) + '</b><span class="text-muted small">' + esc(e.table) + '</span>' +
        (e.keyColumns.length ? '<span class="text-muted small">matched by ' + esc(e.keyColumns.join(' + ')) + (e.contentKeyed ? ' and the row content' : '') + '</span>' : '') + '</div>';
      if (e.status !== 'ok') { html += '<div class="small ' + (e.status === 'failed' ? 'text-danger' : 'text-muted') + ' mt-1">' + (e.status === 'skipped' ? 'Skipped: ' : '') + esc(e.message) + '</div></div>'; return; }
      html += '<div class="mt-1"><span class="mg-stat mg-new">' + n(e.onlyInSource) + ' new in source</span><span class="mg-stat mg-diff">' + n(e.changed) + ' different</span><span class="mg-stat mg-gone">' + n(e.onlyInDestination) + ' only in destination</span><span class="mg-stat mg-same">' + n(e.same) + ' identical</span>' +
        '<span class="text-muted small ms-2">source ' + n(e.sourceRows) + ' rows · destination ' + n(e.destinationRows) + ' rows</span></div>';
      if (e.duplicateKeysSource || e.duplicateKeysDestination) html += '<div class="small text-warning-emphasis">The business key is repeated (' + n(e.duplicateKeysSource) + ' in the source, ' + n(e.duplicateKeysDestination) + ' in the destination): those rows cannot be matched one to one. Choose a key that is unique.</div>';
      html += sampleTable(e.newInSource, 'new in source', 'mg-new') + sampleTable(e.newInDestination, 'only in destination', 'mg-gone');
      if (e.changedRecords.length) {
        html += '<details class="mb-2"><summary class="small"><span class="mg-stat mg-diff">different</span> show ' + e.changedRecords.length + ' with the columns that changed</summary><div class="mg-tbl"><table class="table table-sm small mb-0"><thead><tr><th>Record</th><th>Column</th><th>Source</th><th>Destination</th></tr></thead><tbody>' +
          e.changedRecords.map(function (c) { return c.columns.map(function (col, j) { return '<tr>' + (j === 0 ? '<td rowspan="' + c.columns.length + '">' + esc(keyText(c.key)) + '</td>' : '') + '<td>' + esc(col.column) + '</td><td>' + esc(col.source === null ? '(empty)' : col.source) + '</td><td>' + esc(col.destination === null ? '(empty)' : col.destination) + '</td></tr>'; }).join(''); }).join('') + '</tbody></table></div></details>';
      }
      html += '<div class="d-flex gap-2 flex-wrap">' + (e.onlyInSource ? '<button class="btn btn-sm btn-outline-success no-busy" data-script="insert" data-i="' + i + '" type="button">Script the ' + n(e.onlyInSource) + ' new record(s)</button>' : '') +
        (e.changed && !e.contentKeyed ? '<button class="btn btn-sm btn-outline-warning no-busy" data-script="update" data-i="' + i + '" type="button">Script the ' + n(e.changed) + ' change(s)</button>' : '') + '</div>';
      html += '<details class="mt-2"><summary class="small text-muted">Columns compared (' + e.compared.length + ') and left out (' + e.ignored.length + ')</summary><div class="small mt-1"><b>Compared:</b> ' + esc(e.compared.join(', ') || 'none: only the existence of the record is checked') + '<br><b>Left out:</b> ' + esc(e.ignored.join('; ') || 'none') + '</div></details></div>';
    });
    out.innerHTML = html;
  }
  $('mg-rec-out').addEventListener('click', function (ev) {
    var b = ev.target.closest('button'); if (!b || !lastCompare) return;
    if (b.id === 'mg-rec-csv') {
      var rows = [['Table', 'Name', 'Status', 'New in source', 'Different', 'Only in destination', 'Identical', 'Source rows', 'Destination rows', 'Message']];
      lastCompare.res.results.forEach(function (e) { rows.push([e.table, e.name, e.status, e.onlyInSource, e.changed, e.onlyInDestination, e.same, e.sourceRows, e.destinationRows, e.message || '']); });
      return download('migration-summary.csv', rows.map(function (r) { return r.map(function (v) { return '"' + String(v).replace(/"/g, '""') + '"'; }).join(','); }).join('\r\n'), 'text/csv');
    }
    if (!b.dataset.script) return;
    var e = lastCompare.res.results[Number(b.dataset.i)], def = lastCompare.def.entities.filter(function (x) { return x.name === e.name; })[0] || lastCompare.def.entities[Number(b.dataset.i)];
    busy(b, true);
    api('POST', '/script', { source: lastCompare.sides.source, destination: lastCompare.sides.destination, entity: def, kind: b.dataset.script })
      .then(function (r) { showScript((b.dataset.script === 'insert' ? 'Insert script · ' : 'Update script · ') + e.name + (r.capped ? ' (first ' + r.rows + ' rows)' : ''), r.script, e.table.replace(/[^\w]+/g, '_') + '_' + b.dataset.script + '.sql'); })
      .catch(function (x) { toast(x.message); }).then(function () { busy(b, false); });
  });

  // ------------------------------------------------------------------ schema
  $('mg-schema-run').addEventListener('click', function () {
    var out = $('mg-schema-out'), sides = bothChosen(out); if (!sides) return; var btn = this; busy(btn, true);
    out.innerHTML = '<div class="text-muted small">Reading both databases…</div>';
    api('POST', '/schema', { source: sides.source, destination: sides.destination, routines: $('mg-routines').checked })
      .then(function (r) { schemaRows = r.differences; drawSchema(r, out); }).catch(function (e) { err(out, e); }).then(function () { busy(btn, false); });
  });
  var filterTimer = null; $('mg-schema-filter').addEventListener('input', function () { clearTimeout(filterTimer); filterTimer = setTimeout(drawSchemaRows, 150); });
  var schemaSummary = null;
  function drawSchema(r, out) {
    schemaSummary = r;
    var chips = r.summary.map(function (s) { return '<span class="mg-stat ' + (/Missing/.test(s.kind) ? 'mg-new' : /Only/.test(s.kind) ? 'mg-gone' : 'mg-diff') + '">' + esc(s.area) + ' · ' + esc(s.kind.toLowerCase()) + ': ' + n(s.count) + '</span>'; }).join('');
    out.innerHTML = '<div class="card p-3 mb-3"><div class="small text-muted mb-1">Source: ' + n(r.sourceTables) + ' tables, ' + n(r.sourceRoutines) + ' procedures/views/functions/triggers · Destination: ' + n(r.destinationTables) + ' tables, ' + n(r.destinationRoutines) + '</div>' +
      (r.differences.length ? chips : '<span class="mg-stat mg-same">The structures match.</span>') + '</div><div id="mg-schema-rows"></div>';
    drawSchemaRows();
  }
  function drawSchemaRows() {
    var box = $('mg-schema-rows'); if (!box) return; var f = $('mg-schema-filter').value.toLowerCase();
    var rows = schemaRows.filter(function (d) { return !f || (d.area + ' ' + d.object + ' ' + d.kind + ' ' + d.detail).toLowerCase().indexOf(f) >= 0; });
    var html = '<div class="mg-tbl" style="max-height:560px"><table class="table table-sm small"><thead><tr><th>Area</th><th>Object</th><th>Difference</th><th>Detail</th><th></th></tr></thead><tbody>';
    rows.slice(0, 1500).forEach(function (d, i) {
      var code = d.source !== null && d.source !== undefined && d.area !== 'Column' && d.area !== 'Primary key' || (d.destination && d.area !== 'Column' && d.area !== 'Primary key');
      html += '<tr><td>' + esc(d.area) + '</td><td>' + esc(d.object) + '</td><td>' + esc(d.kind) + '</td><td>' + esc(d.detail) + '</td><td>' + (code ? '<button class="btn btn-sm btn-outline-secondary no-busy" data-code="' + schemaRows.indexOf(d) + '" type="button">Code</button>' : '') + '</td></tr>';
    });
    html += '</tbody></table></div>' + (rows.length > 1500 ? '<div class="small text-muted">Showing the first 1,500 of ' + n(rows.length) + '. Use the filter.</div>' : '');
    box.innerHTML = html;
  }
  $('mg-schema-out').addEventListener('click', function (e) {
    var b = e.target.closest('[data-code]'); if (!b) return; var d = schemaRows[Number(b.dataset.code)], tr = b.closest('tr');
    var next = tr.nextElementSibling; if (next && next.classList.contains('mg-code-row')) { next.remove(); return; }
    var row = document.createElement('tr'); row.className = 'mg-code-row'; row.innerHTML = '<td colspan="5"><div class="row g-2"><div class="col-md-6"><div class="small fw-semibold">Source</div><pre class="mg-code">' + esc(d.source || '(not there)') + '</pre></div><div class="col-md-6"><div class="small fw-semibold">Destination</div><pre class="mg-code">' + esc(d.destination || '(not there)') + '</pre></div></div></td>';
    tr.after(row);
  });

  // ------------------------------------------------------------------ row counts and clean-up
  $('mg-counts-run').addEventListener('click', function () {
    var out = $('mg-counts-out'), sides = bothChosen(out); if (!sides) return; var btn = this; busy(btn, true);
    out.innerHTML = '<div class="text-muted small">Counting…</div>';
    api('POST', '/rowcounts', { source: sides.source, destination: sides.destination, onlyDifferent: $('mg-only-diff').checked, exact: $('mg-exact').checked })
      .then(function (r) { drawCounts(r, out); }).catch(function (e) { err(out, e); }).then(function () { busy(btn, false); });
  });
  function drawCounts(r, out) {
    var html = '<div class="card p-3 mb-2"><div class="small text-muted">' + (r.exact ? 'Exact counts.' : 'Counts from the server\'s own statistics (fast, close to exact).') + ' ' + n(r.rows.length) + ' table(s) listed. ' + (r.suspects ? '<b>' + r.suspects + '</b> look like temporary, backup or dated copies. Tick the ones to clean up in the <b>destination</b>.' : 'No table looks like a leftover.') + '</div></div>' +
      '<div class="mg-tbl" style="max-height:560px"><table class="table table-sm small"><thead><tr><th></th><th>Table</th><th class="text-end">Source</th><th class="text-end">Destination</th><th>Result</th><th>Looks like a leftover?</th></tr></thead><tbody>';
    r.rows.forEach(function (x) {
      var inDest = x.destination !== null && x.destination !== undefined;
      html += '<tr class="' + (x.suspect ? 'table-warning' : '') + '"><td>' + (inDest ? '<input type="checkbox" data-clean="' + esc(x.table) + '"' + (x.suspect ? ' checked' : '') + ' aria-label="Select ' + esc(x.table) + '">' : '') + '</td><td>' + esc(x.table) + '</td><td class="text-end">' + (x.source === null || x.source === undefined ? '–' : n(x.source)) + '</td><td class="text-end">' + (inDest ? n(x.destination) : '–') + '</td><td>' + esc(x.status) + '</td><td>' + esc(x.suspect || '') + '</td></tr>';
    });
    html += '</tbody></table></div><div class="card p-3 mt-2 d-flex flex-row flex-wrap gap-3 align-items-center"><label class="small"><input type="radio" name="mg-clean-mode" value="drop" checked> DROP the tables</label><label class="small"><input type="radio" name="mg-clean-mode" value="delete"> only DELETE their rows</label><button class="btn btn-sm btn-outline-danger" id="mg-clean-go" type="button">Create the clean-up script</button><span class="small text-muted">The script is only shown. A table that other tables point to is left out.</span></div>';
    out.innerHTML = html;
  }
  $('mg-counts-out').addEventListener('click', function (e) {
    if (e.target.id !== 'mg-clean-go') return;
    var tables = Array.prototype.map.call($('mg-counts-out').querySelectorAll('[data-clean]:checked'), function (c) { return c.dataset.clean; });
    if (!tables.length) { toast('Tick at least one table.'); return; }
    var mode = ($('mg-counts-out').querySelector('input[name="mg-clean-mode"]:checked') || {}).value || 'drop';
    api('POST', '/cleanup-script', { destination: ep('d'), tables: tables, mode: mode }).then(function (r) {
      showScript('Clean-up script · ' + tables.length + ' table(s)' + (r.skipped.length ? ' · ' + r.skipped.length + ' left out' : ''), r.script + (r.skipped.length ? '\n-- Left out:\n' + r.skipped.map(function (s) { return '--   ' + s; }).join('\n') + '\n' : ''), 'cleanup.sql');
    }).catch(function (x) { toast(x.message); });
  });

  // ------------------------------------------------------------------ diagram
  var TW = 200, RH = 15, HH = 22, GAPX = 90, GAPY = 24, MAXC = 12;
  $('mg-dia-run').addEventListener('click', function () {
    var out = $('mg-dia-out'), side = $('mg-dia-side').value, e = ep(side); var btn = this;
    if (!e.ref || !e.database) { err(out, 'Choose that side\'s server and database first.'); return; }
    busy(btn, true); out.innerHTML = '<div class="text-muted small">Reading the structure…</div>';
    api('POST', '/diagram', { endpoint: e, modules: mods.saved.map(function (m) { return m.module; }) })
      .then(function (m) { diaModel = m; drawDiagram(m, out); }).catch(function (x) { err(out, x); }).then(function () { busy(btn, false); });
  });
  function layout(g) {
    var names = g.tables.map(function (t) { return t.name; }), depth = {}, edges = g.relations.filter(function (r) { return r.from !== r.to; });
    names.forEach(function (x) { depth[x] = 0; });
    for (var it = 0; it < names.length; it++) { var changed = false; edges.forEach(function (r) { if (depth[r.from] < depth[r.to] + 1 && depth[r.to] + 1 < names.length) { depth[r.from] = depth[r.to] + 1; changed = true; } }); if (!changed) break; }
    var layers = {}; g.tables.forEach(function (t) { (layers[depth[t.name]] = layers[depth[t.name]] || []).push(t); });
    var pos = {}, maxY = 0, cols = Object.keys(layers).map(Number).sort(function (a, b) { return a - b; });
    cols.forEach(function (c, ci) {
      var y = 10; layers[c].forEach(function (t) {
        var shown = Math.min(t.columns.length, MAXC), h = HH + (shown + (t.columns.length > MAXC ? 1 : 0)) * RH + 6;
        pos[t.name] = { x: 10 + ci * (TW + GAPX), y: y, h: h, t: t }; y += h + GAPY;
      }); maxY = Math.max(maxY, y);
    });
    return { pos: pos, w: 20 + cols.length * (TW + GAPX) - GAPX, h: maxY + 10 };
  }
  function ordered(t) { var c = t.columns.slice(); c.sort(function (a, b) { return (b.pk ? 2 : b.fk ? 1 : 0) - (a.pk ? 2 : a.fk ? 1 : 0); }); return c.slice(0, MAXC); }
  function groupSvg(g) {
    var L = layout(g), s = '<svg xmlns="http://www.w3.org/2000/svg" width="' + L.w + '" height="' + L.h + '" viewBox="0 0 ' + L.w + ' ' + L.h + '" role="img" aria-label="Diagram of the ' + esc(g.name) + ' module">';
    g.relations.forEach(function (r) {
      var a = L.pos[r.from], b = L.pos[r.to]; if (!a || !b) return;
      var fi = ordered(a.t).findIndex(function (c) { return r.columns.split(', ').indexOf(c.name) >= 0; }); var ay = a.y + HH + (fi < 0 ? 0 : fi) * RH + RH / 2, by = b.y + HH / 2;
      if (a === b) { s += '<path class="mg-rel" d="M' + (a.x + TW) + ' ' + ay + ' h18 v-20 h-18"/>'; return; }
      var ax = a.x, bx = b.x + TW; if (a.x <= b.x) { ax = a.x + TW; bx = b.x; }
      var mid = (ax + bx) / 2; s += '<path class="mg-rel" d="M' + ax + ' ' + ay + ' C' + mid + ' ' + ay + ' ' + mid + ' ' + by + ' ' + bx + ' ' + by + '"><title>' + esc(r.from + '.' + r.columns + ' → ' + r.to) + '</title></path>';
    });
    Object.keys(L.pos).forEach(function (k) {
      var p = L.pos[k], t = p.t, cols = ordered(t), title = t.name.replace(/^dbo\./, '');
      s += '<g class="mg-dia-t"><rect class="box" x="' + p.x + '" y="' + p.y + '" width="' + TW + '" height="' + p.h + '" rx="4"/><rect class="head" x="' + p.x + '" y="' + p.y + '" width="' + TW + '" height="' + HH + '" rx="4"/><text class="th" x="' + (p.x + 8) + '" y="' + (p.y + 15) + '">' + esc(title.length > 30 ? title.slice(0, 29) + '…' : title) + '</text><title>' + esc(t.name + ' · ' + n(t.rows) + ' rows') + '</title>';
      cols.forEach(function (c, i) {
        var y = p.y + HH + i * RH + 11, cls = c.pk ? 'pk' : c.fk ? 'fk' : '', nm = c.name.length > 22 ? c.name.slice(0, 21) + '…' : c.name;
        s += '<text class="' + cls + '" x="' + (p.x + 8) + '" y="' + y + '">' + (c.pk ? '🔑 ' : c.fk ? '🔗 ' : '') + esc(nm) + '</text><text class="dim" x="' + (p.x + TW - 6) + '" y="' + y + '" text-anchor="end">' + esc(c.type.length > 14 ? c.type.slice(0, 13) + '…' : c.type) + '</text>';
      });
      if (t.columns.length > MAXC) s += '<text class="dim" x="' + (p.x + 8) + '" y="' + (p.y + HH + MAXC * RH + 11) + '">+ ' + (t.columns.length - MAXC) + ' more columns</text>';
      s += '</g>';
    });
    return s + '</svg>';
  }
  function mapSvg(m) {
    var gs = m.groups, W = 760, H = Math.max(360, 120 + gs.length * 14), cx = W / 2, cy = H / 2, R = Math.min(W, H) / 2 - 70, pos = {};
    gs.forEach(function (g, i) { var a = (2 * Math.PI * i) / gs.length - Math.PI / 2; pos[g.name] = { x: cx + R * Math.cos(a), y: cy + R * Math.sin(a) }; });
    var max = Math.max.apply(null, [1].concat(m.groupLinks.map(function (l) { return l.count; })));
    var s = '<svg xmlns="http://www.w3.org/2000/svg" width="' + W + '" height="' + H + '" viewBox="0 0 ' + W + ' ' + H + '" role="img" aria-label="Map of the modules and how they depend on each other">';
    m.groupLinks.forEach(function (l) { var a = pos[l.from], b = pos[l.to]; if (!a || !b) return; s += '<line class="mg-rel" x1="' + a.x + '" y1="' + a.y + '" x2="' + b.x + '" y2="' + b.y + '" style="stroke-width:' + (1 + 4 * l.count / max) + 'px" opacity=".6"><title>' + esc(l.from + ' depends on ' + l.to + ' (' + l.count + ' links)') + '</title></line>'; });
    gs.forEach(function (g) { var p = pos[g.name], w = Math.max(70, g.name.length * 7 + 20); s += '<g class="mg-map-node"><rect x="' + (p.x - w / 2) + '" y="' + (p.y - 17) + '" width="' + w + '" height="34" rx="8" style="fill:var(--bs-body-bg,#fff)"/><rect x="' + (p.x - w / 2) + '" y="' + (p.y - 17) + '" width="' + w + '" height="34" rx="8"/><text x="' + p.x + '" y="' + (p.y - 2) + '" text-anchor="middle" font-weight="600">' + esc(g.name) + '</text><text x="' + p.x + '" y="' + (p.y + 11) + '" text-anchor="middle" class="dim">' + g.tables.length + ' tables</text></g>'; });
    return s + '</svg>';
  }
  function drawDiagram(m, out) {
    var html = '<div class="card p-3 mb-3"><div class="fw-semibold">' + n(m.tableCount) + ' tables in ' + m.groups.length + ' modules</div><div class="small text-muted">A line on the map means tables of one module point at tables of the other (thicker = more links). Open a module below for its tables and relationships.</div>' +
      '<div class="mg-dia mt-2 text-center">' + mapSvg(m) + '</div></div>';
    m.groups.forEach(function (g, i) {
      html += '<details class="card p-3 mb-2" ' + (i === 0 ? 'open' : '') + '><summary class="fw-semibold">' + esc(g.name) + ' <span class="text-muted small">· ' + g.tables.length + ' tables</span></summary><div class="small text-muted my-2">' + esc(g.description) + '</div>' +
        '<div class="mb-2 d-flex gap-2"><button class="btn btn-sm btn-outline-secondary no-busy" data-svg="' + i + '" type="button">Download SVG</button><button class="btn btn-sm btn-outline-secondary no-busy" data-print="' + i + '" type="button">Print</button><span class="small text-muted align-self-center">🔑 key · 🔗 points at another table · hover a line for its columns</span></div>' +
        '<div class="mg-dia" id="mg-dia-' + i + '">' + (g.tables.length > 60 ? '<div class="p-3 small text-muted">This module has ' + g.tables.length + ' tables. <button class="btn btn-sm btn-outline-primary no-busy" data-draw="' + i + '" type="button">Draw them anyway</button></div>' : groupSvg(g)) + '</div></details>';
    });
    out.innerHTML = html;
  }
  $('mg-dia-out').addEventListener('click', function (e) {
    var b = e.target.closest('button'); if (!b || !diaModel) return;
    if (b.dataset.draw) { $('mg-dia-' + b.dataset.draw).innerHTML = groupSvg(diaModel.groups[Number(b.dataset.draw)]); return; }
    if (b.dataset.svg) { var svg = $('mg-dia-' + b.dataset.svg).innerHTML; if (svg.indexOf('<svg') < 0) svg = groupSvg(diaModel.groups[Number(b.dataset.svg)]); download(diaModel.groups[Number(b.dataset.svg)].name + '-diagram.svg', svg.replace(/<title>[\s\S]*?<\/title>/g, ''), 'image/svg+xml'); }
    if (b.dataset.print) { var d = b.closest('details'); document.querySelectorAll('#mg-dia-out details').forEach(function (x) { if (x !== d) x.removeAttribute('open'); }); window.print(); }
  });

  // ------------------------------------------------------------------ start
  api('GET', '/servers').then(function (s) { servers = s; fillServers(); return loadModules(); })
    .catch(function (e) { $('mg-pick-note').textContent = e.message; $('mg-pick-note').classList.add('text-danger'); });
})();
