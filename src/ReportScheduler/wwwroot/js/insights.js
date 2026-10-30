/* VishAi Insights: AI Query Assistant, Data Quality Monitor, Performance Advisor. Plain JS, no build step. Needs monitor.js (VAMon helpers). */
(function () {
  'use strict';
  var M = window.VAMon, esc = M.esc, $ = M.$, qs = M.qs, show = M.show;
  var HDR = { 'X-VishAi-Request': '1' };

  async function call(base, path, body) {
    var opt = body === undefined
      ? { headers: HDR, credentials: 'same-origin' }
      : { method: 'POST', headers: Object.assign({ 'Content-Type': 'application/json' }, HDR), body: JSON.stringify(body), credentials: 'same-origin' };
    var r = await fetch(base + path, opt);
    if (r.redirected && /\/Login/i.test(r.url)) { location.href = '/Login'; throw new Error('Signed out'); }
    var data = null;
    try { data = await r.json(); } catch (e) { /* not json */ }
    if (!r.ok) throw new Error((data && (data.error || data.title)) || r.status + ' ' + r.statusText);
    return data;
  }
  function iapi(path, body) { return call('/api/insights', path, body); }
  function mapi(path, body) { return call('/api/monitor', path, body); }

  /** Browser-based AI: copy a ready prompt and open Claude in a new tab (the claude.ai site or your Claude browser extension picks it up). No API key, and only names / counts leave this page. */
  function askBrowser(prompt, btn) {
    var text = String(prompt || '');
    var done = function () { if (btn) { var t = btn.getAttribute('data-label') || btn.textContent; btn.setAttribute('data-label', t); btn.textContent = 'Prompt copied ✔ opened Claude'; setTimeout(function () { btn.textContent = t; }, 3500); } };
    try { navigator.clipboard.writeText(text); } catch (e) { M.copy && M.copy(text); }
    var url = 'https://claude.ai/new' + (text.length <= 6000 ? '?q=' + encodeURIComponent(text) : '');
    window.open(url, '_blank', 'noopener'); done();
  }
  function aiButton(id, label) { return '<button type="button" class="btn btn-outline-secondary btn-sm no-busy" id="' + id + '" title="Copies the prompt and opens Claude in your browser (claude.ai or the Claude extension)">🌐 ' + label + '</button>'; }

  function store(key, val) { try { if (val === undefined) return localStorage.getItem(key); localStorage.setItem(key, val); } catch (e) { /* storage unavailable */ } return null; }
  function when(iso) { return iso ? new Date(iso + (/Z|[+-]\d\d:?\d\d$/.test(iso) ? '' : 'Z')).toLocaleString() : ''; }
  var SEV = { crit: 'Critical', warn: 'Warning', info: 'Note' };

  // ---------------------------------------------------------------- server / database picker shared by all pages
  async function picker(root, onChange) {
    var tSel = $('#ins-target', root), dSel = $('#ins-db', root);
    var url = new URLSearchParams(location.search);
    var targets = await iapi('/targets');
    if (!targets.length) { tSel.innerHTML = '<option>No servers</option>'; return null; }
    var wantT = url.get('targetId') || store('vishai-ins-target');
    var keepUrl = function () { if (window.VAState) VAState.set({ targetId: tSel.value, db: dSel.value }, true); };
    tSel.innerHTML = targets.map(function (t) { return '<option value="' + t.id + '"' + (String(t.id) === String(wantT) ? ' selected' : '') + '>' + esc(t.name) + (t.group ? ' (' + esc(t.group) + ')' : '') + '</option>'; }).join('');
    async function loadDbs(pref) {
      var id = Number(tSel.value), cur = (targets.filter(function (t) { return t.id === id; })[0] || {}).database || '';
      dSel.innerHTML = '<option>' + esc(cur) + '</option>';
      try {
        var d = await mapi('/databases?' + qs({ targetId: id }));
        var want = (pref || cur || '').toLowerCase();
        // A connection made to master (always the case for an Azure SQL logical server) is not a database anyone wants to scan: start on the first real one.
        if (!pref && want === 'master') { var other = d.databases.filter(function (n) { return n.toLowerCase() !== 'master'; })[0]; if (other) want = other.toLowerCase(); }
        dSel.innerHTML = d.databases.map(function (n) { return '<option' + (n.toLowerCase() === want ? ' selected' : '') + '>' + esc(n) + '</option>'; }).join('');
      } catch (e) { /* keep the connection's own database */ }
    }
    tSel.addEventListener('change', async function () { store('vishai-ins-target', tSel.value); await loadDbs(); keepUrl(); onChange(); });
    dSel.addEventListener('change', function () { keepUrl(); onChange(); });
    if (window.VAState) VAState.onPop(async function () { var t = VAState.get('targetId'); if (t) tSel.value = t; await loadDbs(VAState.get('db')); onChange(); });
    await loadDbs(url.get('db'));
    return { target: function () { return Number(tSel.value); }, db: function () { return dSel.value; }, name: function () { return tSel.options[tSel.selectedIndex] ? tSel.options[tSel.selectedIndex].text : ''; } };
  }

  function toConsole(sql, targetId, db) {
    try { sessionStorage.setItem('vishai-console-sql', sql); } catch (e) { /* ignore */ }
    location.href = '/Monitor/Console?' + qs({ targetId: targetId, db: db });
  }

  // ---------------------------------------------------------------- score ring + category bars + trend
  function ring(score, grade) {
    var r = 56, c = 2 * Math.PI * r, off = c * (1 - Math.max(0, Math.min(100, score)) / 100);
    return '<div class="ins-score grade-' + esc(grade) + '"><svg width="132" height="132" viewBox="0 0 132 132"><circle class="ring-bg" cx="66" cy="66" r="' + r + '" fill="none" stroke-width="12"/>' +
      '<circle class="ring" cx="66" cy="66" r="' + r + '" fill="none" stroke-width="12" stroke-dasharray="' + c.toFixed(1) + '" stroke-dashoffset="' + off.toFixed(1) + '"/></svg>' +
      '<div class="num"><b>' + score + '</b><span>Grade ' + esc(grade) + '</span></div></div>';
  }
  function bars(scores, labels) {
    return Object.keys(scores).map(function (k) {
      var v = scores[k], cls = v >= 85 ? '' : v >= 60 ? 'mid' : 'low';
      return '<div class="mb-2"><div class="d-flex justify-content-between small"><span>' + esc(labels[k] || k) + '</span><span class="text-muted">' + v + '</span></div><div class="cat-bar"><i class="' + cls + '" style="width:' + Math.max(2, v) + '%"></i></div></div>';
    }).join('');
  }
  function trend(runs) {
    var pts = runs.filter(function (r) { return r.status === 'Completed' && r.score !== null; }).slice(0, 20).reverse();
    if (pts.length < 2) return '<div class="text-muted small">Run it again later to see the trend.</div>';
    return '<div class="trend" title="Score over the last runs">' + pts.map(function (r) { return '<i style="height:' + Math.max(4, r.score * 0.44) + 'px" title="' + r.score + ' · ' + esc(when(r.createdUtc)) + '"></i>'; }).join('') + '</div>';
  }

  function findingCard(f, o) {
    var script = f.script || f.sql || '';
    var h = '<div class="card finding f-' + esc(f.severity) + ' mb-2"><div class="card-body py-2 px-3">';
    h += '<div class="d-flex flex-wrap align-items-center gap-2"><span class="sev sev-' + esc(f.severity) + '">' + esc(SEV[f.severity] || f.severity) + '</span>' +
      '<span class="badge text-bg-light border">' + esc(f.category) + '</span><span class="fw-semibold">' + esc(f.title) + '</span></div>';
    if (f.detail) h += '<div class="small mt-1">' + esc(f.detail) + '</div>';
    if (f.evidence) h += '<div class="small text-muted mt-1"><b>Evidence:</b> ' + esc(f.evidence) + '</div>';
    if (f.impact) h += '<div class="small mt-1"><b>Benefit:</b> ' + esc(f.impact) + '</div>';
    var act = f.action || f.suggestion;
    if (act) h += '<div class="small mt-1"><b>What to do:</b> ' + esc(act) + '</div>';
    if (f.count != null && f.total) h += '<div class="small text-muted mt-1">' + Number(f.count).toLocaleString() + ' of ' + Number(f.total).toLocaleString() + ' affected</div>';
    if (script) {
      h += '<details class="mt-2"><summary class="small">' + esc(o.scriptLabel) + '</summary><pre class="sql-view mt-2 mb-1">' + esc(script) + '</pre>';
      if (f.scriptNote) h += '<div class="small text-warning-emphasis mb-1">' + esc(f.scriptNote) + '</div>';
      h += '<button class="btn btn-sm btn-outline-secondary me-1 no-busy" data-copy-text="' + esc(script) + '">Copy</button>' +
        '<button class="btn btn-sm btn-outline-primary no-busy" data-console="' + esc(f.id) + '">Open in console</button></details>';
    }
    // a repeated value the engine could not explain: the DBA can say it is fine, or name the real key, and the next scan obeys
    if (f.category === 'uniqueness' && f.table && f.severity !== 'info') {
      h += '<div class="mt-2 d-flex flex-wrap gap-2">' +
        (f.column ? '<button class="btn btn-sm btn-outline-success no-busy" data-hint="ignore" data-fid="' + esc(f.id) + '" title="Stop reporting repeats in this column">✓ This repeat is fine</button>' : '<button class="btn btn-sm btn-outline-success no-busy" data-hint="ignore-table" data-fid="' + esc(f.id) + '">✓ Skip this table</button>') +
        '<button class="btn btn-sm btn-outline-primary no-busy" data-hint="key" data-fid="' + esc(f.id) + '" title="Name the columns that together identify one row">🔑 Declare the real key…</button></div>';
    }
    return h + '</div></div>';
  }

  // Poll one run until it ends. onTick gets the run row; resolves with the final run.
  function poll(id, onTick) {
    return new Promise(function (resolve, reject) {
      var tries = 0;
      (async function tick() {
        try {
          var r = await iapi('/runs/' + id);
          if (onTick) onTick(r);
          if (r.status === 'Completed' || r.status === 'Failed') return resolve(r);
          if (++tries > 450) return reject(new Error('Still running after 15 minutes. It continues in the background: reload to see the result.'));
          setTimeout(tick, 2000);
        } catch (e) { reject(e); }
      })();
    });
  }

  function historyList(runs, activeId) {
    if (!runs.length) return '<div class="text-muted small p-2">No runs yet for this database.</div>';
    return runs.map(function (r) {
      var badge = r.status === 'Completed' ? '<span class="badge ' + (r.score >= 80 ? 'text-bg-success' : r.score >= 55 ? 'text-bg-warning' : 'text-bg-danger') + '">' + r.score + '</span>'
        : r.status === 'Failed' ? '<span class="badge text-bg-danger">failed</span>' : '<span class="badge text-bg-secondary">' + esc(r.status) + '</span>';
      return '<div class="d-flex align-items-center gap-2 py-1 border-bottom' + (r.id === activeId ? ' fw-semibold' : '') + '"><a href="#" class="flex-grow-1 text-decoration-none small" data-run="' + r.id + '">' + esc(when(r.createdUtc)) + '<br><span class="text-muted">' + esc(r.databaseName || '') + '</span></a>' + badge +
        '<button class="btn btn-sm btn-link text-danger p-0 no-busy" data-del-run="' + r.id + '" title="Delete this run">✕</button></div>';
    }).join('');
  }

  // ---------------------------------------------------------------- shared page for quality + advisor
  function runPage(root, cfg) {
    var P = null, runs = [], current = null, filterSev = '', filterCat = '', activeId = null;
    var out = $('#r-out', root), hist = $('#r-history', root), btn = $('#r-run', root), msg = $('#r-msg', root), trendEl = $('#r-trend', root);
    var findingsById = {};

    function render(run) {
      current = run; activeId = run.id;
      var rep = run.report;
      if (run.status === 'Failed') { out.innerHTML = M.alertBox('danger', '<b>The run failed.</b> ' + esc(run.error || '')); return; }
      if (run.status !== 'Completed' || !rep) { out.innerHTML = '<div class="card p-4 text-center"><div class="spinner-border text-primary mx-auto mb-2"></div><div>' + esc(cfg.working) + ' <span class="text-muted">(' + esc(run.status) + ')</span></div><div class="small text-muted mt-1">It runs on the server: you can leave this page and come back.</div></div>'; return; }
      findingsById = {};
      rep.findings.forEach(function (f) { findingsById[f.id] = f; });
      var counts = { crit: 0, warn: 0, info: 0 };
      rep.findings.forEach(function (f) { counts[f.severity] = (counts[f.severity] || 0) + 1; });
      var cats = Array.from(new Set(rep.findings.map(function (f) { return f.category; })));
      var h = '<div class="card p-3 mb-3"><div class="row g-3 align-items-center"><div class="col-auto">' + ring(rep.score, rep.grade) + '</div>' +
        '<div class="col"><div class="fw-semibold mb-1">' + esc(rep.summary) + '</div><div class="small text-muted mb-2">' + esc(run.targetName) + ' · ' + esc(run.databaseName || '') + (rep.platform ? ' · ' + esc(rep.platform) : '') + ' · ' + esc(when(run.createdUtc)) + ' · ' + (run.durationMs / 1000).toFixed(1) + ' s</div>' +
        '<div class="d-flex flex-wrap gap-2"><span class="sev sev-crit">' + counts.crit + ' critical</span><span class="sev sev-warn">' + counts.warn + ' warnings</span><span class="sev sev-info">' + counts.info + ' notes</span>' +
        cfg.extraStats(rep) + '</div></div>' +
        '<div class="col-lg-4">' + bars(rep.categoryScores, cfg.labels) + '</div></div>';
      var metrics = rep.metrics ? Object.keys(rep.metrics) : [];
      if (metrics.length) h += '<div class="mt-2 small text-muted">' + metrics.map(function (k) { return '<span class="me-3"><b>' + esc(k) + ':</b> ' + esc(rep.metrics[k]) + '</span>'; }).join('') + '</div>';
      h += '</div>';
      if (rep.notes && rep.notes.length) h += '<details class="mb-3"><summary class="small text-muted">' + rep.notes.length + ' note(s) about what was skipped or limited</summary><ul class="small mb-0">' + rep.notes.map(function (n) { return '<li>' + esc(n) + '</li>'; }).join('') + '</ul></details>';
      h += '<div class="d-flex flex-wrap gap-2 align-items-center mb-2"><span class="chip' + (filterSev === '' ? ' on' : '') + '" data-sev="">All (' + rep.findings.length + ')</span>' +
        ['crit', 'warn', 'info'].map(function (s) { return '<span class="chip' + (filterSev === s ? ' on' : '') + '" data-sev="' + s + '">' + SEV[s] + ' (' + counts[s] + ')</span>'; }).join('') +
        '<select class="form-select form-select-sm w-auto ms-auto" id="r-cat"><option value="">All categories</option>' + cats.map(function (c) { return '<option' + (c === filterCat ? ' selected' : '') + ' value="' + esc(c) + '">' + esc(cfg.labels[c] || c) + '</option>'; }).join('') + '</select></div>';
      var shown = rep.findings.filter(function (f) { return (!filterSev || f.severity === filterSev) && (!filterCat || f.category === filterCat); });
      if (!rep.findings.length) h += M.alertBox('success', '<b>Nothing to fix.</b> ' + esc(cfg.clean));
      else if (!shown.length) h += '<div class="text-muted small p-2">No findings match this filter.</div>';
      h += shown.map(function (f) { return findingCard(f, cfg); }).join('');
      if (rep.findings.length) h = h.replace('<select class="form-select form-select-sm w-auto ms-auto" id="r-cat">', aiButton('r-ask-ai', 'Ask Claude to prioritise') + '<select class="form-select form-select-sm w-auto ms-2" id="r-cat">');
      out.innerHTML = h;
      var ask = $('#r-ask-ai', out);
      if (ask) ask.addEventListener('click', function () {
        var lines = rep.findings.slice(0, 40).map(function (f, i) { return (i + 1) + '. [' + (SEV[f.severity] || f.severity) + '] ' + f.title + (f.detail ? ' - ' + String(f.detail).slice(0, 240) : '') + (f.script ? '\n   Proposed script: ' + String(f.script).slice(0, 400) : ''); });
        askBrowser('You are a senior SQL Server DBA. Below are rule-based findings (counts and object names only, no data) from a ' + cfg.kind + ' scan of database "' + (run.databaseName || '') + '" on ' + (run.targetName || 'a server') +
          '. Score ' + rep.score + '/100. Rank what to fix first, explain the risk in plain words, and review each proposed script for safety before I run it.\n\n' + lines.join('\n'), ask);
      });
    }

    async function refreshHistory() {
      if (!P) return;
      try {
        runs = await iapi('/runs?' + qs({ kind: cfg.kind, targetId: P.target(), database: P.db(), take: 30 }));
        hist.innerHTML = historyList(runs, activeId);
        trendEl.innerHTML = trend(runs);
      } catch (e) { hist.innerHTML = M.alertBox('danger', esc(e.message)); }
    }

    async function open(id) {
      try { var r = await iapi('/runs/' + id); render(r); hist.innerHTML = historyList(runs, id); if (r.status === 'Queued' || r.status === 'Running') watch(id); } catch (e) { out.innerHTML = M.alertBox('danger', esc(e.message)); }
    }
    function watch(id) {
      btn.disabled = true; btn.classList.add('is-busy');
      poll(id, function (r) { if (activeId === id) render(r); }).then(function (r) { render(r); }).catch(function (e) { msg.innerHTML = M.alertBox('danger', esc(e.message)); })
        .then(function () { btn.disabled = false; btn.classList.remove('is-busy'); refreshHistory(); });
    }

    async function start() {
      msg.innerHTML = '';
      try {
        var r = await iapi('/runs/start', { kind: cfg.kind, targetId: P.target(), database: P.db() });
        activeId = r.Id || r.id;
        out.innerHTML = '<div class="card p-4 text-center"><div class="spinner-border text-primary mx-auto mb-2"></div><div>' + esc(cfg.working) + '</div></div>';
        watch(activeId); refreshHistory();
      } catch (e) { msg.innerHTML = M.alertBox('danger', esc(e.message)); }
    }

    root.addEventListener('click', function (e) {
      var sev = e.target.closest('[data-sev]'); if (sev && current) { filterSev = sev.getAttribute('data-sev'); render(current); return; }
      var run = e.target.closest('[data-run]'); if (run) { e.preventDefault(); open(Number(run.getAttribute('data-run'))); return; }
      var del = e.target.closest('[data-del-run]');
      if (del) { var id = Number(del.getAttribute('data-del-run')); if (confirm('Delete this run?')) iapi('/runs/delete', { id: id }).then(function () { if (activeId === id) { out.innerHTML = ''; activeId = null; } refreshHistory(); }).catch(function (x) { alert(x.message); }); return; }
      var c = e.target.closest('[data-console]');
      if (c && current) { var f = findingsById[c.getAttribute('data-console')]; if (f) toConsole(f.script || f.sql || '', current.targetId, current.databaseName || P.db()); }
      var hb = e.target.closest('[data-hint]');
      if (hb && current) {
        var hf = findingsById[hb.getAttribute('data-fid')], mode = hb.getAttribute('data-hint'); if (!hf) return;
        var hbody = { targetId: current.targetId, database: current.databaseName || P.db(), table: hf.table, column: mode === 'ignore' ? hf.column : null, mode: mode === 'key' ? 'key' : 'ignore' };
        if (mode === 'key') {
          var cols = prompt('Which columns TOGETHER identify one row in ' + hf.table + '?\nComma separated, for example: Sku, PriceListId', hf.column || ''); if (!cols) return;
          hbody.keyColumns = cols.split(',').map(function (x) { return x.trim(); }).filter(Boolean);
        }
        hb.disabled = true;
        iapi('/rules/hints', hbody).then(function () { hb.outerHTML = '<span class="small text-success">Saved. The next scan will follow it.</span>'; if (window.dispatchEvent) window.dispatchEvent(new Event('va-hints-changed')); }).catch(function (x) { hb.disabled = false; alert(x.message); });
      }
    });
    root.addEventListener('change', function (e) { if (e.target.id === 'r-cat' && current) { filterCat = e.target.value; render(current); } });
    btn.addEventListener('click', start);

    (async function init() {
      try {
        P = await picker(root, function () { activeId = null; out.innerHTML = ''; refreshHistory(); });
        if (!P) { msg.innerHTML = M.alertBox('info', 'Add a database first on the <a href="/Databases">Databases</a> page.'); btn.disabled = true; return; }
        await refreshHistory();
        var latest = runs.filter(function (r) { return r.status === 'Completed' || r.status === 'Running' || r.status === 'Queued'; })[0];
        if (latest) open(latest.id);
        if (cfg.onReady) cfg.onReady(P);
      } catch (e) { msg.innerHTML = M.alertBox('danger', esc(e.message)); }
    })();
    return { picker: function () { return P; } };
  }

  // ---------------------------------------------------------------- Data Quality page
  function qualityPage(root) {
    var ctl = runPage(root, {
      kind: 'quality', working: 'Scanning the database…', scriptLabel: 'Query to inspect the rows', clean: 'No data quality problems were found by the checks that ran.',
      labels: { structure: 'Structure', integrity: 'Integrity', completeness: 'Completeness', validity: 'Validity', uniqueness: 'Uniqueness', freshness: 'Freshness', custom: 'Your rules' },
      extraStats: function (rep) { return '<span class="badge text-bg-light border">' + rep.tablesProfiled + ' of ' + rep.tablesTotal + ' tables profiled</span><span class="badge text-bg-light border">' + Number(rep.rowsSampled).toLocaleString() + ' rows sampled</span>' + (rep.rulesRun ? '<span class="badge text-bg-light border">' + rep.rulesRun + ' rules</span>' : ''); },
      onReady: function () { loadRules(); loadHints(); }
    });
    var rulesBox = $('#q-rules', root), form = $('#q-rule-form', root), formMsg = $('#q-rule-msg', root), editing = 0, ruleCache = [];
    function P() { return ctl.picker(); }
    root.addEventListener('change', function (e) { if (e.target.id === 'ins-target' || e.target.id === 'ins-db') setTimeout(function () { loadRules(); loadHints(); }, 300); });
    var hintsBox = $('#q-hints', root);
    async function loadHints() {
      if (!P() || !hintsBox) return;
      try {
        var list = await iapi('/rules/hints?' + qs({ targetId: P().target(), database: P().db() }));
        hintsBox.innerHTML = !list.length ? '<div class="text-muted small">No decisions yet.</div>' : list.map(function (h) {
          var what = h.mode === 'key' ? '🔑 <b>' + esc(h.tableName) + '</b> is identified by (' + esc(h.keyColumns) + ')' : h.columnName ? '✓ <b>' + esc(h.tableName) + '.' + esc(h.columnName) + '</b> may repeat' : '✓ <b>' + esc(h.tableName) + '</b> is not checked for repeats';
          return '<div class="d-flex align-items-center gap-2 py-1 border-bottom small"><div class="flex-grow-1">' + what + '<div class="text-muted">' + esc(h.createdBy || '') + '</div></div><button class="btn btn-sm btn-outline-danger no-busy" data-del-hint="' + h.id + '">Remove</button></div>';
        }).join('');
      } catch (e) { hintsBox.innerHTML = M.alertBox('danger', esc(e.message)); }
    }
    if (hintsBox) hintsBox.addEventListener('click', async function (e) {
      var d = e.target.closest('[data-del-hint]'); if (!d) return;
      try { await iapi('/rules/hints/delete', { id: Number(d.getAttribute('data-del-hint')) }); loadHints(); } catch (x) { alert(x.message); }
    });
    window.addEventListener('va-hints-changed', function () { setTimeout(loadHints, 300); });

    async function loadRules() {
      if (!P()) return;
      try {
        ruleCache = await iapi('/rules?' + qs({ targetId: P().target(), database: P().db() }));
        rulesBox.innerHTML = !ruleCache.length ? '<div class="text-muted small p-2">No rules yet. Rules run with every scan.</div>' :
          ruleCache.map(function (r) {
            var state = r.lastError ? '<span class="badge text-bg-secondary" title="' + esc(r.lastError) + '">error</span>' : r.lastViolations == null ? '<span class="badge text-bg-light border">not run</span>' :
              r.lastViolations > r.maxViolations ? '<span class="badge text-bg-danger">' + Number(r.lastViolations).toLocaleString() + ' violations</span>' : '<span class="badge text-bg-success">passing</span>';
            return '<div class="d-flex align-items-center gap-2 py-2 border-bottom"><div class="flex-grow-1"><div class="fw-semibold small">' + esc(r.name) + (r.enabled ? '' : ' <span class="text-muted">(off)</span>') + '</div><div class="small text-muted">' + esc(r.description || '') + '</div></div>' +
              '<span class="sev sev-' + esc(r.severity) + '">' + esc(SEV[r.severity] || r.severity) + '</span>' + state +
              '<button class="btn btn-sm btn-outline-secondary no-busy" data-edit-rule="' + r.id + '">Edit</button><button class="btn btn-sm btn-outline-danger no-busy" data-del-rule="' + r.id + '">Delete</button></div>';
          }).join('');
      } catch (e) { rulesBox.innerHTML = M.alertBox('danger', esc(e.message)); }
    }
    function fill(r) {
      editing = r ? r.id : 0;
      $('#q-r-name', root).value = r ? r.name : ''; $('#q-r-desc', root).value = r ? (r.description || '') : '';
      $('#q-r-sql', root).value = r ? r.sql : ''; $('#q-r-sev', root).value = r ? r.severity : 'warn'; $('#q-r-max', root).value = r ? r.maxViolations : 0;
      $('#q-r-on', root).checked = r ? r.enabled : true; $('#q-r-title', root).textContent = r ? 'Edit rule' : 'New rule'; formMsg.innerHTML = '';
    }
    function body() {
      return { id: editing || null, targetId: P().target(), database: P().db(), name: $('#q-r-name', root).value, description: $('#q-r-desc', root).value, sql: $('#q-r-sql', root).value,
        severity: $('#q-r-sev', root).value, maxViolations: Number($('#q-r-max', root).value || 0), enabled: $('#q-r-on', root).checked };
    }
    $('#q-r-test', root).addEventListener('click', async function () {
      formMsg.innerHTML = '<span class="text-muted small">Testing…</span>';
      try {
        var r = await iapi('/rules/test', { targetId: P().target(), database: P().db(), sql: $('#q-r-sql', root).value });
        if (r.error) { formMsg.innerHTML = M.alertBox('danger', esc(r.error)); return; }
        var max = Number($('#q-r-max', root).value || 0);
        formMsg.innerHTML = M.alertBox(r.violations > max ? 'warning' : 'success', '<b>' + Number(r.violations).toLocaleString() + '</b> violation(s) in ' + r.durationMs + ' ms. ' + (r.violations > max ? 'This rule would raise a finding.' : 'This rule passes.')) +
          (r.sample && r.sample.rows.length ? '<div class="card">' + M.renderTable(r.sample) + '</div>' : '');
      } catch (e) { formMsg.innerHTML = M.alertBox('danger', esc(e.message)); }
    });
    $('#q-r-save', root).addEventListener('click', async function () {
      try { await iapi('/rules/save', body()); fill(null); loadRules(); formMsg.innerHTML = M.alertBox('success', 'Rule saved. It runs with the next scan.'); }
      catch (e) { formMsg.innerHTML = M.alertBox('danger', esc(e.message)); }
    });
    $('#q-r-new', root).addEventListener('click', function () { fill(null); });
    rulesBox.addEventListener('click', async function (e) {
      var ed = e.target.closest('[data-edit-rule]'), del = e.target.closest('[data-del-rule]');
      if (ed) fill(ruleCache.filter(function (r) { return r.id === Number(ed.getAttribute('data-edit-rule')); })[0]);
      if (del && confirm('Delete this rule?')) { try { await iapi('/rules/delete', { id: Number(del.getAttribute('data-del-rule')) }); loadRules(); } catch (x) { alert(x.message); } }
    });
    $('#q-r-ex', root).addEventListener('change', function (e) {
      var v = e.target.value; e.target.value = ''; if (!v) return;
      var ex = RULE_EXAMPLES[Number(v)]; $('#q-r-name', root).value = ex[0]; $('#q-r-sql', root).value = ex[1]; $('#q-r-desc', root).value = ex[2];
    });
    $('#q-r-ex', root).innerHTML = '<option value="">Start from an example…</option>' + RULE_EXAMPLES.map(function (x, i) { return '<option value="' + i + '">' + esc(x[0]) + '</option>'; }).join('');
    fill(null);
  }
  var RULE_EXAMPLES = [
    ['Orders without order lines', 'SELECT COUNT(*) FROM dbo.Orders o WHERE NOT EXISTS (SELECT 1 FROM dbo.OrderLines l WHERE l.OrderId = o.Id)', 'Every order should have at least one line. Replace the table and column names with yours.'],
    ['Duplicate e-mail addresses', 'SELECT COUNT(*) FROM (SELECT Email FROM dbo.Customers WHERE Email IS NOT NULL GROUP BY Email HAVING COUNT(*) > 1) d', 'Customers must not share an e-mail address.'],
    ['Records created in the future', 'SELECT COUNT(*) FROM dbo.Orders WHERE CreatedDate > DATEADD(DAY, 1, SYSDATETIME())', 'A created date after today points to a clock or time-zone problem.'],
    ['Negative stock', 'SELECT COUNT(*) FROM dbo.Inventory WHERE QuantityOnHand < 0', 'Stock levels should never be negative.']
  ];

  // ---------------------------------------------------------------- Performance Advisor page
  function advisorPage(root) {
    runPage(root, {
      kind: 'advisor', working: 'Reviewing indexes, queries, waits and settings…', scriptLabel: 'Script to review (the advisor never runs it)', clean: 'The advisor found nothing to improve with the checks that ran.',
      labels: { index: 'Indexes', query: 'Queries', waits: 'Waits', io: 'Storage IO', maintenance: 'Maintenance', configuration: 'Configuration', blocking: 'Blocking', querystore: 'Query Store' },
      extraStats: function () { return ''; }
    });
  }

  // ---------------------------------------------------------------- AI Query Assistant page
  function assistantPage(root) {
    var P = null, schema = null, last = null, lastError = '', busy = false;
    var q = $('#as-q', root), sql = $('#as-sql', root), msg = $('#as-msg', root), out = $('#as-out', root);

    function recent() { try { return JSON.parse(store('vishai-assist-recent') || '[]'); } catch (e) { return []; } }
    function pushRecent(text) {
      var r = recent().filter(function (x) { return x !== text; }); r.unshift(text); store('vishai-assist-recent', JSON.stringify(r.slice(0, 12))); drawRecent();
    }
    function drawRecent() {
      var r = recent();
      $('#as-recent', root).innerHTML = r.length ? r.map(function (t, i) { return '<div class="small py-1 border-bottom"><a href="#" data-recent="' + i + '" class="text-decoration-none">' + esc(t.length > 90 ? t.slice(0, 90) + '…' : t) + '</a></div>'; }).join('') : '<div class="text-muted small">Your recent questions appear here (kept in this browser only).</div>';
    }

    async function loadSchema() {
      var box = $('#as-schema', root); box.innerHTML = '<div class="text-muted small">Loading…</div>'; schema = null;
      try {
        schema = await iapi('/schema?' + qs({ targetId: P.target(), database: P.db() }));
        drawSchema(''); drawExamples();
      } catch (e) { box.innerHTML = M.alertBox('danger', esc(e.message)); }
    }
    function drawSchema(filter) {
      if (!schema) return;
      var f = filter.toLowerCase();
      var list = schema.tables.filter(function (t) { return !f || (t.schema + '.' + t.name).toLowerCase().indexOf(f) >= 0 || t.columns.some(function (c) { return c.name.toLowerCase().indexOf(f) >= 0; }); }).slice(0, 150);
      $('#as-schema', root).innerHTML = '<div class="text-muted small mb-1">' + schema.tables.length + ' tables' + (schema.truncated ? ' (first part of a large schema)' : '') + '. Click to mention one.</div>' +
        list.map(function (t) {
          return '<details><summary class="tbl">' + esc(t.schema + '.' + t.name) + ' <span class="text-muted">~' + Number(t.rows).toLocaleString() + '</span></summary><div class="ps-3 small text-muted">' +
            t.columns.map(function (c) { return esc(c.name) + ' <span class="opacity-75">' + esc(c.type) + (c.pk ? ' 🔑' : '') + '</span>'; }).join('<br>') + '</div><a href="#" class="small ps-3" data-mention="' + esc(t.schema + '.' + t.name) + '">use in question</a></details>';
        }).join('');
    }
    function drawExamples() {
      var box = $('#as-examples', root); if (!schema || !schema.tables.length) { box.innerHTML = ''; return; }
      var t = schema.tables.slice().sort(function (a, b) { return b.rows - a.rows; })[0], ex = [];
      var date = t.columns.filter(function (c) { return /date|time/i.test(c.type) && /creat|modif|updat|date|time/i.test(c.name); })[0];
      var text = t.columns.filter(function (c) { return /char/i.test(c.type) && !/id$/i.test(c.name); })[0];
      ex.push('Show the 20 newest rows in ' + t.schema + '.' + t.name);
      if (date) ex.push('How many rows are added to ' + t.name + ' per month over the last 12 months (by ' + date.name + ')?');
      if (text) ex.push('Which ' + text.name + ' values appear most often in ' + t.name + ', top 15?');
      ex.push('Count the rows in ' + t.schema + '.' + t.name + ' where any column is empty or NULL');
      box.innerHTML = ex.map(function (x) { return '<span class="chip me-1 mb-1" data-example="' + esc(x) + '">' + esc(x.length > 70 ? x.slice(0, 70) + '…' : x) + '</span>'; }).join('');
    }

    function showResult(r, mode) {
      last = r; lastError = '';
      show($('#as-result', root), true);
      sql.value = r.sql || '';
      var badges = '';
      badges += r.safe ? '<span class="badge text-bg-success">Read-only ✔</span>' : '<span class="badge text-bg-danger" title="' + esc(r.safetyNote || '') + '">Not runnable</span>';
      if (r.valid === true) badges += ' <span class="badge text-bg-success">Compiles on this database ✔</span>';
      else if (r.valid === false) badges += ' <span class="badge text-bg-warning" title="' + esc(r.validationMessage || '') + '">Does not compile</span>';
      badges += ' <span class="badge text-bg-light border">Confidence: ' + esc(r.confidence) + '</span> <span class="badge text-bg-light border">' + esc(r.model || '') + '</span>';
      $('#as-badges', root).innerHTML = badges;
      var h = '';
      if (r.explanation) h += '<div class="mb-2">' + esc(r.explanation) + '</div>';
      if (!r.safe && r.safetyNote) h += M.alertBox('danger', esc(r.safetyNote));
      if (r.valid === false) h += M.alertBox('warning', '<b>The database rejected this query:</b> ' + esc(r.validationMessage || '') + ' You can ask the assistant to fix it.');
      if (r.assumptions && r.assumptions.length) h += '<div class="small"><b>Assumptions:</b><ul class="mb-1">' + r.assumptions.map(function (a) { return '<li>' + esc(a) + '</li>'; }).join('') + '</ul></div>';
      if (r.warnings && r.warnings.length) h += '<div class="small text-warning-emphasis"><b>Heads-up:</b><ul class="mb-1">' + r.warnings.map(function (a) { return '<li>' + esc(a) + '</li>'; }).join('') + '</ul></div>';
      if (r.columns && r.columns.length) h += '<div class="small text-muted">Returns: ' + r.columns.map(esc).join(', ') + '</div>';
      $('#as-notes', root).innerHTML = h;
      $('#as-run', root).disabled = !r.safe || !r.sql;
      $('#as-fix', root).classList.toggle('d-none', !(r.valid === false));
      if (r.valid === false) lastError = r.validationMessage || '';
      $('#as-save', root).disabled = !r.safe || !r.sql || P.target() <= 0;
      $('#as-save', root).title = P.target() <= 0 ? 'Reports run on registered databases. Register this one on the Databases page first.' : '';
      out.innerHTML = '';
    }

    async function ask(mode, request, withSql, error) {
      if (busy) return; busy = true; msg.innerHTML = '';
      var btns = $('#as-go', root); btns.disabled = true; btns.classList.add('is-busy');
      try {
        var r = await iapi('/assistant', { targetId: P.target(), database: P.db(), mode: mode, request: request, sql: withSql ? sql.value : null, error: error || null });
        showResult(r, mode);
        if (mode === 'generate' && request) pushRecent(request);
      } catch (e) { msg.innerHTML = M.alertBox('danger', esc(e.message)); }
      busy = false; btns.disabled = false; btns.classList.remove('is-busy');
    }

    async function run() {
      var text = sql.value.trim(); if (!text) return;
      var b = $('#as-run', root); b.disabled = true; out.innerHTML = '<div class="text-muted small p-2">Running (read-only)…</div>';
      try {
        var r = await mapi('/console', { targetId: P.target(), database: P.db(), sql: text, allowChanges: false });
        var h = '';
        if (r.blocked) h += M.alertBox('warning', '<b>Not run.</b> ' + esc(r.blocked));
        if (r.error) { lastError = r.error; h += M.alertBox('danger', esc(r.error)); $('#as-fix', root).classList.remove('d-none'); }
        if (!r.blocked && !r.error) h += '<div class="small text-muted mb-2">' + r.sets.length + ' result set(s) · ' + r.durationMs + ' ms · read-only, nothing is saved</div>';
        (r.sets || []).forEach(function (s, i) { h += '<div class="card mb-3"><div class="card-header small fw-semibold">Result ' + (i + 1) + ' <span class="text-muted">(' + s.rows.length.toLocaleString() + ' rows)</span></div>' + M.renderTable(s) + '</div>'; });
        out.innerHTML = h;
      } catch (e) { out.innerHTML = M.alertBox('danger', esc(e.message)); }
      b.disabled = false;
    }

    $('#as-go', root).addEventListener('click', function () { ask(last && sql.value.trim() && $('#as-refine-mode', root).checked ? 'refine' : 'generate', q.value.trim(), $('#as-refine-mode', root).checked); });
    q.addEventListener('keydown', function (e) { if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') { e.preventDefault(); $('#as-go', root).click(); } });
    $('#as-run', root).addEventListener('click', run);
    sql.addEventListener('keydown', function (e) { if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') { e.preventDefault(); run(); } });
    sql.addEventListener('input', function () { var ok = sql.value.trim().length > 0; $('#as-run', root).disabled = !ok; });
    $('#as-copy', root).addEventListener('click', function (e) { M.copy(sql.value); e.target.textContent = 'Copied ✔'; setTimeout(function () { e.target.textContent = 'Copy'; }, 1500); });
    function schemaText() {
      if (!schema) return '(schema not loaded)';
      var words = (q.value + ' ' + sql.value).toLowerCase();
      var tbl = schema.tables.slice().sort(function (a, b) {
        var am = words.indexOf(a.name.toLowerCase()) >= 0 ? 1 : 0, bm = words.indexOf(b.name.toLowerCase()) >= 0 ? 1 : 0; return (bm - am) || (b.rows - a.rows); }).slice(0, 40);
      return tbl.map(function (t) { return t.schema + '.' + t.name + '(' + t.columns.slice(0, 30).map(function (c) { return c.name + ' ' + c.type + (c.pk ? ' PK' : ''); }).join(', ') + ')'; }).join('\n');
    }
    $('#as-browser', root).addEventListener('click', function (e) {
      var haveSql = sql.value.trim().length > 0 && last;
      var task = haveSql ? (lastError ? 'Fix this query. It failed with: ' + lastError : 'Explain and, if you see problems, improve this query. ' + (q.value.trim() ? 'My request: ' + q.value.trim() : '')) : 'Write the query for this request: ' + q.value.trim();
      if (!haveSql && !q.value.trim()) { msg.innerHTML = M.alertBox('info', 'Type what you want to find out first.'); return; }
      askBrowser('You are a senior SQL Server developer. ' + task + '\n\nRules: one read-only SELECT (no INSERT/UPDATE/DELETE/DDL/EXEC), T-SQL for SQL Server, use only these tables and columns (names only, no data is shared):\n' + schemaText() + (haveSql ? '\n\nCurrent query:\n' + sql.value : '') + '\n\nReply with the SQL in one code block and a short explanation.', e.currentTarget);
    });
    $('#as-explain', root).addEventListener('click', function () { ask('explain', '', true); });
    $('#as-fix', root).addEventListener('click', function () { ask('fix', '', true, lastError); });
    $('#as-console', root).addEventListener('click', function () { toConsole(sql.value, P.target(), P.db()); });
    $('#as-save', root).addEventListener('click', function () {
      var name = (q.value.trim() || 'Assistant query').slice(0, 80);
      location.href = '/Reports/Edit?' + qs({ name: name, db: P.target(), sql: sql.value });
    });
    $('#as-filter', root).addEventListener('input', function (e) { drawSchema(e.target.value); });
    root.addEventListener('click', function (e) {
      var ex = e.target.closest('[data-example]'); if (ex) { q.value = ex.getAttribute('data-example'); q.focus(); }
      var m = e.target.closest('[data-mention]'); if (m) { e.preventDefault(); q.value = (q.value ? q.value + ' ' : '') + m.getAttribute('data-mention'); q.focus(); }
      var rc = e.target.closest('[data-recent]'); if (rc) { e.preventDefault(); q.value = recent()[Number(rc.getAttribute('data-recent'))] || q.value; q.focus(); }
    });

    (async function init() {
      drawRecent();
      try {
        var st = await iapi('/status');
        if (!st.aiConfigured) $('#as-banner', root).innerHTML = M.alertBox('warning', '<b>The Anthropic API key is not set.</b> You can still use the <b>🌐 Ask Claude in browser</b> button, which uses your Claude website or browser extension. Add it under <a href="/Monitor/Settings">Monitor &amp; AI settings</a> to generate queries. You can still browse the schema.');
        P = await picker(root, function () { last = null; show($('#as-result', root), false); loadSchema(); });
        if (!P) { msg.innerHTML = M.alertBox('info', 'Add a database first on the <a href="/Databases">Databases</a> page.'); return; }
        loadSchema();
      } catch (e) { msg.innerHTML = M.alertBox('danger', esc(e.message)); }
    })();
  }

  window.VAMon.extra.quality = qualityPage;
  window.VAMon.extra.advisor = advisorPage;
  window.VAMon.extra.assistant = assistantPage;
})();
