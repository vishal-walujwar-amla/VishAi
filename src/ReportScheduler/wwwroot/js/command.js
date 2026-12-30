/* VishAi DBA command center: one tile page for every server, group pages, and the graphical per-server dashboard. */
(function () {
  'use strict';
  var M = window.VAMon, VAC = window.VAC;
  if (!M || !VAC) return;
  var esc = M.esc, api = M.api, $ = M.$, $all = M.$all;

  var STATE_ORDER = { crit: 4, offline: 3, warn: 2, pending: 1, ok: 0, vpn: -1 };
  /** The group a server is shown under: its Monitor group, or its network zone (EST / CST VPN, Azure) when grouped by network. */
  function zoneLabel(z) { return !z ? 'Network not known yet' : /^azure$/i.test(z) ? 'Azure (internet)' : z + ' network'; }
  var DEFAULT_T = { cpuWarn: 75, cpuCrit: 90, osMemWarn: 90, osMemCrit: 95, diskWarnPct: 20, diskCritPct: 10, ioWarn: 75, ioCrit: 90 };

  function num(v) { return v === null || v === undefined || v === '' || isNaN(Number(v)) ? null : Number(v); }
  function worst(list) { return list.reduce(function (w, s) { return STATE_ORDER[s.state] > STATE_ORDER[w] ? s.state : w; }, list.length ? 'ok' : 'pending'); }
  function isAzureDb(s) { return s.platform === 'Azure SQL Database'; }
  function memUsed(s) { var m = s.metrics || {}; return isAzureDb(s) ? num(m.memory_pct) : (num(m.os_mem_used_pct) !== null ? num(m.os_mem_used_pct) : num(m.memory_pct)); }
  function diskUsed(s) { var f = num((s.metrics || {}).min_disk_free_pct); return f === null ? null : 100 - f; }
  function plural(n, w) { return n + ' ' + w + (n === 1 ? '' : 's'); }
  function fmtDur(sec) { sec = num(sec) || 0; if (sec < 90) return sec + 's'; if (sec < 5400) return Math.round(sec / 60) + ' min'; return (sec / 3600).toFixed(1) + ' h'; }
  function fmtN(v, d) { return v === null || v === undefined ? '–' : Number(v).toLocaleString(undefined, { maximumFractionDigits: d === undefined ? 0 : d }); }

  /** The three gauges on a tile: SQL Server shows CPU / memory / disk, Azure SQL Database shows CPU / data IO / storage. */
  /** Attributes that make an element open the per-database drill-down (dbload.js). */
  function ld(kind, s, tip) { return ' data-load="' + kind + '" data-load-id="' + s.id + '" data-load-name="' + esc(s.name) + '" style="cursor:pointer;position:relative;z-index:2"' + (tip === false ? '' : ' title="Click: which database uses this"'); }

  function gauges(s, t, size) {
    var m = s.metrics || {}, az = isAzureDb(s);
    var mid = az ? num(m.data_io_pct) : memUsed(s);
    var midLabel = az ? 'Data IO' : 'Memory';
    var du = diskUsed(s);
    return '<div class="srv-gauges">' +
      '<div' + (az ? '' : ld('cpu', s)) + '>' + VAC.gauge(num(m.cpu_pct), { size: size, label: az ? 'CPU / DTU' : 'CPU', warn: t.cpuWarn, crit: t.cpuCrit }) + '</div>' +
      '<div' + (az ? '' : ld('mem', s)) + '>' + VAC.gauge(mid, { size: size, label: midLabel, warn: az ? t.ioWarn : t.osMemWarn, crit: az ? t.ioCrit : t.osMemCrit }) + '</div>' +
      '<div>' + VAC.gauge(du, { size: size, label: az ? 'Storage' : 'Disk', warn: 100 - t.diskWarnPct, crit: 100 - t.diskCritPct }) + '</div></div>';
  }

  function kpis(s) {
    var m = s.metrics || {}, blocked = num(m.blocked_requests) || 0;
    return '<div class="srv-kpis"><div><b>' + fmtN(m.user_sessions) + '</b>sessions</div><div><b>' + fmtN(m.active_requests) + '</b>active</div>' +
      '<div><b class="' + (blocked > 0 ? 'text-danger' : '') + '">' + fmtN(m.blocked_requests) + '</b>blocked</div>' +
      '<div><b>' + (m.longest_request_sec !== undefined && m.longest_request_sec !== null ? fmtDur(m.longest_request_sec) : '–') + '</b>longest</div>' +
      '<div' + (isAzureDb(s) ? '' : ld('rpm', s, false)) + ' title="Batch requests per minute (click: requests by database)' + (m.rpm_source ? ' (read from ' + esc(m.rpm_source) + ': the host or elastic pool it runs on)' : '') + '"><b>' + fmtN(m.rpm) + '</b>RPM</div></div>';
  }

  function chips(s, max) {
    var f = s.findings || [];
    if (s.state === 'offline') return '<span class="srv-chip crit" title="' + esc(s.error || '') + '">Unreachable</span><div class="small text-muted mt-1" style="font-size:.72rem">' + esc((s.error || '').slice(0, 110)) + '</div>';
    if (!f.length) return '<span class="srv-chip">All good</span>' + ((s.alerts || []).some(function (a) { return /^Limited/.test(a); }) ? '<span class="srv-chip warn" title="The monitoring login lacks a permission; some metrics are missing.">Limited visibility</span>' : '');
    var shown = f.slice().sort(function (a, b) { return b.severity - a.severity; }).slice(0, max || 3);
    return shown.map(function (x) {
      return '<button type="button" class="srv-chip srv-chip-btn ' + (x.severity >= 2 ? 'crit' : 'warn') + ' no-busy"' + alertAttrs(s, x.kind) + ' title="' + esc(x.title) + ' - click for the details and a one-click fix">' + esc(x.title) + ' ›</button>';
    }).join('') + (f.length > shown.length ? '<button type="button" class="srv-chip srv-chip-btn no-busy"' + alertAttrs(s) + ' title="Every alert of this server">+' + (f.length - shown.length) + ' more ›</button>' : '');
  }

  /** Opens this server's alerts in the alert drawer (alert-center.js) on the same page: evidence, ⚡ Fix, Acknowledge, Clear. */
  function alertAttrs(s, kind) { return ' data-cc-alerts="' + s.id + '" data-cc-name="' + esc(s.name) + '"' + (kind ? ' data-cc-kind="' + esc(kind) + '"' : ''); }

  /** A thin bar with the value at the end: the Compact and List views use these instead of round gauges (about a third of the height). */
  function meter(label, v, warn, crit, extra) {
    var c = v === null ? '' : v >= crit ? 'crit' : v >= warn ? 'warn' : 'ok';
    return '<div class="cc-meter"' + (extra || '') + '>' + (label ? '<span class="cc-meter-l">' + label + '</span>' : '') + '<span class="cc-meter-bar"><i class="' + c + '" style="width:' + (v === null ? 0 : Math.min(100, Math.max(0, v))).toFixed(0) + '%"></i></span><b>' + (v === null ? '–' : Math.round(v) + '%') + '</b></div>';
  }
  function meters(s, t, labels) {
    var m = s.metrics || {}, az = isAzureDb(s);
    return meter(labels ? (az ? 'CPU/DTU' : 'CPU') : '', num(m.cpu_pct), t.cpuWarn, t.cpuCrit, az ? '' : ld('cpu', s)) +
      meter(labels ? (az ? 'Data IO' : 'Memory') : '', az ? num(m.data_io_pct) : memUsed(s), az ? t.ioWarn : t.osMemWarn, az ? t.ioCrit : t.osMemCrit, az ? '' : ld('mem', s)) +
      meter(labels ? (az ? 'Storage' : 'Disk') : '', diskUsed(s), 100 - t.diskWarnPct, 100 - t.diskCritPct);
  }

  function volMin(s) { return (s.volumes || []).filter(function (x) { return x.freePct !== null && x.freePct !== undefined; }).sort(function (a, b) { return a.freePct - b.freePct; })[0] || null; }
  function fmtGb(g) { if (g === null || g === undefined || g === '') return '–'; g = Number(g); if (isNaN(g)) return '–'; return g >= 1024 ? (g / 1024).toFixed(1) + ' TB' : g < 1 ? Math.round(g * 1024) + ' MB' : g.toFixed(g < 10 ? 1 : 0) + ' GB'; }
  function editionShort(e) { return String(e || '').replace(/\s*\(.*\)/, '').replace(/\s*Edition/i, '').trim(); }

  function agentText(s) {
    var m = s.metrics || {}, st = m.agent_status, failed = num(m.failed_jobs_24h) || 0, jobs = num(m.agent_jobs_total);
    if (!st && jobs === null) return '–';
    var out = st === 'Stopped' ? '<b class="text-danger">stopped</b>' : st ? '<span class="text-success">' + esc(String(st).toLowerCase()) + '</span>' : '';
    if (jobs !== null) out += (out ? ' · ' : '') + jobs + ' job' + (jobs === 1 ? '' : 's') + (num(m.agent_jobs_running) ? ', ' + num(m.agent_jobs_running) + ' running' : '');
    if (failed > 0) out += ' · <b class="text-danger">' + failed + ' failed (24 h)</b>';
    return out;
  }

  /** The "every detail" strip of a server tile: version, databases and size, largest database, fullest disk, Agent, uptime. Hidden on S-size tiles. */
  function details(s) {
    var m = s.metrics || {}, az = isAzureDb(s), v = volMin(s), rows = [];
    var ver = String(m.product_version || '').split('.').slice(0, 2).join('.');
    rows.push(['Version', az ? esc([m.service_tier, m.service_objective].filter(Boolean).join(' · ') || '–') : esc([editionShort(m.edition), ver].filter(Boolean).join(' · ') || '–')]);
    var srv = m.azure_scope === 'server';   // Azure logical server (connected to master): every database together
    rows.push([az && !srv ? 'Database size' : 'Databases', az && !srv ? fmtGb(m.total_db_gb) : fmtN(m.db_count) + ' · ' + fmtGb(m.total_db_gb)]);
    if ((!az || srv) && m.largest_db) rows.push(['Largest', esc(m.largest_db) + ' · ' + fmtGb(m.largest_db_gb)]);
    rows.push([az ? (srv ? 'Fullest database' : 'Storage') : 'Fullest disk', v ? esc(v.mount) + ' · ' + Math.round(100 - v.freePct) + '% used · ' + fmtGb(v.freeGb) + ' free' : '–']);
    if (!az) rows.push(['SQL Agent', agentText(s)]);
    if (!az) rows.push(['Backups', num(m.dbs_missing_backup) > 0 ? '<a class="text-danger fw-bold cc-above" href="/Monitor/Databases?targetId=' + s.id + '&dbh=problems" title="Open these databases: each warning has a one-click backup">' + num(m.dbs_missing_backup) + ' DB(s) without a recent full ›</a>' : (m.dbs_missing_backup === undefined ? '–' : '<span class="text-success">all recent</span>')]);
    rows.push(['Uptime', m.uptime_min !== undefined && m.uptime_min !== null ? fmtDur(num(m.uptime_min) * 60) : '–']);
    return '<dl class="srv-details va-hide-s">' + rows.map(function (r) { return '<div><dt>' + r[0] + '</dt><dd>' + r[1] + '</dd></div>'; }).join('') + '</dl>';
  }

  function tile(s, t, alertCounts, big) {
    if (s.state === 'vpn') {
      // Behind a disconnected VPN: no stale gauges, just why and what to do.
      return '<div class="srv-tile card p-3 state-vpn" data-tile-id="srv-' + s.id + '"><div class="fw-semibold d-flex align-items-center gap-1" style="min-width:0">' + M.dot('vpn') +
        '<a class="stretched-link text-reset text-decoration-none text-truncate" href="/Monitor/Instance?id=' + s.id + '">' + esc(s.name) + '</a></div>' +
        '<div class="small text-muted text-truncate">' + esc(s.platform || '') + (s.platform ? ' · ' : '') + esc(zoneLabel(s.zone)) + '</div>' +
        '<div class="small mt-2">🔌 ' + esc(s.error || 'VPN not connected') + '</div>' +
        '<div class="mt-1" style="font-size:.7rem"><span class="text-muted">' + esc(s.server) + '</span></div></div>';
    }
    var ac = alertCounts[s.id] || { warn: 0, crit: 0 };
    var open = ac.warn + ac.crit;
    return '<div class="srv-tile card p-3 state-' + esc(s.state) + '" data-tile-id="srv-' + s.id + '">' +
      '<div class="d-flex justify-content-between align-items-start gap-2"><div style="min-width:0"><div class="fw-semibold d-flex align-items-center gap-1" style="min-width:0">' + M.dot(s.state) + '<a class="stretched-link text-reset text-decoration-none text-truncate" href="/Monitor/Instance?id=' + s.id + '" title="Open the detailed view">' + esc(s.name) + '</a></div>' +
      '<div class="small text-muted text-truncate">' + esc(s.platform || 'connecting…') + (s.database && s.platform === 'Azure SQL Database' ? ' · ' + esc(s.database) : '') + '</div></div>' +
      (open ? '<button type="button" class="badge border-0 cc-above no-busy ' + (ac.crit ? 'bg-danger' : 'bg-warning text-dark') + '"' + alertAttrs(s) + ' title="Open alerts: details and one-click fixes">🔔 ' + open + '</button>' : '') + '</div>' +
      '<div class="my-2">' + gauges(s, t, big ? 104 : 88) + '</div>' + kpis(s) + details(s) +
      '<div class="d-flex align-items-center gap-2 mt-2 va-hide-s"><span class="text-primary">' + VAC.spark(s.cpuHistory, 70, 22) + '</span><span class="small text-muted">CPU, last ' + Math.round((s.cpuHistory || []).length * 0.5) + ' min</span></div>' +
      '<div class="mt-2" style="min-height:26px">' + chips(s, 3) + '</div>' +
      '<div class="d-flex flex-wrap align-items-center gap-2 mt-1" style="font-size:.7rem"><span class="text-muted">' + esc(s.server) + ' · ' + (s.lastPolledUtc ? M.ago(s.lastPolledUtc) : 'not polled yet') + '</span>' +
      '<span class="ms-auto srv-links"><a href="/Monitor/Databases?targetId=' + s.id + '">🗄 Databases</a>' + (isAzureDb(s) ? '' : '<a href="#" data-load="jobs" data-load-id="' + s.id + '" data-load-name="' + esc(s.name) + '" title="SQL Agent jobs of this instance: view and run">🗓 Jobs</a>') + '</span></div></div>';
  }

  /** Compact view: name, three thin bars, the key numbers and the warnings, about half the height of a full tile. */
  function tileCompact(s, t, alertCounts) {
    if (s.state === 'vpn') return tile(s, t, alertCounts, false);
    var m = s.metrics || {}, ac = alertCounts[s.id] || { warn: 0, crit: 0 }, open = ac.warn + ac.crit, blocked = num(m.blocked_requests) || 0;
    return '<div class="srv-tile cc-compact card p-2 px-3 state-' + esc(s.state) + '" data-tile-id="srv-' + s.id + '">' +
      '<div class="d-flex justify-content-between align-items-center gap-2"><div class="fw-semibold d-flex align-items-center gap-1 text-truncate" style="min-width:0">' + M.dot(s.state) +
      '<a class="stretched-link text-reset text-decoration-none text-truncate" href="/Monitor/Instance?id=' + s.id + '" title="' + esc(s.name + ' · ' + s.server + ' · ' + (s.platform || '')) + '">' + esc(s.name) + '</a></div>' +
      (open ? '<button type="button" class="badge border-0 cc-above no-busy ' + (ac.crit ? 'bg-danger' : 'bg-warning text-dark') + '"' + alertAttrs(s) + ' title="Open alerts">🔔 ' + open + '</button>' : '') + '</div>' +
      '<div class="cc-meters my-1">' + meters(s, t, true) + '</div>' +
      '<div class="cc-nums small text-muted"><span><b>' + fmtN(m.user_sessions) + '</b> sessions</span><span><b>' + fmtN(m.active_requests) + '</b> active</span><span><b class="' + (blocked ? 'text-danger' : '') + '">' + fmtN(m.blocked_requests) + '</b> blocked</span><span' + (isAzureDb(s) ? '' : ld('rpm', s, false)) + '><b>' + fmtN(m.rpm) + '</b> RPM</span></div>' +
      (s.state === 'ok' ? '' : '<div class="mt-1">' + chips(s, 2) + '</div>') + '</div>';
  }

  /** List view: one row per server, every figure clickable (bars open the per-database drill-down, warnings open the alerts). */
  function listTable(arr, t, alertCounts) {
    return '<div class="table-responsive"><table class="table table-sm table-hover align-middle mb-0 cc-list" data-no-sort><thead><tr><th>Server</th><th class="cc-col-bar">CPU</th><th class="cc-col-bar">Memory / IO</th><th class="cc-col-bar">Disk / storage</th>' +
      '<th class="text-end">Sessions</th><th class="text-end">Blocked</th><th class="text-end">RPM</th><th>Needs attention</th><th></th></tr></thead><tbody>' +
      arr.map(function (s) {
        var m = s.metrics || {}, ac = alertCounts[s.id] || { warn: 0, crit: 0 }, open = ac.warn + ac.crit, blocked = num(m.blocked_requests) || 0;
        var bars = s.state === 'vpn' ? '<td colspan="3" class="small text-muted">🔌 ' + esc(s.error || 'VPN not connected') + '</td>' : '<td>' + meters(s, t, false).replace(/<\/div><div class="cc-meter"/g, '</div></td><td><div class="cc-meter"') + '</td>';
        return '<tr class="cc-row state-' + esc(s.state) + '"><td style="min-width:180px"><div class="d-flex align-items-center gap-1">' + M.dot(s.state) + '<a class="fw-semibold text-reset" href="/Monitor/Instance?id=' + s.id + '">' + esc(s.name) + '</a></div><div class="small text-muted text-truncate" style="max-width:260px">' + esc(s.platform || '') + ' · ' + esc(s.server) + '</div></td>' +
          bars + '<td class="text-end">' + fmtN(m.user_sessions) + '</td><td class="text-end' + (blocked ? ' text-danger fw-bold' : '') + '">' + fmtN(m.blocked_requests) + '</td><td class="text-end">' + fmtN(m.rpm) + '</td>' +
          '<td style="min-width:200px">' + (s.state === 'ok' ? '<span class="srv-chip">All good</span>' : chips(s, 2)) + (open ? ' <button type="button" class="badge border-0 no-busy ' + (ac.crit ? 'bg-danger' : 'bg-warning text-dark') + '"' + alertAttrs(s) + '>🔔 ' + open + '</button>' : '') + '</td>' +
          '<td class="text-nowrap small srv-links"><a href="/Monitor/Databases?targetId=' + s.id + '">🗄 DBs</a>' + (isAzureDb(s) ? '' : '<a href="#" data-load="jobs" data-load-id="' + s.id + '" data-load-name="' + esc(s.name) + '">🗓 Jobs</a>') + '</td></tr>';
      }).join('') + '</tbody></table></div>';
  }

  var HEALTH_GROUP = { crit: '1 · Critical', offline: '2 · Unreachable', warn: '3 · Warning', pending: '4 · Checking', ok: '5 · Healthy', vpn: '6 · VPN not connected' };

  // ====================================================================================================================
  // Command center / group page
  // ====================================================================================================================
  function commandPage(root) {
    var fixedGroup = root.getAttribute('data-group') || '';
    var saved = {}; try { saved = JSON.parse(localStorage.getItem('va-cc-filter') || '{}'); } catch (e) { /* ignore */ }
    var BYS = ['group', 'zone', 'platform', 'health', 'none'], VIEWS = ['cards', 'compact', 'list'];
    var f = { group: fixedGroup || saved.group || '', q: '', platform: saved.platform || '', problems: !!saved.problems, sort: saved.sort || 'state', by: BYS.indexOf(saved.by) >= 0 ? saved.by : 'group',
      view: VIEWS.indexOf(saved.view) >= 0 ? saved.view : 'cards', state: '', showVpn: false };
    var ovOpen = localStorage.getItem('va-cc-ov') !== '0';
    var zones = [];
    function keyOf(s) {
      if (f.by === 'zone') return zoneLabel(s.zone);
      if (f.by === 'platform') return s.platform || 'Platform not known yet';
      if (f.by === 'health') return HEALTH_GROUP[s.state] || s.state;
      if (f.by === 'none') return 'All servers';
      return s.group;
    }
    function movable() { return f.by === 'group' || f.by === 'zone'; }
    // ---- arranging: move servers between groups / networks, rename and order groups (administrators or "monitor.settings")
    var canMove = root.getAttribute('data-can-move') === '1' && !fixedGroup;   // and only while grouped by Monitor group or network (movable())
    var arrange = false, picked = {}, drag = null, keyZone = {};
    var gOrder = { group: [], zone: [] };
    try { var go = JSON.parse(localStorage.getItem('va-cc-gorder') || 'null'); if (go) gOrder = { group: go.group || [], zone: go.zone || [] }; } catch (e) { /* ignore */ }
    fetch('/api/prefs/command-group-order', { credentials: 'same-origin' }).then(function (r) { return r.ok ? r.json() : null; }).then(function (d) {
      if (d && d.value && (d.value.group || d.value.zone)) { gOrder = { group: d.value.group || [], zone: d.value.zone || [] }; render(); }
    }).catch(function () { /* the browser copy still works */ });
    function saveOrder() {
      try { localStorage.setItem('va-cc-gorder', JSON.stringify(gOrder)); } catch (e) { /* ignore */ }
      fetch('/api/prefs/command-group-order', { method: 'PUT', credentials: 'same-origin', headers: { 'Content-Type': 'application/json', 'X-VishAi-Request': '1' }, body: JSON.stringify({ value: gOrder }) }).catch(function () { /* ignore */ });
    }
    /** Groups in the person's own order first (saved per user), then the rest worst first. */
    function orderGroups(keys, by) {
      var ord = gOrder[f.by] || [];
      return keys.sort(function (a, b) {
        var ia = ord.indexOf(a), ib = ord.indexOf(b);
        if (ia >= 0 || ib >= 0) return (ia < 0 ? 1e6 : ia) - (ib < 0 ? 1e6 : ib);
        return by ? (STATE_ORDER[worst(by[b])] - STATE_ORDER[worst(by[a])]) || a.localeCompare(b) : a.localeCompare(b);
      });
    }
    var items = [], alertCounts = {}, thresholds = DEFAULT_T, latest = [], timer = null, collapsed = {};
    try { collapsed = JSON.parse(localStorage.getItem('va-cc-collapsed') || '{}'); } catch (e) { /* ignore */ }
    var hours = Number(localStorage.getItem('va-group-hours')) || 6;

    // Filters live in the address too (g, q, platform, problems, sort), so Back / Forward / reload keep the view.
    function fromUrl() {
      if (!window.VAState) return;
      var g = VAState.get('g'); if (g !== null && !fixedGroup) f.group = g; else if (!fixedGroup && location.search.indexOf('g=') < 0 && location.search.length > 1) f.group = f.group;
      if (VAState.get('q') !== null) f.q = VAState.get('q');
      if (VAState.get('platform') !== null) f.platform = VAState.get('platform');
      if (VAState.get('problems') !== null) f.problems = VAState.get('problems') === '1';
      if (VAState.get('sort') !== null) f.sort = VAState.get('sort') || 'state';
      if (VIEWS.indexOf(VAState.get('view')) >= 0) f.view = VAState.get('view');
      if (BYS.indexOf(VAState.get('by')) >= 0 && !fixedGroup) f.by = VAState.get('by');
      if (VAState.get('state') !== null) f.state = VAState.get('state') || '';
    }
    function toUrl(push) { if (window.VAState) VAState.set({ g: fixedGroup ? null : f.group, q: f.q, platform: f.platform, problems: f.problems ? 1 : null, sort: f.sort !== 'state' ? f.sort : null, view: f.view !== 'cards' ? f.view : null, by: !fixedGroup && f.by !== 'group' ? f.by : null, state: f.state || null }, push); }
    fromUrl();
    if (window.VAState) VAState.onPop(function () { f.group = fixedGroup ? f.group : ''; f.q = ''; f.platform = ''; f.problems = false; f.sort = 'state'; f.view = 'cards'; f.by = 'group'; f.state = ''; fromUrl(); render(); });

    function save() { try { localStorage.setItem('va-cc-filter', JSON.stringify({ group: fixedGroup ? '' : f.group, platform: f.platform, problems: f.problems, sort: f.sort, by: f.by, view: f.view })); } catch (e) { /* ignore */ } }
    function visible() {
      var q = f.q.toLowerCase();
      return items.filter(function (s) {
        if (fixedGroup && s.group !== fixedGroup) return false;
        if (!fixedGroup && f.group && keyOf(s) !== f.group) return false;
        if (s.state === 'vpn' && !f.showVpn) return false;
        if (f.platform === 'azure' && !/Azure/.test(s.platform || '')) return false;
        if (f.platform === 'sql' && (!s.platform || /Azure/.test(s.platform))) return false;
        if (f.problems && s.state === 'ok') return false;
        if (f.state && (f.state === 'crit' ? s.state !== 'crit' && s.state !== 'offline' : s.state !== f.state)) return false;
        if (q && (s.name + ' ' + s.server + ' ' + s.group + ' ' + (s.zone || '')).toLowerCase().indexOf(q) < 0) return false;
        return true;
      });
    }
    function sorter(a, b) {
      if (f.sort === 'cpu') return (num((b.metrics || {}).cpu_pct) || -1) - (num((a.metrics || {}).cpu_pct) || -1);
      if (f.sort === 'name') return a.name.localeCompare(b.name);
      return (STATE_ORDER[b.state] - STATE_ORDER[a.state]) || a.name.localeCompare(b.name);
    }

    function rankCard(id, title, rows, opts) {
      opts = opts || {};
      return '<div class="card p-3 h-100" data-tile-id="' + id + '"><div class="small text-muted mb-1">' + title + (rows.length > 7 ? ' <span class="text-muted">- all ' + rows.length + ' servers</span>' : '') + '</div>' + (rows.length ? '<div class="va-scroll">' + VAC.hbars(rows, { max: opts.max }) + '</div>' : '<div class="vac-empty">' + (opts.empty || 'No data yet') + '</div>') + '</div>';
    }
    function listCard(id, title, lines, empty) {
      return '<div class="card p-3 h-100" data-tile-id="' + id + '"><div class="small text-muted mb-1">' + title + '</div>' + (lines.length ? lines.join('') : '<div class="vac-empty">' + empty + '</div>') + '</div>';
    }
    function link(s, html, tab) { return '<a class="d-flex justify-content-between gap-2 text-decoration-none small py-1" style="color:inherit" href="/Monitor/Instance?id=' + s.id + (tab ? '&tab=' + tab : '') + '">' + html + '</a>'; }

    function loadHref(kind, s) { return '#load:' + kind + ':' + s.id + ':' + encodeURIComponent(s.name); }

    function overview(list) {
      var counts = { ok: 0, warn: 0, crit: 0, offline: 0, pending: 0 }; list.forEach(function (s) { counts[s.state] = (counts[s.state] || 0) + 1; });
      var donut = VAC.donut([{ label: 'Healthy', value: counts.ok, color: VAC.colors.ok }, { label: 'Warning', value: counts.warn, color: VAC.colors.warn }, { label: 'Critical', value: counts.crit, color: VAC.colors.crit },
        { label: 'Unreachable', value: counts.offline, color: VAC.colors.offline }, { label: 'Checking', value: counts.pending, color: '#cbd5e1' }], { size: 118, center: list.length });
      var legend = [['ok', 'Healthy'], ['warn', 'Warning'], ['crit', 'Critical'], ['offline', 'Unreachable']].map(function (x) {
        return '<button type="button" class="cc-legend no-busy' + (f.state === x[0] ? ' on' : '') + '" data-cc-state="' + x[0] + '" title="Show only these servers (click again for all)"><span class="state-dot state-' + x[0] + '"></span> ' + counts[x[0]] + ' ' + x[1] + '</button>'; }).join('') +
        (f.state ? '<button type="button" class="btn btn-sm btn-link p-0 no-busy" data-cc-state="">Show all</button>' : '');
      var href = function (s) { return '/Monitor/Instance?id=' + s.id; };
      var cpuRows = list.filter(function (s) { return num((s.metrics || {}).cpu_pct) !== null; }).sort(function (a, b) { return num(b.metrics.cpu_pct) - num(a.metrics.cpu_pct); })
        .map(function (s) { var v = num(s.metrics.cpu_pct); return { label: s.name, value: v, text: Math.round(v) + '%', color: v >= thresholds.cpuCrit ? VAC.colors.crit : v >= thresholds.cpuWarn ? VAC.colors.warn : VAC.colors.blue, href: loadHref('cpu', s) }; });
      var vols = []; list.forEach(function (s) { (s.volumes || []).forEach(function (v) { if (v.freePct !== null && v.freePct !== undefined) vols.push({ s: s, v: v }); }); });
      vols.sort(function (a, b) { return a.v.freePct - b.v.freePct; });
      var diskRows = vols.slice(0, 6).map(function (x) { var used = 100 - x.v.freePct; return { label: x.s.name + ' ' + x.v.mount, value: used, text: Math.round(used) + '% · ' + fmtGb(x.v.freeGb) + ' free', color: used >= 100 - thresholds.diskCritPct ? VAC.colors.crit : used >= 100 - thresholds.diskWarnPct ? VAC.colors.warn : VAC.colors.teal, href: href(x.s) }; });
      var al = latest.slice(0, 6).map(function (a) {
        return '<a class="d-flex gap-2 text-decoration-none py-1 small align-items-start" style="color:inherit" href="/Monitor/Instance?id=' + a.targetId + '&tab=alerts"><span class="badge ' + (a.severity === 'crit' ? 'bg-danger' : 'bg-warning text-dark') + '">' + (a.severity === 'crit' ? 'CRIT' : 'WARN') + '</span>' +
          '<span class="flex-grow-1" style="min-width:0"><b>' + esc(a.targetName) + '</b> ' + esc(a.title) + '<br><span class="text-muted" style="font-size:.7rem">' + M.ago(a.openedUtc) + (a.acked ? ' · acknowledged' : '') + '</span></span>' +
          '<span class="badge bg-success align-self-center" role="button" data-fix="' + a.id + '" data-fix-target="' + a.targetId + '" title="One-click fix">⚡ Fix</span></a>'; }).join('');

      var withM = function (k) { return list.filter(function (s) { return num((s.metrics || {})[k]) !== null; }); };
      var maxGb = Math.max.apply(null, [1].concat(withM('largest_db_gb').map(function (s) { return num(s.metrics.largest_db_gb); })));
      var largest = withM('largest_db_gb').sort(function (a, b) { return num(b.metrics.largest_db_gb) - num(a.metrics.largest_db_gb); }).slice(0, 6)
        .map(function (s) { return { label: s.name + ' · ' + (s.metrics.largest_db || '?'), value: num(s.metrics.largest_db_gb), text: fmtGb(s.metrics.largest_db_gb), color: VAC.colors.violet, href: '/Monitor/Databases?targetId=' + s.id }; });
      var totals = withM('total_db_gb').sort(function (a, b) { return num(b.metrics.total_db_gb) - num(a.metrics.total_db_gb); }).slice(0, 6);
      var maxTot = Math.max.apply(null, [1].concat(totals.map(function (s) { return num(s.metrics.total_db_gb); })));
      var totalRows = totals.map(function (s) { return { label: s.name + (num(s.metrics.db_count) ? ' (' + num(s.metrics.db_count) + ' DBs)' : ''), value: num(s.metrics.total_db_gb), text: fmtGb(s.metrics.total_db_gb), color: VAC.colors.cyan, href: '/Monitor/Databases?targetId=' + s.id }; });
      var sessRows = withM('user_sessions').sort(function (a, b) { return num(b.metrics.user_sessions) - num(a.metrics.user_sessions); });
      var maxSes = Math.max.apply(null, [1].concat(sessRows.map(function (s) { return num(s.metrics.user_sessions); })));
      var sessions = sessRows.map(function (s) { var b = num(s.metrics.blocked_requests) || 0; return { label: s.name, value: num(s.metrics.user_sessions), text: fmtN(s.metrics.user_sessions) + (b ? ' · ' + b + ' blocked' : ''), color: b ? VAC.colors.crit : VAC.colors.blue, href: href(s) }; });
      var rpmRows = withM('rpm').sort(function (a, b) { return num(b.metrics.rpm) - num(a.metrics.rpm); });
      var maxRpm = Math.max.apply(null, [1].concat(rpmRows.map(function (s) { return num(s.metrics.rpm); })));
      var rpm = rpmRows.map(function (s) { return { label: s.name, value: num(s.metrics.rpm), text: fmtN(s.metrics.rpm) + ' RPM', color: VAC.colors.cyan, href: loadHref('rpm', s) }; });
      var memRows = list.filter(function (s) { return memUsed(s) !== null; }).sort(function (a, b) { return memUsed(b) - memUsed(a); })
        .map(function (s) { var v = memUsed(s); return { label: s.name, value: v, text: Math.round(v) + '%' + (num((s.metrics || {}).ple_sec) ? ' · PLE ' + fmtN(s.metrics.ple_sec) + 's' : ''), color: v >= thresholds.osMemCrit ? VAC.colors.crit : v >= thresholds.osMemWarn ? VAC.colors.warn : VAC.colors.violet, href: loadHref('mem', s) }; });
      var backupLines = list.filter(function (s) { return num((s.metrics || {}).dbs_missing_backup) > 0; }).sort(function (a, b) { return num(b.metrics.dbs_missing_backup) - num(a.metrics.dbs_missing_backup); }).slice(0, 6)
        .map(function (s) { return link(s, '<span class="text-truncate"><b>' + esc(s.name) + '</b></span><span class="text-danger">' + num(s.metrics.dbs_missing_backup) + ' without a recent full backup</span>', 'Maintenance'); });
      var agentLines = list.filter(function (s) { return (s.metrics || {}).agent_status === 'Stopped' || num((s.metrics || {}).failed_jobs_24h) > 0; })
        .map(function (s) { return link(s, '<span class="text-truncate"><b>' + esc(s.name) + '</b></span><span>' + agentText(s) + '</span>', 'agent'); }).slice(0, 6);
      var restart = withM('uptime_min').sort(function (a, b) { return num(a.metrics.uptime_min) - num(b.metrics.uptime_min); }).slice(0, 5)
        .map(function (s) { return link(s, '<span class="text-truncate"><b>' + esc(s.name) + '</b></span><span class="text-muted">up ' + fmtDur(num(s.metrics.uptime_min) * 60) + '</span>'); });

      var cards = [
        '<div class="card p-3 h-100" data-tile-id="health"><div class="small text-muted mb-1">Fleet health</div><div class="d-flex align-items-center gap-3">' + donut + '<div>' + legend + '</div></div></div>',
        rankCard('cpu', 'Busiest servers (CPU) - click for CPU by database', cpuRows, { max: 100, empty: 'Waiting for the first poll…' }),
        rankCard('disks', 'Fullest disks (used)', diskRows, { max: 100, empty: 'No disk data yet' }),
        '<div class="card p-3 h-100" data-tile-id="alerts"><div class="d-flex justify-content-between"><span class="small text-muted mb-1">Open alerts</span><a class="small" href="/Monitor/Alerts">all alerts →</a></div>' + (al || '<div class="vac-empty">No open alerts 🎉</div>') + '</div>',
        rankCard('largestdb', 'Largest database per server', largest, { max: maxGb }),
        rankCard('totalsize', 'Data size per server', totalRows, { max: maxTot }),
        rankCard('sessions', 'Most sessions', sessions, { max: maxSes }),
        rankCard('rpm', 'Busiest by requests per minute (RPM) - click for requests by database', rpm, { max: maxRpm, empty: 'Needs two polls to measure a rate' }),
        rankCard('memory', 'Memory pressure - click for memory by database', memRows, { max: 100 }),
        listCard('backups', 'Backup gaps', backupLines, 'Every database has a recent full backup 🎉'),
        listCard('agent', 'SQL Agent attention', agentLines, 'No stopped Agents or failed jobs 🎉'),
        listCard('restarts', 'Recently restarted', restart, 'No uptime data yet')
      ];
      return '<div class="va-grid mb-3" style="--va-min:270px" data-layout-key="command-cards" data-default-size="m">' + cards.join('') + '</div>';
    }

    function filters(all) {
      var groups = {}; all.forEach(function (s) { (groups[keyOf(s)] = groups[keyOf(s)] || []).push(s); });
      var pills = '';
      if (!fixedGroup) {
        pills = '<button class="cc-pill ' + (!f.group ? 'active' : '') + '" data-group="">All servers (' + all.length + ')</button>' +
          orderGroups(Object.keys(groups), groups).map(function (g) { return '<button class="cc-pill ' + (f.group === g ? 'active' : '') + '" data-group="' + esc(g) + '">' + M.dot(worst(groups[g])) + ' ' + esc(g) + ' (' + groups[g].length + ')</button>'; }).join('');
      }
      var arr = canMove && movable() ? '<button type="button" class="btn btn-sm ' + (arrange ? 'btn-success' : 'btn-outline-primary') + ' no-busy" id="cc-arrange" title="Drag servers to another group, make a new group, rename and order groups">' + (arrange ? '✓ Done arranging' : '⇄ Arrange servers') + '</button>' : '';
      return '<div class="d-flex flex-wrap gap-2 align-items-center mb-3">' + arr + pills +
        '<span class="ms-auto d-flex flex-wrap gap-2 align-items-center"><input class="form-control form-control-sm" style="width:170px" id="cc-q" placeholder="Search servers…" value="' + esc(f.q) + '">' +
        '<select class="form-select form-select-sm w-auto" id="cc-platform"><option value="">All platforms</option><option value="sql"' + (f.platform === 'sql' ? ' selected' : '') + '>SQL Server</option><option value="azure"' + (f.platform === 'azure' ? ' selected' : '') + '>Azure SQL</option></select>' +
        (fixedGroup ? '' : '<select class="form-select form-select-sm w-auto" id="cc-by" title="How the servers are grouped on this page">' +
          [['group', 'Group by: Monitor group'], ['zone', 'Group by: Network (VPN)'], ['platform', 'Group by: Platform'], ['health', 'Group by: Health'], ['none', 'No grouping']].map(function (o) { return '<option value="' + o[0] + '"' + (f.by === o[0] ? ' selected' : '') + '>' + o[1] + '</option>'; }).join('') + '</select>') +
        '<div class="btn-group btn-group-sm" role="group" aria-label="View">' + [['cards', '▦ Cards', 'Full tiles with gauges and details'], ['compact', '▤ Compact', 'Small tiles: bars, numbers and warnings'], ['list', '☰ List', 'One row per server']].map(function (o) {
          return '<button type="button" class="btn btn-outline-secondary no-busy' + (f.view === o[0] ? ' active' : '') + '" data-cc-view="' + o[0] + '" aria-pressed="' + (f.view === o[0]) + '" title="' + o[2] + '">' + o[1] + '</button>'; }).join('') + '</div>' +
        '<select class="form-select form-select-sm w-auto" id="cc-sort"><option value="state">Worst first</option><option value="name"' + (f.sort === 'name' ? ' selected' : '') + '>Name</option><option value="cpu"' + (f.sort === 'cpu' ? ' selected' : '') + '>CPU</option></select>' +
        '<span class="form-check form-switch mb-0"><input class="form-check-input" type="checkbox" id="cc-problems"' + (f.problems ? ' checked' : '') + '><label class="form-check-label small" for="cc-problems">Problems only</label></span></span></div>';
    }

    function render() {
      if (window.VATiles && (VATiles.isEditing('command-cards') || VATiles.isEditing('command-servers'))) return;   // never rebuild under the user's hands
      if (drag) return;
      root.classList.toggle('cc-arranging', arrange);
      var list = visible().sort(sorter);
      var all = items.filter(function (s) { return (!fixedGroup || s.group === fixedGroup) && s.state !== 'vpn'; });
      var head = $('#cc-top', root);
      var cnt0 = { crit: 0, warn: 0, offline: 0, ok: 0 }; all.forEach(function (s) { if (cnt0[s.state] !== undefined) cnt0[s.state]++; });
      head.innerHTML = vpnBanner() + '<details class="cc-ov mb-2" id="cc-ov"' + (ovOpen ? ' open' : '') + '><summary class="cc-ov-head"><b>📊 Fleet overview</b><span class="small text-muted">' + plural(all.length, 'server') +
        (cnt0.crit ? ' · <span class="text-danger fw-bold">' + cnt0.crit + ' critical</span>' : '') + (cnt0.offline ? ' · <span class="text-danger fw-bold">' + cnt0.offline + ' unreachable</span>' : '') +
        (cnt0.warn ? ' · <span class="text-warning-emphasis fw-bold">' + cnt0.warn + ' warning</span>' : '') + ' · ' + cnt0.ok + ' healthy · ' + plural(latest.length, 'open alert') + '</span><span class="small text-muted ms-auto">' + (ovOpen ? 'Hide charts ▴' : 'Show charts ▾') + '</span></summary>' + overview(all) + '</details>';
      $('#cc-filters', root).innerHTML = filters(items);
      var q = $('#cc-q', root); if (document.activeElement && document.activeElement.id === 'cc-q') { /* keep focus handled by not re-rendering input while typing */ }
      var byGroup = {}; keyZone = {};
      list.forEach(function (s) { var k = keyOf(s); (byGroup[k] = byGroup[k] || []).push(s); keyZone[k] = s.zone || null; });
      if (arrange) items.forEach(function (s) { var k = keyOf(s); if (!(k in keyZone)) keyZone[k] = s.zone || null; });
      var html = '';
      if (!items.length) html = '<div class="card p-4 text-center"><div class="fs-5 mb-1">No servers are monitored yet</div><div class="text-muted mb-3">Add your production servers and they appear here as live tiles.</div><div><a class="btn btn-primary" href="/Databases/Edit">+ Add server</a></div></div>';
      else if (!list.length) html = '<div class="text-muted p-3">Nothing matches these filters.</div>';
      var ordered = orderGroups(Object.keys(byGroup), byGroup);
      if (arrange && !movable()) arrange = false;
      if (arrange) html += selBar(ordered) + '<div class="alert alert-info small py-2 mb-2">Drag a server onto another group (or tick several and use <b>Move to</b>). Drop it on <b>+ New group</b> to make one. Drag inside a group to change the order; ▲ ▼ order the groups; ✎ renames a group. Every move is saved for everyone and audited; the order is yours.</div>';
      ordered.forEach(function (g, gi) {
        var arr = byGroup[g], w = worst(arr), cnt = { crit: 0, warn: 0, offline: 0 }; arr.forEach(function (s) { if (cnt[s.state] !== undefined) cnt[s.state]++; });
        var open = collapsed[g] && !arrange ? '' : ' open';
        var tools = arrange ? '<span class="ms-auto d-flex gap-1 cc-gtools">' +
          '<button type="button" class="btn btn-sm btn-outline-secondary no-busy" data-gmove="-1" data-gkey="' + esc(g) + '" title="Move this group up"' + (gi === 0 ? ' disabled' : '') + '>▲</button>' +
          '<button type="button" class="btn btn-sm btn-outline-secondary no-busy" data-gmove="1" data-gkey="' + esc(g) + '" title="Move this group down"' + (gi === ordered.length - 1 ? ' disabled' : '') + '>▼</button>' +
          (f.by === 'group' ? '<button type="button" class="btn btn-sm btn-outline-secondary no-busy" data-grename="' + esc(g) + '" title="Rename this group">✎ Rename</button>' : '') + '</span>' : '';
        html += '<details class="mb-2 cc-group" data-g="' + esc(g) + '" data-drop-g="' + esc(g) + '"' + open + '><summary class="grp-head" style="cursor:pointer;list-style:none">' + M.dot(w) + '<h5>' + esc(g) + '</h5>' +
          '<span class="text-muted small">' + plural(arr.length, 'server') + (cnt.crit ? ' · <b class="text-danger">' + cnt.crit + ' critical</b>' : '') + (cnt.offline ? ' · <b class="text-danger">' + cnt.offline + ' unreachable</b>' : '') + (cnt.warn ? ' · <b class="text-warning-emphasis">' + cnt.warn + ' warning</b>' : '') + '</span>' +
          (arrange ? tools : fixedGroup || f.by !== 'group' ? '' : '<a class="btn btn-sm btn-outline-primary ms-auto" href="/Monitor/Group?name=' + encodeURIComponent(g) + '">Group page →</a>') + '</summary>' +
          (f.view === 'list' && !arrange ? listTable(arr, thresholds, alertCounts) :
          '<div class="va-grid" style="--va-min:' + (f.view === 'compact' ? 230 : 290) + 'px" data-layout-key="command-servers" data-default-size="m">' + arr.map(function (s) { return arrangeWrap(s, f.view === 'compact' ? tileCompact(s, thresholds, alertCounts) : tile(s, thresholds, alertCounts, !!fixedGroup)); }).join('') + '</div>') + '</details>';
      });

      $('#cc-tiles', root).innerHTML = html;
      if (window.VATiles) VATiles.init();
      var polled = items.map(function (s) { return s.lastPolledUtc; }).filter(Boolean).sort().pop();
      var lu = $('#cc-updated', root); if (lu) lu.textContent = polled ? 'Updated ' + M.ago(polled) : '';
    }

    /** In arrange mode a tile is draggable and has a tick box (to move several at once). */
    function arrangeWrap(s, html) {
      if (!arrange || s.id === 0) return html;
      return html.replace('<div class="srv-tile card p-3', '<div draggable="true" data-arr-id="' + s.id + '" class="srv-tile card p-3' + (picked[s.id] ? ' cc-picked' : ''))
        .replace('<div class="fw-semibold d-flex align-items-center gap-1" style="min-width:0">', '<div class="fw-semibold d-flex align-items-center gap-1" style="min-width:0"><input type="checkbox" class="form-check-input me-1 cc-pick" data-pick="' + s.id + '"' + (picked[s.id] ? ' checked' : '') + ' aria-label="Select ' + esc(s.name) + '">');
    }
    function pickedIds() { return Object.keys(picked).filter(function (k) { return picked[k]; }).map(Number); }
    function selBar(groups) {
      var n = pickedIds().length;
      return '<div class="cc-selbar card p-2 mb-2 d-flex flex-row flex-wrap align-items-center gap-2">' +
        '<div class="cc-newgroup px-3 py-2 rounded" data-drop-new role="button" tabindex="0" title="Drop servers here, or tick servers and click">＋ New ' + (f.by === 'zone' ? 'network' : 'group') + ' (drop here)</div>' +
        '<b>' + n + ' selected</b>' +
        '<select class="form-select form-select-sm w-auto" id="cc-moveto"' + (n ? '' : ' disabled') + '>' + groups.map(function (g) { return '<option value="' + esc(g) + '">' + esc(g) + '</option>'; }).join('') +
        '<option value="__new">＋ New ' + (f.by === 'zone' ? 'network' : 'group') + '…</option></select>' +
        '<button type="button" class="btn btn-sm btn-primary no-busy" id="cc-moveto-go"' + (n ? '' : ' disabled') + '>Move to</button>' +
        '<button type="button" class="btn btn-sm btn-outline-secondary no-busy" id="cc-pick-none"' + (n ? '' : ' disabled') + '>Clear</button>' +
        '<span class="small text-muted ms-auto">Sizes and tile order inside a group: <b>✎ Customize layout</b> above the servers.</span></div>';
    }
    /** Moves servers to a group (or network, when grouped by network). key = an existing group label, or null to ask for a new name. */
    function moveTo(ids, key) {
      ids = ids.filter(function (i) { return i > 0; });
      if (!ids.length) return;
      var zoneMode = f.by === 'zone', value;
      if (key === null) {
        value = prompt(zoneMode ? 'Name of the new network (for example EST or CST):' : 'Name of the new group (for example Production):', '');
        if (value === null || !value.trim()) return;
        value = value.trim();
      } else value = zoneMode ? keyZone[key] || '' : key;
      var body = zoneMode ? { ids: ids, zone: value, setZone: true } : { ids: ids, group: value };
      api('/servers/move', body).then(function (r) {
        items.forEach(function (s) { if (ids.indexOf(s.id) >= 0) { if (zoneMode) s.zone = value || null; else s.group = value || 'Other'; } });
        picked = {};
        M.toast ? M.toast((r.changed || 0) + ' server(s) moved.') : null;
        render();
      }).catch(function (e) { alert(e.message); });
    }

    /** One line per network zone whose VPN is not connected: its servers are left out of the counts and hidden unless shown. */
    function vpnBanner() {
      var down = zones.filter(function (z) { return z.down; });
      if (!down.length) return '';
      return down.map(function (z) {
        var n = items.filter(function (s) { return s.state === 'vpn' && (s.zone || '').toLowerCase() === String(z.zone).toLowerCase() && (!fixedGroup || s.group === fixedGroup); }).length;
        if (!n) return '';
        return '<div class="alert alert-secondary d-flex flex-wrap align-items-center gap-2 py-2 mb-2" data-vpn-zone="' + esc(z.zone) + '"><span>🔌 <b>' + esc(z.label) + ' not connected (VPN).</b> ' + n + ' server(s) ' + (f.showVpn ? 'shown greyed out' : 'hidden') +
          ' and left out of the counts and alerts' + (z.sinceUtc ? ', since ' + esc(M.ago(z.sinceUtc)) : '') + '. Connect the ' + esc(z.zone) + ' VPN; VishAi checks again on every poll.</span>' +
          '<button type="button" class="btn btn-sm btn-outline-secondary ms-auto no-busy" data-vpn-show>' + (f.showVpn ? 'Hide them' : 'Show them') + '</button></div>';
      }).join('');
    }

    async function loadSummary() { try { var s = await api('/alerts/summary'); latest = (s.latest || []).filter(function (a) { return !a.acked && (!fixedGroup || items.some(function (i) { return i.id === a.targetId && i.group === fixedGroup; })); }); } catch (e) { /* the bell shows the error */ } }

    async function load() {
      try {
        var d = await api('/fleet');
        items = d.items || []; zones = d.zones || []; alertCounts = d.alerts || {}; thresholds = Object.assign({}, DEFAULT_T, d.thresholds || {});
        M.show($('#cc-disabled', root), !d.enabled);
        await loadSummary(); render();
        if (fixedGroup) loadGroupCharts();
        var next = items.some(function (s) { return s.state === 'pending'; }) ? 4000 : Math.max(10, d.pollSeconds || 30) * 1000;
        clearTimeout(timer); timer = setTimeout(load, next);
      } catch (e) {
        $('#cc-tiles', root).innerHTML = M.alertBox('danger', esc(e.message));
        clearTimeout(timer); timer = setTimeout(load, 15000);
      }
    }

    // ---- group page: the servers of one group on the same charts
    var chartKey = '';
    async function loadGroupCharts() {
      var box = $('#grp-charts', root); if (!box) return;
      var list = items.filter(function (s) { return s.group === fixedGroup; }).slice(0, 12);
      var key = list.map(function (s) { return s.id; }).join(',') + '|' + hours;
      if (!list.length) { box.innerHTML = ''; return; }
      try {
        var hist = await Promise.all(list.map(function (s) { return api('/history?targetId=' + s.id + '&hours=' + hours).then(function (h) { return { s: s, pts: h.points || [] }; }); }));
        var palette = [VAC.colors.blue, VAC.colors.cyan, VAC.colors.pink, VAC.colors.amber, VAC.colors.teal, VAC.colors.violet, '#ef4444', '#84cc16', '#0ea5e9', '#f97316', '#a855f7', '#64748b'];
        function series(sel) { return hist.map(function (h, i) { return { name: h.s.name, color: palette[i % palette.length], data: h.pts.map(function (p) { return [Date.parse(p.t), sel(p)]; }) }; }); }
        if (chartKey !== key || !box.dataset.ready) {
          box.dataset.ready = '1'; chartKey = key;
          box.innerHTML = '<div class="card p-3 mb-3"><div class="d-flex flex-wrap justify-content-between align-items-center mb-2"><div class="fw-semibold">Compare servers</div><div class="btn-group btn-group-sm" id="grp-range">' +
            [1, 6, 24, 168].map(function (h) { return '<button class="btn btn-outline-secondary ' + (h === hours ? 'active' : '') + '" data-hours="' + h + '">' + (h < 24 ? h + ' h' : h === 24 ? '24 h' : '7 d') + '</button>'; }).join('') + '</div></div>' +
            '<div class="row g-3"><div class="col-lg-4"><div class="small text-muted">CPU %</div><div id="gc-cpu"></div></div><div class="col-lg-4"><div class="small text-muted">Memory used %</div><div id="gc-mem"></div></div><div class="col-lg-4"><div class="small text-muted">User sessions</div><div id="gc-ses"></div></div></div></div>';
        }
        VAC.line($('#gc-cpu', root), series(function (p) { return p.cpu; }), { yMax: 100, unit: '%', height: 170, thresholds: [{ v: thresholds.cpuCrit, color: VAC.colors.crit }] });
        VAC.line($('#gc-mem', root), series(function (p) { return p.osMemUsed !== null && p.osMemUsed !== undefined ? p.osMemUsed : p.memory; }), { yMax: 100, unit: '%', height: 170, thresholds: [{ v: thresholds.osMemCrit, color: VAC.colors.crit }] });
        VAC.line($('#gc-ses', root), series(function (p) { return p.sessions; }), { height: 170 });
      } catch (e) { box.innerHTML = M.alertBox('danger', esc(e.message)); }
    }

    root.addEventListener('click', function (e) {
      var al = e.target.closest('[data-cc-alerts]');
      if (al && !arrange) {
        e.preventDefault(); e.stopPropagation();
        var tid = Number(al.getAttribute('data-cc-alerts'));
        if (window.VAAlertCenter) window.VAAlertCenter.open(null, { targetId: tid, name: al.getAttribute('data-cc-name'), kind: al.getAttribute('data-cc-kind') });
        else location.href = '/Monitor/Instance?id=' + tid + '&tab=alerts';
        return;
      }
      var st = e.target.closest('[data-cc-state]'); if (st) { var sv = st.getAttribute('data-cc-state'); f.state = f.state === sv ? '' : sv; toUrl(true); render(); return; }
      var vw = e.target.closest('[data-cc-view]'); if (vw) { f.view = vw.getAttribute('data-cc-view'); save(); toUrl(true); render(); return; }
      if (e.target.closest('[data-vpn-show]')) { f.showVpn = !f.showVpn; render(); return; }
      if (e.target.closest('#cc-arrange')) { arrange = !arrange; picked = {}; render(); return; }
      if (arrange) {
        var pk = e.target.closest('[data-pick]'); if (pk) { e.stopPropagation(); picked[pk.getAttribute('data-pick')] = pk.checked; render(); return; }
        if (e.target.closest('.srv-tile')) { e.preventDefault(); return; }   // arranging: tiles never navigate
        var gm = e.target.closest('[data-gmove]');
        if (gm) {
          e.preventDefault();
          var keys = Array.prototype.map.call(root.querySelectorAll('details.cc-group'), function (d) { return d.getAttribute('data-g'); });
          var k = gm.getAttribute('data-gkey'), i = keys.indexOf(k), j = i + Number(gm.getAttribute('data-gmove'));
          if (i < 0 || j < 0 || j >= keys.length) return;
          keys.splice(i, 1); keys.splice(j, 0, k); gOrder[f.by] = keys; saveOrder(); render(); return;
        }
        var rn = e.target.closest('[data-grename]');
        if (rn) {
          e.preventDefault();
          var from = rn.getAttribute('data-grename'), to = prompt('New name for the group "' + from + '":', from);
          if (to === null || !to.trim() || to.trim() === from) return;
          api('/groups/rename', { from: from, to: to.trim() }).then(function (r) {
            items.forEach(function (s) { if (s.group === from) s.group = r.group; });
            gOrder.group = gOrder.group.map(function (x) { return x === from ? r.group : x; }); saveOrder(); render();
          }).catch(function (er) { alert(er.message); });
          return;
        }
        if (e.target.closest('#cc-moveto-go')) { var v = $('#cc-moveto', root).value; moveTo(pickedIds(), v === '__new' ? null : v); return; }
        if (e.target.closest('#cc-pick-none')) { picked = {}; render(); return; }
        if (e.target.closest('[data-drop-new]')) { if (pickedIds().length) moveTo(pickedIds(), null); return; }
        if (e.target.closest('summary.grp-head')) { e.preventDefault(); return; }   // groups stay open while arranging
      }
      var g = e.target.closest('[data-group]'); if (g && !fixedGroup) { f.group = g.getAttribute('data-group'); save(); toUrl(true); render(); return; }
      var hr = e.target.closest('[data-hours]'); if (hr) { hours = Number(hr.getAttribute('data-hours')); try { localStorage.setItem('va-group-hours', hours); } catch (err) { /* ignore */ } chartKey = ''; $('#grp-charts', root).dataset.ready = ''; loadGroupCharts(); return; }
      if (e.target.closest('#btn-refresh')) { var b = e.target.closest('#btn-refresh'); b.disabled = true; api('/fleet/refresh', {}).then(function () { setTimeout(function () { b.disabled = false; load(); }, 2500); }); }
    });
    root.addEventListener('toggle', function (e) {
      if (e.target.id === 'cc-ov') { ovOpen = e.target.open; try { localStorage.setItem('va-cc-ov', ovOpen ? '1' : '0'); } catch (err) { /* ignore */ } var h = e.target.querySelector('.cc-ov-head .ms-auto'); if (h) h.textContent = ovOpen ? 'Hide charts ▴' : 'Show charts ▾'; return; }
    }, true);
    root.addEventListener('toggle', function (e) { var d = e.target.closest && e.target.closest('details.cc-group'); if (d) { collapsed[d.getAttribute('data-g')] = !d.open; try { localStorage.setItem('va-cc-collapsed', JSON.stringify(collapsed)); } catch (err) { /* ignore */ } } }, true);
    root.addEventListener('input', function (e) { if (e.target.id === 'cc-q') { f.q = e.target.value; toUrl(false); var pos = e.target.selectionStart; renderTilesOnly(); } });
    function renderTilesOnly() { var keep = $('#cc-q', root); var v = keep ? keep.value : ''; var sel = keep ? keep.selectionStart : 0; render(); var q2 = $('#cc-q', root); if (q2) { q2.focus(); q2.setSelectionRange(sel, sel); } }
    // ---- drag servers between groups (arrange mode). Same group = reorder (saved in the tile layout); another group = move (saved for everyone).
    function groupOf(el) { var d = el && el.closest && el.closest('[data-drop-g]'); return d ? d.getAttribute('data-drop-g') : null; }
    function clearHot() { Array.prototype.forEach.call(root.querySelectorAll('.cc-drop-hot'), function (x) { x.classList.remove('cc-drop-hot'); }); }
    root.addEventListener('dragstart', function (e) {
      if (!arrange) return;
      var t = e.target.closest && e.target.closest('[data-arr-id]'); if (!t) return;
      var id = Number(t.getAttribute('data-arr-id'));
      drag = { el: t, from: groupOf(t), ids: picked[id] && pickedIds().length > 1 ? pickedIds() : [id] };
      e.dataTransfer.effectAllowed = 'move'; try { e.dataTransfer.setData('text/plain', String(id)); } catch (err) { /* old browsers */ }
      setTimeout(function () { t.classList.add('va-dragging'); }, 0);
    });
    root.addEventListener('dragover', function (e) {
      if (!drag) return;
      var zone = e.target.closest && (e.target.closest('[data-drop-new]') || e.target.closest('[data-drop-g]')); if (!zone) return;
      e.preventDefault(); e.dataTransfer.dropEffect = 'move';
      clearHot(); zone.classList.add('cc-drop-hot');
      // inside its own group: reorder live, like Customize layout
      var over = e.target.closest('[data-arr-id]');
      if (over && over !== drag.el && drag.ids.length === 1 && over.parentElement === drag.el.parentElement) {
        var r = over.getBoundingClientRect(), midY = r.top + r.height / 2, band = r.height * 0.25;
        var after = e.clientY > midY + band || (Math.abs(e.clientY - midY) <= band && e.clientX > r.left + r.width / 2);
        over.parentElement.insertBefore(drag.el, after ? over.nextSibling : over);
      }
    });
    root.addEventListener('drop', function (e) {
      if (!drag) return;
      e.preventDefault();
      var d = drag; endArrangeDrag();
      if (e.target.closest('[data-drop-new]')) { moveTo(d.ids, null); return; }
      var g = groupOf(e.target);
      if (g === null) return;
      if (g !== d.from) moveTo(d.ids, g);
      else if (window.VATiles && VATiles.save) VATiles.save('command-servers');
    });
    function endArrangeDrag() { if (drag && drag.el) drag.el.classList.remove('va-dragging'); drag = null; clearHot(); }
    root.addEventListener('dragend', function () { if (drag) { endArrangeDrag(); render(); } });
    root.addEventListener('keydown', function (e) { if (arrange && (e.key === 'Enter' || e.key === ' ') && e.target.matches && e.target.matches('[data-drop-new]')) { e.preventDefault(); e.target.click(); } });

    root.addEventListener('change', function (e) {
      if (e.target.id === 'cc-platform') { f.platform = e.target.value; save(); toUrl(true); render(); }
      else if (e.target.id === 'cc-by') { f.by = BYS.indexOf(e.target.value) >= 0 ? e.target.value : 'group'; f.group = ''; if (!movable()) arrange = false; save(); toUrl(true); render(); }
      else if (e.target.id === 'cc-sort') { f.sort = e.target.value; save(); toUrl(true); render(); }
      else if (e.target.id === 'cc-problems') { f.problems = e.target.checked; save(); toUrl(true); render(); }
    });
    load();
  }

  // ====================================================================================================================
  // Per-server dashboard (tab on the server page)
  // ====================================================================================================================
  var dashTimer = null;
  function dashboardTab(box, ctx) {
    var id = ctx.id, hours = Number(localStorage.getItem('va-dash-hours')) || 6;
    box.innerHTML = '<div class="p-3"><div id="d-top"></div>' +
      '<div class="d-flex flex-wrap justify-content-between align-items-center my-3 gap-2"><div class="fw-semibold">Health history</div><div class="d-flex gap-2 align-items-center"><span class="small text-muted" id="d-live"></span>' +
      '<div class="btn-group btn-group-sm" id="d-range">' + [1, 6, 24, 168].map(function (h) { return '<button class="btn btn-outline-secondary ' + (h === hours ? 'active' : '') + '" data-hours="' + h + '">' + (h < 24 ? h + ' h' : h === 24 ? '24 h' : '7 d') + '</button>'; }).join('') + '</div></div></div>' +
      '<div id="d-timeline" class="mb-3"></div><div class="row g-3" id="d-charts"></div></div>';

    function chartCard(title, idn, note) { return '<div class="col-lg-6"><div class="card p-3 h-100"><div class="d-flex justify-content-between"><div class="fw-semibold small">' + esc(title) + '</div><div class="small text-muted">' + (note || '') + '</div></div><div id="' + idn + '"></div></div></div>'; }

    async function load() {
      try {
        var res = await Promise.all([api('/fleet'), api('/history?targetId=' + id + '&hours=' + hours), api('/alerts?state=active&targetId=' + id + '&take=30')]);
        if (!box.isConnected || !$('#d-top', box)) return;   // the tab was switched while the data was loading
        var fleet = res[0], hist = res[1], alerts = res[2];
        var s = (fleet.items || []).filter(function (x) { return x.id === id; })[0], t = Object.assign({}, DEFAULT_T, fleet.thresholds || {});
        if (!s) { $('#d-top', box).innerHTML = M.alertBox('info', 'This server is not being polled yet. Make sure <b>Monitor this server</b> is ticked for it on the Databases page.'); return; }
        var m = s.metrics || {}, az = isAzureDb(s), pts = hist.points || [];
        // ---- top strip
        var vols = (s.volumes || []).map(function (v) {
          var used = v.freePct === null || v.freePct === undefined ? null : 100 - v.freePct;
          return { label: v.mount, value: used, text: (v.freeGb !== null && v.freeGb !== undefined ? fmtN(v.freeGb, 1) + ' GB free' : Math.round(used) + '%'), color: used >= 100 - t.diskCritPct ? VAC.colors.crit : used >= 100 - t.diskWarnPct ? VAC.colors.warn : VAC.colors.teal };
        });
        var al = alerts.map(function (a) {
          return '<div class="d-flex gap-2 align-items-start py-1 small"><span class="badge ' + (a.severity === 'crit' ? 'bg-danger' : 'bg-warning text-dark') + '">' + (a.severity === 'crit' ? 'CRIT' : 'WARN') + '</span><span class="flex-grow-1"><b>' + esc(a.title) + '</b><br><span class="text-muted" style="font-size:.72rem">' + esc(a.detail || '') + ' · since ' + M.ago(a.openedUtc) + (a.ackedBy ? ' · ack by ' + esc(a.ackedBy) : '') + '</span></span>' +
            '<button class="btn btn-sm btn-success py-0 no-busy" data-fix="' + a.id + '" data-fix-target="' + id + '">⚡ Fix</button> ' + (a.ackedUtc ? '' : '<button class="btn btn-sm btn-outline-secondary py-0 no-busy" data-ack="' + a.id + '">Ack</button>') + '</div>'; }).join('');
        $('#d-top', box).innerHTML = '<div class="row g-3"><div class="col-lg-5"><div class="card p-3 h-100 state-' + esc(s.state) + '" style="border-left:5px solid ' + (VAC.colors[s.state] || '#94a3b8') + '">' +
          '<div class="d-flex justify-content-between"><div class="fw-semibold">' + M.dot(s.state) + ' ' + esc(M.STATE_LABEL[s.state] || s.state) + '</div><div class="small text-muted">polled ' + M.ago(s.lastPolledUtc) + ' · ' + s.pollMs + ' ms</div></div>' +
          '<div class="my-2">' + gauges(s, t, 110) + '</div>' + kpis(s) +
          '<div class="srv-kpis mt-2"><div><b>' + fmtN(m.rpm) + '</b>requests/min</div><div><b>' + fmtN(m.connections) + '</b>connections</div><div><b>' + (az ? '–' : fmtN(m.ple_sec)) + '</b>PLE (s)</div><div><b>' + (m.uptime_min !== undefined && m.uptime_min !== null ? fmtDur(m.uptime_min * 60) : '–') + '</b>uptime</div></div>' +
          '<div class="mt-2">' + chips(s, 6) + '</div></div></div>' +
          '<div class="col-lg-4"><div class="card p-3 h-100"><div class="small text-muted mb-1">' + (az ? 'Database storage' : 'Disk volumes') + '</div>' + (vols.length ? VAC.hbars(vols, { max: 100 }) : '<div class="vac-empty">No volume data (needs VIEW SERVER STATE).</div>') +
          (m.log_used_pct !== undefined && m.log_used_pct !== null ? '<div class="small text-muted mt-3 mb-1">Fullest transaction log</div>' + VAC.hbars([{ label: m.log_used_db || 'log', value: num(m.log_used_pct), text: Math.round(m.log_used_pct) + '%', color: num(m.log_used_pct) >= t.logUsedCrit ? VAC.colors.crit : num(m.log_used_pct) >= t.logUsedWarn ? VAC.colors.warn : VAC.colors.cyan }], { max: 100 }) : '') + '</div></div>' +
          '<div class="col-lg-3"><div class="card p-3 h-100"><div class="d-flex justify-content-between"><div class="small text-muted mb-1">Open alerts</div>' + (alerts.some(function (a) { return !a.ackedUtc; }) ? '<button class="btn btn-sm btn-link py-0 no-busy" data-ack-all="1">Ack all</button> <button class="btn btn-sm btn-outline-danger py-0 no-busy" data-clear-all="1" title="Dismiss them from the lists">Clear all</button>' : '') + '</div>' + (al || '<div class="vac-empty">No open alerts</div>') + '</div></div></div>';

        // ---- charts
        var stateMap = pts.map(function (p) { return { t: Date.parse(p.t), state: p.state }; });
        $('#d-timeline', box).innerHTML = VAC.timeline(stateMap);
        var mk = function (sel) { return pts.map(function (p) { return [Date.parse(p.t), sel(p)]; }); };
        var c = $('#d-charts', box);
        if (!c.dataset.built || c.dataset.az !== String(az)) {
          c.dataset.built = '1'; c.dataset.az = String(az);
          c.innerHTML = chartCard(az ? 'CPU / DTU %' : 'CPU %', 'ch-cpu', 'average and peak') + chartCard(az ? 'Resource usage %' : 'Memory %', 'ch-mem') +
            chartCard('Sessions', 'ch-ses') + chartCard(az ? 'Workers % of limit' : 'Requests per minute (RPM)', 'ch-thr', az ? '' : 'batch requests × 60') + (az ? chartCard('Requests per minute (RPM)', 'ch-rpm', 'batch requests × 60') : '') +
            chartCard('Blocked requests & deadlocks', 'ch-blk') + chartCard(az ? 'Storage free %' : 'Fullest disk: free % and fullest log: used %', 'ch-disk');
        }
        VAC.line($('#ch-cpu', box), [{ name: 'CPU avg', color: VAC.colors.blue, type: 'area', unit: '%', data: mk(function (p) { return p.cpu; }) }, { name: 'CPU peak', color: VAC.colors.pink, dash: '3 3', unit: '%', data: mk(function (p) { return p.cpuMax; }) }],
          { yMax: 100, height: 180, thresholds: [{ v: t.cpuWarn, color: VAC.colors.warn }, { v: t.cpuCrit, color: VAC.colors.crit }] });
        if (az) VAC.line($('#ch-mem', box), [{ name: 'Data IO', color: VAC.colors.cyan, unit: '%', data: mk(function (p) { return p.dataIo; }) }, { name: 'Log IO', color: VAC.colors.violet, unit: '%', data: mk(function (p) { return p.logWrite; }) }, { name: 'Memory', color: VAC.colors.amber, unit: '%', data: mk(function (p) { return p.memory; }) }], { yMax: 100, height: 180, thresholds: [{ v: t.ioWarn, color: VAC.colors.warn }, { v: t.ioCrit, color: VAC.colors.crit }] });
        else VAC.line($('#ch-mem', box), [{ name: 'OS memory used', color: VAC.colors.violet, type: 'area', unit: '%', data: mk(function (p) { return p.osMemUsed; }) }, { name: 'SQL memory vs target', color: VAC.colors.amber, unit: '%', data: mk(function (p) { return p.memory; }) }], { yMax: 100, height: 180, thresholds: [{ v: t.osMemWarn, color: VAC.colors.warn }, { v: t.osMemCrit, color: VAC.colors.crit }] });
        VAC.line($('#ch-ses', box), [{ name: 'User sessions', color: VAC.colors.blue, type: 'area', data: mk(function (p) { return p.sessions; }) }, { name: 'Active requests', color: VAC.colors.teal, data: mk(function (p) { return p.active; }) }], { height: 180 });
        if (az) VAC.line($('#ch-thr', box), [{ name: 'Workers', color: VAC.colors.cyan, unit: '%', data: mk(function (p) { return p.worker; }) }], { yMax: 100, height: 180 });
        var rpmSeries = [{ name: 'Requests/min', color: VAC.colors.cyan, type: 'area', data: mk(function (p) { return p.batchReqSec === null || p.batchReqSec === undefined ? null : Math.round(p.batchReqSec * 60); }) }];
        if (az) VAC.line($('#ch-rpm', box), rpmSeries, { height: 180 }); else VAC.line($('#ch-thr', box), rpmSeries, { height: 180 });
        VAC.line($('#ch-blk', box), [{ name: 'Blocked (peak)', color: VAC.colors.crit, type: 'bar', data: mk(function (p) { return p.blocked; }) }, { name: 'Deadlocks', color: VAC.colors.amber, type: 'bar', data: mk(function (p) { return p.deadlocks; }) }], { height: 180 });
        VAC.line($('#ch-disk', box), az ? [{ name: 'Storage free', color: VAC.colors.teal, type: 'area', unit: '%', data: mk(function (p) { return p.minDiskFree; }) }] :
          [{ name: 'Fullest disk free', color: VAC.colors.teal, type: 'area', unit: '%', data: mk(function (p) { return p.minDiskFree; }) }, { name: 'Fullest log used', color: VAC.colors.pink, unit: '%', data: mk(function (p) { return p.logUsed; }) }],
          { yMax: 100, height: 180, thresholds: [{ v: t.diskWarnPct, color: VAC.colors.warn }, { v: t.diskCritPct, color: VAC.colors.crit }] });
        $('#d-live', box).textContent = 'live · updated ' + new Date().toLocaleTimeString();
      } catch (e) { var top = $('#d-top', box); if (top) top.innerHTML = M.alertBox('danger', esc(e.message)); }
    }

    box.addEventListener('click', async function (e) {
      var hr = e.target.closest('[data-hours]'); if (hr) { hours = Number(hr.getAttribute('data-hours')); try { localStorage.setItem('va-dash-hours', hours); } catch (err) { /* ignore */ } $all('#d-range .btn', box).forEach(function (b) { b.classList.toggle('active', Number(b.getAttribute('data-hours')) === hours); }); load(); return; }
      var ack = e.target.closest('[data-ack]'); if (ack) { await api('/alerts/ack', { id: Number(ack.getAttribute('data-ack')) }); load(); window.dispatchEvent(new Event('va-alerts-changed')); return; }
      if (e.target.closest('[data-clear-all]')) { if (confirm('Clear all open alerts of this server? They leave the lists; they close by themselves when the problem ends.')) { await api('/alerts/dismiss', { targetId: id }); load(); window.dispatchEvent(new Event('va-alerts-changed')); } return; }
      if (e.target.closest('[data-ack-all]')) { await api('/alerts/ack', { all: true, targetId: id }); load(); window.dispatchEvent(new Event('va-alerts-changed')); }
    });
    load();
    clearInterval(dashTimer); dashTimer = setInterval(load, 15000);
  }
  function disposeDashboard() { clearInterval(dashTimer); dashTimer = null; }

  M.extra.command = commandPage;
  M.instanceTabs = M.instanceTabs || [];
  M.instanceTabs.push({ key: 'dashboard', label: '📊 Dashboard', before: true, render: dashboardTab, dispose: disposeDashboard });
  M.gauges = gauges; M.kpis = kpis; M.chips = chips;
})();

