/* Security investigation: one click, one report. Runs /api/monitor/changes/investigate and renders findings (with the flagged scripts),
 * a timeline of who did what from where, and a standalone HTML report the DBA can download. Every value is escaped before it is shown. */
(function () {
  'use strict';
  var root = document.getElementById('iv-root');
  if (!root) return;
  var HDR = { 'X-VishAi-Request': '1', 'Content-Type': 'application/json' };
  var $ = function (id) { return document.getElementById(id); };
  var report = null, serverNow = null, tlFilter = 'Medium', tlText = '';
  var SEV = ['Critical', 'High', 'Medium', 'Low', 'Info'], COLORS = { Critical: '#b91c1c', High: '#ea580c', Medium: '#ca8a04', Low: '#2563eb', Info: '#64748b' };

  function esc(s) { return String(s === null || s === undefined ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function get(path) { return fetch('/api/monitor' + path, { credentials: 'same-origin', headers: { 'X-VishAi-Request': '1' } }).then(j); }
  function post(path, body, extra) { return fetch('/api/monitor' + path, Object.assign({ method: 'POST', credentials: 'same-origin', headers: HDR, body: JSON.stringify(body) }, extra || {})).then(j); }
  function j(r) {
    if (r.redirected && /\/Login/i.test(r.url)) { location.href = '/Login'; throw new Error('Signed out'); }
    return r.json().catch(function () { return {}; }).then(function (d) { if (!r.ok) throw new Error(d.error || ('Request failed (' + r.status + ')')); return d; });
  }
  function pad(n) { return (n < 10 ? '0' : '') + n; }
  function parseNaive(s) { var m = /^(\d{4})-(\d\d)-(\d\d)[T ](\d\d):(\d\d)/.exec(s || ''); return m ? new Date(Date.UTC(+m[1], +m[2] - 1, +m[3], +m[4], +m[5])) : new Date(Date.now() - new Date().getTimezoneOffset() * 60000); }
  function toInput(d) { return d.getUTCFullYear() + '-' + pad(d.getUTCMonth() + 1) + '-' + pad(d.getUTCDate()) + 'T' + pad(d.getUTCHours()) + ':' + pad(d.getUTCMinutes()); }
  function fmt(iso) { return iso ? String(iso).replace('T', ' ').slice(0, 19) : ''; }

  // ------------------------------------------------------------------ pickers
  var sel = $('iv-target'), dbSel = $('iv-db');
  fetch('/api/insights/targets', { credentials: 'same-origin' }).then(j).then(function (list) {
    var q = new URLSearchParams(location.search), pre = Number(q.get('targetId'));
    sel.innerHTML = list.map(function (t) { return '<option value="' + t.id + '"' + (t.id === pre ? ' selected' : '') + '>' + esc(t.name) + '</option>'; }).join('');
    sel.addEventListener('change', loadDbs); loadDbs();
  }).catch(function (e) { $('iv-msg').textContent = e.message; });

  function loadDbs() {
    dbSel.innerHTML = '<option>Loading…</option>';
    get('/databases?targetId=' + encodeURIComponent(sel.value)).then(function (d) {
      dbSel.innerHTML = d.databases.map(function (n) { return '<option' + (n === d.current ? ' selected' : '') + '>' + esc(n) + '</option>'; }).join('');
      probeNow();
    }).catch(function () { dbSel.innerHTML = ''; });
  }
  function probeNow() {
    if (!dbSel.value) return;
    get('/changes/probe?targetId=' + encodeURIComponent(sel.value) + '&database=' + encodeURIComponent(dbSel.value)).then(function (p) {
      if (p.error) { $('iv-now').textContent = p.error; return; }
      serverNow = parseNaive(p.serverNow); $('iv-now').textContent = p.platform + ' · server time now ' + fmt(p.serverNow) + (p.serverOffset ? ' (UTC' + p.serverOffset + ')' : '');
      if (!$('iv-from').value) setRange(24);
    }).catch(function () { /* the probe is only a convenience */ });
  }
  dbSel.addEventListener('change', probeNow);
  function setRange(hours) { var now = serverNow || new Date(Date.now() - new Date().getTimezoneOffset() * 60000); $('iv-from').value = toInput(new Date(now.getTime() - hours * 3600000)); $('iv-to').value = toInput(new Date(now.getTime() + 60000)); }
  root.addEventListener('click', function (e) { var b = e.target.closest('[data-iv-range]'); if (b) setRange(Number(b.getAttribute('data-iv-range'))); });

  // ------------------------------------------------------------------ run
  $('iv-run').addEventListener('click', function () {
    var kws = $('iv-kw').value.split(',').map(function (s) { return s.trim(); }).filter(Boolean);
    if (!dbSel.value) return ($('iv-msg').textContent = 'Choose a database.');
    if (!$('iv-from').value || !$('iv-to').value) return ($('iv-msg').textContent = 'Choose the time range.');
    $('iv-run').disabled = true; $('iv-msg').innerHTML = '<span class="spinner-border spinner-border-sm me-2"></span>Investigating… this reads the catalog, statement history, trace and error log and can take a minute.';
    $('iv-out').innerHTML = '';
    post('/changes/investigate', { targetId: Number(sel.value), database: dbSel.value, from: $('iv-from').value, to: $('iv-to').value, keywords: kws, includeDataAudit: $('iv-data').checked }, { vaLabel: 'Security investigation of ' + dbSel.value, vaKey: 'investigate' })
      .then(function (r) { report = r; $('iv-msg').textContent = ''; draw(); })
      .catch(function (e) { $('iv-msg').innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>'; })
      .then(function () { $('iv-run').disabled = false; });
  });

  // ------------------------------------------------------------------ rendering (used on the page and in the downloaded file)
  function badge(sev) { return '<span class="iv-sev" style="background:' + (COLORS[sev] || COLORS.Info) + '">' + esc(sev) + '</span>'; }

  function highlight(script, hits) {
    var out = esc(script);
    (hits || []).forEach(function (h) {
      var snip = String(h.snippet || '').replace(/…$/, ''); if (snip.length < 3) return;
      var e = esc(snip); if (out.indexOf(e) >= 0) out = out.split(e).join('<mark title="' + esc(h.label) + '">' + e + '</mark>');
    });
    return out;
  }

  function rowHtml(f, r) {
    var cells = r.cells.map(function (c) { return '<td>' + esc(c) + '</td>'; }).join('');
    var hits = (r.hits || []).length ? '<div class="iv-hits">' + r.hits.map(function (h) { return '<div>' + badge(h.severity) + ' <b>' + esc(h.label) + '</b> — ' + esc(h.why) + (h.snippet ? ' <code>' + esc(h.snippet) + '</code>' : '') + '</div>'; }).join('') + '</div>' : '';
    var detail = '';
    if (r.script || hits) detail = '<details class="iv-det"><summary>' + (r.script ? 'Read the script' : 'Why flagged') + '</summary>' + hits + (r.script ? '<pre class="iv-pre">' + highlight(r.script, r.hits) + '</pre>' : '') + '</details>';
    return '<tr class="iv-r-' + esc(r.severity) + '"><td>' + badge(r.severity) + '</td>' + cells + '<td class="iv-detcell">' + detail + '</td></tr>';
  }

  function findingHtml(f) {
    var sev = f.checked ? (f.count > 0 ? f.severity : 'Info') : 'Info';
    var head = '<summary><span class="iv-ftitle">' + (f.checked ? badge(f.count > 0 ? f.severity : 'Info') : '<span class="iv-sev" style="background:#475569">Not checked</span>') + ' <b>' + esc(f.title) + '</b>' +
      (f.checked ? ' <span class="iv-count">' + (f.count > 0 ? f.count + ' item' + (f.count === 1 ? '' : 's') : 'clean') + '</span>' : '') + '</span></summary>';
    var body = '<div class="iv-fbody"><p class="iv-what">' + esc(f.what) + '</p>';
    if (f.message) body += '<p class="iv-msg ' + (f.checked ? '' : 'iv-warn') + '">' + esc(f.message) + '</p>';
    if (f.rows.length) {
      body += '<div class="iv-scroll"><table class="iv-table"><thead><tr><th></th>' + f.columns.map(function (c) { return '<th>' + esc(c) + '</th>'; }).join('') + '<th>Analyse</th></tr></thead><tbody>' + f.rows.map(function (r) { return rowHtml(f, r); }).join('') + '</tbody></table></div>';
      if (f.truncated) body += '<p class="iv-msg">Showing the first ' + f.rows.length + ' of ' + f.count + ', worst first.</p>';
    }
    if (f.count > 0 && f.action) body += '<p class="iv-act"><b>What to do:</b> ' + esc(f.action) + '</p>';
    return '<details class="iv-finding iv-f-' + esc(sev) + '"' + (f.checked && f.count > 0 && (f.severity === 'Critical' || f.severity === 'High') ? ' open' : '') + '>' + head + body + '</div></details>';
  }

  function timelineHtml(r, filter, text) {
    var min = SEV.indexOf(filter), t = (text || '').toLowerCase();
    var items = r.timeline.filter(function (x) { return SEV.indexOf(x.severity) <= min && (!t || (x.event + ' ' + (x.object || '') + ' ' + (x.who || '') + ' ' + (x.from || '') + ' ' + (x.app || '')).toLowerCase().indexOf(t) >= 0); });
    if (!items.length) return '<p class="iv-msg">No events at this level in the window.</p>';
    return '<div class="iv-scroll"><table class="iv-table"><thead><tr><th></th><th>Time</th><th>Event</th><th>Object</th><th>Who</th><th>From (host / address)</th><th>Application</th><th>Source</th></tr></thead><tbody>' +
      items.map(function (x) { return '<tr><td>' + badge(x.severity) + '</td><td>' + esc(fmt(x.time)) + '</td><td>' + esc(x.event) + '</td><td>' + esc(x.object || '') + '</td><td>' + esc(x.who || '—') + '</td><td>' + esc(x.from || '—') + '</td><td>' + esc(x.app || '—') + '</td><td>' + esc(x.source) + '</td></tr>'; }).join('') + '</tbody></table></div>';
  }

  function summaryHtml(r) {
    var chips = ['Critical', 'High', 'Medium', 'Low'].map(function (s) { return '<span class="iv-chip" style="border-color:' + COLORS[s] + '"><b style="color:' + COLORS[s] + '">' + (r.counts[s] || 0) + '</b> ' + s + '</span>'; }).join('') +
      '<span class="iv-chip"><b>' + (r.counts.Clean || 0) + '</b> clean</span><span class="iv-chip' + (r.counts.NotChecked ? ' iv-chip-warn' : '') + '"><b>' + (r.counts.NotChecked || 0) + '</b> not checked</span>';
    var h = '<div class="iv-verdict" style="border-color:' + COLORS[r.verdict] + '"><div>' + badge(r.verdict) + ' <b>' + esc(r.headline) + '</b></div><div class="iv-meta">' + esc(r.server) + ' · ' + esc(r.database) + ' · ' + esc(r.platform) + ' · ' + esc(fmt(r.from)) + ' → ' + esc(fmt(r.to)) +
      (r.keywords.length ? ' · searched for: ' + r.keywords.map(esc).join(', ') : '') + ' · generated ' + esc(fmt(r.generatedUtc)) + ' UTC</div><div class="iv-chips">' + chips + '</div></div>';
    if (r.nextSteps.length) h += '<div class="iv-steps"><b>What to do next</b><ol>' + r.nextSteps.map(function (s) { return '<li>' + esc(s) + '</li>'; }).join('') + '</ol></div>';
    return h;
  }

  function coverageHtml(r) {
    return '<ul class="iv-cov">' + r.findings.map(function (f) { return '<li>' + (f.checked ? '✔' : '⚠') + ' ' + esc(f.title) + (f.checked ? '' : ' — ' + esc(f.message || 'not checked')) + '</li>'; }).join('') + '</ul>' +
      '<p class="iv-msg"><b>Limits</b></p><ul>' + r.limits.map(function (l) { return '<li class="iv-msg">' + esc(l) + '</li>'; }).join('') + '</ul>';
  }

  function fullHtml(r, forFile) {
    var s = summaryHtml(r);
    if (r.dataAuditRunId) s += '<p class="iv-msg">The data audit (deleted / inserted rows) was started as audit #' + r.dataAuditRunId + ' — open <b>Change &amp; delete audit → Data changes &amp; deletes</b> to read it when it finishes.</p>';
    s += '<h5 class="iv-h">Findings</h5>' + r.findings.map(findingHtml).join('');
    s += '<h5 class="iv-h">Timeline <small>(who did what, from where)</small></h5>' + (forFile ? timelineHtml(r, 'Info', '') : '<div class="iv-tlbar"><label class="small">Show <select id="iv-tl-sev" class="form-select form-select-sm d-inline-block w-auto">' + ['High', 'Medium', 'Low', 'Info'].map(function (x) { return '<option' + (x === tlFilter ? ' selected' : '') + '>' + x + '</option>'; }).join('') + '</select> and above</label> <input id="iv-tl-q" class="form-control form-control-sm d-inline-block w-auto" placeholder="Search who / host / object…" value="' + esc(tlText) + '"></div><div id="iv-tl">' + timelineHtml(r, tlFilter, tlText) + '</div>');
    s += '<h5 class="iv-h">Coverage and limits</h5>' + coverageHtml(r);
    return s;
  }

  function draw() {
    var bar = '<div class="d-flex flex-wrap gap-2 mb-3"><button class="btn btn-sm btn-primary no-busy" id="iv-dl" type="button">Download report (HTML)</button><button class="btn btn-sm btn-outline-secondary no-busy" id="iv-csv" type="button">Timeline (CSV)</button><button class="btn btn-sm btn-outline-secondary no-busy" id="iv-print" type="button">Print / PDF</button></div>';
    $('iv-out').innerHTML = bar + '<div class="iv-report">' + fullHtml(report, false) + '</div>';
  }
  root.addEventListener('input', function (e) { if (e.target.id === 'iv-tl-q') { tlText = e.target.value; $('iv-tl').innerHTML = timelineHtml(report, tlFilter, tlText); } });
  root.addEventListener('change', function (e) { if (e.target.id === 'iv-tl-sev') { tlFilter = e.target.value; $('iv-tl').innerHTML = timelineHtml(report, tlFilter, tlText); } });

  function save(name, type, text) { var a = document.createElement('a'); a.href = URL.createObjectURL(new Blob([text], { type: type })); a.download = name; document.body.appendChild(a); a.click(); a.remove(); }
  function baseName() { return 'security-investigation-' + String(report.database).replace(/[^A-Za-z0-9_-]/g, '') + '-' + String(report.from).slice(0, 10); }
  root.addEventListener('click', function (e) {
    if (!report) return;
    if (e.target.closest('#iv-print')) return window.print();
    if (e.target.closest('#iv-dl')) {
      var css = 'body{font:14px/1.45 Segoe UI,Arial,sans-serif;margin:24px;color:#0f172a}' + CSS;
      save(baseName() + '.html', 'text/html', '<!doctype html><html><head><meta charset="utf-8"><title>Security investigation — ' + esc(report.database) + '</title><style>' + css + '</style></head><body><h2>Security investigation</h2><div class="iv-report">' + fullHtml(report, true) + '</div></body></html>');
    }
    if (e.target.closest('#iv-csv')) {
      var q = function (v) { var t = v === null || v === undefined ? '' : String(v); if (/^[=+\-@\t\r]/.test(t)) t = "'" + t; return '"' + t.replace(/"/g, '""') + '"'; };   // never let a cell start a spreadsheet formula
      var rows = [['Time', 'Severity', 'Event', 'Object', 'Who', 'From', 'Application', 'Source']].concat(report.timeline.map(function (x) { return [fmt(x.time), x.severity, x.event, x.object, x.who, x.from, x.app, x.source]; }));
      save(baseName() + '-timeline.csv', 'text/csv', '﻿' + rows.map(function (r) { return r.map(q).join(','); }).join('\r\n'));
    }
  });

  var CSS = '.iv-sev{color:#fff;border-radius:4px;padding:1px 7px;font-size:.75rem;font-weight:600;white-space:nowrap}.iv-verdict{border-left:6px solid;padding:10px 14px;background:#f8fafc;margin-bottom:12px;border-radius:4px}.iv-meta{color:#475569;font-size:.85rem;margin:4px 0}.iv-chip{display:inline-block;border:1px solid #cbd5e1;border-radius:99px;padding:1px 10px;margin:2px 6px 2px 0;font-size:.85rem}.iv-chip-warn{border-color:#ca8a04}' +
    '.iv-finding{border:1px solid #e2e8f0;border-radius:6px;margin:8px 0}.iv-finding summary{padding:8px 12px;cursor:pointer}.iv-fbody{padding:0 12px 10px}.iv-count{color:#64748b;font-size:.85rem;margin-left:6px}.iv-what{color:#334155}.iv-msg{color:#64748b;font-size:.85rem}.iv-warn{color:#b45309}.iv-act{background:#f1f5f9;padding:6px 10px;border-radius:4px}' +
    '.iv-scroll{overflow:auto;max-width:100%}.iv-table{border-collapse:collapse;width:100%;font-size:.82rem}.iv-table th,.iv-table td{border-bottom:1px solid #e2e8f0;padding:4px 8px;text-align:left;vertical-align:top}.iv-table th{background:#f1f5f9;white-space:nowrap}.iv-pre{background:#0f172a;color:#e2e8f0;padding:10px;border-radius:4px;overflow:auto;max-height:420px;white-space:pre-wrap;word-break:break-word}.iv-pre mark{background:#facc15;color:#000;padding:0 2px;border-radius:2px}' +
    '.iv-hits div{margin:3px 0}.iv-h{margin:18px 0 6px}.iv-steps{background:#fffbeb;border:1px solid #fde68a;padding:8px 14px;border-radius:4px;margin-bottom:10px}.iv-cov{list-style:none;padding-left:0}';
  var st = document.createElement('style'); st.textContent = CSS; document.head.appendChild(st);

  // open the tab straight from a link (?tab=security)
  if (/[?&]tab=security/.test(location.search) && window.bootstrap && $('tab-sec-btn')) window.bootstrap.Tab.getOrCreateInstance($('tab-sec-btn')).show();
})();
