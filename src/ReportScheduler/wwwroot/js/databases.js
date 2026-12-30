/* VishAi database health: every database of a server (or of all servers) as tiles or a list, with size, backups, log and a health verdict.
 * Used by the "Databases" tab of a server page and by /Monitor/Databases. Needs monitor.js (VAMon) and tile-layout.js (VATiles). */
(function () {
  'use strict';
  var M = window.VAMon; if (!M) return;
  var esc = M.esc, api = M.api, $ = M.$;
  var SYSTEM = ['master', 'model', 'msdb', 'tempdb'];
  var HEALTH = { crit: ['Critical', 'text-bg-danger'], warn: ['Warning', 'text-bg-warning'], ok: ['Healthy', 'text-bg-success'], ignored: ['Ignored', 'text-bg-secondary'] };
  var ORDER = { crit: 0, warn: 1, ok: 2, ignored: 3 };

  function num(v) { return v === null || v === undefined || v === '' || isNaN(Number(v)) ? null : Number(v); }
  function fmtSize(mb) {
    mb = num(mb); if (mb === null) return '–';
    if (mb >= 1048576) return (mb / 1048576).toFixed(2) + ' TB';
    if (mb >= 1024) return (mb / 1024).toFixed(mb >= 10240 ? 1 : 2) + ' GB';
    return mb.toFixed(mb >= 100 ? 0 : 1) + ' MB';
  }
  function ago(iso) { return iso ? M.ago(iso) : 'never'; }
  function bar(pct, warn, crit, title) {
    pct = num(pct); if (pct === null) return '';
    var cls = pct >= crit ? 'low' : pct >= warn ? 'mid' : '';
    return '<div class="cat-bar" title="' + esc(title || '') + '"><i class="' + cls + '" style="width:' + Math.max(2, Math.min(100, pct)) + '%"></i></div>';
  }
  function chip(health) { var h = HEALTH[health] || HEALTH.ok; return '<span class="badge ' + h[1] + '">' + h[0] + '</span>'; }

  // ---------------------------------------------------------------- one-click fixes for the warnings
  /** May this person run DBA actions here? The page says so (data-can-act, the same rule as the server); the server checks every run again. */
  function canAct() { return !!(M.openAction && document.querySelector('[data-can-act="1"]')); }
  function stamp() { var d = new Date(), p = function (n) { return (n < 10 ? '0' : '') + n; }; return d.getFullYear() + p(d.getMonth() + 1) + p(d.getDate()) + '_' + p(d.getHours()) + p(d.getMinutes()); }
  /** A backup file in the last folder this browser backed up to (remembered by dba.js), else nothing so the dialog asks. */
  function backupTarget(d, type) {
    var folder = ''; try { folder = localStorage.getItem('va-backup-folder') || ''; } catch (e) { /* ignore */ }
    if (!folder) return undefined;
    var url = /^https:\/\//i.test(folder), sep = url || folder.indexOf('/') >= 0 ? '/' : '\\';
    return folder.replace(/[\\/]+$/, '') + sep + String(d.name).replace(/[^A-Za-z0-9_.-]/g, '_') + '_' + type.toUpperCase() + '_' + stamp() + (type === 'Log' ? '.trn' : '.bak');
  }
  /** The repair for one warning: [action key, values, button text] or null (then the chip only explains). Nothing runs before the
   *  person has seen the T-SQL in the action dialog and confirmed it; Allow changes, the write gate and the audit apply as always. */
  function fixFor(d, f) {
    var db = { database: d.name }, full = d.recovery === 'FULL' || d.recovery === 'BULK_LOGGED';
    function backup(type) { return ['backup', Object.assign({ type: type, target: backupTarget(d, type) }, db), type === 'Log' ? 'Back up the log' : type === 'Differential' ? 'Differential backup' : 'Full backup']; }
    if (/^State is (OFFLINE|RECOVERY_PENDING)/i.test(f)) return ['set_online', db, 'Bring online'];
    if (/No full or differential backup/i.test(f)) return backup('Differential');
    if (/full backup/i.test(f)) return backup('Full');
    if (/log backup/i.test(f) && full) return backup('Log');
    if (/Transaction log \d+% full/i.test(f) && full) return backup('Log');
    if (/CHECKDB/i.test(f)) return ['checkdb', Object.assign({ mode: 'PHYSICAL_ONLY' }, db), 'Run CHECKDB'];
    if (/^AUTO_SHRINK is on/i.test(f)) return ['set_option', Object.assign({ option: 'AUTO_SHRINK', value: 'OFF' }, db), 'Turn AUTO_SHRINK off'];
    if (/^AUTO_CLOSE is on/i.test(f)) return ['set_option', Object.assign({ option: 'AUTO_CLOSE', value: 'OFF' }, db), 'Turn AUTO_CLOSE off'];
    if (/^PAGE_VERIFY is/i.test(f)) return ['set_option', Object.assign({ option: 'PAGE_VERIFY', value: 'CHECKSUM' }, db), 'Set PAGE_VERIFY to CHECKSUM'];
    if (/^Storage \d+% of the/i.test(f) && d.tier) return ['az_max_size', db, 'Raise the size limit'];
    return null;
  }
  /** One warning as a chip: a button with the fix when there is one, the CPU drill-down for load warnings, else plain text. */
  function findingChip(d, f) {
    var cls = 'srv-chip ' + (d.health === 'crit' ? 'crit' : 'warn');
    if (/^(CPU|Data IO|Log IO|Workers|Sessions)\b|^Log cannot truncate: ACTIVE_TRANSACTION/i.test(f) && canCpu(d))
      return '<a href="#" class="' + cls + ' text-decoration-none" ' + cpuAttrs(d) + ' title="See what is running and using the resources">' + esc(f) + ' ›</a>';
    var fx = canAct() ? fixFor(d, f) : null;
    if (fx) return '<button type="button" class="' + cls + ' srv-chip-btn no-busy" data-dbfix="' + esc(fx[0]) + '" data-dbfix-values="' + esc(JSON.stringify(fx[1])) + '" data-dbfix-target="' + esc(d.targetId) + '" title="' + esc(f) + ': ' + esc(fx[2]) + ' (you see the T-SQL before anything runs)">⚡ ' + esc(f) + '</button>';
    return '<span class="' + cls + '" title="' + esc(f) + '">' + esc(f) + '</span>';
  }

  // ---------------------------------------------------------------- tile
  function tile(d, maxMb, showServer) {
    var az = !!d.tier, size = num(d.sizeMb);
    var pct = size !== null && maxMb ? Math.max(2, size * 100 / maxMb) : 0;
    var meta = [];
    if (az) {
      meta.push(['Tier', esc([d.tier, d.objective].filter(Boolean).join(' · ') || '–')]);
      if (d.elasticPool) meta.push(['Elastic pool', esc(d.elasticPool) + (num(d.poolCpuPct) !== null ? ' · CPU ' + Math.round(d.poolCpuPct) + '% · storage ' + Math.round(d.poolStoragePct || 0) + '%' : '')]);
      if (num(d.maxSizeMb)) meta.push(['Storage limit', fmtSize(d.maxSizeMb) + (num(d.usedPct) !== null ? ' · ' + d.usedPct + '% used' : '')]);
      if (num(d.cpuPct) !== null) meta.push(['CPU / Data IO / Log IO', (canCpu(d) ? cpuLink(d, '<b>' + Math.round(d.cpuPct) + '%</b>') : Math.round(d.cpuPct) + '%') + ' · ' + Math.round(d.dataIoPct || 0) + '% · ' + Math.round(d.logWritePct || 0) + '%']);
      if (num(d.workersPct) !== null) meta.push(['Workers / Sessions', Math.round(d.workersPct) + '% · ' + Math.round(d.sessionsPct || 0) + '%']);
    } else {
      meta.push(['Data / Log', fmtSize(d.dataMb) + ' / ' + fmtSize(d.logMb)]);
      meta.push(['Recovery · compat', esc((d.recovery || '–') + ' · ' + (d.compatLevel || '–'))]);
      meta.push(['Last full backup', d.backupKnown === false ? '<span class="text-muted">unknown</span>' : ago(d.lastFull)]);
      meta.push(['Last log backup', d.backupKnown === false ? '<span class="text-muted">unknown</span>' : (d.recovery === 'SIMPLE' ? '<span class="text-muted">n/a (SIMPLE)</span>' : ago(d.lastLog))]);
      meta.push(['Last CHECKDB', d.lastCheckDb ? ago(d.lastCheckDb) : 'never']);
      if (num(d.logUsedPct) !== null) meta.push(['Log used', Math.round(d.logUsedPct) + '%']);
    }
    var findings = (d.findings || []).slice(0, 4).map(function (f) { return findingChip(d, f); }).join('') +
      ((d.findings || []).length > 4 ? '<span class="srv-chip">+' + (d.findings.length - 4) + '</span>' : '');
    var id = 'db-' + d.targetId + '-' + d.name;
    return '<div class="db-tile card p-3 h-100 health-' + esc(d.health) + '" data-tile-id="' + esc(id) + '">' +
      '<div class="d-flex justify-content-between align-items-start gap-2"><div style="min-width:0"><div class="fw-semibold text-truncate" title="' + esc(d.name) + '">' + selBox(d) + '🗄 ' + esc(d.name) + '</div>' +
      '<div class="small text-muted text-truncate">' + (showServer ? esc(d.serverName) + ' · ' : '') + esc(d.state) + (d.isReadOnly ? ' · read-only' : '') + '</div></div>' + chip(d.health) + '</div>' +
      '<div class="my-2"><div class="d-flex align-items-baseline justify-content-between"><span class="fs-4 fw-bold">' + fmtSize(d.sizeMb) + '</span><span class="small text-muted va-hide-s">' + (maxMb ? Math.round(pct) + '% of the largest' : '') + '</span></div>' +
      '<div class="cat-bar"><i style="width:' + pct + '%;background:var(--va-1)"></i></div>' +
      (az && num(d.usedPct) !== null ? '<div class="small text-muted mt-1">Storage limit</div>' + bar(d.usedPct, 80, 90, d.usedPct + '% of the limit') : '') +
      (!az && num(d.logUsedPct) !== null ? '<div class="small text-muted mt-1 va-hide-s">Log used</div><div class="va-hide-s">' + bar(d.logUsedPct, 80, 90, d.logUsedPct + '% of the log') + '</div>' : '') + '</div>' +
      '<dl class="srv-details va-hide-s">' + meta.map(function (r) { return '<div><dt>' + r[0] + '</dt><dd>' + r[1] + '</dd></div>'; }).join('') + '</dl>' +
      '<div class="mt-2" style="min-height:24px">' + (findings || (d.health === 'ignored' ? '<span class="srv-chip">Left out of alerts</span>' : '<span class="srv-chip">All good</span>')) + '</div>' +
      '<div class="small mt-1 va-hide-s db-links"><a href="/Monitor/Instance?id=' + d.targetId + '">Server</a><a href="/Insights/Advisor?targetId=' + d.targetId + '&db=' + encodeURIComponent(d.name) + '">📈 Advisor</a><a href="/Insights/Quality?targetId=' + d.targetId + '&db=' + encodeURIComponent(d.name) + '">🛡 Quality</a>' + cpuLink(d) + profilerLink(d) + '</div></div>';
  }

  /** "CPU & activity" opens the CPU drill-down (db-cpu.js): running requests, CPU history, top queries, waits. Only online databases. */
  function cpuAttrs(d) { return 'data-dbcpu="' + esc(d.targetId) + '" data-dbname="' + esc(d.name) + '" data-dbserver="' + esc(d.serverName || '') + '"'; }
  function canCpu(d) { return !!window.VADbCpu && (!d.state || d.state === 'ONLINE'); }
  function cpuLink(d, label, cls) { return canCpu(d) ? '<a href="#" class="' + (cls || '') + '" ' + cpuAttrs(d) + ' title="What is using the CPU of ' + esc(d.name) + ': running requests, CPU history, top queries, waits">' + (label || '⚡ CPU & activity') + '</a>' : ''; }

  /** "Profiler" opens SQL Profiler on this database and starts tracing it; shown only to people whose menu has SQL Profiler, never for system databases. */
  function profilerLink(d, cls) {
    if (!document.querySelector('#va-side a[href="/Profiler"]') || SYSTEM.indexOf(String(d.name).toLowerCase()) >= 0 || d.state && d.state !== 'ONLINE') return '';
    return '<a class="' + (cls || '') + '" href="/Profiler?ref=m:' + d.targetId + '&db=' + encodeURIComponent(d.name) + '&start=1" title="Open SQL Profiler on ' + esc(d.name) + ' and start tracing its stored procedures">🔬 Profiler</a>';
  }

  // ---------------------------------------------------------------- selection (many databases at once, through VABulk in bulk-actions.js)
  var SEL = {};
  function selKey(d) { return d.targetId + '|' + d.name; }
  function canBulk() { return !!window.VABulk; }
  function selBox(d) {
    if (!canBulk() || (d.state && d.state !== 'ONLINE')) return '';
    return '<input class="form-check-input me-1" type="checkbox" data-dsel="' + esc(selKey(d)) + '"' + (SEL[selKey(d)] ? ' checked' : '') + ' aria-label="Select ' + esc(d.name) + '">';
  }

  // ---------------------------------------------------------------- list
  function table(items, showServer, sort) {
    var cols = [['name', 'Database'], showServer ? ['serverName', 'Server'] : null, ['health', 'Health'], ['state', 'State'], ['sizeMb', 'Size'], ['dataMb', 'Data'], ['logMb', 'Log'], ['recovery', 'Recovery'],
      ['compatLevel', 'Compat'], ['lastFull', 'Last full'], ['lastLog', 'Last log'], ['lastCheckDb', 'CHECKDB'], ['logUsedPct', 'Log used'], ['findings', 'Findings']].filter(Boolean);
    var h = '<div class="table-responsive"><table class="table table-sm align-middle mb-0"><thead><tr>' + (canBulk() ? '<th style="width:1.5rem"><input class="form-check-input" type="checkbox" data-dall aria-label="Select all shown"></th>' : '') + cols.map(function (c) {
      return '<th><a href="#" class="text-decoration-none text-reset" data-sort="' + c[0] + '">' + c[1] + (sort.key === c[0] ? (sort.dir > 0 ? ' ▲' : ' ▼') : '') + '</a></th>'; }).join('') + '</tr></thead><tbody>';
    items.forEach(function (d) {
      h += '<tr class="health-' + esc(d.health) + '">' + (canBulk() ? '<td>' + selBox(d) + '</td>' : '') + '<td class="fw-semibold">' + esc(d.name) + (profilerLink(d) || canCpu(d) ? '<div class="small fw-normal d-flex gap-2">' + cpuLink(d, '⚡ CPU') + profilerLink(d) + '</div>' : '') + '</td>' + (showServer ? '<td>' + esc(d.serverName) + '</td>' : '') + '<td>' + chip(d.health) + '</td><td>' + esc(d.state) + '</td>' +
        '<td class="text-end">' + fmtSize(d.sizeMb) + '</td><td class="text-end">' + fmtSize(d.dataMb) + '</td><td class="text-end">' + fmtSize(d.logMb) + '</td><td>' + esc(d.recovery || '–') + '</td><td>' + (d.compatLevel || '–') + '</td>' +
        '<td>' + (d.backupKnown === false ? '–' : ago(d.lastFull)) + '</td><td>' + (d.backupKnown === false ? '–' : ago(d.lastLog)) + '</td><td>' + (d.lastCheckDb ? ago(d.lastCheckDb) : '–') + '</td>' +
        '<td class="text-end">' + (num(d.logUsedPct) !== null ? Math.round(d.logUsedPct) + '%' : '–') + '</td><td class="small">' + (d.findings || []).map(function (f) { return findingChip(d, f); }).join('') + '</td></tr>';
    });
    return h + '</tbody></table></div>';
  }

  function sortValue(d, key) {
    if (key === 'health') return ORDER[d.health];
    if (key === 'findings') return (d.findings || []).length;
    var v = d[key]; if (key === 'lastFull' || key === 'lastLog' || key === 'lastCheckDb') return v ? Date.parse(v) : 0;
    return typeof v === 'string' ? v.toLowerCase() : (v === null || v === undefined ? -1 : v);
  }

  // ---------------------------------------------------------------- the view
  /** opts: { targetId (number or 'all'), pickerBox (optional element to put the server picker in) } */
  function view(box, opts) {
    var results = [], f = { q: '', health: '', system: true, ignored: true, mode: 'tiles' }, sort = { key: 'sizeMb', dir: -1 };
    try { var saved = JSON.parse(localStorage.getItem('va-dbview') || '{}'); f.mode = saved.mode || 'tiles'; f.system = saved.system !== false; f.ignored = saved.ignored !== false; } catch (e) { /* defaults */ }
    var timer = null;
    // The health filter, search and view live in the address too (dbh, dbq, dbm), so Back and reload return to the same list.
    function urlIn() {
      if (!window.VAState) return;
      var h = VAState.get('dbh'); if (h !== null && ['', 'problems', 'crit', 'warn', 'ok', 'ignored'].indexOf(h) >= 0) f.health = h;
      if (VAState.get('dbq') !== null) f.q = VAState.get('dbq');
      var m = VAState.get('dbm'); if (m === 'tiles' || m === 'list') f.mode = m;
    }
    function urlOut(push) { if (window.VAState) VAState.set({ dbh: f.health || null, dbq: f.q || null, dbm: f.mode !== 'tiles' ? f.mode : null }, push); }
    urlIn();
    var disposed = false;
    if (window.VAState) VAState.onPop(function () { if (disposed || !box.isConnected || !results.length) return; f.health = ''; f.q = ''; urlIn(); toolbar(); body(); });
    box.innerHTML = '<div class="p-3"><div id="dbv-note"></div><div id="dbv-sum" class="mb-3"></div>' +
      '<div class="d-flex flex-wrap gap-2 align-items-center mb-2" id="dbv-bar"></div><div data-layout-host="databases" id="dbv-host"></div><div id="dbv-body"><div class="text-muted"><span class="spinner-border spinner-border-sm me-2"></span>Loading databases…</div></div></div>';

    function all() {
      var out = []; results.forEach(function (r) {
        (r.items || []).forEach(function (i) { var c = Object.assign({}, i); c.targetId = r.targetId; c.serverName = r.targetName; c.platform = r.platform; out.push(c); });
      }); return out;
    }
    function visible() {
      var q = f.q.toLowerCase();
      return all().filter(function (d) {
        if (f.health === 'problems' ? d.health !== 'crit' && d.health !== 'warn' : f.health && d.health !== f.health) return false;
        if (!f.system && SYSTEM.indexOf(d.name.toLowerCase()) >= 0) return false;
        if (!f.ignored && d.health === 'ignored') return false;
        return !q || (d.name + ' ' + d.serverName).toLowerCase().indexOf(q) >= 0;
      });
    }

    function summary(items) {
      var c = { crit: 0, warn: 0, ok: 0, ignored: 0 }; items.forEach(function (d) { c[d.health] = (c[d.health] || 0) + 1; });
      var total = items.reduce(function (a, d) { return a + (num(d.sizeMb) || 0); }, 0);
      var big = items.slice().sort(function (a, b) { return (num(b.sizeMb) || 0) - (num(a.sizeMb) || 0); })[0];
      var card = function (label, value, sub, cls) { return '<div class="col-6 col-md-3"><div class="card p-2 px-3 h-100"><div class="small text-muted">' + label + '</div><div class="fs-5 fw-bold ' + (cls || '') + '">' + value + '</div><div class="small text-muted text-truncate">' + (sub || '&nbsp;') + '</div></div></div>'; };
      $('#dbv-sum', box).innerHTML = '<div class="row g-2">' + card('Databases', items.length, results.length > 1 ? results.length + ' servers' : (results[0] ? esc(results[0].platform || '') : '')) +
        card('Total size', fmtSize(total), 'data + log') + card('Largest', big ? fmtSize(big.sizeMb) : '–', big ? esc(big.name) : '') +
        card('Health', '<span class="text-danger">' + c.crit + '</span> / <span class="text-warning-emphasis">' + c.warn + '</span> / <span class="text-success">' + c.ok + '</span>', 'critical / warning / healthy' + (c.ignored ? ' · ' + c.ignored + ' ignored' : '')) + '</div>';
    }

    function nSel() { return all().filter(function (d) { return SEL[selKey(d)]; }).length; }
    function toolbar() {
      var counts = { '': all().length, crit: 0, warn: 0, ok: 0, ignored: 0 }; all().forEach(function (d) { counts[d.health]++; }); counts.problems = counts.crit + counts.warn;
      $('#dbv-bar', box).innerHTML = '<input class="form-control form-control-sm" style="width:190px" id="dbv-q" placeholder="Search databases…" value="' + esc(f.q) + '">' +
        [['', 'All'], ['problems', 'Needs attention'], ['crit', 'Critical'], ['warn', 'Warning'], ['ok', 'Healthy'], ['ignored', 'Ignored']].map(function (x) { return '<span class="chip' + (f.health === x[0] ? ' on' : '') + '" data-h="' + x[0] + '">' + x[1] + ' (' + counts[x[0]] + ')</span>'; }).join('') +
        '<span class="form-check form-switch mb-0 ms-2"><input class="form-check-input" type="checkbox" id="dbv-sys"' + (f.system ? ' checked' : '') + '><label class="form-check-label small" for="dbv-sys">System DBs</label></span>' +
        '<span class="form-check form-switch mb-0"><input class="form-check-input" type="checkbox" id="dbv-ign"' + (f.ignored ? ' checked' : '') + '><label class="form-check-label small" for="dbv-ign">Ignored</label></span>' +
        '<span class="ms-auto d-flex gap-2"><div class="btn-group btn-group-sm"><button class="btn btn-outline-secondary no-busy' + (f.mode === 'tiles' ? ' active' : '') + '" data-mode="tiles">▦ Tiles</button><button class="btn btn-outline-secondary no-busy' + (f.mode === 'list' ? ' active' : '') + '" data-mode="list">☰ List</button></div>' +
        (canBulk() ? '<button class="btn btn-sm btn-primary no-busy" id="dbv-bulk" title="Back up, maintain indexes, update statistics, check integrity… on every ticked database">▶ Run on selected (<span id="dbv-nsel">' + nSel() + '</span>)</button>' : '') +
        '<button class="btn btn-sm btn-outline-secondary no-busy" id="dbv-refresh" title="Read the servers again">↻</button></span>';
    }

    function body() {
      var items = visible(), showServer = results.length > 1;
      summary(all());
      var host = $('#dbv-body', box);
      if (!items.length) { host.innerHTML = '<div class="text-muted p-3">' + (all().length ? 'Nothing matches these filters.' : 'No databases were returned.') + '</div>'; return; }
      if (f.mode === 'list') {
        items.sort(function (a, b) { var x = sortValue(a, sort.key), y = sortValue(b, sort.key); return (x < y ? -1 : x > y ? 1 : 0) * sort.dir; });
        host.innerHTML = '<div class="card">' + table(items, showServer, sort) + '</div>'; return;
      }
      items.sort(function (a, b) { return ORDER[a.health] - ORDER[b.health] || (num(b.sizeMb) || 0) - (num(a.sizeMb) || 0) || a.name.localeCompare(b.name); });
      var max = Math.max.apply(null, [1].concat(items.map(function (d) { return num(d.sizeMb) || 0; })));
      host.innerHTML = '<div class="va-grid" style="--va-min:270px" data-layout-key="databases" data-default-size="m">' + items.map(function (d) { return tile(d, max, showServer); }).join('') + '</div>';
      if (window.VATiles) VATiles.init();
    }

    function notes() {
      var n = []; results.forEach(function (r) {
        if (r.error) n.push(M.alertBox('danger', '<b>' + esc(r.targetName) + ':</b> ' + esc(r.error)));
        (r.notes || []).forEach(function (t) { n.push(M.alertBox('info', (results.length > 1 ? '<b>' + esc(r.targetName) + ':</b> ' : '') + esc(t))); });
      });
      $('#dbv-note', box).innerHTML = n.join('');
    }

    async function load(refresh) {
      try {
        var r = opts.targetId === 'all' ? await api('/dbhealth/all' + (refresh ? '?refresh=true' : '')) : [await api('/dbhealth?' + M.qs({ targetId: opts.targetId, refresh: refresh ? 'true' : '' }))];
        if (!box.isConnected) return;
        results = r; notes(); toolbar(); body();
      } catch (e) { $('#dbv-body', box).innerHTML = M.alertBox('danger', esc(e.message)); }
    }

    box.addEventListener('click', function (e) {
      var cp = e.target.closest('[data-dbcpu]'); if (cp) { e.preventDefault(); window.VADbCpu.open({ targetId: Number(cp.getAttribute('data-dbcpu')), database: cp.getAttribute('data-dbname'), server: cp.getAttribute('data-dbserver') }); return; }
      var fx = e.target.closest('[data-dbfix]');
      if (fx) {
        e.preventDefault();
        var vals = {}; try { vals = JSON.parse(fx.getAttribute('data-dbfix-values') || '{}'); } catch (x) { /* none */ }
        M.openAction(fx.getAttribute('data-dbfix'), vals, Number(fx.getAttribute('data-dbfix-target')));
        return;
      }
      var h = e.target.closest('[data-h]'); if (h) { f.health = h.getAttribute('data-h'); urlOut(true); toolbar(); body(); return; }
      var m = e.target.closest('[data-mode]'); if (m) { f.mode = m.getAttribute('data-mode'); urlOut(true); try { localStorage.setItem('va-dbview', JSON.stringify({ mode: f.mode, system: f.system, ignored: f.ignored })); } catch (x) { /* ignore */ } toolbar(); body(); return; }
      var s = e.target.closest('[data-sort]'); if (s) { e.preventDefault(); var k = s.getAttribute('data-sort'); sort = { key: k, dir: sort.key === k ? -sort.dir : (k === 'name' || k === 'serverName' ? 1 : -1) }; body(); return; }
      if (e.target.closest('#dbv-bulk')) {
        var targets = all().filter(function (d) { return SEL[selKey(d)]; }).map(function (d) { return { targetId: d.targetId, server: d.serverName, database: d.name }; });
        window.VABulk.open({ targets: targets, title: 'Run on ' + targets.length + ' database(s)' });
        return;
      }
      if (e.target.closest('#dbv-refresh')) { var b = e.target.closest('#dbv-refresh'); b.disabled = true; load(true).then(function () { b.disabled = false; }); }
    });
    box.addEventListener('input', function (e) { if (e.target.id === 'dbv-q') { f.q = e.target.value; urlOut(false); body(); } });
    box.addEventListener('change', function (e) {
      var k = e.target.getAttribute('data-dsel');
      if (k !== null) { SEL[k] = e.target.checked; var n = $('#dbv-nsel', box); if (n) n.textContent = nSel(); return; }
      if (e.target.hasAttribute('data-dall')) { var on = e.target.checked; visible().forEach(function (d) { if (!d.state || d.state === 'ONLINE') SEL[selKey(d)] = on; }); body(); var n2 = $('#dbv-nsel', box); if (n2) n2.textContent = nSel(); return; }
      if (e.target.id === 'dbv-sys') f.system = e.target.checked; else if (e.target.id === 'dbv-ign') f.ignored = e.target.checked; else return;
      try { localStorage.setItem('va-dbview', JSON.stringify({ mode: f.mode, system: f.system, ignored: f.ignored })); } catch (x) { /* ignore */ }
      body();
    });
    load(false);
    timer = setInterval(function () { if (!box.isConnected) { clearInterval(timer); return; } if (!(window.VATiles && VATiles.isEditing('databases'))) load(false); }, 60000);
    return { dispose: function () { disposed = true; clearInterval(timer); } };
  }

  // ---------------------------------------------------------------- server page tab
  var live = null;
  M.instanceTabs = M.instanceTabs || [];
  M.instanceTabs.push({
    key: 'databases', label: '🗄 Databases', before: true,
    render: function (box, ctx) { if (live) live.dispose(); live = view(box, { targetId: ctx.id }); },
    dispose: function () { if (live) live.dispose(); live = null; }
  });

  // ---------------------------------------------------------------- stand-alone page
  M.extra.databases = function (root) {
    var sel = $('#dbp-target', root), box = $('#dbp-body', root), v = null;
    var preTarget = new URLSearchParams(location.search).get('targetId');
    function start() { if (v) v.dispose(); v = view(box, { targetId: sel.value === 'all' ? 'all' : Number(sel.value) }); }
    // the chosen server is in the address (targetId), so Back returns to it
    if (window.VAState) VAState.onPop(function () { var t = VAState.get('targetId') || 'all'; if (sel.options.length && sel.value !== t && sel.querySelector('option[value="' + CSS.escape(t) + '"]')) { sel.value = t; start(); } });
    (async function () {
      try {
        var d = await api('/fleet'); var items = (d.items || []).filter(function (s) { return !s.isBuiltIn || true; });
        sel.innerHTML = '<option value="all">All servers (' + items.length + ')</option>' + items.map(function (s) { return '<option value="' + s.id + '"' + (String(s.id) === preTarget ? ' selected' : '') + '>' + esc(s.name) + (s.group ? ' (' + esc(s.group) + ')' : '') + '</option>'; }).join('');
        if (!items.length) { box.innerHTML = '<div class="p-3">' + M.alertBox('info', 'No monitored servers yet. Tick <b>Monitor this server</b> on a connection in <a href="/Databases">Databases</a>.') + '</div>'; return; }
        if (preTarget && !sel.querySelector('option[value="' + CSS.escape(preTarget) + '"]')) sel.value = 'all';
        sel.addEventListener('change', function () { if (window.VAState) VAState.set({ targetId: sel.value === 'all' ? null : sel.value, dbh: null, dbq: null }, true); start(); }); start();
      } catch (e) { box.innerHTML = '<div class="p-3">' + M.alertBox('danger', esc(e.message)) + '</div>'; }
    })();
  };
  M.fmtSize = fmtSize;
})();
