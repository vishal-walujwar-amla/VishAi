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
  // The list of databases for one background investigation (any servers).
  var LIST = [];
  function drawList() {
    $('iv-list').innerHTML = LIST.length ? '<span class="small text-muted me-1">' + LIST.length + ' database(s):</span>' + LIST.map(function (x, i) {
      return '<span class="badge text-bg-secondary fw-normal">' + esc(x.server + ' / ' + x.database) + ' <button type="button" class="btn-close btn-close-white ms-1" style="font-size:.55rem" data-iv-rm="' + i + '" aria-label="Remove"></button></span>'; }).join('') +
      ' <button type="button" class="btn btn-sm btn-link p-0 ms-1" data-iv-clear>clear</button>' : '';
  }
  function addOne(targetId, server, database) {
    if (LIST.some(function (x) { return x.targetId === targetId && x.database.toLowerCase() === database.toLowerCase(); })) return;
    if (LIST.length >= 50) { $('iv-msg').textContent = 'At most 50 databases in one investigation.'; return; }
    LIST.push({ targetId: targetId, server: server, database: database });
  }
  var SYSTEM_DBS = ['master', 'model', 'msdb', 'tempdb'];
  $('iv-add').addEventListener('click', function () { if (!dbSel.value) return; addOne(Number(sel.value), sel.options[sel.selectedIndex].text, dbSel.value); drawList(); });
  $('iv-add-all').addEventListener('click', function () {
    Array.prototype.forEach.call(dbSel.options, function (o) { if (SYSTEM_DBS.indexOf(o.value.toLowerCase()) < 0 && o.value !== 'Loading…') addOne(Number(sel.value), sel.options[sel.selectedIndex].text, o.value); });
    drawList();
  });
  root.addEventListener('click', function (e) {
    var rm = e.target.closest('[data-iv-rm]'); if (rm) { LIST.splice(Number(rm.getAttribute('data-iv-rm')), 1); drawList(); return; }
    if (e.target.closest('[data-iv-clear]')) { LIST = []; drawList(); }
  });

  $('iv-run').addEventListener('click', function () {
    var kws = $('iv-kw').value.split(',').map(function (s) { return s.trim(); }).filter(Boolean);
    if (!LIST.length && !dbSel.value) return ($('iv-msg').textContent = 'Choose a database.');
    if (!$('iv-from').value || !$('iv-to').value) return ($('iv-msg').textContent = 'Choose the time range.');
    var mailMe = $('iv-mailme').checked, extra = $('iv-mail').value.trim();
    var deep = !$('iv-deep') || $('iv-deep').checked;
    if (LIST.length || mailMe || extra) {
      // Background: many databases and/or an e-mail. The page may be left; the run is listed under Investigations.
      var targets = LIST.length ? LIST : [{ targetId: Number(sel.value), server: sel.options[sel.selectedIndex].text, database: dbSel.value }];
      $('iv-run').disabled = true; $('iv-msg').textContent = 'Starting…';
      post('/changes/investigations', { targets: targets.map(function (t) { return { targetId: t.targetId, database: t.database }; }), from: $('iv-from').value, to: $('iv-to').value, keywords: kws, scanData: deep,
          includeDataAudit: $('iv-data').checked, emailMe: mailMe, emailTo: extra })
        .then(function (r) {
          $('iv-msg').innerHTML = '<span class="text-success">Investigation #' + r.id + ' started on ' + targets.length + ' database(s).</span> ' +
            ((r.emailTo || []).length ? 'The report will be e-mailed to ' + esc(r.emailTo.join(', ')) + '.' : mailMe ? '<span class="text-warning-emphasis">Your account has no e-mail address, so it will not be e-mailed: add one under your account, or type an address.</span>' : '');
          LIST = []; drawList(); openRun = r.id; loadRuns();
        })
        .catch(function (e) { $('iv-msg').innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>'; })
        .then(function () { $('iv-run').disabled = false; });
      return;
    }
    $('iv-run').disabled = true; $('iv-msg').innerHTML = '<span class="spinner-border spinner-border-sm me-2"></span>Investigating… this reads the catalog, the whole statement history, open sessions, trace, error log' + (deep ? ' and a sample of table data' : '') + ' and can take a minute or two.';
    $('iv-out').innerHTML = ''; $('iv-pick').innerHTML = '';
    post('/changes/investigate', { targetId: Number(sel.value), database: dbSel.value, from: $('iv-from').value, to: $('iv-to').value, keywords: kws, includeDataAudit: $('iv-data').checked, scanData: deep }, { vaLabel: 'Security investigation of ' + dbSel.value, vaKey: 'investigate' })
      .then(function (r) { report = r; $('iv-msg').textContent = ''; draw(); })
      .catch(function (e) { $('iv-msg').innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>'; })
      .then(function () { $('iv-run').disabled = false; });
  });

  // ------------------------------------------------------------------ background investigations
  var openRun = Number(new URLSearchParams(location.search).get('run')) || null, runsTimer = null, shownRun = null;
  var RUN_CLS = { Succeeded: 'success', CompletedWithErrors: 'warning', Failed: 'danger', Running: 'primary', Queued: 'secondary' };
  function loadRuns() {
    clearTimeout(runsTimer);
    get('/changes/investigations?take=15').then(function (list) {
      $('iv-runs').innerHTML = list.length ? '<div class="table-responsive"><table class="table table-sm align-middle mb-0" data-no-sort><thead><tr><th>#</th><th>Started</th><th>By</th><th>Databases</th><th>State</th><th>Result</th><th>E-mail</th><th></th></tr></thead><tbody>' +
        list.map(function (r) {
          var busy = r.status === 'Queued' || r.status === 'Running';
          return '<tr><td>' + r.id + '</td><td>' + esc(fmt(r.createdUtc)) + ' UTC</td><td>' + esc(r.createdBy || '') + '</td><td>' + r.done + ' / ' + r.total + '</td><td><span class="badge text-bg-' + (RUN_CLS[r.status] || 'secondary') + '">' + esc(r.status) + '</span>' +
            (busy ? ' <span class="spinner-border spinner-border-sm"></span>' : '') + '</td><td class="small" style="white-space:pre-line">' + esc(r.summary || r.error || '') + '</td><td class="small">' + esc(r.emailStatus || (r.emailTo ? 'to ' + r.emailTo.replace(/;/g, ', ') : '')) + '</td><td class="text-nowrap">' +
            (busy ? '' : '<button type="button" class="btn btn-sm btn-outline-primary no-busy" data-iv-open="' + r.id + '">Open</button> <a class="btn btn-sm btn-outline-secondary" href="/api/monitor/changes/investigations/' + r.id + '/report.html">⬇ HTML</a>') + '</td></tr>';
        }).join('') + '</tbody></table></div>' : 'No background investigation yet.';
      if (list.some(function (r) { return r.status === 'Queued' || r.status === 'Running'; })) runsTimer = setTimeout(loadRuns, 4000);
      if (openRun && list.some(function (r) { return r.id === openRun && r.status !== 'Queued' && r.status !== 'Running'; })) { var id = openRun; openRun = null; showRun(id); }
    }).catch(function (e) { $('iv-runs').textContent = e.message; });
  }
  function showRun(id) {
    get('/changes/investigations/' + id).then(function (r) {
      shownRun = r;
      var parts = r.parts || [];
      if (!parts.length) { $('iv-pick').innerHTML = '<div class="text-muted small">Investigation #' + r.id + ' has no report to show' + (r.error ? ': ' + esc(r.error) : '.') + '</div>'; $('iv-out').innerHTML = ''; return; }
      $('iv-pick').innerHTML = '<div class="d-flex flex-wrap align-items-center gap-2"><b>Investigation #' + r.id + '</b><span class="small text-muted">' + parts.length + ' database(s) · pick one:</span>' + parts.map(function (p, i) {
        var v = p.report ? p.report.verdict : 'not run';
        return '<button type="button" class="btn btn-sm btn-outline-secondary no-busy" data-iv-part="' + i + '">' + esc(p.server + ' / ' + p.database) + ' <span class="badge" style="background:' + (COLORS[v] || '#6c757d') + '">' + esc(v) + '</span></button>';
      }).join('') + '</div>';
      showPart(0);
    }).catch(function (e) { $('iv-pick').innerHTML = '<span class="text-danger small">' + esc(e.message) + '</span>'; });
  }
  function showPart(i) {
    var p = shownRun && shownRun.parts[i]; if (!p) return;
    Array.prototype.forEach.call(document.querySelectorAll('[data-iv-part]'), function (b) { b.classList.toggle('active', Number(b.getAttribute('data-iv-part')) === i); });
    if (!p.report) { $('iv-out').innerHTML = '<div class="alert alert-warning">' + esc(p.server + ' / ' + p.database) + ' was not investigated: ' + esc(p.error) + '</div>'; return; }
    report = p.report; draw();
  }
  root.addEventListener('click', function (e) {
    var o = e.target.closest('[data-iv-open]'); if (o) { showRun(Number(o.getAttribute('data-iv-open'))); $('iv-pick').scrollIntoView({ behavior: 'smooth' }); return; }
    var pt = e.target.closest('[data-iv-part]'); if (pt) showPart(Number(pt.getAttribute('data-iv-part')));
  });
  $('iv-runs-refresh').addEventListener('click', loadRuns);
  loadRuns();

  // ------------------------------------------------------------------ rendering (used on the page and in the downloaded file)
  function badge(sev) { sev = sevName(sev); return '<span class="iv-sev" style="background:' + (COLORS[sev] || COLORS.Info) + '">' + esc(sev) + '</span>'; }

  // ------------------------------------------------------------------ SQL-injection incidents: where it starts, where it came from, who sent it, what it reached
  var SEVN = ['Info', 'Low', 'Medium', 'High', 'Critical'];
  function sevName(s) { return typeof s === 'number' ? (SEVN[s] || 'Info') : (s || 'Info'); }
  function num(n) { return n === null || n === undefined ? '' : Number(n).toLocaleString(); }

  function allIncidents(r) {
    var seen = {}, out = [];
    r.findings.forEach(function (f) { f.rows.forEach(function (row) { var i = row.incident; if (i && !seen[i.id]) { seen[i.id] = 1; out.push(i); } }); });
    var rank = { Critical: 0, High: 1, Medium: 2, Low: 3, Info: 4 };
    return out.sort(function (a, b) { return (rank[a.severity] - rank[b.severity]) || String((b.execution || {}).last || '').localeCompare(String((a.execution || {}).last || '')); });
  }
  function findIncident(id) { return report ? allIncidents(report).filter(function (i) { return i.id === id; })[0] : null; }
  function senderText(i) {
    var s = (i.sources || [])[0];
    if (!s) return 'not recorded';
    var who = (s.host || '?') + ' (' + (s.address || '?') + (s.place ? ', ' + s.place : '') + ') · ' + (s.login || '?') + ' · ' + (s.program || '?');
    return (s.match === 'exact' ? 'SENT BY session ' + s.session + ': ' : '≈ ') + who;
  }
  function kindLabel(k) { return { procedure: 'Inside a stored procedure', prepared: 'Client: prepared statement', adhoc: 'Client: ad hoc SQL' }[k] || 'Unknown'; }

  function incidentHtml(i) {
    var e = i.execution || {};
    var h = '<div class="iv-inc"><div class="iv-inc-head"><span class="iv-inc-id">' + esc(i.id) + '</span> ' + badge(i.severity) + ' <span class="iv-inc-cls">' + esc(i.classification) + '</span>' +
      '<span class="iv-btns ms-auto"><button type="button" class="btn btn-sm btn-primary no-busy" data-iv-copy="' + esc(i.id) + '">Copy report</button> <button type="button" class="btn btn-sm btn-outline-secondary no-busy" data-iv-txt="' + esc(i.id) + '">Download .txt</button></span></div>';
    if ((i.techniques || []).length) h += '<div class="iv-chips2">' + i.techniques.map(function (t) { return '<span class="iv-tech">' + esc(t) + '</span>'; }).join('') + '</div>';
    // where in the statement the attack starts
    if (i.payload) {
      h += '<div class="iv-inc-sec"><div class="iv-inc-t">Where the injection starts' + (i.startsAt >= 0 ? ' <small>(character ' + (i.startsAt + 1) + ')</small>' : '') + '</div>' +
        '<pre class="iv-split"><span class="iv-app">' + esc(i.appPart || '') + '</span><mark class="iv-pay" title="Injected text">' + esc(i.payload) + '</mark></pre>' +
        '<div class="iv-legend"><span class="iv-app-k"></span> the application\'s own query <span class="iv-pay-k"></span> the injected text</div>' +
        (i.searchHint ? '<div class="small mt-1">Search the application code for: <code class="iv-hint">' + esc(i.searchHint) + '</code></div>' : '') + '</div>';
    }
    h += '<div class="iv-inc-grid">';
    h += '<div class="iv-card"><div class="iv-inc-t">Where it comes from</div><div class="iv-kind">' + esc(kindLabel(i.kind)) + (i.procedure ? ': <b>' + esc(i.procedure) + '</b>' : '') + '</div><p class="small mb-1">' + esc(i.origin) + '</p>' +
      '<div class="small text-muted">Database ' + esc(i.database || '') + ' · evidence: ' + esc(i.evidence || '') + '</div></div>';
    var src = i.sources || [];
    h += '<div class="iv-card iv-wide"><div class="iv-inc-t">Who sent it</div>';
    if (src.length) {
      h += '<div class="iv-scroll"><table class="iv-table iv-mini"><thead><tr><th></th><th>Host</th><th>Address</th><th>Place</th><th>Login</th><th>Program</th><th>Requests</th></tr></thead><tbody>' + src.map(function (s) {
        return '<tr class="' + (s.match === 'exact' ? 'iv-exact' : '') + '"><td>' + (s.match === 'exact' ? '<span class="iv-sev" style="background:#b91c1c">sent it</span>' : '<span class="iv-sev" style="background:#64748b">connected then</span>') + '</td><td>' + esc(s.host || '—') + '</td><td>' + esc(s.address || '—') + '</td><td>' + esc(s.place || '—') + '</td><td>' + esc(s.login || '—') + '</td><td>' + esc(s.program || '—') + '</td><td>' + (s.match === 'exact' ? 'session ' + esc(s.session) : esc(num(s.requests))) + '</td></tr>';
      }).join('') + '</tbody></table></div>';
    }
    h += '<p class="small text-muted mb-0">' + esc(i.sourceNote || '') + '</p></div>';
    h += '<div class="iv-card"><div class="iv-inc-t">How it ran</div><div class="small"><b>First</b> ' + esc(fmt(e.first) || 'not recorded') + ' · <b>last</b> ' + esc(fmt(e.last) || 'not recorded') + '</div><div class="small">' + esc(i.result || '') + '</div>' +
      ((e.failed && e.failed === e.runs) ? '<div class="small text-danger">Every run failed: someone was probing; the input is still injectable.</div>' : '') +
      (e.avgReads ? '<div class="small text-muted">' + num(Math.round(e.avgReads)) + ' logical reads and ' + num(Math.round(e.avgCpuMs || 0)) + ' ms CPU per run on average</div>' : '') + '</div>';
    var tb = i.tables || [];
    h += '<div class="iv-card"><div class="iv-inc-t">Data at risk</div>' + (tb.length ? '<ul class="iv-tables">' + tb.map(function (t) {
      return '<li><b>' + esc(t.name) + '</b>' + (t.system ? ' <span class="text-muted">(system catalog: mapping the database)</span>' : '') + (t.rows !== null && t.rows !== undefined ? ' · ' + num(t.rows) + ' rows' : '') +
        (t.written ? ' · <span class="text-danger fw-semibold">written / dropped</span>' : '') + ((t.sensitive || []).length ? '<div>' + t.sensitive.map(function (c) { return '<span class="iv-sens">' + esc(c) + '</span>'; }).join('') + '</div>' : '') + '</li>';
    }).join('') + '</ul>' : '<p class="small text-muted mb-0">No table named in the statement.</p>') + '</div>';
    h += '</div>';
    if ((i.steps || []).length) h += '<div class="iv-inc-sec"><div class="iv-inc-t">What to do</div><ol class="small mb-0">' + i.steps.map(function (s) { return '<li>' + esc(s) + '</li>'; }).join('') + '</ol></div>';
    return h + '</div>';
  }

  function registerHtml(r) {
    var list = allIncidents(r);
    if (!list.length) return '';
    return '<h5 class="iv-h">SQL injection incidents <small>(' + list.length + ')</small></h5><div class="iv-btns mb-2"><button type="button" class="btn btn-sm btn-outline-secondary no-busy" id="iv-inc-csv">Incidents (CSV)</button> <button type="button" class="btn btn-sm btn-outline-secondary no-busy" id="iv-inc-all">Copy all incident reports</button></div>' +
      '<div class="iv-scroll"><table class="iv-table"><thead><tr><th></th><th>Incident</th><th>Last seen</th><th>Runs / result</th><th>Where it comes from</th><th>Likely sender</th><th>Techniques</th></tr></thead><tbody>' + list.map(function (i) {
        var e = i.execution || {};
        return '<tr><td>' + badge(i.severity) + '</td><td><a href="#inc-' + esc(i.id) + '" data-iv-goto="' + esc(i.id) + '">' + esc(i.id) + '</a></td><td>' + esc(fmt(e.last) || '—') + '</td><td>' + esc(i.result || '') + '</td><td>' + esc(kindLabel(i.kind)) + (i.procedure ? ': ' + esc(i.procedure) : '') + ' · ' + esc(i.database || '') + '</td><td>' + esc(senderText(i)) + '</td><td>' + esc((i.techniques || []).join('; ')) + '</td></tr>';
      }).join('') + '</tbody></table></div>';
  }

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
    if (r.incident) {
      detail = '<details class="iv-det iv-det-inc" id="inc-' + esc(r.incident.id) + '"' + (openInc-- > 0 ? ' open' : '') + '><summary>🔎 Incident ' + esc(r.incident.id) + ': where it starts, who sent it</summary>' + incidentHtml(r.incident) +
        '<details class="iv-det mt-2"><summary>Why flagged, and the whole statement</summary>' + hits + '<pre class="iv-pre">' + highlight(r.script, r.hits) + '</pre></details></details>';
      return '<tr class="iv-r-' + esc(r.severity) + '"><td>' + badge(r.severity) + '</td>' + cells + '<td></td></tr><tr class="iv-inc-row"><td></td><td colspan="' + (r.cells.length + 1) + '">' + detail + '</td></tr>';
    }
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

  var openInc = 0;
  function fullHtml(r, forFile) {
    openInc = forFile ? 999 : 2;   // the two worst incidents open on the page; all of them in the downloaded file
    var s = summaryHtml(r) + registerHtml(r);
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

  function copyText(text, btn) {
    var done = function () { var o = btn.textContent; btn.textContent = 'Copied ✓'; setTimeout(function () { btn.textContent = o; }, 1500); };
    if (navigator.clipboard && window.isSecureContext) navigator.clipboard.writeText(text).then(done, function () { fallback(); });
    else fallback();
    function fallback() { var t = document.createElement('textarea'); t.value = text; t.style.position = 'fixed'; t.style.opacity = '0'; document.body.appendChild(t); t.select(); try { document.execCommand('copy'); done(); } catch (x) { /* nothing */ } t.remove(); }
  }
  function save(name, type, text) { var a = document.createElement('a'); a.href = URL.createObjectURL(new Blob([text], { type: type })); a.download = name; document.body.appendChild(a); a.click(); a.remove(); }
  function baseName() { return 'security-investigation-' + String(report.database).replace(/[^A-Za-z0-9_-]/g, '') + '-' + String(report.from).slice(0, 10); }
  root.addEventListener('click', function (e) {
    if (!report) return;
    if (e.target.closest('#iv-print')) return window.print();
    if (e.target.closest('#iv-dl')) {
      var css = 'body{font:14px/1.45 Segoe UI,Arial,sans-serif;margin:24px;color:#0f172a}' + CSS + '.iv-btns{display:none}';
      save(baseName() + '.html', 'text/html', '<!doctype html><html><head><meta charset="utf-8"><title>Security investigation — ' + esc(report.database) + '</title><style>' + css + '</style></head><body><h2>Security investigation</h2><div class="iv-report">' + fullHtml(report, true) + '</div></body></html>');
    }
    var cp = e.target.closest('[data-iv-copy]'), tx = e.target.closest('[data-iv-txt]'), go = e.target.closest('[data-iv-goto]');
    if (cp) { var ic = findIncident(cp.getAttribute('data-iv-copy')); if (ic) copyText(ic.reportText, cp); return; }
    if (tx) { var it = findIncident(tx.getAttribute('data-iv-txt')); if (it) save(it.id + '.txt', 'text/plain', it.reportText); return; }
    if (go) { e.preventDefault(); var d = document.getElementById('inc-' + go.getAttribute('data-iv-goto')); if (d) { d.open = true; var p = d.closest('details.iv-finding'); if (p) p.open = true; d.scrollIntoView({ behavior: 'smooth', block: 'center' }); } return; }
    if (e.target.closest('#iv-inc-all')) { copyText(allIncidents(report).map(function (i) { return i.reportText; }).join('\n----------------------------------------\n\n'), e.target.closest('#iv-inc-all')); return; }
    if (e.target.closest('#iv-inc-csv')) {
      var qq = function (v) { var t = v === null || v === undefined ? '' : String(v); if (/^[=+\-@\t\r]/.test(t)) t = "'" + t; return '"' + t.replace(/"/g, '""') + '"'; };
      var rows2 = [['Incident', 'Severity', 'First seen', 'Last seen', 'Result', 'Where it comes from', 'Procedure', 'Database', 'Likely sender', 'Techniques', 'Tables', 'Injected text', 'Search the code for']].concat(allIncidents(report).map(function (i) {
        var ex = i.execution || {};
        return [i.id, i.severity, fmt(ex.first), fmt(ex.last), i.result, kindLabel(i.kind), i.procedure, i.database, senderText(i), (i.techniques || []).join('; '), (i.tables || []).map(function (t) { return t.name; }).join('; '), i.payload, i.searchHint];
      }));
      save(baseName() + '-incidents.csv', 'text/csv', '\ufeff' + rows2.map(function (r) { return r.map(qq).join(','); }).join('\r\n'));
      return;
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
    '.iv-inc-row>td{border-bottom:2px solid #e2e8f0}.iv-det-inc>summary{font-weight:600;color:#b91c1c}.iv-inc{border:1px solid #fecaca;background:#fffafa;border-radius:6px;padding:10px 12px;margin-top:6px}.iv-inc-head{display:flex;flex-wrap:wrap;gap:8px;align-items:center;margin-bottom:6px}.iv-inc-id{font:600 1rem ui-monospace,Consolas,monospace}.iv-inc-cls{color:#475569;font-size:.8rem}.iv-chips2{margin:2px 0 8px}.iv-tech{display:inline-block;background:#eef2ff;color:#3730a3;border-radius:99px;padding:1px 9px;margin:2px 4px 2px 0;font-size:.78rem}.iv-inc-t{font-weight:600;font-size:.85rem;margin-bottom:4px;color:#0f172a}.iv-inc-sec{margin:8px 0}.iv-inc-grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(320px,1fr));gap:10px;margin:8px 0}.iv-scroll{overflow-x:auto;margin-bottom:4px}@media (min-width:1200px){.iv-wide{grid-column:span 2}}.iv-card{background:#fff;border:1px solid #e2e8f0;border-radius:6px;padding:8px 10px;min-width:0}.iv-kind{font-size:.9rem;margin-bottom:4px}.iv-split{background:#0f172a;color:#cbd5e1;padding:10px;border-radius:4px;white-space:pre-wrap;word-break:break-word;max-height:260px;overflow:auto;margin:0}.iv-split .iv-pay{background:#dc2626;color:#fff;padding:0 2px;border-radius:2px}.iv-legend{font-size:.75rem;color:#64748b;margin-top:3px}.iv-app-k,.iv-pay-k{display:inline-block;width:10px;height:10px;border-radius:2px;margin:0 3px 0 8px;vertical-align:middle}.iv-app-k{background:#0f172a}.iv-pay-k{background:#dc2626}.iv-hint{background:#f1f5f9;padding:1px 6px;border-radius:3px}.iv-mini{font-size:.76rem}.iv-exact td{background:#fef2f2;font-weight:600}.iv-tables{padding-left:16px;margin:0;font-size:.82rem}.iv-sens{display:inline-block;background:#fff7ed;color:#9a3412;border:1px solid #fed7aa;border-radius:3px;padding:0 5px;margin:2px 3px 0 0;font-size:.72rem}' +
    '[data-bs-theme=dark] .iv-inc{background:transparent;border-color:#7f1d1d}[data-bs-theme=dark] .iv-card{background:rgba(255,255,255,.03);border-color:#334155}[data-bs-theme=dark] .iv-inc-t{color:inherit}[data-bs-theme=dark] .iv-exact td{background:rgba(220,38,38,.15)}[data-bs-theme=dark] .iv-tech{background:#312e81;color:#e0e7ff}[data-bs-theme=dark] .iv-sens{background:#431407;color:#fed7aa;border-color:#7c2d12}[data-bs-theme=dark] .iv-hint{background:#1e293b}' +
    // Dark themes: every light panel above follows the theme (the downloaded report keeps the light look).
    '[data-bs-theme=dark] .iv-verdict{background:var(--bs-tertiary-bg);color:var(--bs-body-color)}[data-bs-theme=dark] .iv-meta,[data-bs-theme=dark] .iv-inc-cls{color:var(--bs-secondary-color)}[data-bs-theme=dark] .iv-chip{border-color:var(--bs-border-color)}' +
    '[data-bs-theme=dark] .iv-finding{border-color:var(--bs-border-color)}[data-bs-theme=dark] .iv-count,[data-bs-theme=dark] .iv-msg{color:var(--bs-secondary-color)}[data-bs-theme=dark] .iv-what{color:var(--bs-body-color)}[data-bs-theme=dark] .iv-warn{color:#fbbf24}[data-bs-theme=dark] .iv-det-inc>summary{color:#f87171}' +
    '[data-bs-theme=dark] .iv-act{background:var(--bs-tertiary-bg);color:var(--bs-body-color)}[data-bs-theme=dark] .iv-table th{background:var(--bs-tertiary-bg);color:var(--bs-body-color)}[data-bs-theme=dark] .iv-table th,[data-bs-theme=dark] .iv-table td,[data-bs-theme=dark] .iv-inc-row>td{border-color:var(--bs-border-color)}' +
    '[data-bs-theme=dark] .iv-steps{background:rgba(234,179,8,.10);border-color:rgba(234,179,8,.45);color:var(--bs-body-color)}' +
    '.iv-hits div{margin:3px 0}.iv-h{margin:18px 0 6px}.iv-steps{background:#fffbeb;border:1px solid #fde68a;padding:8px 14px;border-radius:4px;margin-bottom:10px}.iv-cov{list-style:none;padding-left:0}';
  var st = document.createElement('style'); st.textContent = CSS; document.head.appendChild(st);

  // open the tab straight from a link (?tab=security)
  if (/[?&]tab=security/.test(location.search) && window.bootstrap && $('tab-sec-btn')) window.bootstrap.Tab.getOrCreateInstance($('tab-sec-btn')).show();
})();
