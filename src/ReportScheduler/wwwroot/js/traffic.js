/* VishAi Database traffic dashboard (Pages/Monitor/Traffic.cshtml, API /api/monitor/traffic).
 * Security verdict, world map (Equal Earth projection, countries shaded by the chosen measure, arcs from each source to the server
 * it talks to, suspicious addresses in red, zoomed to the traffic), databases / sources / threats panel, security findings,
 * then timeline by country, regions, a source -> server -> database Sankey, ranked bars, top clients and collection status.
 * Plain SVG, no dependencies. Every text from the server is escaped; the server decides what a person may change. */
(function () {
  'use strict';
  var root = document.getElementById('trf-root'); if (!root) return;
  var HDR = { 'X-VishAi-Request': '1' };
  var NS_W = 1000;
  var STORE = 'trf-state';

  var METRICS = [
    { k: 'req', label: 'Requests', s: 'req', long: 'Requests (TDS packets received)', fmt: fmtNum },
    { k: 'resp', label: 'Responses', s: 'resp', long: 'Responses (TDS packets sent)', fmt: fmtNum },
    { k: 'bytesOut', label: 'Data out ≈', s: 'out', long: 'Data sent to clients (upper bound)', fmt: fmtBytes },
    { k: 'bytesIn', label: 'Data in ≈', s: 'in', long: 'Data received from clients (upper bound)', fmt: fmtBytes },
    { k: 'cpuMs', label: 'CPU time', s: 'CPU', long: 'CPU time used by these sessions', fmt: fmtMs },
    { k: 'reads', label: 'Logical reads', s: 'reads', long: 'Pages read (logical reads)', fmt: fmtNum },
    { k: 'connects', label: 'Connections opened', s: 'conn', long: 'New connections opened', fmt: fmtNum }
  ];
  var SERIES = ['var(--trf-s1)', 'var(--trf-s2)', 'var(--trf-s3)', 'var(--trf-s4)', 'var(--trf-s5)'];

  var KEEP = ['range', 'hide', 'metric', 'metrics', 'external', 'region', 'mapMode', 'side', 'detail', 'base', 'proj', 'motion', 'hrole'];
  var S = { hrole: 'all', range: '24h', target: '', db: '', hide: [], metric: 'req', external: false, region: 'c', mapMode: 'all', side: 'dbs', detail: 'time', tlTable: false, base: 'day', proj: 'globe', motion: true, flow: null, cfg: null, data: null, world: null, view: null, autoFit: true, timer: null, seq: 0 };
  try { var saved = JSON.parse(localStorage.getItem(STORE) || '{}'); KEEP.forEach(function (k) { if (saved[k] !== undefined) S[k] = saved[k]; }); } catch (e) { /* ignore */ }
  // One filter only: the servers and databases the person unticked ("3" = server 3, "3:Sales" = one database).
  if (!Array.isArray(S.hide)) S.hide = [];
  // Measures shown together on the globe; S.metric (one of them) sizes the lines and ranks everything.
  if (!Array.isArray(S.metrics)) S.metrics = [S.metric];
  S.metrics = METRICS.map(function (m) { return m.k; }).filter(function (k) { return S.metrics.indexOf(k) >= 0; });
  if (!S.metrics.length) S.metrics = ['req'];
  if (S.metrics.indexOf(S.metric) < 0) S.metric = S.metrics[0];
  S.target = ''; S.db = '';
  function save() { try { var o = {}; KEEP.forEach(function (k) { o[k] = S[k]; }); localStorage.setItem(STORE, JSON.stringify(o)); } catch (e) { /* ignore */ } }

  // ------------------------------------------------------------------ helpers
  function $(id) { return document.getElementById(id); }
  function esc(s) { return String(s === null || s === undefined ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function fmtNum(v) {
    v = Number(v) || 0; var a = Math.abs(v);
    if (a >= 1e9) return (v / 1e9).toFixed(a >= 1e10 ? 0 : 1) + 'B';
    if (a >= 1e6) return (v / 1e6).toFixed(a >= 1e7 ? 0 : 1) + 'M';
    if (a >= 1e4) return (v / 1e3).toFixed(0) + 'k';
    if (a >= 1e3) return (v / 1e3).toFixed(1) + 'k';
    return String(Math.round(v));
  }
  function fmtBytes(v) {
    v = Number(v) || 0; var u = ['B', 'KB', 'MB', 'GB', 'TB']; var i = 0;
    while (v >= 1024 && i < u.length - 1) { v /= 1024; i++; }
    return (i === 0 ? Math.round(v) : v.toFixed(v >= 100 ? 0 : 1)) + ' ' + u[i];
  }
  function fmtMs(v) {
    v = Number(v) || 0;
    if (v < 1000) return Math.round(v) + ' ms';
    var s = v / 1000; if (s < 120) return s.toFixed(s >= 10 ? 0 : 1) + ' s';
    var m = s / 60; if (m < 120) return m.toFixed(m >= 10 ? 0 : 1) + ' min';
    return (m / 60).toFixed(1) + ' h';
  }
  function metric() { return METRICS.find(function (m) { return m.k === S.metric; }) || METRICS[0]; }
  function val(t) { return t ? Number(t[S.metric]) || 0 : 0; }
  function shownMetrics() { return METRICS.filter(function (m) { return S.metrics.indexOf(m.k) >= 0; }); }
  function many() { return S.metrics.length > 1; }
  /** Every ticked measure of a total, short: "req 1.2k · resp 980 · CPU 3 s". */
  function mline(t, sep) { return shownMetrics().map(function (m) { return m.s + ' ' + m.fmt(t ? t[m.k] : 0); }).join(sep || ' · '); }
  /** The same, two measures per line, for labels on the globe. */
  function mlines(t) { var a = shownMetrics().map(function (m) { return m.s + ' ' + m.fmt(t ? t[m.k] : 0); }), out = []; for (var i = 0; i < a.length; i += 2) out.push(a.slice(i, i + 2).join(' · ')); return out.join('\n'); }
  /** What the map shows, in words. */
  function measureWords() {
    var ms = shownMetrics();
    if (ms.length === METRICS.length) return 'All measures (sized by ' + metric().label.toLowerCase() + ')';
    return ms.length > 1 ? ms.map(function (m) { return m.label; }).join(', ') + ' (sized by ' + metric().label.toLowerCase() + ')' : metric().long;
  }
  function any(t) { return !!t && ((Number(t.req) || 0) + (Number(t.resp) || 0) + (Number(t.connects) || 0) + (Number(t.cpuMs) || 0) + (Number(t.bytesOut) || 0)) > 0; }
  /** A source known only by its country: drawn at the country's centre, never at street level. */
  function approx(src) { return !!src && src.kind === 'geo' && !src.city; }
  /** How much in the period, in words: "1.2k requests". */
  function total(n, what) { n = Number(n) || 0; return fmtNum(n) + ' ' + what + (n === 1 ? '' : 's'); }
  function pct(a, b) { return b > 0 ? Math.round(a * 1000 / b) / 10 : 0; }
  function when(iso) { if (!iso) return 'never'; var d = new Date(iso); return isNaN(d) ? '' : d.toLocaleString(); }
  function ago(iso) {
    if (!iso) return 'never'; var s = Math.round((Date.now() - new Date(iso).getTime()) / 1000);
    if (s < 5) return 'just now';   // a clock a little ahead of this browser must never read "-1079 s ago"
    if (s < 60) return s + ' s ago'; if (s < 3600) return Math.round(s / 60) + ' min ago'; if (s < 86400) return Math.round(s / 3600) + ' h ago'; return Math.round(s / 86400) + ' d ago';
  }

  function api(method, url, body, raw) {
    var init = { method: method, credentials: 'same-origin', headers: Object.assign({}, HDR) };
    if (raw) { init.body = raw; init.headers['Content-Type'] = 'application/octet-stream'; }
    else if (body !== undefined) { init.body = JSON.stringify(body); init.headers['Content-Type'] = 'application/json'; }
    return fetch(url, init).then(function (r) {
      return r.text().then(function (t) {
        var j = null; try { j = t ? JSON.parse(t) : null; } catch (e) { /* not JSON */ }
        if (!r.ok) { var err = new Error((j && j.error) || ('HTTP ' + r.status)); err.status = r.status; throw err; }
        return j;
      });
    });
  }

  // ------------------------------------------------------------------ geography
  var A1 = 1.340264, A2 = -0.081106, A3 = 0.000893, A4 = 0.003796, MM = Math.sqrt(3) / 2;
  function eqEarth(lon, lat) {
    var l = lon * Math.PI / 180, p = lat * Math.PI / 180;
    var t = Math.asin(MM * Math.sin(p)), t2 = t * t, t6 = t2 * t2 * t2;
    return [l * Math.cos(t) / (MM * (A1 + 3 * A2 * t2 + t6 * (7 * A3 + 9 * A4 * t2))), t * (A1 + A2 * t2 + t6 * (A3 + A4 * t2))];
  }
  var XMAX = eqEarth(180, 0)[0], SCALE = NS_W / (2 * XMAX);
  var YTOP = eqEarth(0, 84)[1] * SCALE, YBOT = eqEarth(0, -58)[1] * SCALE;
  var MAP_H = Math.round(YTOP - YBOT);
  function P(lon, lat) { var q = eqEarth(lon, lat); return [NS_W / 2 + q[0] * SCALE, YTOP - q[1] * SCALE]; }

  function loadWorld() {
    if (S.world) return Promise.resolve(S.world);
    return fetch(root.getAttribute('data-world'), { credentials: 'same-origin' }).then(function (r) { return r.json(); }).then(function (w) {
      var by = {}; w.countries.forEach(function (c) { by[c.i] = c; }); w.by = by; S.world = w; return w;
    });
  }
  function country(iso) { return S.world && iso ? S.world.by[iso] : null; }
  function groupName(k) {
    if (k === 'internal') return 'Internal (same machine, private and named networks)';
    if (k === 'unknown') return 'Unknown location';
    var c = country(k); return c ? c.n : k;
  }
  function centroid(iso) { var c = country(iso); return c ? P(c.x, c.y) : null; }
  function has(v) { return v !== null && v !== undefined; }
  /** [lon, lat] of a place: its own coordinates (a city from the IP table, a named network, a placed server), else its country's centre. */
  function placeLL(kind, lat, lon, iso) {
    if ((kind === 'geo' || kind === 'network' || kind === 'server') && has(lat) && has(lon)) return [lon, lat];
    if ((kind === 'geo' || kind === 'network' || kind === 'server') && iso) { var c = country(iso); return c ? [c.x, c.y] : null; }
    return null;
  }
  function serverLL(s) { return s && s.place ? placeLL('server', s.place.lat, s.place.lon, s.place.iso) : null; }
  function sourceLL(src) { return src ? placeLL(src.kind, src.lat, src.lon, src.iso) : null; }
  function threatLL(t) { return placeLL(t.placeKind, t.lat, t.lon, t.iso); }

  // ------------------------------------------------------------------ tooltip
  var tip = $('trf-tip'), TIPS = [];
  function tipRows(t) {
    return '<table>' + METRICS.filter(function (m) { return m.k !== 'connects' || t.connects; }).map(function (m) {
      return '<tr' + (S.metrics.indexOf(m.k) >= 0 ? ' class="fw-bold"' : '') + '><td>' + (m.k === S.metric && many() ? '&#9679; ' : '') + '' + esc(m.label) + '</td><td>' + esc(m.fmt(t[m.k])) + '</td></tr>';
    }).join('') + (t.sessions !== undefined ? '<tr><td>Peak sessions</td><td>' + esc(fmtNum(t.sessions)) + '</td></tr>' : '') + '</table>';
  }
  function addTip(html) { TIPS.push(html); return TIPS.length - 1; }
  function showTip(e, html) {
    tip.innerHTML = html; tip.hidden = false;
    var w = tip.offsetWidth, h = tip.offsetHeight, x = e.clientX + 14, y = e.clientY + 14;
    if (x + w > window.innerWidth - 8) x = e.clientX - w - 14;
    if (y + h > window.innerHeight - 8) y = e.clientY - h - 14;
    tip.style.left = Math.max(4, x) + 'px'; tip.style.top = Math.max(4, y) + 'px';
  }
  function hideTip() { tip.hidden = true; }
  root.addEventListener('mousemove', function (e) {
    var el = e.target.closest ? e.target.closest('[data-tip]') : null;
    if (el && root.contains(el)) showTip(e, TIPS[+el.getAttribute('data-tip')] || ''); else if (!e.target.closest || !e.target.closest('[data-tl]')) hideTip();
  });
  root.addEventListener('mouseleave', hideTip);

  // ------------------------------------------------------------------ filters
  function buildFilters() {
    $('trf-range').innerHTML = ['1h', '6h', '24h', '7d', '30d'].map(function (r) {
      return '<button type="button" class="btn btn-outline-secondary' + (r === S.range ? ' active' : '') + '" data-range="' + r + '" aria-pressed="' + (r === S.range) + '">' + r + '</button>';
    }).join('');
    renderMeasures();
    $('trf-external').checked = !!S.external;
    root.querySelectorAll('[data-mode]').forEach(function (b) { var on = b.getAttribute('data-mode') === S.mapMode; b.classList.toggle('active', on); b.setAttribute('aria-pressed', String(on)); });
  }
  $('trf-range').addEventListener('click', function (e) {
    var b = e.target.closest('[data-range]'); if (!b) return;
    S.range = b.getAttribute('data-range'); S.autoFit = true; save(); buildFilters(); load();
  });
  /** The Measure checklist: tick any number; the "Size by" choice is one of the ticked ones. */
  function renderMeasures() {
    var ms = shownMetrics();
    $('trf-mpick-btn').textContent = ms.length === METRICS.length ? 'Measures: All' : ms.length > 1 ? 'Measures: ' + ms.length + ' (size by ' + metric().label + ')' : 'Measure: ' + metric().label;
    $('trf-mpick-list').innerHTML = METRICS.map(function (m) {
      var on = S.metrics.indexOf(m.k) >= 0, id = 'trf-mp-' + m.k;
      return '<div class="trf-mrow"><input class="form-check-input" type="checkbox" id="' + id + '" data-metric="' + m.k + '"' + (on ? ' checked' : '') + '>' +
        '<label for="' + id + '">' + esc(m.label) + ' <small class="text-muted">' + esc(m.long) + '</small></label>' +
        '<label class="sz"><input type="radio" name="trf-size-by" data-size="' + m.k + '"' + (m.k === S.metric ? ' checked' : '') + (on ? '' : ' disabled') + '> Size by</label></div>';
    }).join('');
  }
  function setMeasures(list, sizeBy) {
    S.metrics = METRICS.map(function (m) { return m.k; }).filter(function (k) { return list.indexOf(k) >= 0; });
    if (!S.metrics.length) S.metrics = [sizeBy || S.metric || 'req'];
    if (sizeBy && S.metrics.indexOf(sizeBy) >= 0) S.metric = sizeBy;
    if (S.metrics.indexOf(S.metric) < 0) S.metric = S.metrics[0];
    save(); renderMeasures(); if (S.data) { TIPS = []; render(); }
  }
  $('trf-mpick-panel').addEventListener('change', function (e) {
    var cb = e.target.closest('input[data-metric]'), r = e.target.closest('input[data-size]');
    if (r) { setMeasures(S.metrics, r.getAttribute('data-size')); return; }
    if (!cb) return;
    var k = cb.getAttribute('data-metric'), l = S.metrics.filter(function (x) { return x !== k; });
    if (cb.checked) l.push(k);
    setMeasures(l, cb.checked && !S.metrics.length ? k : null);
  });
  $('trf-mpick-panel').addEventListener('click', function (e) {
    var b = e.target.closest('[data-mpick]'); if (!b) return;
    var a = b.getAttribute('data-mpick');
    setMeasures(a === 'all' ? METRICS.map(function (m) { return m.k; }) : [a], a === 'all' ? S.metric : a);
  });
  document.addEventListener('click', function (e) { var d = $('trf-mpick'); if (d.open && !d.contains(e.target)) d.open = false; });
  $('trf-live-find').addEventListener('input', function (e) { LIVE.find = e.target.value; renderLive(); });

  // ------------------------------------------------------------------ audit report: one self-contained HTML file of what the page shows
  function auditReport() {
    var d = S.data; if (!d) return;
    var T = d.totals, TH = threats(), L = LIVE.data;
    function tbl(head, rows) { return rows.length ? '<table><thead><tr>' + head.map(function (h) { return '<th>' + esc(h) + '</th>'; }).join('') + '</tr></thead><tbody>' + rows.map(function (r) { return '<tr>' + r.map(function (c) { return '<td>' + esc(c) + '</td>'; }).join('') + '</tr>'; }).join('') + '</tbody></table>' : '<p class="m">None.</p>'; }
    var servers = (S.cfg ? S.cfg.servers : []).filter(function (s) { return !hidesServer(s.id); });
    var hiddenDbs = S.hide.filter(function (h) { return h.indexOf(':') > 0; }).map(function (h) { var i = h.indexOf(':'); return serverName(+h.slice(0, i)) + ' / ' + h.slice(i + 1); });
    var html = '<!DOCTYPE html><html lang="en"><head><meta charset="utf-8"><title>Database traffic report</title><style>' +
      'body{font:14px/1.45 Segoe UI,Arial,sans-serif;color:#111;margin:24px;max-width:1200px}h1{font-size:22px;margin:0 0 4px}h2{font-size:16px;margin:22px 0 6px;border-bottom:1px solid #ccc;padding-bottom:3px}' +
      'table{border-collapse:collapse;width:100%;font-size:12px}th,td{border:1px solid #ddd;padding:3px 6px;text-align:left;vertical-align:top}th{background:#f2f2f2}.m{color:#555}.k{display:inline-block;margin:0 18px 8px 0}.k b{display:block;font-size:18px}' +
      '.sev-critical,.sev-high{color:#a40000;font-weight:600}</style></head><body>' +
      '<h1>Database traffic report</h1><div class="m">Period: ' + esc(new Date(d.fromUtc).toLocaleString()) + ' – ' + esc(new Date(d.toUtc).toLocaleString()) + ' (' + esc(rangeWords()) + ') · generated ' + esc(new Date().toLocaleString()) + ' by VishAi</div>' +
      '<p>Servers included: ' + esc(servers.map(function (s) { return s.name; }).join(', ') || 'none') + (hiddenDbs.length ? '<br>Databases left out: ' + esc(hiddenDbs.join(', ')) : '') + '</p>' +
      '<h2>Summary</h2>' + [['Client addresses', fmtNum(d.clients)], ['Requests (packets in)', fmtNum(T.req)], ['Responses (packets out)', fmtNum(T.resp)], ['Data in ≈', fmtBytes(T.bytesIn)], ['Data out ≈', fmtBytes(T.bytesOut)], ['Connections opened', fmtNum(T.connects)], ['Peak open sessions', fmtNum(T.sessions)], ['Security', (d.security && d.security.verdict) || '']]
        .map(function (k) { return '<span class="k">' + esc(k[0]) + '<b>' + esc(k[1]) + '</b></span>'; }).join('') +
      '<h2>Open connections at ' + esc(L ? new Date(L.atUtc).toLocaleString() : '(not read)') + '</h2>' +
      (L ? '<p>' + fmtNum(L.total) + ' open, ' + fmtNum(L.running) + ' running a query.</p>' + tbl(['Server', 'Database', 'Client machine', 'Address', 'From', 'Program', 'Login', 'Open', 'Running'], L.rows.map(function (r) { return [r.server, r.database, r.host, r.addr, r.place, r.program, r.login, r.sessions, r.active]; })) : '<p class="m">Not available.</p>') +
      '<h2>Traffic by server and database</h2>' + tbl(['Server', 'Database', 'Requests', 'Responses', 'Data out ≈', 'Connections opened', 'Peak sessions'], (d.databases || []).map(function (x) { return [serverName(x.targetId), x.database, fmtNum(x.totals.req), fmtNum(x.totals.resp), fmtBytes(x.totals.bytesOut), fmtNum(x.totals.connects), fmtNum(x.totals.sessions)]; })) +
      '<h2>Client machines</h2>' + tbl(['Server', 'Database', 'Client machine', 'Address', 'From', 'Program', 'Login', 'Requests', 'Responses', 'Data out ≈', 'Connections opened'], (d.topClients || []).map(function (c) { var src = sourceById(c.source); return [serverName(c.targetId), c.database, c.host, c.addr, src ? sourceLabel(src) : '', c.program, c.login, fmtNum(c.totals.req), fmtNum(c.totals.resp), fmtBytes(c.totals.bytesOut), fmtNum(c.totals.connects)]; })) +
      '<h2>Countries</h2>' + tbl(['Country / place', 'Requests', 'Responses', 'Data out ≈'], (d.countries || []).map(function (c) { return [groupName(c.key), fmtNum(c.totals.req), fmtNum(c.totals.resp), fmtBytes(c.totals.bytesOut)]; })) +
      '<h2>Security findings</h2>' + (TH.length ? '<table><thead><tr><th>Severity</th><th>Finding</th><th>Address</th><th>Server / database</th><th>First – last seen</th><th>Count</th><th>Technique</th></tr></thead><tbody>' + TH.map(function (t) {
          return '<tr><td class="sev-' + esc(t.severity) + '">' + esc(t.severity) + '</td><td><b>' + esc(t.title) + '</b><br>' + esc(t.detail) + '<br><i>' + esc(t.advice) + '</i></td><td>' + esc(t.addr || '') + '</td><td>' + esc((has(t.targetId) ? serverName(t.targetId) : '') + (t.database ? ' / ' + t.database : '')) + '</td><td>' + esc(new Date(t.firstUtc).toLocaleString() + ' – ' + new Date(t.lastUtc).toLocaleString()) + '</td><td>' + esc(t.count) + '</td><td>' + esc(t.technique + ' ' + t.techniqueName) + '</td></tr>'; }).join('') + '</tbody></table>' : '<p>No finding in this period.</p>') +
      '<h2>How this was measured</h2><p class="m">VishAi reads each server\'s user sessions (sys.dm_exec_connections and sys.dm_exec_sessions) every ' + esc(S.cfg ? S.cfg.pollSeconds : 30) + ' seconds and keeps ' + esc(S.cfg ? S.cfg.bucketMinutes : 5) + '-minute totals per client. ' +
      'Requests and responses are network packets; data is packets × packet size (an upper bound). SQL Server sees the machine that opens the connection (usually an application server), never the end user behind it. ' +
      'Places come from server settings, named networks and an offline IP table; a server with no known place is listed but not mapped. VishAi\'s own monitoring connections are left out.</p></body></html>';
    var a = document.createElement('a');
    a.href = URL.createObjectURL(new Blob([html], { type: 'text/html' }));
    a.download = 'database-traffic-report-' + S.range + '-' + new Date().toISOString().slice(0, 16).replace(/[:T]/g, '') + '.html';
    document.body.appendChild(a); a.click(); setTimeout(function () { URL.revokeObjectURL(a.href); a.remove(); }, 1000);
  }
  $('trf-audit-btn').addEventListener('click', auditReport);
  $('trf-hosts-card').addEventListener('click', function (e) {
    var b = e.target.closest('[data-hrole]'); if (b) { S.hrole = b.getAttribute('data-hrole'); save(); TIPS = []; renderHosts(); return; }
    var sv = e.target.closest('[data-hserver]'); if (sv) { focusServer(+sv.getAttribute('data-hserver')); return; }
    var th = e.target.closest('[data-hthreat]'); if (th) { var card = $('trf-security-card'); if (card) card.scrollIntoView({ behavior: 'smooth', block: 'start' }); }
  });
  $('trf-external').addEventListener('change', function () { S.external = this.checked; S.autoFit = true; save(); load(); });
  // Ticking a box waits a moment, so several boxes can be changed before the numbers are added up again.
  // Every box can always be ticked by hand: a database under an unticked server brings that server back with only that database.
  function dbsOfServer(id) { return ((S.data && S.data.allDatabases) || []).filter(function (x) { return x.targetId === id; }).map(function (x) { return x.database || ''; }); }
  $('trf-pick-list').addEventListener('change', function (e) {
    var cb = e.target.closest('input[data-hide-key]'); if (!cb) return;
    var key = cb.getAttribute('data-hide-key'), set = {};
    S.hide.forEach(function (k) { set[k] = 1; });
    var colon = key.indexOf(':');
    if (colon < 0) {
      // A server box: ticked = the server and all its databases, unticked = none of it.
      Object.keys(set).forEach(function (k) { if (k.indexOf(key + ':') === 0) delete set[k]; });
      if (cb.checked) delete set[key]; else set[key] = 1;
    } else {
      var sid = key.slice(0, colon);
      if (cb.checked && set[sid]) {
        delete set[sid];
        dbsOfServer(+sid).forEach(function (db) { var k = sid + ':' + db; if (k !== key) set[k] = 1; });
      }
      if (cb.checked) delete set[key]; else set[key] = 1;
    }
    setHide(Object.keys(set), true);
  });
  $('trf-pick-panel').addEventListener('click', function (e) {
    var b = e.target.closest('[data-pick]'); if (!b) return;
    var a = b.getAttribute('data-pick');
    if (a === 'all') setHide([], false);
    else if (a === 'none') setHide((S.cfg ? S.cfg.servers : []).map(function (s) { return String(s.id); }), false);
    else if (a === 'match') onlyMatching();
    else if (a === 'only') { $('trf-pick').open = false; focusDatabase(+b.getAttribute('data-t'), b.getAttribute('data-db')); }
    else if (a === 'only-server') { $('trf-pick').open = false; focusServer(+b.getAttribute('data-t')); }
  });
  $('trf-pick-find').addEventListener('input', filterPick);
  $('trf-pick-find').addEventListener('keydown', function (e) { if (e.key === 'Enter') { e.preventDefault(); onlyMatching(); } });
  /** Shows only the rows whose server or database name contains the search text. */
  function filterPick() {
    var q = $('trf-pick-find').value.trim().toLowerCase(), n = 0;
    $('trf-pick-list').querySelectorAll('.trf-pick-srv').forEach(function (g) {
      var srv = (g.getAttribute('data-name') || '').toLowerCase(), srvHit = !q || srv.indexOf(q) >= 0, any = false;
      g.querySelectorAll('.trf-pick-row.db').forEach(function (r) {
        var hit = srvHit || (r.getAttribute('data-name') || '').toLowerCase().indexOf(q) >= 0;
        r.hidden = !hit; if (hit && r.getAttribute('data-name') !== null) { any = true; n++; }
      });
      g.hidden = !(srvHit || any);
    });
    $('trf-pick-match').hidden = !q;
    $('trf-pick-match').textContent = 'Only matching (' + n + ')';
  }
  /** Keeps exactly the databases the search finds (a server whose name matches keeps all of its databases). */
  function onlyMatching() {
    var q = $('trf-pick-find').value.trim().toLowerCase(); if (!q || !S.cfg) return;
    var list = [];
    S.cfg.servers.forEach(function (s) {
      if (s.name.toLowerCase().indexOf(q) >= 0) return;
      var dbs = dbsOfServer(s.id), keep = dbs.filter(function (db) { return db.toLowerCase().indexOf(q) >= 0; });
      if (!keep.length) { list.push(String(s.id)); return; }
      dbs.forEach(function (db) { if (keep.indexOf(db) < 0) list.push(s.id + ':' + db); });
    });
    setHide(list, false);
  }
  document.addEventListener('click', function (e) { var d = $('trf-pick'); if (d.open && !d.contains(e.target)) d.open = false; });
  function setHide(list, later) {
    S.hide = list.slice(0, 500); S.autoFit = true; save(); renderPick();
    clearTimeout(S.pickTimer);
    if (later) S.pickTimer = setTimeout(load, 700); else load();
  }
  $('trf-refresh').addEventListener('click', function () { loadConfig().then(function () { return load(true); }); });
  $('trf-map-mode').addEventListener('click', function (e) {
    var b = e.target.closest('[data-mode]'); if (!b) return;
    S.mapMode = b.getAttribute('data-mode'); S.autoFit = true; save(); buildFilters(); if (S.data) { TIPS = []; renderMap(); }
  });
  $('trf-help-btn').addEventListener('click', function () {
    var h = $('trf-help'), open = h.classList.toggle('d-none') === false; this.setAttribute('aria-expanded', String(open));
  });
  root.querySelectorAll('[data-region]').forEach(function (b) {
    b.classList.toggle('active', b.getAttribute('data-region') === S.region);
    b.addEventListener('click', function () {
      S.region = b.getAttribute('data-region'); save();
      root.querySelectorAll('[data-region]').forEach(function (x) { x.classList.toggle('active', x === b); });
      renderRegions();
    });
  });
  $('trf-tl-table-btn').addEventListener('click', function () { S.tlTable = !S.tlTable; this.setAttribute('aria-pressed', String(S.tlTable)); this.textContent = S.tlTable ? 'Chart' : 'Table'; renderTimeline(); });

  // Tabs without Bootstrap's script: a button shows its pane and hides its siblings.
  function tabs(listId, attr, paneAttr, key) {
    var list = $(listId);
    function show(name) {
      list.querySelectorAll('[' + attr + ']').forEach(function (b) { var on = b.getAttribute(attr) === name; b.classList.toggle('active', on); b.setAttribute('aria-selected', String(on)); });
      root.querySelectorAll('[' + paneAttr + ']').forEach(function (p) { p.hidden = p.getAttribute(paneAttr) !== name; });
      S[key] = name; save();
    }
    list.addEventListener('click', function (e) { var b = e.target.closest('[' + attr + ']'); if (b) show(b.getAttribute(attr)); });
    show(S[key] || list.querySelector('[' + attr + ']').getAttribute(attr));
    return show;
  }
  var showSide = tabs('trf-side-tabs', 'data-side', 'data-side-pane', 'side');
  var showDetail = tabs('trf-detail-tabs', 'data-detail', 'data-detail-pane', 'detail');

  function query() {
    var q = 'range=' + encodeURIComponent(S.range);
    S.hide.forEach(function (k) { q += '&hide=' + encodeURIComponent(k); });
    if (S.external) q += '&external=true';
    return q;
  }
  function timeZone() { try { return Intl.DateTimeFormat().resolvedOptions().timeZone || ''; } catch (e) { return ''; } }

  // ------------------------------------------------------------------ loading
  function loadConfig() {
    return api('GET', '/api/monitor/traffic/config?tz=' + encodeURIComponent(timeZone())).then(function (c) {
      S.cfg = c;
      $('trf-poll').textContent = c.pollSeconds;
      $('trf-settings-btn').classList.toggle('d-none', !c.canEdit);
      $('trf-auto-btn').classList.toggle('d-none', !c.canEdit);
      renderPick();
      renderStatus(); renderAttribution();
    });
  }
  function hidesServer(id) { return S.hide.indexOf(String(id)) >= 0; }
  function hidesDb(id, db) { return hidesServer(id) || S.hide.indexOf(id + ':' + (db || '')) >= 0; }
  /** The "Servers & databases" checklist: every server, and under it every database with its requests and responses of the period. */
  function renderPick() {
    var c = S.cfg, list = $('trf-pick-list'), btn = $('trf-pick-btn'); if (!c) return;
    var all = (S.data && S.data.allDatabases) || [], byServer = {};
    all.forEach(function (x) { (byServer[x.targetId] = byServer[x.targetId] || []).push(x); });
    var shownSrv = c.servers.filter(function (s) { return !hidesServer(s.id); }).length;
    var dbCount = all.length, shownDb = all.filter(function (x) { return !hidesDb(x.targetId, x.database); }).length;
    btn.textContent = !S.hide.length ? 'Servers & databases: All' :
      'Showing ' + shownSrv + ' of ' + c.servers.length + ' servers' + (dbCount ? ', ' + shownDb + ' of ' + dbCount + ' databases' : '');
    btn.classList.toggle('btn-outline-secondary', !S.hide.length);
    btn.classList.toggle('btn-warning', !!S.hide.length);
    function io(t) { return '<span class="trf-pick-n" title="Requests to the server / responses back in ' + esc(rangeWords()) + '"><b class="rq">&#8593; ' + esc(fmtNum(t.req)) + '</b> <b class="rs">&#8595; ' + esc(fmtNum(t.resp)) + '</b></span>'; }
    var y = list.scrollTop;
    list.innerHTML = c.servers.length ? c.servers.map(function (s) {
      var dbs = (byServer[s.id] || []).slice().sort(function (a, b) { return b.totals.req - a.totals.req; });
      var sum = { req: 0, resp: 0 }; dbs.forEach(function (x) { sum.req += x.totals.req; sum.resp += x.totals.resp; });
      var off = hidesServer(s.id), some = !off && dbs.some(function (x) { return hidesDb(s.id, x.database); }), id = 'trf-pk-' + s.id;
      return '<div class="trf-pick-srv' + (off ? ' off' : '') + '" data-name="' + esc(s.name) + '"><div class="trf-pick-row srv"><input class="form-check-input" type="checkbox" id="' + id + '" data-hide-key="' + s.id + '"' + (off ? '' : ' checked') + (some ? ' data-some="1"' : '') + '>' +
        '<label for="' + id + '"><strong>' + esc(s.name) + '</strong> <small class="text-muted">' + dbs.length + ' database' + (dbs.length === 1 ? '' : 's') + '</small></label>' + io(sum) +
        '<button type="button" class="btn btn-sm btn-link p-0" data-pick="only-server" data-t="' + s.id + '">Only</button></div>' +
        (dbs.length ? dbs.map(function (x, i) {
          var did = id + '-' + i, k = s.id + ':' + (x.database || ''), hid = hidesDb(s.id, x.database);
          return '<div class="trf-pick-row db" data-name="' + esc(x.database || '') + '"><input class="form-check-input" type="checkbox" id="' + did + '" data-hide-key="' + esc(k) + '"' + (hid ? '' : ' checked') + '>' +
            '<label for="' + did + '">' + esc(x.database || '(no database)') + '</label>' + io(x.totals) +
            '<button type="button" class="btn btn-sm btn-link p-0" data-pick="only" data-t="' + s.id + '" data-db="' + esc(x.database || '') + '">Only</button></div>';
        }).join('') : '<div class="trf-pick-row db text-muted small">No traffic in ' + esc(rangeWords()) + '.</div>') + '</div>';
    }).join('') : '<div class="small text-muted">No servers are monitored yet.</div>';
    // A server with some databases unticked shows a half-ticked box.
    list.querySelectorAll('input[data-some]').forEach(function (i) { i.indeterminate = true; });
    list.scrollTop = y;
    filterPick();
  }
  function load(fresh) {
    var seq = ++S.seq;
    $('trf-csv').href = '/api/monitor/traffic/clients.csv?' + query();
    $('trf-threats-csv').href = '/api/monitor/traffic/threats.csv?' + query();
    $('trf-updated').textContent = 'Loading…';
    return Promise.all([loadWorld(), api('GET', '/api/monitor/traffic?' + query() + (fresh === true ? '&fresh=true' : ''))]).then(function (res) {
      if (seq !== S.seq) return;
      // The server shares one calculation per view for a minute: the time shown is when the numbers were added up.
      var body = res[1] || {}; S.data = body.report || body; S.loadedAt = Date.now();
      $('trf-notices').querySelectorAll('.trf-load-error').forEach(function (n) { n.remove(); });
      S.retried = false;
      renderPick();
      render();
      var at = body.generatedUtc ? new Date(body.generatedUtc) : new Date();
      $('trf-updated').textContent = 'Updated ' + at.toLocaleTimeString();
    }).catch(function (e) {
      if (seq !== S.seq) return;
      $('trf-updated').textContent = '';
      $('trf-notices').querySelectorAll('.trf-load-error').forEach(function (n) { n.remove(); });
      // A busy database (503) is retried on its own once; the numbers already on the page stay usable meanwhile.
      var auto = e.status === 503 && !S.retried;
      S.retried = auto;
      $('trf-notices').insertAdjacentHTML('afterbegin', '<div class="alert alert-warning small trf-load-error">' + (S.data ? 'Could not refresh the traffic (the figures below are from the last load): ' : 'Could not load the traffic: ') + esc(e.message) +
        (auto ? ' Trying again in 20 seconds.' : '') + ' <button type="button" class="btn btn-sm btn-outline-secondary ms-2" data-act="retry-load">Try again now</button>' +
        (S.range !== '6h' && S.range !== '1h' ? ' <button type="button" class="btn btn-sm btn-outline-secondary ms-1" data-act="short-range">Show the last 6 hours</button>' : '') + '</div>');
      if (auto) { clearTimeout(S.retryTimer); S.retryTimer = setTimeout(function () { if (seq === S.seq) load(); }, 20000); }
    }).then(schedule);
  }
  function schedule() {
    clearTimeout(S.timer);
    // Short ranges move: refresh every minute while the page is visible.
    if (S.range === '1h' || S.range === '6h' || S.range === '24h') S.timer = setTimeout(function () { if (!document.hidden) load(); else schedule(); }, 60000);
  }
  /** Shows one database (or everything again, with null) on the whole page by unticking everything else. */
  function focusDatabase(targetId, db) {
    if (targetId === null || targetId === undefined) { setHide([], false); return; }
    var list = (S.cfg ? S.cfg.servers : []).filter(function (s) { return s.id !== targetId; }).map(function (s) { return String(s.id); });
    ((S.data && S.data.allDatabases) || []).forEach(function (x) { if (x.targetId === targetId && (x.database || '') !== (db || '')) list.push(targetId + ':' + (x.database || '')); });
    setHide(list, false);
  }
  function focusServer(targetId) {
    setHide((S.cfg ? S.cfg.servers : []).filter(function (s) { return s.id !== targetId; }).map(function (s) { return String(s.id); }), false);
  }

  function serverById(id) { return S.cfg ? S.cfg.servers.find(function (s) { return s.id === id; }) : null; }
  function serverName(id) { var s = serverById(id); return s ? s.name : '#' + id; }
  function serverPoint(s) {
    if (!s || !s.place) return null;
    if (s.place.lat !== null && s.place.lat !== undefined && s.place.lon !== null && s.place.lon !== undefined) return P(s.place.lon, s.place.lat);
    return s.place.iso ? centroid(s.place.iso) : null;
  }
  function sourceById(key) { return (S.data.sources || []).find(function (s) { return s.key === key; }); }
  function sourcePoint(src) {
    if (!src) return null;
    if ((src.kind === 'network' || src.kind === 'geo') && has(src.lat) && has(src.lon)) return P(src.lon, src.lat);
    if ((src.kind === 'geo' || src.kind === 'network') && src.iso) return centroid(src.iso);
    return null;   // local, private, unplaced networks: drawn as a halo at the server; unknown: not drawn
  }
  /** The client machines (host names) behind a source place, busiest first: what the place really is (VM-WS-SHOP-1, not "Charleston"). */
  function hostsAt(key) {
    var by = {};
    ((S.data && S.data.topClients) || []).forEach(function (c) { if (c.source !== key) return; var h = c.host || c.addr; by[h] = (by[h] || 0) + val(c.totals); });
    return Object.keys(by).sort(function (a, b) { return by[b] - by[a]; });
  }
  function hostLabel(src) { var h = src ? hostsAt(src.key) : []; return h.length ? h[0] + (h.length > 1 ? ' +' + (h.length - 1) : '') : sourceLabel(src); }
  function sourceLabel(src) {
    if (!src) return '';
    if (src.kind === 'geo') return src.city ? src.label + ' (' + src.iso + ')' : groupName(src.iso);
    if (src.kind === 'network') return src.label + (src.city ? ' (' + src.city + ')' : '');
    return src.label;
  }

  // ------------------------------------------------------------------ security helpers
  var SEV = { critical: { n: 4, label: 'Critical' }, high: { n: 3, label: 'High' }, medium: { n: 2, label: 'Medium' }, low: { n: 1, label: 'Low' } };
  function sevBadge(s) { return '<span class="trf-sev trf-sev-' + esc(s) + '">' + esc((SEV[s] || SEV.low).label) + '</span>'; }
  function threats() { return (S.data && S.data.threats) || []; }
  /** Worst finding per address, for marking addresses in the tables and on the map. */
  function suspects() {
    var by = {};
    threats().forEach(function (t) { if (!t.addr) return; var k = t.addr.toLowerCase(); if (!by[k] || by[k].rank < t.rank) by[k] = t; });
    return by;
  }
  function threatPlace(t) {
    if ((t.placeKind === 'network' || t.placeKind === 'geo') && has(t.lat) && has(t.lon)) return P(t.lon, t.lat);
    if ((t.placeKind === 'geo' || t.placeKind === 'network') && t.iso) return centroid(t.iso);
    return null;   // same machine, private network, unknown: marked at the server
  }
  function threatWhere(t) {
    if (t.placeKind === 'geo') { var src = (S.data.sources || []).find(function (x) { return x.key === t.sourceKey; }); return src && src.city ? src.label + ', ' + groupName(t.iso) : groupName(t.iso); }
    if (t.placeKind === 'local') return 'same machine';
    if (t.placeKind === 'private') return 'private network';
    if (t.placeKind === 'network') { var s = (S.data.sources || []).find(function (x) { return x.key === t.sourceKey; }); return s ? sourceLabel(s) : 'named network'; }
    return 'unknown location';
  }
  function blockedNetwork(addr) { return S.cfg && S.cfg.networks.some(function (n) { return n.kind === 'blocked' && (n.cidr === addr + '/32' || n.cidr === addr + '/128'); }); }

  // ------------------------------------------------------------------ render
  function render() {
    TIPS = [];
    var d = S.data; if (!d) return;
    renderNotices(); renderRca(); renderSecBar(); renderKpis(); loadLive(); renderHosts(); renderMap(); renderStory(); renderSideDbs(); renderSources(); renderSideThreats(); renderSecurity();
    renderTimeline(); renderRegions(); renderSankey(); renderBars(); renderClients();
  }

  // ------------------------------------------------------------------ pain points (traffic-rca.js): what to fix first, then trusted addresses
  function renderRca() {
    var el = $('trf-rca'); if (!el || !window.VARca) return;
    if (!el._rca) window.VARca.mount(el, { canEdit: !!(S.cfg && S.cfg.canEdit), onAnalyse: openAnalysis, onFocus: focusDatabase, onTrusted: function () { load(true); } });
    el._rca.opts.canEdit = !!(S.cfg && S.cfg.canEdit);
    var th = threats().map(function (t) {
      return { id: t.id, severity: t.severity, title: t.title, detail: t.detail, advice: t.advice, evidence: t.evidence, addr: t.addr, targetId: t.targetId,
        server: t.targetId !== null && t.targetId !== undefined ? serverName(t.targetId) : '', database: t.database, login: t.login, program: t.program, analysable: analysable(t) };
    });
    window.VARca.refresh(el, { hide: S.hide, threats: th, trusted: (S.data.security || {}).trusted || 0 });
  }

  // ------------------------------------------------------------------ open connections now (last poll of each server)
  var LIVE = { data: null, busy: false, find: '' };
  function loadLive() {
    if (LIVE.busy) return;
    LIVE.busy = true;
    var q = S.hide.map(function (k) { return 'hide=' + encodeURIComponent(k); }).join('&');
    api('GET', '/api/monitor/traffic/live' + (q ? '?' + q : '')).then(function (j) { LIVE.data = j; renderLive(); })
      .catch(function (e) { var el = $('trf-live'); if (el) el.innerHTML = '<div class="trf-empty">Could not read the open connections: ' + esc(e.message) + '</div>'; })
      .then(function () { LIVE.busy = false; });
  }
  function renderLive() {
    var j = LIVE.data, el = $('trf-live'); if (!el || !j) return;
    var TH = threats(), f = LIVE.find.toLowerCase();
    var rows = j.rows.filter(function (r) { return !f || [r.server, r.database, r.host, r.addr, r.login, r.program, r.place].join(' ').toLowerCase().indexOf(f) >= 0; });
    $('trf-live-sub').textContent = j.collecting ? (fmtNum(j.total) + ' connection' + (j.total === 1 ? '' : 's') + ' open, ' + fmtNum(j.running) + ' running a query · as of ' + new Date(j.atUtc).toLocaleTimeString() + ' · VishAi\'s own connections left out')
      : 'This app instance is not collecting, so it cannot see the open connections.';
    // Per server and database: how many are open and from how many machines.
    var by = {};
    rows.forEach(function (r) { var k = r.server + ' / ' + (r.database || '(none)'); var b = by[k] || (by[k] = { n: 0, run: 0, hosts: {}, places: {} }); b.n += r.sessions; b.run += r.active; b.hosts[r.host || r.addr] = 1; if (r.place) b.places[r.place] = 1; });
    var keys = Object.keys(by).sort(function (a, b) { return by[b].n - by[a].n; });
    $('trf-live-sum').innerHTML = keys.slice(0, 12).map(function (k) { var b = by[k];
      return '<div class="trf-live-chip" data-tip="' + addTip('<div class="h">' + esc(k) + '</div><div>' + esc(Object.keys(b.hosts).slice(0, 8).join(', ')) + '</div><div class="text-muted">' + esc(Object.keys(b.places).slice(0, 4).join(' · ')) + '</div>') + '"><strong>' + esc(k) + '</strong><span>' + fmtNum(b.n) + ' open · ' + fmtNum(b.run) + ' running · ' + Object.keys(b.hosts).length + ' machine' + (Object.keys(b.hosts).length === 1 ? '' : 's') + '</span></div>'; }).join('') +
      (keys.length > 12 ? '<div class="small text-muted align-self-center">+' + (keys.length - 12) + ' more</div>' : '');
    if (!rows.length) { el.innerHTML = '<div class="trf-empty">' + (j.rows.length ? 'No open connection matches the filter.' : 'No user connection is open on the ticked servers right now.') + '</div>'; return; }
    el.innerHTML = '<table class="table table-sm table-hover align-middle mb-0"><thead><tr><th>Server</th><th>Database</th><th>Client machine</th><th>Address</th><th>From</th><th>Program</th><th>Login</th><th class="text-end">Open</th><th class="text-end">Running</th></tr></thead><tbody>' +
      rows.map(function (r) {
        var srv = serverById(r.targetId), role = roleOf({ program: r.program, host: r.host, kind: r.kind }, srv ? srv.name : r.server);
        var bad = TH.filter(function (t) { return t.addr && t.addr === r.addr; }).sort(function (a, b) { return b.rank - a.rank; })[0];
        return '<tr' + (bad && bad.rank >= 3 ? ' class="trf-live-bad"' : '') + '><td>' + esc(r.server) + '</td><td>' + esc(r.database || '') + '</td><td><span class="trf-h-key ' + role + '" title="' + esc(ROLE[role]) + '"></span>' + esc(r.host || '—') + '</td>' +
          '<td><code>' + esc(r.addr) + '</code></td><td>' + (r.iso ? '<span class="trf-iso">' + esc(r.iso) + '</span>' : '') + esc(r.place || '') + '</td><td class="small">' + esc(r.program || '') + '</td><td>' + esc(r.login || '') + '</td>' +
          '<td class="text-end" data-sort="' + r.sessions + '">' + fmtNum(r.sessions) + '</td><td class="text-end" data-sort="' + r.active + '">' + fmtNum(r.active) + (bad ? ' ' + sevBadge(bad.severity) : '') + '</td></tr>';
      }).join('') + '</tbody></table>' + (j.truncated ? '<div class="small text-muted p-1">and ' + j.truncated + ' smaller clients</div>' : '');
  }

  // ------------------------------------------------------------------ who talks to the databases (client machine -> server -> database)
  var TOOL_RE = /management studio|azure data studio|sqlcmd|ssms|dbeaver|datagrip|toad|heidisql|linqpad|navicat|sql developer|query analyzer|excel|power bi|osql|bcp|sqlpackage/i;
  var SVC_RE = /sqlagent|sql server agent|reporting services|integration services|ssis|replication|repl-|log ?shipping|database mail|dtsx|sqlserverceip/i;
  function roleOf(c, serverName) {
    var p = c.program || '', h = (c.host || '').toUpperCase(), sn = (serverName || '').toUpperCase().split(/[\\,.:]/)[0];
    if (c.kind === 'local' || (h && sn && h === sn)) return 'self';
    if (SVC_RE.test(p)) return 'svc';
    if (TOOL_RE.test(p)) return 'tool';
    return 'app';
  }
  var ROLE = { app: 'application', tool: 'person with a SQL tool', svc: 'SQL Server service', self: 'on the database machine' };
  function renderHosts() {
    var el = $('trf-hosts'), d = S.data; if (!el || !d) return;
    var TH = threats(), list = d.topClients || [];
    Array.prototype.forEach.call(document.querySelectorAll('[data-hrole]'), function (b) { b.classList.toggle('active', b.getAttribute('data-hrole') === S.hrole); });
    var hosts = {}, servers = {}, dbs = {}, links1 = {}, links2 = {};
    list.forEach(function (c) {
      var srv = serverById(c.targetId), sname = srv ? srv.name : '#' + c.targetId, role = roleOf(c, sname);
      var bad = TH.filter(function (t) { return t.addr && t.addr === c.addr && (!has(t.targetId) || t.targetId === c.targetId); }).sort(function (a, b) { return b.rank - a.rank; })[0];
      if (S.hrole === 'app' && role !== 'app') return;
      if (S.hrole === 'tool' && role !== 'tool') return;
      if (S.hrole === 'bad' && !(bad && bad.rank >= 2)) return;
      var hk = (c.host || c.addr || '?').toUpperCase();
      var h = hosts[hk] || (hosts[hk] = { key: hk, name: c.host || c.addr, addrs: {}, programs: {}, logins: {}, roles: {}, totals: zero(), bad: null, place: '' });
      h.addrs[c.addr] = 1; if (c.program) h.programs[c.program] = 1; if (c.login) h.logins[c.login] = 1; h.roles[role] = (h.roles[role] || 0) + 1; addT(h.totals, c.totals);
      if (bad && (!h.bad || bad.rank > h.bad.rank)) h.bad = bad;
      var src = sourceById(c.source); if (src && !h.place) h.place = sourceLabel(src);
      var s = servers[c.targetId] || (servers[c.targetId] = { key: c.targetId, name: sname, totals: zero() }); addT(s.totals, c.totals);
      var dk = c.targetId + ':' + (c.database || '');
      var db = dbs[dk] || (dbs[dk] = { key: dk, name: c.database || '(none)', server: sname, totals: zero() }); addT(db.totals, c.totals);
      var l1 = hk + '|' + c.targetId; (links1[l1] = links1[l1] || { a: hk, b: c.targetId, totals: zero(), bad: false }); addT(links1[l1].totals, c.totals); if (bad && bad.rank >= 3) links1[l1].bad = true;
      var l2 = c.targetId + '|' + dk; (links2[l2] = links2[l2] || { a: c.targetId, b: dk, totals: zero() }); addT(links2[l2].totals, c.totals);
    });
    var byVal = function (o) { return Object.keys(o).map(function (k) { return o[k]; }).sort(function (a, b) { return val(b.totals) - val(a.totals); }); };
    var H = byVal(hosts), SV = byVal(servers), DB = byVal(dbs);
    var MAXH = 22, MAXD = 22, more = H.length - MAXH;
    H = H.slice(0, MAXH); var hk = {}; H.forEach(function (h) { hk[h.key] = 1; });
    DB = DB.slice(0, MAXD); var dk = {}; DB.forEach(function (x) { dk[x.key] = 1; });
    $('trf-hosts-sub').textContent = Object.keys(hosts).length + ' client machine' + (Object.keys(hosts).length === 1 ? '' : 's') + ' → ' + SV.length + ' server' + (SV.length === 1 ? '' : 's') + ' → ' + Object.keys(dbs).length + ' database' + (Object.keys(dbs).length === 1 ? '' : 's') + ' in ' + rangeWords() + ' · sized by ' + metric().label.toLowerCase();
    if (!H.length) { el.innerHTML = '<div class="trf-empty">' + (list.length ? 'No client of this kind in the period.' : 'No client traffic in the period.') + '</div>'; return; }
    var W = Math.max(760, el.clientWidth || 1000), RH = 30, n = Math.max(H.length, SV.length, DB.length), HT = n * RH + 20;
    var cw = Math.min(300, W * 0.3), x1 = 4, x2 = W / 2 - cw / 2, x3 = W - cw - 4;
    function ys(arr) { var gap = (HT - 20) / arr.length, o = {}; arr.forEach(function (it, i) { o[it.key] = 10 + gap * i + gap / 2; }); return o; }
    var yH = ys(H), yS = ys(SV), yD = ys(DB);
    var lmax = 1; Object.keys(links1).forEach(function (k) { lmax = Math.max(lmax, val(links1[k].totals)); }); Object.keys(links2).forEach(function (k) { lmax = Math.max(lmax, val(links2[k].totals)); });
    function curve(xa, ya, xb, yb) { var m = (xa + xb) / 2; return 'M' + xa.toFixed(1) + ',' + ya.toFixed(1) + ' C' + m.toFixed(1) + ',' + ya.toFixed(1) + ' ' + m.toFixed(1) + ',' + yb.toFixed(1) + ' ' + xb.toFixed(1) + ',' + yb.toFixed(1); }
    function wOf(t) { return Math.max(1.2, 14 * Math.sqrt(val(t) / lmax)); }
    var out = '';
    Object.keys(links1).forEach(function (k) {
      var l = links1[k]; if (!hk[l.a] || !has(yS[l.b])) return;
      var t = addTip('<div class="h">' + esc(hosts[l.a].name) + ' → ' + esc(servers[l.b].name) + '</div>' + tipRows(l.totals));
      out += '<path class="trf-h-link' + (l.bad ? ' bad' : '') + '" d="' + curve(x1 + cw, yH[l.a], x2, yS[l.b]) + '" stroke-width="' + wOf(l.totals).toFixed(1) + '" data-tip="' + t + '"></path>';
    });
    Object.keys(links2).forEach(function (k) {
      var l = links2[k]; if (!dk[l.b] || !has(yS[l.a])) return;
      var t = addTip('<div class="h">' + esc(servers[l.a].name) + ' → ' + esc(dbs[l.b].name) + '</div>' + tipRows(l.totals));
      out += '<path class="trf-h-link" d="' + curve(x2 + cw, yS[l.a], x3, yD[l.b]) + '" stroke-width="' + wOf(l.totals).toFixed(1) + '" data-tip="' + t + '"></path>';
    });
    function clip(s, n) { s = String(s || ''); return s.length > n ? s.slice(0, n - 1) + '…' : s; }
    function box(x, y, cls, title, sub, tip, attrs) {
      return '<g class="trf-h-node ' + cls + '" data-tip="' + tip + '"' + (attrs || '') + '><rect x="' + x.toFixed(1) + '" y="' + (y - 13).toFixed(1) + '" width="' + cw.toFixed(1) + '" height="26" rx="5"></rect>' +
        '<text x="' + (x + 9).toFixed(1) + '" y="' + (y - 1).toFixed(1) + '" class="t">' + esc(clip(title, Math.floor(cw / 7.2))) + '</text>' +
        '<text x="' + (x + 9).toFixed(1) + '" y="' + (y + 10).toFixed(1) + '" class="s">' + esc(clip(sub, Math.floor(cw / 5.6))) + '</text></g>';
    }
    H.forEach(function (h) {
      var role = Object.keys(h.roles).sort(function (a, b) { return h.roles[b] - h.roles[a]; })[0];
      var addrs = Object.keys(h.addrs), progs = Object.keys(h.programs), logins = Object.keys(h.logins);
      var tip = addTip('<div class="h">' + esc(h.name) + '</div><div class="text-muted mb-1">' + esc(ROLE[role]) + (h.place ? ' · ' + esc(h.place) : '') + '</div>' +
        '<table><tr><td>Address</td><td>' + esc(addrs.slice(0, 4).join(', ')) + '</td></tr><tr><td>Program</td><td>' + esc(progs.slice(0, 3).join(', ')) + '</td></tr><tr><td>Login</td><td>' + esc(logins.slice(0, 4).join(', ')) + '</td></tr></table>' +
        tipRows(h.totals) + (h.bad ? '<div class="mt-1">' + sevBadge(h.bad.severity) + ' ' + esc(h.bad.title) + '</div>' : ''));
      out += box(x1, yH[h.key], 'role-' + role + (h.bad && h.bad.rank >= 2 ? ' bad' : ''), (h.bad && h.bad.rank >= 2 ? '⚠ ' : '') + h.name,
        addrs[0] + ' · ' + (logins[0] || '') + ' · ' + metric().fmt(val(h.totals)), tip, h.bad ? ' data-hthreat="' + esc(h.bad.id) + '"' : '');
    });
    SV.forEach(function (sv) { out += box(x2, yS[sv.key], 'server', sv.name, metric().fmt(val(sv.totals)) + ' ' + metric().label.toLowerCase(), addTip('<div class="h">' + esc(sv.name) + '</div>' + tipRows(sv.totals)), ' data-hserver="' + sv.key + '"'); });
    DB.forEach(function (x) { out += box(x3, yD[x.key], 'db', x.name, x.server + ' · ' + metric().fmt(val(x.totals)), addTip('<div class="h">' + esc(x.name) + '</div><div class="text-muted mb-1">on ' + esc(x.server) + '</div>' + tipRows(x.totals))); });
    el.innerHTML = '<svg viewBox="0 0 ' + W + ' ' + HT + '" width="100%" height="' + HT + '" role="img" aria-label="Client machines to database servers to databases">' + out + '</svg>' +
      (more > 0 ? '<div class="small text-muted px-1">and ' + more + ' smaller client machine' + (more === 1 ? '' : 's') + ' (all in Top clients and the CSV)</div>' : '');
  }

  /** One plain sentence on top: how much, from where, to what, and whether anything looks wrong. */
  function renderStory() {
    var el = $('trf-story'); if (!el) return;
    var d = S.data, t = d.totals || {}, dbs = (d.databases || []).filter(function (x) { return any(x.totals); });
    var srvIds = {}; dbs.forEach(function (x) { srvIds[x.targetId] = 1; });
    var places = (d.sources || []).filter(function (x) { return (x.kind === 'geo' || x.kind === 'network') && any(x.totals); });
    if (!any(t)) { el.innerHTML = '<span>📭 No traffic recorded in ' + esc(rangeWords()) + (S.hide.length ? ' for the servers and databases you ticked' : '') + ' yet.</span>'; return; }
    var busy = Object.keys(G.routes || {}).map(function (k) { return G.routes[k]; }).sort(function (p, q) { return q.a.totals.req - p.a.totals.req; })[0];
    var busySrv = busy && serverById(busy.a.t);
    var sec = d.security || {}, bad = (sec.critical || 0) + (sec.high || 0);
    el.innerHTML = '<span>In ' + esc(rangeWords()) + ', <b>' + esc(fmtNum(d.clients || 0)) + ' client' + (d.clients === 1 ? '' : 's') + '</b>' +
      (places.length ? ' from <b>' + places.length + ' place' + (places.length === 1 ? '' : 's') + '</b>' : '') +
      ' sent <b>' + esc(total(t.req, 'request')) + '</b> and received <b>' + esc(total(t.resp, 'response')) + '</b> (' + esc(fmtBytes(t.bytesOut)) + ')' +
      ' to <b>' + dbs.length + ' database' + (dbs.length === 1 ? '' : 's') + '</b> on <b>' + Object.keys(srvIds).length + ' server' + (Object.keys(srvIds).length === 1 ? '' : 's') + '</b>.</span>' +
      (busy && !busy.a.internal ? ' <span>Busiest route: <b>' + esc(sourceLabel(busy.a.src)) + '</b> → <b>' + esc(busySrv ? busySrv.name : '#' + busy.a.t) + '</b>' + (busy.dbs[0] ? ' (' + esc(busy.dbs[0]) + ')' : '') + '.</span>' : '') +
      ' <span class="' + (bad ? 'text-danger fw-semibold' : 'text-success') + '">' + (bad ? '⚠ ' + bad + ' serious security finding' + (bad === 1 ? '' : 's') + ' below.' : (sec.total ? '✓ Nothing serious; ' + sec.total + ' minor finding' + (sec.total === 1 ? '' : 's') + '.' : '✓ Nothing suspicious.')) + '</span>';
  }

  function renderNotices() {
    var c = S.cfg, d = S.data, h = '';
    if (d && d.partialFromUtc) h += '<div class="alert alert-info small">Showing traffic from ' + esc(new Date(d.partialFromUtc).toLocaleString()) + ' on: the older days of this period are still being added up after the upgrade (a few minutes). They appear on their own.</div>';
    if (c && !c.enabled) h += '<div class="alert alert-secondary small">Traffic collection is switched off (setting <code>Traffic:Enabled</code>).</div>';
    else if (c && !c.collecting) h += '<div class="alert alert-secondary small">This app instance is not collecting traffic: another instance holds the collector lock, or it is starting. The numbers below are what has been stored.</div>';
    if (c && !c.geo) {
      h += '<div class="alert alert-warning small d-flex flex-wrap align-items-center gap-2"><span>No IP table is loaded, so public addresses show as <em>Unknown location</em>.</span>' +
        (c.canEdit ? '<button type="button" class="btn btn-sm btn-warning ms-auto" data-act="geo-download">Download DB-IP Lite now</button>' : '<span class="ms-auto">Ask an administrator to load one (Places &amp; networks).</span>') + '</div>';
    }
    var unplaced = c ? c.servers.filter(function (s) { return !serverPoint(s); }) : [];
    var near = c ? c.servers.filter(function (s) { return s.place && s.place.source === 'clients'; }) : [];
    var g = c && c.guesses;
    // Places an earlier Auto-configure guessed from the browser's time zone, which the IP table contradicts: everything was drawn at the
    // viewer's home (servers "in India" while they run in US data centres). One click puts them where they are.
    if (g && (g.networks.length || g.defaultPlace)) {
      h += '<div class="alert alert-warning small d-flex flex-wrap align-items-center gap-2 py-2"><span>📍 Some places were guessed from your time zone, not from the servers: ' +
        g.networks.slice(0, 3).map(function (n) { return '<strong>' + esc(n.cidr) + '</strong> is drawn in ' + esc(n.from) + ' but the IP table puts it in <strong>' + esc(n.to) + '</strong>'; }).join('; ') +
        (g.defaultPlace ? (g.networks.length ? '; ' : '') + 'every server without a place is drawn at <strong>' + esc(g.defaultPlace) + '</strong>' : '') + '. That is why traffic seems to travel to or from there.</span>' +
        (c.canEdit ? '<button type="button" class="btn btn-sm btn-warning ms-auto" data-act="fix-places">Fix places</button>' : '<span class="ms-auto">Ask an administrator to fix the places.</span>') + '</div>';
    }
    if (unplaced.length) {
      h += '<div class="alert alert-info small d-flex flex-wrap align-items-center gap-2 py-2"><span>' + unplaced.length + ' server' + (unplaced.length > 1 ? 's have' : ' has') + ' no known place, so ' + (unplaced.length > 1 ? 'they are' : 'it is') + ' not drawn on the map (' +
        esc(unplaced.slice(0, 3).map(function (s) { return s.name; }).join(', ')) + (unplaced.length > 3 ? '…' : '') + '). Their traffic is still counted everywhere else. Set the Azure region or location under Places &amp; networks.</span>' +
        (c.canEdit ? '<button type="button" class="btn btn-sm btn-outline-primary ms-auto" data-act="open-settings">Places &amp; networks</button>' : '') + '</div>';
    }
    if (near.length && !S.autoHint) {
      h += '<div class="alert alert-light border small d-flex flex-wrap align-items-center gap-2 py-2"><span>📍 ' + near.length + ' server' + (near.length > 1 ? 's are' : ' is') + ' drawn beside ' + (near.length > 1 ? 'their' : 'its') + ' own application servers (where most of ' + (near.length > 1 ? 'their' : 'its') + ' clients connect from), because nothing else tells where ' + (near.length > 1 ? 'they run' : 'it runs') + ': ' +
        esc(near.slice(0, 3).map(function (s) { return s.name; }).join(', ')) + (near.length > 3 ? '…' : '') + '. Set the Azure region under Places &amp; networks to make it exact.</span><button type="button" class="btn-close btn-sm" data-act="hide-auto" aria-label="Hide"></button></div>';
    }
    if (!d.totals.req && !d.totals.cpuMs && !d.totals.connects) {
      h += '<div class="alert alert-light border small mb-3">No traffic recorded for this period yet. The collector reads the connections every ' + (c ? c.pollSeconds : 30) +
        ' s and stores ' + (c ? c.bucketMinutes : 5) + '-minute buckets; the first numbers appear after the second sample. Check <em>Collection status</em> below.</div>';
    }
    $('trf-notices').innerHTML = h;
  }

  function renderSecBar() {
    var s = S.data.security, el = $('trf-secbar');
    if (!s) { el.hidden = true; return; }
    var icon = { attack: '🚨', suspicious: '⚠️', review: '🔎', clear: '✅' }[s.level] || '🛡';
    var counts = ['critical', 'high', 'medium', 'low'].filter(function (k) { return s[k] > 0; }).map(function (k) { return '<button type="button" class="trf-secchip" data-act="sev" data-sev="' + k + '">' + sevBadge(k) + ' ' + s[k] + '</button>'; }).join('');
    el.className = 'trf-secbar trf-secbar-' + s.level + ' mb-3';
    el.innerHTML = '<span class="trf-secbar-icon" aria-hidden="true">' + icon + '</span><div class="trf-secbar-text"><strong>' + esc(s.verdict) + '</strong>' +
      '<span>' + fmtNum(s.failedSignIns) + ' failed sign-in' + (s.failedSignIns === 1 ? '' : 's') + (s.suspiciousAddresses ? ' · ' + s.suspiciousAddresses + ' suspicious address' + (s.suspiciousAddresses === 1 ? '' : 'es') : '') +
      (s.baselineAvailable ? '' : ' · new-source checks start after a day of history') + '</span></div><div class="trf-secbar-chips">' + counts + '</div>' +
      (s.total ? '<button type="button" class="btn btn-sm btn-light ms-auto" data-act="to-security">View findings ↓</button>' : '');
    el.hidden = false;
  }

  function renderKpis() {
    var d = S.data, t = d.totals, s = d.security || {};
    var countries = d.countries.filter(function (c) { return c.key !== 'internal' && c.key !== 'unknown' && val(c.totals) > 0; });
    var ext = d.countries.filter(function (c) { return c.key !== 'internal'; }).reduce(function (a, c) { return a + val(c.totals); }, 0);
    var dbs = (d.databases || []).filter(function (x) { return val(x.totals) > 0; });
    var srv = {}; dbs.forEach(function (x) { srv[x.targetId] = 1; });
    var items = [
      { v: fmtNum(t.req), l: 'Requests', s: fmtNum(t.resp) + ' responses' },
      { v: fmtBytes(t.bytesOut), l: 'Data out ≈', s: fmtBytes(t.bytesIn) + ' in · upper bound' },
      { v: fmtMs(t.cpuMs), l: 'CPU time', s: fmtNum(t.reads) + ' logical reads' },
      { v: fmtNum(d.clients), l: 'Clients', s: fmtNum(t.connects) + ' connections · peak ' + fmtNum(t.sessions) },
      { v: String(dbs.length), l: 'Databases', s: 'on ' + Object.keys(srv).length + ' server' + (Object.keys(srv).length === 1 ? '' : 's') },
      { v: String(countries.length), l: 'Countries', s: pct(ext, val(t)) + '% of ' + metric().label.toLowerCase() + ' from outside' },
      { v: s.total ? String(s.total) : '0', l: 'Security findings', s: s.total ? (s.critical ? s.critical + ' critical · ' : '') + (s.high ? s.high + ' high · ' : '') + fmtNum(s.failedSignIns) + ' failed sign-ins' : 'nothing suspicious', cls: s.level ? 'trf-kpi-' + s.level : '' }
    ];
    $('trf-kpis').innerHTML = items.map(function (k) {
      return '<div class="trf-kpi ' + (k.cls || '') + '"><div class="v">' + esc(k.v) + '</div><div class="l">' + esc(k.l) + '</div><div class="s" title="' + esc(k.s) + '">' + esc(k.s) + '</div></div>';
    }).join('');
  }

  // ------------------------------------------------------------------ map
  var BASE = null;
  function baseSvg() {
    if (BASE) return BASE;
    var h = '';
    // Outline of the projected world (lon -180/180 between the latitudes shown) and a 30° graticule.
    var edge = [], lat, lon;
    for (lat = -58; lat <= 84; lat += 2) edge.push(P(-180, lat));
    for (lat = 84; lat >= -58; lat -= 2) edge.push(P(180, lat));
    h += '<path class="trf-sphere" d="M' + edge.map(function (p) { return p[0].toFixed(1) + ' ' + p[1].toFixed(1); }).join('L') + 'Z"/>';
    var g = '';
    for (lon = -150; lon <= 150; lon += 30) { var pts = []; for (lat = -58; lat <= 84; lat += 4) pts.push(P(lon, lat)); g += 'M' + pts.map(function (p) { return p[0].toFixed(1) + ' ' + p[1].toFixed(1); }).join('L'); }
    [-30, 0, 30, 60].forEach(function (la) { var pts = []; for (var lo = -180; lo <= 180; lo += 5) pts.push(P(lo, la)); g += 'M' + pts.map(function (p) { return p[0].toFixed(1) + ' ' + p[1].toFixed(1); }).join('L'); });
    h += '<path class="trf-graticule" d="' + g + '"/>';
    S.world.countries.forEach(function (c) {
      if (!c.g) return;
      var d = c.g.map(function (ring) {
        var s = '';
        for (var i = 0; i < ring.length; i += 2) { var p = P(ring[i], Math.max(-58, Math.min(84, ring[i + 1]))); s += (i ? 'L' : 'M') + p[0].toFixed(1) + ' ' + p[1].toFixed(1); }
        return s + 'Z';
      }).join('');
      h += '<path class="trf-country" data-iso="' + esc(c.i) + '" d="' + d + '"/>';
    });
    BASE = h; return h;
  }

  /** Height over width of the map view: the world's own shape, or taller on a phone so the map is not a thin strip. */
  function ratio() { var el = $('trf-map'), cw = el ? el.clientWidth : 0; return cw && cw < 620 ? 0.8 : MAP_H / NS_W; }
  function maxW() { return Math.min(NS_W, MAP_H / ratio()); }
  function worldView() { var w = maxW(), h = w * ratio(); return { x: (NS_W - w) / 2, y: (MAP_H - h) / 2, w: w, h: h }; }
  function mapView() { if (!S.view) S.view = worldView(); return S.view; }
  /** Zooms to the points that matter (servers with traffic, sources, suspicious addresses), so short routes are visible. */
  function fitView(points) {
    if (!points.length) return worldView();
    var x0 = Infinity, y0 = Infinity, x1 = -Infinity, y1 = -Infinity;
    points.forEach(function (p) { x0 = Math.min(x0, p[0]); y0 = Math.min(y0, p[1]); x1 = Math.max(x1, p[0]); y1 = Math.max(y1, p[1]); });
    var r = ratio(), w = Math.max(NS_W / 7, (x1 - x0) * 1.35, (y1 - y0) * 1.35 / r);
    w = Math.min(maxW(), w);
    var hgt = w * r, cx = (x0 + x1) / 2, cy = (y0 + y1) / 2;
    var v = { x: cx - w / 2, y: cy - hgt / 2, w: w, h: hgt };
    v.x = Math.max(0, Math.min(NS_W - v.w, v.x)); v.y = Math.max(0, Math.min(MAP_H - v.h, v.y));
    return v;
  }

  function renderMap() {
    var wrap = $('trf-map'), d = S.data, threatsOnly = S.mapMode === 'threats';
    // Country shading: six steps of one blue ramp on a log scale (traffic spans orders of magnitude).
    var byIso = {}, max = 0, min = Infinity;
    d.countries.forEach(function (c) { var x = val(c.totals); if (c.key.length === 2 && x > 0) { byIso[c.key] = c; max = Math.max(max, x); min = Math.min(min, x); } });
    var lmin = Math.log10(Math.max(1, min)), lmax = Math.log10(Math.max(1, max));
    function bin(x) { if (lmax - lmin < 1e-9) return 6; return 1 + Math.min(5, Math.floor((Math.log10(Math.max(1, x)) - lmin) / (lmax - lmin) * 6)); }

    // Destinations (only the chosen server when one is chosen).
    var servers = {}, serverIds = [];
    (S.cfg ? S.cfg.servers : []).forEach(function (s) {
      if (hidesServer(s.id)) return;
      var p = serverPoint(s); if (p) { servers[s.id] = { s: s, base: p, p: p }; serverIds.push(s.id); }
    });
    var srvTotals = {}; d.servers.forEach(function (x) { srvTotals[x.key] = x.totals; });
    var sus = suspects(), TH = threats();

    // Routes: source place -> server; internal traffic becomes a halo at the server.
    var pairs = {}, internal = {}, dbsOf = {};
    (d.databases || []).forEach(function (x) { if (val(x.totals) > 0) (dbsOf[x.targetId] = dbsOf[x.targetId] || []).push(x); });
    d.flows.forEach(function (f) {
      var src = sourceById(f.source), sp = sourcePoint(src);
      if (!servers[f.targetId]) return;
      if (!sp) {
        if (src && src.kind !== 'unknown') { var it = internal[f.targetId] || (internal[f.targetId] = { totals: zero(), labels: {}, dbT: {} }); addT(it.totals, f.totals); it.labels[sourceLabel(src)] = 1; addT(it.dbT[f.database || '(none)'] = it.dbT[f.database || '(none)'] || zero(), f.totals); }
        return;
      }
      var key = f.source + '|' + f.targetId;
      var pr = pairs[key] || (pairs[key] = { key: key, src: src, sp: sp, t: f.targetId, totals: zero(), dbs: {}, dbT: {} });
      addT(pr.totals, f.totals); pr.dbs[f.database || '(none)'] = (pr.dbs[f.database || '(none)'] || 0) + val(f.totals);
      addT(pr.dbT[f.database || '(none)'] = pr.dbT[f.database || '(none)'] || zero(), f.totals);
    });
    // Every route with any traffic stays on the map (a measure such as "connections opened" is often 0 for a busy, pooled client); the measure only orders and sizes them.
    var arcs = Object.keys(pairs).map(function (k2) { return pairs[k2]; }).filter(function (a) { return any(a.totals); }).sort(function (a, b) { return val(b.totals) - val(a.totals) || b.totals.req - a.totals.req; });
    // Suspicious addresses with a place of their own (the internet, named networks); the others are marked at their server.
    var marks = TH.filter(function (t) { return t.addr && t.rank >= 2 && (t.targetId === null || t.targetId === undefined || servers[t.targetId]); }).map(function (t) { return { t: t, p: threatPlace(t) }; });
    var markAt = {};
    marks.forEach(function (m) { if (!m.p) return; var k2 = m.t.addr.toLowerCase(); if (!markAt[k2] || markAt[k2].t.rank < m.t.rank) markAt[k2] = m; });
    var atServer = {};
    marks.forEach(function (m) { if (m.p || m.t.targetId === null || m.t.targetId === undefined) return; var cur = atServer[m.t.targetId]; if (!cur || cur.rank < m.t.rank) atServer[m.t.targetId] = m.t; });

    if (globeOn()) { renderGlobe({ servers: servers, serverIds: serverIds, srvTotals: srvTotals, arcs: arcs, internal: internal, marks: marks, markAt: markAt, atServer: atServer, byIso: byIso, bin: bin, min: min, max: max, threatsOnly: threatsOnly, dbsOf: dbsOf, sus: sus }); return; }
    G.flatShown = true;

    // The view: fitted to what is drawn unless the person moved the map.
    if (S.autoFit) {
      var pts = [];
      var active = serverIds.filter(function (id) { return srvTotals[id] || internal[id] || atServer[id]; });
      (active.length ? active : serverIds).forEach(function (id) { pts.push(servers[id].base); });
      if (!threatsOnly) arcs.slice(0, 120).forEach(function (a) { pts.push(a.sp); });
      Object.keys(markAt).forEach(function (k2) { pts.push(markAt[k2].p); });
      if (threatsOnly) { pts = Object.keys(markAt).map(function (k2) { return markAt[k2].p; }); Object.keys(atServer).forEach(function (id) { pts.push(servers[id].base); }); marks.forEach(function (m) { if (m.p && servers[m.t.targetId]) pts.push(servers[m.t.targetId].base); }); }
      S.view = fitView(pts);
    }
    var v = mapView(), k = NS_W / v.w;   // zoom factor: marks keep their size on screen

    // Servers sharing a spot (one city, one country) are spread on a small circle so each stays visible.
    var spots = {};
    serverIds.forEach(function (id) { var p = servers[id].base, key2 = Math.round(p[0] * 2) + '|' + Math.round(p[1] * 2); (spots[key2] = spots[key2] || []).push(id); });
    Object.keys(spots).forEach(function (key2) {
      var ids = spots[key2]; if (ids.length < 2) return;
      ids.sort(function (a, b) { return val(srvTotals[b]) - val(srvTotals[a]); });
      var r = (ids.length > 6 ? 16 : 11) / k;
      ids.forEach(function (id, i) { var a = -Math.PI / 2 + i * 2 * Math.PI / ids.length; servers[id].p = [servers[id].base[0] + r * Math.cos(a), servers[id].base[1] + r * Math.sin(a)]; });
    });
    // A source in the same place as its server is drawn a little off it, so the route is still visible.
    function near(p, q) { var dx = p[0] - q[0], dy = p[1] - q[1]; return Math.sqrt(dx * dx + dy * dy) < 26 / k; }
    function offPoint(sp, tp) { return near(sp, tp) ? [tp[0] - 34 / k, tp[1] - 22 / k] : sp; }

    var labels = [];   // candidates, placed later without overlaps
    var h = '<svg viewBox="' + [v.x, v.y, v.w, v.h].map(function (n) { return n.toFixed(1); }).join(' ') + '" preserveAspectRatio="xMidYMid meet" aria-hidden="true"><g>' + baseSvg() + '</g><g class="trf-ov">';
    function route(sp, tp, cls, w, tipI, flow) {
      var dx = tp[0] - sp[0], dy = tp[1] - sp[1], dist = Math.sqrt(dx * dx + dy * dy);
      // Bow every route upwards, like a flight path, so routes to one server fan out instead of overlapping.
      var cx = (sp[0] + tp[0]) / 2, cy = Math.min(sp[1], tp[1]) - Math.max(dist * 0.22, 8 / k);
      var path = 'M' + sp[0].toFixed(2) + ' ' + sp[1].toFixed(2) + 'Q' + cx.toFixed(2) + ' ' + cy.toFixed(2) + ' ' + tp[0].toFixed(2) + ' ' + tp[1].toFixed(2);
      var s = '<path class="' + cls + '" d="' + path + '" stroke-width="' + w.toFixed(2) + '"/>';
      if (flow) s += '<path class="trf-arc-flow' + (cls.indexOf('bad') >= 0 ? ' bad' : '') + '" d="' + path + '" stroke-width="' + Math.max(1.2, w * 0.55).toFixed(2) + '"/>';
      return s + '<path class="trf-arc-hit" d="' + path + '" data-tip="' + tipI + '"/>';
    }

    var srcAgg = {}, amax = arcs.length ? val(arcs[0].totals) : 1;
    if (!threatsOnly) {
      arcs.slice(0, 120).forEach(function (a, i) {
        var tp = servers[a.t].p, sp = offPoint(a.sp, tp);
        var bad = TH.some(function (t) { return t.rank >= 3 && t.sourceKey === a.src.key && (t.targetId === a.t || t.targetId === null || t.targetId === undefined) && t.placeKind === a.src.kind; });
        var w = 1 + 5 * Math.sqrt(val(a.totals) / amax);
        var tipI = addTip('<div class="h">' + esc(sourceLabel(a.src)) + ' → ' + esc(servers[a.t].s.name) + '</div>' +
          '<div class="text-muted mb-1">' + esc(Object.keys(a.dbs).sort(function (x, y) { return a.dbs[y] - a.dbs[x]; }).slice(0, 4).join(', ')) + '</div>' + tipRows(a.totals));
        h += route(sp, tp, 'trf-arc' + (bad ? ' bad' : ''), w, tipI, i < 25);
        var s = srcAgg[a.src.key] || (srcAgg[a.src.key] = { src: a.src, sp: sp, totals: zero(), servers: {} }); addT(s.totals, a.totals); s.servers[servers[a.t].s.name] = 1;
      });
    }
    // Routes of suspicious addresses: red, dashed, to the server they tried.
    var threatRoutes = {};
    marks.forEach(function (m) {
      if (!m.p || m.t.targetId === null || m.t.targetId === undefined || !servers[m.t.targetId]) return;
      var key2 = m.t.addr + '|' + m.t.targetId; if (threatRoutes[key2]) return; threatRoutes[key2] = 1;
      var tp = servers[m.t.targetId].p, sp = offPoint(m.p, tp);
      var ti = addTip('<div class="h">' + sevBadge(m.t.severity) + ' ' + esc(m.t.title) + '</div><div class="text-muted">' + esc(m.t.addr) + ' → ' + esc(servers[m.t.targetId].s.name) + '</div>');
      h += route(sp, tp, 'trf-threat-arc', 1.6, ti, false);
      if (!near(m.p, tp)) return;
      markAt[m.t.addr.toLowerCase()].p = sp;
    });
    // Sources (bubble area follows the measure).
    var srcs = Object.keys(srcAgg).map(function (k2) { return srcAgg[k2]; }).sort(function (a, b) { return val(b.totals) - val(a.totals); });
    var smax = srcs.length ? val(srcs[0].totals) : 1;
    srcs.forEach(function (s, i) {
      var r = (3 + 11 * Math.sqrt(val(s.totals) / smax)) / k;
      var ti = addTip('<div class="h">' + esc(sourceLabel(s.src)) + '</div><div class="text-muted mb-1">' + esc(s.src.clients + ' client' + (s.src.clients === 1 ? '' : 's') + ' · to ' + Object.keys(s.servers).join(', ')) + '</div>' + tipRows(s.totals));
      h += '<circle class="trf-src" cx="' + s.sp[0].toFixed(2) + '" cy="' + s.sp[1].toFixed(2) + '" r="' + r.toFixed(2) + '" data-tip="' + ti + '"/>';
      labels.push({ x: s.sp[0] + r + 3 / k, y: s.sp[1] + 4 / k, text: s.src.kind === 'geo' ? s.src.iso : sourceLabel(s.src), prio: 50 - i, cls: '' });
    });
    // Servers: a diamond, a halo for traffic from the same machine or private networks, a red ring when something suspicious happened there.
    var imax = 0; Object.keys(internal).forEach(function (id) { imax = Math.max(imax, val(internal[id].totals)); });
    var ranked = serverIds.slice().sort(function (a, b) { return val(srvTotals[b]) - val(srvTotals[a]); });
    ranked.forEach(function (id, i) {
      var sv = servers[id], p = sv.p, it = internal[id], s = 6 / k, bad = atServer[id];
      if (threatsOnly && !bad && !marks.some(function (m) { return m.t.targetId === id; })) return;
      if (!threatsOnly && it && val(it.totals) > 0 && imax > 0) {
        var hr = (10 + 14 * Math.sqrt(val(it.totals) / imax)) / k;
        h += '<circle class="trf-halo" cx="' + p[0].toFixed(2) + '" cy="' + p[1].toFixed(2) + '" r="' + hr.toFixed(2) + '" stroke-width="' + (2 + 3 * Math.sqrt(val(it.totals) / imax)).toFixed(1) + '"/>';
      }
      if (bad) h += '<circle class="trf-threat-ring trf-threat-' + esc(bad.severity) + '" cx="' + p[0].toFixed(2) + '" cy="' + p[1].toFixed(2) + '" r="' + (14 / k).toFixed(2) + '"/>';
      var dbl = (dbsOf[id] || []).sort(function (a, b) { return val(b.totals) - val(a.totals); });
      var ti = addTip('<div class="h">🗄 ' + esc(sv.s.name) + '</div><div class="text-muted mb-1">' + esc(sv.s.place.label || '') + (sv.s.platform ? ' · ' + esc(sv.s.platform) : '') + '</div>' +
        (srvTotals[id] ? tipRows(srvTotals[id]) : '<div>No traffic in this period.</div>') +
        (it && val(it.totals) > 0 ? '<div class="mt-1 text-muted">Of which internal (' + esc(Object.keys(it.labels).slice(0, 3).join(', ')) + '): ' + esc(metric().fmt(val(it.totals))) + '</div>' : '') +
        (dbl.length ? '<div class="mt-1"><strong>Databases</strong>: ' + esc(dbl.slice(0, 5).map(function (x) { return (x.database || '(none)') + ' ' + metric().fmt(val(x.totals)); }).join(' · ')) + (dbl.length > 5 ? ' …' : '') + '</div>' : '') +
        (bad ? '<div class="mt-1">' + sevBadge(bad.severity) + ' ' + esc(bad.title) + '</div>' : '') + '<div class="text-muted mt-1 small">Click to show only this server.</div>');
      h += '<rect class="trf-srv" data-srv="' + id + '" x="' + (p[0] - s).toFixed(2) + '" y="' + (p[1] - s).toFixed(2) + '" width="' + (2 * s).toFixed(2) + '" height="' + (2 * s).toFixed(2) + '" transform="rotate(45 ' + p[0].toFixed(2) + ' ' + p[1].toFixed(2) + ')" data-tip="' + ti + '"/>';
      labels.push({ x: p[0] + 10 / k, y: p[1] - 8 / k, text: sv.s.name + (dbl.length === 1 ? ' · ' + (dbl[0].database || '') : dbl.length > 1 ? ' · ' + dbl.length + ' dbs' : ''), prio: 100 - i + (bad ? 50 : 0), cls: bad ? ' bad' : '' });
    });
    // Suspicious addresses: a red marker where they come from.
    Object.keys(markAt).forEach(function (k2) {
      var m = markAt[k2], p = m.p, r = (m.t.rank >= 4 ? 8 : m.t.rank === 3 ? 7 : 6) / k;
      var all = TH.filter(function (t) { return t.addr && t.addr.toLowerCase() === k2; });
      var ti = addTip('<div class="h">⚠ ' + esc(m.t.addr) + '</div><div class="text-muted mb-1">' + esc(threatWhere(m.t)) + '</div>' + all.slice(0, 4).map(function (t) { return '<div>' + sevBadge(t.severity) + ' ' + esc(t.title) + '</div>'; }).join('') + '<div class="text-muted mt-1 small">Click for the findings.</div>');
      h += '<circle class="trf-threat-pulse trf-threat-' + esc(m.t.severity) + '" cx="' + p[0].toFixed(2) + '" cy="' + p[1].toFixed(2) + '" r="' + (r * 1.9).toFixed(2) + '"/>';
      h += '<circle class="trf-threat-dot trf-threat-' + esc(m.t.severity) + '" data-threat-addr="' + esc(m.t.addr) + '" cx="' + p[0].toFixed(2) + '" cy="' + p[1].toFixed(2) + '" r="' + r.toFixed(2) + '" data-tip="' + ti + '"/>';
      labels.push({ x: p[0] + r + 3 / k, y: p[1] + 4 / k, text: m.t.addr, prio: 200 + m.t.rank, cls: ' bad' });
    });
    // Labels, most important first, skipping any that would overlap one already placed.
    var boxes = [], fs = 11 / k;
    labels.sort(function (a, b) { return b.prio - a.prio; }).forEach(function (l) {
      var text = l.text.length > 34 ? l.text.slice(0, 33) + '…' : l.text;
      var b = { x0: l.x, y0: l.y - fs, x1: l.x + text.length * fs * 0.58, y1: l.y + fs * 0.3 };
      if (b.x1 > v.x + v.w || b.y0 < v.y) return;
      if (boxes.some(function (o) { return b.x0 < o.x1 && b.x1 > o.x0 && b.y0 < o.y1 && b.y1 > o.y0; })) return;
      boxes.push(b);
      h += '<text class="trf-label' + l.cls + '" x="' + l.x.toFixed(2) + '" y="' + l.y.toFixed(2) + '" font-size="' + fs.toFixed(2) + '" style="stroke-width:' + (3 / k).toFixed(2) + 'px">' + esc(text) + '</text>';
    });
    h += '</g></svg>';
    wrap.innerHTML = h;
    // Fill and tooltips of the countries (the base paths are shared, so they are styled after insertion).
    wrap.querySelectorAll('.trf-country').forEach(function (el) {
      var iso = el.getAttribute('data-iso'), c = byIso[iso];
      if (c && !threatsOnly) {
        el.setAttribute('fill', 'var(--trf-seq-' + bin(val(c.totals)) + ')'); el.classList.add('has');
        el.setAttribute('data-tip', addTip('<div class="h">' + esc(groupName(iso)) + '</div><div class="text-muted mb-1">' + esc((country(iso) || {}).s || '') + ' · ' + pct(val(c.totals), val(d.totals)) + '% of ' + esc(metric().label.toLowerCase()) + '</div>' + tipRows(c.totals)));
      } else el.setAttribute('fill', 'var(--trf-land)');
    });
    var nSus = Object.keys(sus).filter(function (a) { return sus[a].rank >= 2; }).length;
    $('trf-map-sub').textContent = (threatsOnly ? 'Suspicious addresses only' : measureWords()) + ' · ' + arcs.length + ' route' + (arcs.length === 1 ? '' : 's') + ' · ' + serverIds.length + ' server' + (serverIds.length === 1 ? '' : 's') +
      (nSus ? ' · ' + nSus + ' suspicious address' + (nSus === 1 ? '' : 'es') : '') + ' · drag, Ctrl + scroll or double-click to zoom';
    var steps = [1, 2, 3, 4, 5, 6].map(function (i) { return '<i style="background:var(--trf-seq-' + i + ')"></i>'; }).join('');
    $('trf-map-legend').innerHTML =
      (threatsOnly ? '' : '<span>' + esc(metric().label) + ' per country: ' + esc(max ? metric().fmt(min) : '0') + '<span class="ramp" aria-hidden="true">' + steps + '</span>' + esc(max ? metric().fmt(max) : '0') + ' <span class="text-muted">(log scale)</span></span>' +
      '<span><svg width="26" height="12" aria-hidden="true"><path d="M1 10 Q13 0 25 10" fill="none" stroke="var(--trf-flow)" stroke-width="2.5"/></svg> route, thicker = more</span>' +
      '<span><svg width="12" height="12" aria-hidden="true"><circle cx="6" cy="6" r="5" fill="var(--trf-flow)"/></svg> source</span>') +
      '<span><svg width="14" height="14" aria-hidden="true"><rect x="3" y="3" width="8" height="8" transform="rotate(45 7 7)" fill="var(--trf-server)"/></svg> database server</span>' +
      (threatsOnly ? '' : '<span><svg width="16" height="16" aria-hidden="true"><circle cx="8" cy="8" r="6" fill="none" stroke="var(--trf-server)" stroke-opacity=".4" stroke-width="2.5"/></svg> internal traffic</span>') +
      '<span><svg width="16" height="16" aria-hidden="true"><circle cx="8" cy="8" r="5" fill="var(--trf-bad)"/></svg> suspicious address</span>' +
      '<span><svg width="26" height="12" aria-hidden="true"><path d="M1 10 Q13 0 25 10" fill="none" stroke="var(--trf-bad)" stroke-width="2" stroke-dasharray="4 3"/></svg> its route</span>';
  }
  function zero() { return { req: 0, resp: 0, bytesIn: 0, bytesOut: 0, cpuMs: 0, reads: 0, writes: 0, connects: 0 }; }
  function addT(a, b) { Object.keys(a).forEach(function (k) { a[k] += Number(b[k]) || 0; }); }

  // Zoom and pan by moving the viewBox; marks are re-drawn at their screen size. Any move stops the automatic fit.
  // Turning a phone or resizing across the phone width changes the map's shape: fit again.
  (function () { var last = null, t = null; window.addEventListener('resize', function () { clearTimeout(t); t = setTimeout(function () { var r = ratio(); if (last !== null && r !== last && S.data) { S.view = null; S.autoFit = true; TIPS = []; renderMap(); } last = r; }, 150); }); setTimeout(function () { last = ratio(); }, 0); })();
  (function zoom() {
    var wrap = $('trf-map'), drag = null, moved = false;
    function rel(e) { var r = wrap.getBoundingClientRect(), v = mapView(); return [v.x + (e.clientX - r.left) / r.width * v.w, v.y + (e.clientY - r.top) / r.height * v.h]; }
    function zoomAt(f, cx, cy) {
      S.autoFit = false;
      var v = mapView(), w = Math.max(NS_W / 40, Math.min(maxW(), v.w * f)), hgt = w * ratio();
      v.x = cx - (cx - v.x) * w / v.w; v.y = cy - (cy - v.y) * hgt / v.h; v.w = w; v.h = hgt; clamp(); if (S.data) { TIPS = []; renderMap(); }
    }
    function clamp() { var v = mapView(); v.x = Math.max(0, Math.min(NS_W - v.w, v.x)); v.y = Math.max(0, Math.min(MAP_H - v.h, v.y)); }
    // Ctrl (or Cmd) + wheel zooms; a plain wheel keeps scrolling the page.
    wrap.addEventListener('wheel', function (e) { if (G.globe || (!e.ctrlKey && !e.metaKey)) return; e.preventDefault(); var p = rel(e); zoomAt(e.deltaY < 0 ? 0.8 : 1.25, p[0], p[1]); }, { passive: false });
    wrap.addEventListener('pointerdown', function (e) { if (G.globe || e.button !== 0) return; moved = false; drag = { x: e.clientX, y: e.clientY, v: Object.assign({}, mapView()) }; wrap.setPointerCapture(e.pointerId); wrap.classList.add('dragging'); });
    wrap.addEventListener('pointermove', function (e) {
      if (!drag) return; var r = wrap.getBoundingClientRect(), v = mapView();
      if (Math.abs(e.clientX - drag.x) + Math.abs(e.clientY - drag.y) > 4) { moved = true; S.autoFit = false; }
      v.x = drag.v.x - (e.clientX - drag.x) / r.width * v.w; v.y = drag.v.y - (e.clientY - drag.y) / r.height * v.h; clamp();
      var svg = wrap.querySelector('svg'); if (svg) svg.setAttribute('viewBox', [v.x, v.y, v.w, v.h].map(function (n) { return n.toFixed(1); }).join(' '));
    });
    function end(e) {
      var was = drag; drag = null; wrap.classList.remove('dragging');
      if (!was || moved || !e || e.type !== 'pointerup') return;
      // A click (not a drag): a server shows only that server, a suspicious address opens its findings.
      var el = document.elementFromPoint(e.clientX, e.clientY);
      var srv = el && el.closest ? el.closest('[data-srv]') : null, th = el && el.closest ? el.closest('[data-threat-addr]') : null;
      if (th) { openFindings(th.getAttribute('data-threat-addr')); return; }
      if (srv) focusDatabase(+srv.getAttribute('data-srv'), '');
    }
    wrap.addEventListener('pointerup', end); wrap.addEventListener('pointercancel', end);
    wrap.addEventListener('dblclick', function (e) { if (G.globe) return; var p = rel(e); zoomAt(0.5, p[0], p[1]); });
    $('trf-zoom-in').addEventListener('click', function () { if (G.globe) { G.globe.zoomIn(); return; } var v = mapView(); zoomAt(0.66, v.x + v.w / 2, v.y + v.h / 2); });
    $('trf-zoom-out').addEventListener('click', function () { if (G.globe) { G.globe.zoomOut(); return; } var v = mapView(); zoomAt(1.5, v.x + v.w / 2, v.y + v.h / 2); });
    $('trf-zoom-fit').addEventListener('click', function () { S.autoFit = true; S.flow = null; if (S.data) { TIPS = []; renderMap(); } });
    $('trf-zoom-reset').addEventListener('click', function () { S.autoFit = false; if (G.globe) { G.globe.world(); return; } S.view = worldView(); if (S.data) { TIPS = []; renderMap(); } });
  })();

  // ------------------------------------------------------------------ globe (traffic-globe.js: MapLibre with NASA imagery and street maps)
  // The globe draws whenever the browser has WebGL; the flat SVG map above stays as the fallback (no WebGL, ?map=flat, module failed).
  var G = { globe: null, failed: /[?&]map=flat\b/.test(location.search), waiting: false, flatShown: false, fitted: false, routes: {}, liveNote: '' };
  function mapCfg() { try { return JSON.parse(root.getAttribute('data-map') || '{}'); } catch (e) { return {}; } }
  function globeOn() { return !G.failed && !!S.world && (!!G.globe || !window.VAGlobe || window.VAGlobe.supported); }
  function minutes() { var d = S.data, m = d ? (Date.parse(d.toUtc) - Date.parse(d.fromUtc)) / 60000 : 0; return m > 0 ? m : 1440; }
  /** A count per minute in words: "1.2k/min", "40/h", "<1/h". */
  function rate(perMin) {
    if (!perMin) return '0';
    if (perMin >= 1) return fmtNum(perMin) + '/min';
    var h = perMin * 60; return h >= 1 ? fmtNum(h) + '/h' : '<1/h';
  }
  function rangeWords() { return { '1h': 'the last hour', '6h': 'the last 6 hours', '24h': 'the last 24 hours', '7d': 'the last 7 days', '30d': 'the last 30 days' }[S.range] || 'the period'; }

  function startGlobe() {
    if (G.globe) return true;
    var wrap = $('trf-map');
    if (!window.VAGlobe) {
      if (!G.waiting) {
        G.waiting = true;
        window.addEventListener('va-globe-ready', function () { if (S.data) { TIPS = []; renderMap(); } }, { once: true });
        setTimeout(function () { if (!G.globe && !window.VAGlobe) { G.failed = true; if (S.data) { TIPS = []; renderMap(); } } }, 8000);
      }
      if (!G.flatShown) wrap.innerHTML = '<div class="trf-g-wait">Loading the globe…</div>';
      return false;
    }
    try {
      wrap.innerHTML = ''; wrap.classList.add('is-globe'); wrap.setAttribute('role', 'region');
      var div = document.createElement('div'); div.className = 'trf-globe'; wrap.appendChild(div);
      var home = S.cfg && S.cfg.home;
      G.globe = window.VAGlobe.create(div, {
        tiles: mapCfg(), world: S.world, center: home ? [home.lon, home.lat] : undefined, fullscreenEl: $('trf-map-card'),
        onTip: function (html, e) { showTip(e, html); }, onHideTip: hideTip,
        onServer: function (id) { focusDatabase(id, ''); },
        onThreat: openFindings,
        onRoute: function (id) { selectFlow(id, true); },
        onSource: function (key) { S.flow = null; S.flowSrc = key; S.flowHidden = false; renderFlowPanel(); var s = sourceById(key), ll = sourceLL(s); if (ll) G.globe.flyTo(ll, approx(s) ? 3.5 : 0); },
        onMove: function () { S.autoFit = false; },
        onZoom: function (z) { wrap.setAttribute('data-zoom', z.toFixed(2)); },
        onLiveFailed: function () { G.liveNote = 'The live NASA and street tiles could not be loaded by this browser (no internet access, or a proxy blocks them): showing the built-in NASA globe, which goes to city level only.'; renderGlobeNote(); }
      });
      G.globe.setBase(S.base); if (S.proj === 'flat') G.globe.setProjection('flat');
      G.globe.setMotion(S.motion !== false);
      syncMapButtons();
      return true;
    } catch (e) {
      G.failed = true; G.globe = null; wrap.classList.remove('is-globe'); wrap.setAttribute('role', 'img'); wrap.innerHTML = '';
      return false;
    }
  }

  function renderGlobe(x) {
    if (!G.globe && !startGlobe()) { if (G.failed) { TIPS = []; renderMap(); } return; }
    var d = S.data, threatsOnly = x.threatsOnly, mins = minutes(), TH = threats();
    var model = { servers: [], routes: [], sources: [], threats: [], countries: {} };

    // Server positions; servers sharing a spot sit on a small ring so each can be told apart when zoomed in.
    var LL = {}, spots = {};
    x.serverIds.forEach(function (id) { var p = serverLL(x.servers[id].s); if (p) LL[id] = p.slice(); });
    Object.keys(LL).forEach(function (id) { var k = LL[id][0].toFixed(2) + '|' + LL[id][1].toFixed(2); (spots[k] = spots[k] || []).push(+id); });
    Object.keys(spots).forEach(function (k) {
      var ids = spots[k]; if (ids.length < 2) return;
      ids.forEach(function (id, i) { var a = 2 * Math.PI * i / ids.length; LL[id] = [LL[id][0] + 0.04 * Math.cos(a), LL[id][1] + 0.03 * Math.sin(a)]; });
    });

    // Routes: one per source place and server, with the databases it reaches; packets only on the 40 busiest.
    G.routes = {};
    var amax = x.arcs.length ? val(x.arcs[0].totals) : 1, srcAgg = {};
    if (!threatsOnly) x.arcs.slice(0, 150).forEach(function (a, i) {
      var to = LL[a.t], from = sourceLL(a.src); if (!to || !from) return;
      if (Math.abs(from[0] - to[0]) < 0.02 && Math.abs(from[1] - to[1]) < 0.02) from = [to[0] - 0.06, to[1] + 0.035];   // same spot: a short hop that stays visible
      var bad = TH.some(function (t) { return t.rank >= 3 && t.sourceKey === a.src.key && (t.targetId === a.t || !has(t.targetId)) && t.placeKind === a.src.kind; });
      var w = Math.sqrt(val(a.totals) / (amax || 1));
      var q = a.totals.req > 0 ? Math.max(1, Math.min(6, Math.round(1 + 5 * w))) : 0;
      var p = a.totals.resp > 0 ? Math.max(1, Math.min(6, Math.round(Math.max(1, q) * Math.min(1.5, a.totals.resp / Math.max(1, a.totals.req))))) : 0;
      var dbs = Object.keys(a.dbT).sort(function (m, n) { return val(a.dbT[n]) - val(a.dbT[m]); });
      var route = { id: a.key, from: from, to: to, w: w, bad: bad, approx: approx(a.src), q: i < 40 ? q : 0, p: i < 40 ? p : 0, seed: (i * 0.137) % 1,
        tip: '<div class="h">' + esc(hostLabel(a.src)) + ' → ' + esc(x.servers[a.t].s.name) + '</div><div class="text-muted">' + esc(sourceLabel(a.src)) + '</div>' +
          '<div class="text-muted mb-1">' + esc(dbs.slice(0, 4).join(', ')) + (dbs.length > 4 ? ' …' : '') + '</div>' +
          '<div class="mb-1"><span class="trf-g-key q"></span> ' + esc(total(a.totals.req, 'request')) + ' &nbsp; <span class="trf-g-key p"></span> ' + esc(total(a.totals.resp, 'response')) + ' <span class="text-muted">in ' + esc(rangeWords()) + '</span></div>' +
          (approx(a.src) ? '<div class="text-muted mb-1">Placed by country only: the line starts at the country\'s centre.</div>' : '') +
          tipRows(a.totals) + '<div class="text-muted small mt-1">Click for the databases on this route.</div>' };
      model.routes.push(route);
      G.routes[a.key] = { a: a, from: from, to: to, dbs: dbs, bad: bad };
      var s = srcAgg[a.src.key] || (srcAgg[a.src.key] = { src: a.src, ll: from, totals: zero(), servers: {} }); addT(s.totals, a.totals); s.servers[x.servers[a.t].s.name] = 1;
    });
    // Traffic from the same machine and private networks has no place of its own: a ring at the server, listed with the flows.
    var imax = 0; Object.keys(x.internal).forEach(function (id) { imax = Math.max(imax, val(x.internal[id].totals)); });
    Object.keys(x.internal).forEach(function (id) {
      var it = x.internal[id]; if (!LL[id] || !val(it.totals)) return;
      G.routes['int|' + id] = { a: { key: 'int|' + id, internal: true, src: { label: Object.keys(it.labels).slice(0, 3).join(', '), kind: 'internal' }, t: +id, totals: it.totals, dbT: it.dbT || {} },
        from: LL[id], to: LL[id], dbs: Object.keys(it.dbT || {}).sort(function (m, n) { return val(it.dbT[n]) - val(it.dbT[m]); }) };
    });

    // Sources: dot area follows the measure; the 14 biggest carry a label with their request rate.
    var srcs = Object.keys(srcAgg).map(function (k) { return srcAgg[k]; }).sort(function (a, b) { return val(b.totals) - val(a.totals); });
    var smax = srcs.length ? val(srcs[0].totals) : 1;
    srcs.forEach(function (s, i) {
      var bad = TH.some(function (t) { return t.rank >= 3 && t.sourceKey === s.src.key; });
      model.sources.push({ key: s.src.key, lon: s.ll[0], lat: s.ll[1], r: Math.sqrt(val(s.totals) / (smax || 1)), bad: bad, prio: 200 - i, approx: approx(s.src),
        label: i < 14 ? hostLabel(s.src) : '', sub: i < 14 ? (many() ? mlines(s.totals) : S.metric === 'req' ? total(s.totals.req, 'request') : metric().fmt(val(s.totals)) + ' ' + metric().label.toLowerCase()) + (approx(s.src) ? (many() ? '\n' : ' · ') + 'whole country' : '') : '',
        tip: '<div class="h">' + esc(hostLabel(s.src)) + '</div><div class="text-muted mb-1">' + esc(sourceLabel(s.src)) + (hostsAt(s.src.key).length > 1 ? '<br>' + esc(hostsAt(s.src.key).slice(0, 6).join(', ')) : '') + '<br>' + esc(s.src.clients + ' client address' + (s.src.clients === 1 ? '' : 'es') + ' · to ' + Object.keys(s.servers).join(', ')) + '</div>' + tipRows(s.totals) });
    });

    // Suspicious addresses with a place of their own; their routes are red and dashed.
    var seen = {};
    Object.keys(x.markAt).forEach(function (k) {
      var m = x.markAt[k], ll = threatLL(m.t); if (!ll) return;
      var all = TH.filter(function (t) { return t.addr && t.addr.toLowerCase() === k; });
      model.threats.push({ addr: m.t.addr, lon: ll[0], lat: ll[1], sev: m.t.severity, rank: m.t.rank, label: m.t.addr,
        tip: '<div class="h">⚠ ' + esc(m.t.addr) + '</div><div class="text-muted mb-1">' + esc(threatWhere(m.t)) + '</div>' + all.slice(0, 4).map(function (t) { return '<div>' + sevBadge(t.severity) + ' ' + esc(t.title) + '</div>'; }).join('') + '<div class="text-muted mt-1 small">Click for the findings.</div>' });
    });
    x.marks.forEach(function (m) {
      var ll = threatLL(m.t); if (!ll || !has(m.t.targetId) || !LL[m.t.targetId]) return;
      var key = m.t.addr + '|' + m.t.targetId; if (seen[key]) return; seen[key] = 1;
      model.routes.push({ id: 't|' + key, from: ll, to: LL[m.t.targetId], threat: true, bad: true, w: 0 });
    });

    // Servers.
    var ranked = x.serverIds.slice().sort(function (a, b) { return val(x.srvTotals[b]) - val(x.srvTotals[a]); });
    ranked.forEach(function (id, i) {
      var sv = x.servers[id], p = LL[id], it = x.internal[id], bad = x.atServer[id]; if (!p) return;
      if (threatsOnly && !bad && !x.marks.some(function (m) { return m.t.targetId === id; })) return;
      var dbl = (x.dbsOf[id] || []).slice().sort(function (a, b) { return val(b.totals) - val(a.totals); });
      var tot = x.srvTotals[id];
      model.servers.push({ id: id, name: sv.s.name, lon: p[0], lat: p[1], prio: 100 - i, bad: bad ? bad.severity : null, dim: !tot,
        halo: it && val(it.totals) > 0 && imax > 0 ? Math.sqrt(val(it.totals) / imax) : 0,
        sub: (dbl.length === 1 ? (dbl[0].database || '(no database)') : dbl.length > 1 ? dbl.length + ' databases' : 'no traffic') + (tot ? (many() ? '\n' + mlines(tot) : ' · ' + rate(tot.req / mins) + ' req') : ''),
        tip: '<div class="h">🗄 ' + esc(sv.s.name) + '</div><div class="text-muted mb-1">' + esc(sv.s.place.label || '') + (sv.s.platform ? ' · ' + esc(sv.s.platform) : '') + '</div>' +
          (tot ? '<div class="mb-1"><span class="trf-g-key q"></span> ' + esc(rate(tot.req / mins)) + ' requests &nbsp; <span class="trf-g-key p"></span> ' + esc(rate(tot.resp / mins)) + ' responses</div>' + tipRows(tot) : '<div>No traffic in this period.</div>') +
          (it && val(it.totals) > 0 ? '<div class="mt-1 text-muted">Of which internal (' + esc(Object.keys(it.labels).slice(0, 3).join(', ')) + '): ' + esc(metric().fmt(val(it.totals))) + '</div>' : '') +
          (dbl.length ? '<div class="mt-1"><strong>Databases</strong>: ' + esc(dbl.slice(0, 6).map(function (y) { return (y.database || '(none)') + ' ' + metric().fmt(val(y.totals)); }).join(' · ')) + (dbl.length > 6 ? ' …' : '') + '</div>' : '') +
          (bad ? '<div class="mt-1">' + sevBadge(bad.severity) + ' ' + esc(bad.title) + '</div>' : '') + '<div class="text-muted mt-1 small">Click to show only this server.</div>' });
    });

    if (!threatsOnly) Object.keys(x.byIso).forEach(function (iso) { model.countries[iso] = x.bin(val(x.byIso[iso].totals)); });
    G.globe.setData(model);

    if (S.autoFit) {
      var pts = [];
      model.servers.forEach(function (s) { if (!s.dim || !model.routes.length) pts.push([s.lon, s.lat]); });
      model.routes.slice(0, 120).forEach(function (r) { pts.push(r.from); });
      model.threats.forEach(function (t) { pts.push([t.lon, t.lat]); });
      var busiest = model.servers.slice().sort(function (m, n) { return n.prio - m.prio; })[0];
      G.globe.fit(pts, !G.fitted, busiest ? [busiest.lon, busiest.lat] : undefined); G.fitted = true;
    }

    var nSus = Object.keys(x.sus).filter(function (a) { return x.sus[a].rank >= 2; }).length;
    $('trf-map-sub').textContent = (threatsOnly ? 'Suspicious addresses only' : measureWords()) + ' · ' + x.arcs.length + ' route' + (x.arcs.length === 1 ? '' : 's') + ' · ' + model.servers.length + ' server' + (model.servers.length === 1 ? '' : 's') +
      (nSus ? ' · ' + nSus + ' suspicious address' + (nSus === 1 ? '' : 'es') : '') + ' · drag to turn, Ctrl + scroll to zoom, right-drag to tilt';
    var steps = [1, 2, 3, 4, 5, 6].map(function (i) { return '<i style="background:var(--trf-seq-' + i + ')"></i>'; }).join('');
    $('trf-map-legend').innerHTML =
      (threatsOnly ? '' : '<span><span class="trf-g-key q"></span> request packets, client → server</span><span><span class="trf-g-key p"></span> response packets, server → client</span>' +
        '<span><svg width="26" height="12" aria-hidden="true"><path d="M1 10 Q13 0 25 10" fill="none" stroke="#7dd3fc" stroke-width="3"/></svg> route, thicker = more</span>' +
        '<span><svg width="12" height="12" aria-hidden="true"><circle cx="6" cy="6" r="5" fill="#22d3ee" stroke="#fff"/></svg> source (city, named network or country)</span>') +
      '<span><svg width="14" height="14" aria-hidden="true"><rect x="3" y="3" width="8" height="8" transform="rotate(45 7 7)" fill="var(--trf-server)"/></svg> database server</span>' +
      (threatsOnly ? '' : '<span><svg width="16" height="16" aria-hidden="true"><circle cx="8" cy="8" r="6" fill="none" stroke="#a78bfa" stroke-width="2.5"/></svg> internal traffic</span>') +
      '<span><svg width="16" height="16" aria-hidden="true"><circle cx="8" cy="8" r="5" fill="var(--trf-bad)"/></svg> suspicious address</span>' +
      (threatsOnly ? '' : '<span>' + esc(metric().label) + ' per country: ' + esc(x.max ? metric().fmt(x.min) : '0') + '<span class="ramp" aria-hidden="true">' + steps + '</span>' + esc(x.max ? metric().fmt(x.max) : '0') + '</span>');
    renderFlowPanel(); renderGlobeNote(); syncMapButtons();
  }

  function renderGlobeNote() {
    var el = $('trf-globe-note'); if (!el) return;
    var geo = S.cfg && S.cfg.geo, h = '';
    if (G.liveNote) h += '<div>' + esc(G.liveNote) + '</div>';
    if (G.globe && geo && !geo.cities) h += '<div>Internet addresses are placed at their country\'s centre. ' + (S.cfg.canEdit ? 'Load the city table under <em>Places &amp; networks</em> to place them in their city.' : 'An administrator can load the city table to place them in their city.') + '</div>';
    el.innerHTML = h; el.hidden = !h;
  }

  /** The panel over the globe: the busiest flows, or one route with each database it reaches. */
  function renderFlowPanel() {
    var el = $('trf-flow'); if (!el) return;
    if (!G.globe || !S.data) { el.hidden = true; return; }
    el.hidden = false;
    if (S.flowHidden) { el.className = 'trf-flow collapsed'; el.innerHTML = '<button type="button" class="btn btn-sm btn-dark" data-act="flow-show" aria-expanded="false">☰ Flows</button>'; return; }
    el.className = 'trf-flow';
    var mins = minutes(), sel = S.flow && G.routes[S.flow], h = '';
    var close = '<button type="button" class="btn-close btn-close-white btn-sm ms-auto" data-act="flow-hide" aria-label="Hide the flows panel"></button>';
    if (sel) {
      var a = sel.a, srv = serverById(a.t), t = a.totals;
      h += '<div class="trf-flow-h"><button type="button" class="btn btn-sm btn-link p-0 text-reset" data-act="flow-back">← All flows</button>' + close + '</div>';
      h += '<div class="trf-flow-route"><span>' + (a.internal ? '🏠 ' : '📍 ') + '<b>' + esc(a.internal ? 'Internal: ' + a.src.label : sourceLabel(a.src)) + '</b></span><span class="arrow" aria-hidden="true">→</span><span>🗄 <b>' + esc(srv ? srv.name : '#' + a.t) + '</b></span></div>';
      h += '<div class="trf-flow-sub">' + esc(a.internal ? 'Same machine and private networks have no place of their own; they are drawn as the ring around the server.' :
        ({ geo: 'Internet address' + (a.src.city ? 'es in this city' : 'es in this country'), network: 'Named network' + (a.src.networkKind ? ' (' + a.src.networkKind + ')' : ''), unknown: 'Unknown place' }[a.src.kind] || '') + ' · ' + a.src.clients + ' client' + (a.src.clients === 1 ? '' : 's')) +
        (srv && srv.place && srv.place.label ? ' · server in ' + esc(srv.place.label) : '') + '</div>';
      if (approx(a.src)) h += '<div class="trf-flow-sub">📌 Placed by country only (no city for these addresses), so the line starts at the centre of the country.</div>';
      h += '<div class="trf-flow-rates"><div><span class="trf-g-key q"></span><b>' + esc(fmtNum(t.req)) + '</b><small>requests in · ' + esc(rate(t.req / mins)) + '</small></div><div><span class="trf-g-key p"></span><b>' + esc(fmtNum(t.resp)) + '</b><small>responses out · ' + esc(rate(t.resp / mins)) + '</small></div>' +
        '<div><b>' + esc(fmtBytes(t.bytesIn)) + '</b><small>data in ≈</small></div><div><b>' + esc(fmtBytes(t.bytesOut)) + '</b><small>data out ≈</small></div></div>';
      h += '<div class="trf-flow-t">Databases on this route</div><div class="trf-flow-dbs"><table><thead><tr><th>Database</th><th class="r">Req</th><th class="r">Resp</th><th class="r">Out ≈</th><th class="r">CPU</th><th></th></tr></thead><tbody>' +
        sel.dbs.map(function (db) {
          var x = a.dbT[db];
          return '<tr><td title="' + esc(db) + '">' + esc(db) + '</td><td class="r" title="' + esc(rate(x.req / mins)) + '">' + esc(fmtNum(x.req)) + '</td><td class="r" title="' + esc(rate(x.resp / mins)) + '">' + esc(fmtNum(x.resp)) + '</td><td class="r">' + esc(fmtBytes(x.bytesOut)) + '</td><td class="r">' + esc(fmtMs(x.cpuMs)) + '</td>' +
            '<td class="r"><button type="button" class="btn btn-sm btn-outline-light py-0 px-1" data-focus-target="' + a.t + '" data-focus-db="' + esc(db === '(none)' ? '' : db) + '" title="Show only this database on the whole page">Only</button></td></tr>';
        }).join('') + '</tbody></table></div>';
      h += '<div class="trf-flow-note">Totals for ' + esc(rangeWords()) + ' (the small text is the average per minute or hour). Requests and responses are network packets between the client and SQL Server; data is an upper bound.</div>';
    } else {
      var list = Object.keys(G.routes).map(function (k) { return G.routes[k]; });
      if (S.flowSrc) list = list.filter(function (r) { return r.a.src.key === S.flowSrc; });
      list.sort(function (p, q) { return val(q.a.totals) - val(p.a.totals) || q.a.totals.req - p.a.totals.req; });
      var src = S.flowSrc ? sourceById(S.flowSrc) : null;
      h += '<div class="trf-flow-h"><div><strong>' + (src ? esc(sourceLabel(src)) : 'Live flows') + '</strong><small>' + (src ? 'every server this place talks to' : 'busiest first · totals for ' + esc(rangeWords())) + '</small></div>' +
        (src ? '<button type="button" class="btn btn-sm btn-link p-0 text-reset ms-2" data-act="flow-back">All</button>' : '') + close + '</div>';
      if (!list.length) h += '<div class="trf-flow-note">' + (S.data && S.data.totals && any(S.data.totals) ? 'The traffic of this period comes only from clients without a place on the map (same machine, private networks not named yet). See <em>Top clients</em> below, or name the network under <em>Places &amp; networks</em>.' : 'No traffic recorded in this period yet.') + '</div>';
      h += '<div class="trf-flow-list">' + list.slice(0, 12).map(function (r) {
        var a = r.a, srv = serverById(a.t);
        return '<button type="button" class="trf-flow-row' + (r.bad ? ' bad' : '') + '" data-flow="' + esc(a.key) + '"><span class="n"><span class="pt"><b>' + esc(a.internal ? 'Internal' : sourceLabel(a.src)) + '</b> → <b>' + esc(srv ? srv.name : '#' + a.t) + '</b></span>' +
          '<small>' + esc(r.dbs.slice(0, 3).join(', ') + (r.dbs.length > 3 ? ' +' + (r.dbs.length - 3) : '')) + '</small></span>' +
          '<span class="v"><span title="requests · ' + esc(rate(a.totals.req / mins)) + '"><span class="trf-g-key q"></span>' + esc(fmtNum(a.totals.req)) + '</span><span title="responses · ' + esc(rate(a.totals.resp / mins)) + '"><span class="trf-g-key p"></span>' + esc(fmtNum(a.totals.resp)) + '</span></span></button>';
      }).join('') + '</div>' + (list.length > 12 ? '<div class="trf-flow-note">' + (list.length - 12) + ' more in <em>Source → server → database</em> below.</div>' : '');
    }
    el.innerHTML = h;
  }

  function selectFlow(key, fly) {
    var r = G.routes[key]; if (!r) return;
    S.flow = key; S.flowHidden = false; renderFlowPanel();
    if (fly && G.globe) { if (r.a.internal) G.globe.flyTo(r.to, 6); else G.globe.fit([r.from, r.to], true, undefined, approx(r.a.src) ? 4.5 : 9); S.autoFit = false; }
  }

  function syncMapButtons() {
    var on = !!G.globe, c = mapCfg();
    root.querySelectorAll('.trf-g-only').forEach(function (e) { e.classList.toggle('d-none', !on); });
    root.querySelectorAll('[data-base]').forEach(function (b) {
      var k = b.getAttribute('data-base'), avail = k === 'day' || (k === 'night' && !!c.night) || (k === 'street' && !!c.street);
      b.disabled = !avail; b.classList.toggle('active', S.base === k); b.setAttribute('aria-pressed', String(S.base === k));
    });
    root.querySelectorAll('[data-proj]').forEach(function (b) { var k = b.getAttribute('data-proj'); b.classList.toggle('active', S.proj === k); b.setAttribute('aria-pressed', String(S.proj === k)); });
    var mo = $('trf-motion'); if (mo) { var m = S.motion !== false; mo.classList.toggle('active', m); mo.setAttribute('aria-pressed', String(m)); mo.textContent = m ? '⏸ Packets' : '▶ Packets'; }
  }
  (function mapButtons() {
    var card = $('trf-map-card'); if (!card) return;
    card.addEventListener('click', function (e) {
      var b = e.target.closest('[data-base]');
      if (b && G.globe) { S.base = b.getAttribute('data-base'); save(); G.globe.setBase(S.base); syncMapButtons(); return; }
      var pj = e.target.closest('[data-proj]');
      if (pj && G.globe) { S.proj = pj.getAttribute('data-proj'); save(); G.globe.setProjection(S.proj); syncMapButtons(); return; }
      if (e.target.closest('#trf-motion') && G.globe) { S.motion = !(S.motion !== false); save(); G.globe.setMotion(S.motion); syncMapButtons(); return; }
      var fl = e.target.closest('[data-flow]'); if (fl) { selectFlow(fl.getAttribute('data-flow'), true); return; }
      var act = e.target.closest('[data-act]'); if (!act) return;
      var k2 = act.getAttribute('data-act');
      if (k2 === 'flow-back') { S.flow = null; S.flowSrc = null; renderFlowPanel(); }
      else if (k2 === 'flow-hide') { S.flowHidden = true; renderFlowPanel(); }
      else if (k2 === 'flow-show') { S.flowHidden = false; renderFlowPanel(); }
    });
  })();

  // ------------------------------------------------------------------ side panel: databases and threats
  function renderSideDbs() {
    var d = S.data, el = $('trf-side-dbs'), TH = threats();
    var list = (d.databases || []).filter(function (x) { return val(x.totals) > 0; }).sort(function (a, b) { return val(b.totals) - val(a.totals); });
    var head = '';
    if (S.hide.length) head = '<div class="trf-focus mb-2"><span>' + esc($('trf-pick-btn').textContent) + '</span><button type="button" class="btn btn-sm btn-link p-0 ms-auto" data-act="focus-all">Show all</button></div>';
    if (!list.length) { el.innerHTML = head + '<div class="trf-empty">No database traffic in this period.</div>'; return; }
    var max = val(list[0].totals), total = val(d.totals);
    el.innerHTML = head + '<div class="small text-muted mb-1">Requests &#8593; and responses &#8595; per database. Click one to show only its traffic; tick and untick them under Servers &amp; databases.</div><div class="trf-dblist">' + list.slice(0, 60).map(function (x) {
      var n = TH.filter(function (t) { return t.targetId === x.targetId && (!t.database || t.database === x.database) && t.rank >= 2; });
      var worst = n.reduce(function (a, t) { return !a || t.rank > a.rank ? t : a; }, null);
      var ti = addTip('<div class="h">' + esc(x.database || '(no database)') + '</div><div class="text-muted mb-1">' + esc(serverName(x.targetId)) + ' · ' + pct(val(x.totals), total) + '%</div>' + tipRows(x.totals) +
        (n.length ? '<div class="mt-1">' + n.slice(0, 3).map(function (t) { return sevBadge(t.severity) + ' ' + esc(t.title); }).join('<br>') + '</div>' : ''));
      var on = S.hide.length > 0 && list.length === 1;
      return '<button type="button" class="trf-dbrow' + (on ? ' on' : '') + '" data-focus-target="' + x.targetId + '" data-focus-db="' + esc(x.database) + '" data-tip="' + ti + '">' +
        '<span class="n"><strong>' + esc(x.database || '(no database)') + '</strong><small>' + esc(serverName(x.targetId)) + '</small></span>' +
        '<span class="b"><i style="width:' + Math.max(1, val(x.totals) * 100 / max).toFixed(1) + '%"></i></span>' +
        '<span class="v">' + esc(many() ? mline(x.totals) : metric().fmt(val(x.totals))) + (worst ? ' ' + sevBadge(worst.severity) : '') + '<small class="trf-io"><b class="rq">&#8593; ' + esc(fmtNum(x.totals.req)) + '</b> <b class="rs">&#8595; ' + esc(fmtNum(x.totals.resp)) + '</b></small></span></button>';
    }).join('') + '</div>' + (list.length > 60 ? '<div class="small text-muted mt-2">' + (list.length - 60) + ' more in Breakdown.</div>' : '');
  }

  function renderSideThreats() {
    var TH = threats(), el = $('trf-side-threats'), badge = $('trf-side-threat-count');
    var n = TH.filter(function (t) { return t.rank >= 2; }).length, worst = TH[0];
    badge.textContent = TH.length ? String(TH.length) : '';
    badge.className = 'badge rounded-pill ' + (!TH.length ? '' : worst.rank >= 4 ? 'text-bg-danger' : worst.rank === 3 ? 'text-bg-warning' : 'text-bg-secondary');
    if (!TH.length) { el.innerHTML = '<div class="trf-empty">✅ Nothing suspicious in this period.</div>'; return; }
    el.innerHTML = (n ? '' : '<div class="small text-muted mb-2">Only low findings: worth a glance, nothing alarming.</div>') + TH.slice(0, 40).map(function (t) {
      return '<button type="button" class="trf-threat-row" data-open-threat="' + esc(t.id) + '">' + sevBadge(t.severity) + '<span class="t">' + esc(t.title) + '<small>' + esc((t.addr ? t.addr + ' · ' : '') + (t.targetId !== null && t.targetId !== undefined ? serverName(t.targetId) : '') + ' · ' + ago(t.lastUtc)) + '</small></span></button>';
    }).join('');
  }

  // ------------------------------------------------------------------ security findings
  S.sev = S.sev || 'all';
  S.open = {};
  function renderSecurity() {
    var TH = threats(), el = $('trf-security'), sec = S.data.security || {};
    var counts = { all: TH.length }; ['critical', 'high', 'medium', 'low'].forEach(function (k) { counts[k] = TH.filter(function (t) { return t.severity === k; }).length; });
    $('trf-sev-filter').innerHTML = ['all', 'critical', 'high', 'medium', 'low'].map(function (k) {
      return '<button type="button" class="btn btn-outline-secondary' + (S.sev === k ? ' active' : '') + '" data-sevf="' + k + '"' + (k !== 'all' && !counts[k] ? ' disabled' : '') + '>' + (k === 'all' ? 'All' : SEV[k].label) + ' ' + counts[k] + '</button>';
    }).join('');
    var list = TH.filter(function (t) { return S.sev === 'all' || t.severity === S.sev; });
    if (!TH.length) {
      el.innerHTML = '<div class="trf-clear"><div class="fs-3">✅</div><div><strong>No suspicious activity found in this period.</strong><div class="small text-muted">Checked: attack tools and scanners by application name, password guessing and spraying (' + fmtNum(sec.failedSignIns || 0) + ' failed sign-ins read), guessing followed by a working connection, ' +
        'default accounts (sa, admin…) and hands-on tools used from the internet, application logins used by hand, ' + (sec.baselineAvailable ? 'first traffic from a new country or address, ' : '') + 'connection floods, large transfers to the internet, hidden or changing client names, and networks you marked as blocked.</div></div></div>';
      return;
    }
    var canEdit = S.cfg && S.cfg.canEdit;
    var h = '<div class="table-responsive"><table class="table table-sm table-hover mb-0 align-middle trf-sec-table" data-no-sort><thead><tr><th>Severity</th><th>Finding</th><th>Technique</th><th>From</th><th>Server · database</th><th>Login · application</th><th>Last seen</th><th class="text-end">Count</th><th></th></tr></thead><tbody>';
    list.forEach(function (t) {
      var open = !!S.open[t.id];
      var tq = t.technique.indexOf('T') === 0 ? '<a href="https://attack.mitre.org/techniques/' + esc(t.technique.replace('.', '/')) + '/" target="_blank" rel="noopener noreferrer">' + esc(t.technique) + '</a>' : esc(t.technique);
      h += '<tr class="trf-sec-' + esc(t.severity) + '" data-threat="' + esc(t.id) + '"><td>' + sevBadge(t.severity) + '</td>' +
        '<td class="trf-sec-finding"><div class="fw-semibold">' + esc(t.title) + '</div><div class="small text-muted">' + esc(t.detail) + '</div></td>' +
        '<td class="small text-nowrap" data-label="Technique">' + tq + '<div class="text-muted">' + esc(t.techniqueName) + '</div><div class="text-muted">' + esc(t.tactic) + '</div></td>' +
        '<td class="small text-nowrap" data-label="From">' + (t.addr ? '<code>' + esc(t.addr) + '</code>' : '–') + '<div class="text-muted">' + esc(t.addr ? threatWhere(t) : '') + '</div></td>' +
        '<td class="small" data-label="Server">' + esc(t.targetId !== null && t.targetId !== undefined ? serverName(t.targetId) : 'several') + (t.database ? '<div class="text-muted">' + esc(t.database) + '</div>' : '') + '</td>' +
        '<td class="small" data-label="Login">' + esc(t.login || '') + (t.program ? '<div class="text-muted text-truncate" style="max-width:200px" title="' + esc(t.program) + '">' + esc(t.program) + '</div>' : '') + '</td>' +
        '<td class="small text-nowrap" data-label="Last seen" title="' + esc(when(t.lastUtc)) + '">' + esc(ago(t.lastUtc)) + '</td><td class="text-end small" data-label="Count">' + fmtNum(t.count) + '</td>' +
        '<td class="text-nowrap text-end trf-sec-actions">' + (analysable(t) ? '<button type="button" class="btn btn-sm btn-primary" data-analyse="' + esc(t.id) + '" title="What moved, which statements and tables, who is connected now, what the login may read">🔎 Analyse</button> ' : '') +
          '<button type="button" class="btn btn-sm btn-outline-secondary" data-toggle-threat="' + esc(t.id) + '" aria-expanded="' + open + '">' + (open ? 'Hide' : 'What to do') + '</button>' +
        (canEdit && t.addr && window.VARca ? ' <button type="button" class="btn btn-sm btn-outline-success" data-trust-addr="' + esc(t.addr) + '" title="This machine is known and safe: leave its findings out from now on">✓ Trust</button>' : '') +
        (canEdit && t.canBlock && !blockedNetwork(t.addr) && t.placeKind !== 'local' ? ' <button type="button" class="btn btn-sm btn-outline-danger" data-block="' + esc(t.id) + '" title="Mark this address as blocked: any further traffic or sign-in from it is a critical finding">🚫 Block</button>' : '') + '</td></tr>';
      if (open) h += '<tr class="trf-sec-more"><td class="trf-sec-pad"></td><td colspan="8"><div class="trf-advice"><strong>What to do:</strong> ' + esc(t.advice) + '</div>' +
        (t.evidence && t.evidence.length ? '<ul class="small mb-1 mt-1">' + t.evidence.map(function (x) { return '<li>' + esc(x) + '</li>'; }).join('') + '</ul>' : '') +
        '<div class="small text-muted">First seen ' + esc(when(t.firstUtc)) + ' · last seen ' + esc(when(t.lastUtc)) + ' · id ' + esc(t.id) + '</div></td></tr>';
    });
    el.innerHTML = h + '</tbody></table></div>';
  }
  function openFindings(addr) {
    var t = threats().find(function (x) { return x.addr && x.addr.toLowerCase() === String(addr).toLowerCase(); });
    if (!t) return;
    S.open[t.id] = true; S.sev = 'all'; renderSecurity();
    var row = $('trf-security').querySelector('[data-threat="' + CSS.escape(t.id) + '"]');
    (row || $('trf-security-card')).scrollIntoView({ behavior: 'smooth', block: 'center' });
    if (row) { row.classList.add('trf-flash'); setTimeout(function () { row.classList.remove('trf-flash'); }, 1600); }
  }
  root.addEventListener('click', function (e) {
    var f = e.target.closest('[data-focus-target]');
    if (f) { focusDatabase(+f.getAttribute('data-focus-target'), f.getAttribute('data-focus-db')); return; }
    var sf = e.target.closest('[data-sevf]'); if (sf) { S.sev = sf.getAttribute('data-sevf'); renderSecurity(); return; }
    var tg = e.target.closest('[data-toggle-threat]'); if (tg) { var id = tg.getAttribute('data-toggle-threat'); S.open[id] = !S.open[id]; renderSecurity(); return; }
    var ot = e.target.closest('[data-open-threat]');
    if (ot) { var th = threats().find(function (x) { return x.id === ot.getAttribute('data-open-threat'); }); if (th) { S.open[th.id] = true; S.sev = 'all'; renderSecurity(); var r = $('trf-security').querySelector('[data-threat="' + CSS.escape(th.id) + '"]'); if (r) { r.scrollIntoView({ behavior: 'smooth', block: 'center' }); r.classList.add('trf-flash'); setTimeout(function () { r.classList.remove('trf-flash'); }, 1600); } } return; }
    var tr = e.target.closest('[data-trust-addr]'); if (tr) { window.VARca.manage({ canEdit: true, addr: tr.getAttribute('data-trust-addr'), onChange: function () { load(true); } }); return; }
    var bl = e.target.closest('[data-block]'); if (bl) { blockAddress(threats().find(function (x) { return x.id === bl.getAttribute('data-block'); }), bl); return; }
    var an = e.target.closest('[data-analyse]'); if (an) { openAnalysis(threats().find(function (x) { return x.id === an.getAttribute('data-analyse'); })); }
  });

  // ------------------------------------------------------------------ threat analysis (administrators)
  // What moved, which statements most likely returned it, which tables (row counts, sensitive column names), who is connected now,
  // what the login may read, and next steps. Everything is text: nothing from the server is inserted as HTML.
  var canAnalyse = root.getAttribute('data-can-analyse') === '1';
  function analysable(t) { return canAnalyse && t && t.addr && t.targetId !== null && t.targetId !== undefined; }
  function analysisUrl(t, fmt) {
    var login = t.login && t.login.indexOf(',') < 0 ? t.login : '';
    return '/api/monitor/traffic/analysis?targetId=' + encodeURIComponent(t.targetId) + '&addr=' + encodeURIComponent(t.addr) +
      (t.database ? '&database=' + encodeURIComponent(t.database) : '') + (login ? '&login=' + encodeURIComponent(login) : '') +
      '&from=' + encodeURIComponent(t.firstUtc) + '&to=' + encodeURIComponent(t.lastUtc) + (fmt ? '&format=' + fmt : '');
  }
  var anModal = $('trf-an'), anBody = $('trf-an-body'), anCopy = $('trf-an-copy'), anTxt = $('trf-an-txt'), anReport = '';
  function openAnalysis(t) {
    if (!analysable(t)) return;
    anReport = ''; anCopy.disabled = true; anTxt.classList.add('disabled'); anTxt.setAttribute('aria-disabled', 'true'); anTxt.href = '#';
    $('trf-an-title').textContent = '🔎 Threat analysis: ' + t.addr + ' → ' + serverName(t.targetId) + (t.database ? ' / ' + t.database : '');
    anBody.innerHTML = '<div class="text-muted">Reading the traffic of ' + esc(t.addr) + ', the statements the server ran in that period, the tables they touch and the login\u2019s rights…</div>';
    window.bootstrap.Modal.getOrCreateInstance(anModal).show();
    fetch(analysisUrl(t), { credentials: 'same-origin', vaLabel: 'Analysing the traffic of ' + t.addr }).then(function (r) {
      return r.json().catch(function () { return null; }).then(function (j) { if (!r.ok) throw new Error((j && j.error) || ('HTTP ' + r.status)); return j; });
    }).then(function (j) {
      anReport = j.report || ''; anCopy.disabled = !anReport;
      anTxt.href = analysisUrl(t, 'txt'); anTxt.classList.remove('disabled'); anTxt.removeAttribute('aria-disabled');
      anBody.innerHTML = renderAnalysis(j.analysis, t);
    }).catch(function (er) { anBody.innerHTML = '<div class="alert alert-danger mb-0">' + esc(er.message) + '</div>'; });
  }
  anCopy.addEventListener('click', function () {
    if (!anReport) return;
    navigator.clipboard.writeText(anReport).then(function () { anCopy.textContent = '✅ Copied'; setTimeout(function () { anCopy.textContent = '📋 Copy report'; }, 1500); },
      function () { alert('Copy is not allowed here: use Download .txt.'); });
  });
  function anTime(iso) { return iso ? when(iso) : '–'; }
  function anShares(title, xs) {
    if (!xs || !xs.length) return '';
    var max = Math.max.apply(null, xs.map(function (x) { return x.bytesOut; })) || 1;
    return '<div class="trf-an-share"><h6>' + esc(title) + '</h6>' + xs.slice(0, 8).map(function (x) {
      return '<div class="trf-an-bar"><span class="n" title="' + esc(x.name) + '">' + esc(x.name) + '</span><span class="b"><i style="width:' + Math.max(2, Math.round(x.bytesOut * 100 / max)) + '%"></i></span><span class="v">' + esc(fmtBytes(x.bytesOut)) + '</span></div>';
    }).join('') + '</div>';
  }
  function anTimeline(points) {
    if (!points || !points.length) return '<div class="small text-muted">No traffic stored for this address in the period.</div>';
    // at most 144 bars: 5-minute points are added up into wider bars on long periods
    var per = Math.max(1, Math.ceil(points.length / 144)), bars = [];
    for (var i = 0; i < points.length; i += per) {
      var g = points.slice(i, i + per);
      bars.push({ utc: g[0].utc, out: g.reduce(function (s, p) { return s + p.bytesOut; }, 0), inb: g.reduce(function (s, p) { return s + p.bytesIn; }, 0) });
    }
    var max = Math.max.apply(null, bars.map(function (b) { return b.out; })) || 1, w = 100 / bars.length;
    var svg = '<svg class="trf-an-chart" viewBox="0 0 100 40" preserveAspectRatio="none" role="img" aria-label="Data sent to the address over time">' + bars.map(function (b, k) {
      var h = Math.max(b.out > 0 ? 0.8 : 0, b.out * 38 / max);
      return '<rect x="' + (k * w + w * 0.1).toFixed(3) + '" y="' + (40 - h).toFixed(3) + '" width="' + (w * 0.8).toFixed(3) + '" height="' + h.toFixed(3) + '"><title>' + esc(when(b.utc) + ': ' + fmtBytes(b.out) + ' sent, ' + fmtBytes(b.inb) + ' received') + '</title></rect>';
    }).join('') + '</svg>';
    return svg + '<div class="d-flex justify-content-between small text-muted"><span>' + esc(when(bars[0].utc)) + '</span><span>' + (per > 1 ? 'each bar = ' + (per * 5) + ' min' : 'each bar = 5 min') + '</span><span>' + esc(when(bars[bars.length - 1].utc)) + '</span></div>';
  }
  function anHours(hours) {
    if (!hours || !hours.length) return '';
    var by = {}; hours.forEach(function (h) { by[h.hour] = h.bytesOut; });
    var max = Math.max.apply(null, hours.map(function (h) { return h.bytesOut; })) || 1, cells = '';
    for (var h = 0; h < 24; h++) {
      var v = by[h] || 0, o = v ? 0.15 + 0.85 * v / max : 0;
      cells += '<span class="c' + (v ? ' on' : '') + '" style="--o:' + o.toFixed(2) + '" title="' + esc(h + ':00 UTC: ' + fmtBytes(v)) + '">' + h + '</span>';
    }
    return '<h6 class="mt-3">Hour of day the data left (UTC)</h6><div class="trf-an-hours">' + cells + '</div>';
  }
  function renderAnalysis(a, t) {
    var lv = { suspicious: ['danger', 'Possible data theft'], review: ['warning', 'Needs review'], clear: ['success', 'Looks expected'] }[a.level] || ['secondary', a.level];
    var h = '<div class="trf-an-verdict trf-an-' + esc(a.level) + '"><span class="badge text-bg-' + lv[0] + '">' + esc(lv[1]) + '</span> <strong>' + esc(a.verdict) + '</strong>' +
      (a.reasons.length ? '<ul class="mb-0 mt-2 small">' + a.reasons.map(function (r) { return '<li>' + esc(r) + '</li>'; }).join('') + '</ul>' : '') + '</div>';
    var kpi = function (label, value, sub) { return '<div class="trf-an-kpi"><div class="l">' + esc(label) + '</div><div class="v">' + esc(value) + '</div>' + (sub ? '<div class="s">' + esc(sub) + '</div>' : '') + '</div>'; };
    h += '<h5 class="mt-3">What moved</h5><div class="trf-an-kpis">' +
      kpi('Sent to ' + a.addr, fmtBytes(a.bytesOut), 'upper bound: packets × packet size') +
      kpi('Received from it', fmtBytes(a.bytesIn), fmtNum(a.requests) + ' requests') +
      kpi('Rows read (logical reads)', fmtNum(a.logicalReads), 'CPU ' + fmtMs(a.cpuMs)) +
      kpi('Busiest 5 minutes', a.peakUtc ? fmtBytes(a.peakBytesOut) : '–', a.peakUtc ? when(a.peakUtc) : '') +
      kpi('Share of all data the server sent', a.shareOfServerPct === null || a.shareOfServerPct === undefined ? '–' : a.shareOfServerPct + '%', '') +
      kpi('Active', a.activeFromUtc ? a.days + ' day' + (a.days === 1 ? '' : 's') : '–', a.activeFromUtc ? when(a.activeFromUtc) + ' – ' + when(a.activeToUtc) : '') + '</div>';
    h += '<div class="small text-muted mb-1">First seen on this server: ' + esc(a.firstEverUtc ? when(a.firstEverUtc) : 'unknown') +
      (a.otherServers.length ? ' · also connected to ' + esc(a.otherServers.map(serverName).join(', ')) : '') + '</div>';
    h += anTimeline(a.timeline) + anHours(a.hours);
    h += '<div class="trf-an-shares">' + anShares('Databases', a.byDatabase) + anShares('Logins', a.byLogin) + anShares('Programs', a.byProgram) + anShares('Host names', a.byHost) + '</div>';

    h += '<h5 class="mt-3">Which data most likely left</h5><p class="small text-muted mb-2">Statements the server ran in ' + esc(a.analysedDatabase || 'the database') + ' during the period, most rows returned first. ' +
      '<span class="badge text-bg-danger">exact</span> = a session from ' + esc(a.addr) + ' is running it now or ran it last; <span class="badge text-bg-secondary">likely</span> = same database and time (SQL Server does not record which client ran a statement).</p>';
    if (!a.statements.length) h += '<div class="small text-muted">No statements found for this period (Query Store off and the plan cache already emptied, or nothing ran).</div>';
    else h += '<div class="table-responsive"><table class="table table-sm align-top trf-an-table" data-no-sort><thead><tr><th>Match</th><th>Source</th><th class="text-end">Rows returned</th><th class="text-end">Runs</th><th class="text-end">Reads</th><th>Tables</th><th>Last run</th><th>Statement</th></tr></thead><tbody>' +
      a.statements.map(function (s) {
        return '<tr><td><span class="badge text-bg-' + (s.match === 'exact' ? 'danger' : 'secondary') + '">' + esc(s.match) + '</span></td><td class="small">' + esc(s.source) + (s.procedure ? '<div class="text-muted">' + esc(s.procedure) + '</div>' : '') + '</td>' +
          '<td class="text-end">' + (s.rows === null || s.rows === undefined ? '–' : fmtNum(s.rows)) + '</td><td class="text-end">' + (s.executions === null || s.executions === undefined ? '–' : fmtNum(s.executions)) + '</td><td class="text-end">' + (s.reads === null || s.reads === undefined ? '–' : fmtNum(s.reads)) + '</td>' +
          '<td class="small">' + (s.tables.length ? s.tables.map(function (x) { return '<span class="trf-an-chip">' + esc(x) + '</span>'; }).join(' ') : '–') + '</td><td class="small text-nowrap">' + esc(anTime(s.lastUtc)) + '</td>' +
          '<td class="trf-an-sql"><details><summary>' + esc(s.text.slice(0, 90)) + (s.text.length > 90 ? '…' : '') + '</summary><pre>' + esc(s.text) + '</pre></details></td></tr>';
      }).join('') + '</tbody></table></div>';
    if (a.tables.length) h += '<h6 class="mt-2">Tables those statements read</h6><div class="table-responsive"><table class="table table-sm trf-an-table" data-no-sort><thead><tr><th>Table</th><th class="text-end">Rows</th><th>Sensitive columns (names only)</th></tr></thead><tbody>' +
      a.tables.map(function (x) {
        return '<tr><td><code>' + esc(x.name) + '</code></td><td class="text-end">' + (x.rows === null || x.rows === undefined ? '–' : fmtNum(x.rows)) + '</td><td>' +
          (x.sensitive.length ? x.sensitive.map(function (c) { return '<span class="trf-an-chip warn">' + esc(c) + '</span>'; }).join(' ') : '<span class="text-muted small">none by name</span>') + '</td></tr>';
      }).join('') + '</tbody></table></div>';

    h += '<h5 class="mt-3">Connected now from ' + esc(a.addr) + '</h5>';
    h += !a.sessions.length ? '<div class="small text-muted">No open connection from this address right now.</div>' :
      '<div class="table-responsive"><table class="table table-sm trf-an-table" data-no-sort><thead><tr><th>Session</th><th>Login</th><th>Program · host</th><th>Database</th><th>Connected</th><th class="text-end">Rows of last request</th><th>Last statement</th></tr></thead><tbody>' +
      a.sessions.map(function (x) {
        return '<tr><td>' + esc(x.sessionId) + '</td><td>' + esc(x.login) + '</td><td class="small">' + esc(x.program) + '<div class="text-muted">' + esc(x.host) + '</div></td><td>' + esc(x.database) + '</td><td class="small text-nowrap">' + esc(when(x.connectUtc)) + '</td><td class="text-end">' + fmtNum(x.rowCount) + '</td>' +
          '<td class="trf-an-sql">' + (x.statement ? '<details><summary>' + esc(x.statement.slice(0, 80)) + '…</summary><pre>' + esc(x.statement) + '</pre></details>' : '–') + '</td></tr>';
      }).join('') + '</tbody></table></div>';

    if (a.loginChecked) h += '<h5 class="mt-3">What the login ' + esc(a.loginChecked) + ' may read</h5><div>' + (a.loginReach.length ? a.loginReach.map(function (r) {
      var wide = ['sysadmin', 'db_owner', 'securityadmin', 'CONTROL SERVER', 'db_datareader'].indexOf(r) >= 0;
      return '<span class="trf-an-chip' + (wide ? ' warn' : '') + '">' + esc(r) + '</span>';
    }).join(' ') : '<span class="small text-muted">No server or database roles: only what was granted directly.</span>') + '</div>';

    h += '<h5 class="mt-3">What to do next</h5><ol class="small">' + a.steps.map(function (s) { return '<li>' + esc(s) + '</li>'; }).join('') + '</ol>';
    if (a.captureScript) h += '<details class="small"><summary>Capture script: record every statement of this login from now on</summary><pre class="trf-an-pre">' + esc(a.captureScript) + '</pre></details>';
    if (a.notChecked.length) h += '<div class="alert alert-warning small mt-3 mb-0"><strong>Not checked</strong> (this is not a clean result):<ul class="mb-0">' + a.notChecked.map(function (n) { return '<li>' + esc(n) + '</li>'; }).join('') + '</ul></div>';
    h += '<p class="small text-muted mt-3 mb-0">The database only sees the machine that connects (' + esc(a.addr) + '), never the person behind an application. Period analysed: ' + esc(when(a.fromUtc)) + ' – ' + esc(when(a.toUtc)) + '.</p>';
    return h;
  }
  function blockAddress(t, btn) {
    if (!t || !t.addr) return;
    if (!confirm('Mark ' + t.addr + ' as blocked?\n\nAny further traffic or sign-in from it becomes a critical finding here. This does not change a firewall: block it there too.')) return;
    btn.disabled = true;
    var v6 = t.addr.indexOf(':') >= 0;
    api('POST', '/api/monitor/traffic/networks', { id: null, cidr: t.addr + (v6 ? '/128' : '/32'), label: 'Blocked: ' + t.addr, kind: 'blocked', iso: t.iso || null, city: null, lat: null, lon: null })
      .then(function () { return loadConfig().then(load); })
      .catch(function (er) { btn.disabled = false; alert(er.message); });
  }

  // ------------------------------------------------------------------ auto-configure
  var autoModal = $('trf-auto'), autoBody = $('trf-auto-body'), autoApply = $('trf-auto-apply'), autoPlan = null;
  function openAuto() {
    autoPlan = null; autoApply.disabled = true;
    autoBody.innerHTML = '<div class="text-muted">Working out what can be placed automatically…</div>';
    window.bootstrap.Modal.getOrCreateInstance(autoModal).show();
    api('POST', '/api/monitor/traffic/autoconfigure', { tz: timeZone(), apply: false, ids: null }).then(function (r) {
      autoPlan = r;
      var h = '';
      if (r.home) h += '<p class="small mb-2">Your browser says you are in <strong>' + esc(r.home.city) + ', ' + esc(r.home.country) + '</strong> (time zone ' + esc(r.home.tz) + '). Servers in the cloud keep the country of their address; servers and address ranges on your own network are placed here. Nothing is looked up online.</p>';
      if (r.message) h += '<div class="alert alert-light border small">' + esc(r.message) + '</div>';
      h += r.items.map(function (i) {
        return '<label class="trf-auto-item"><input type="checkbox" class="form-check-input mt-1" data-auto-id="' + esc(i.id) + '"' + (i.checked ? ' checked' : '') + '><span><strong>' + esc(i.title) + '</strong><span class="d-block small text-muted">' + esc(i.detail) + '</span></span></label>';
      }).join('');
      h += '<p class="small text-muted mt-3 mb-0">Everything stays editable under Places &amp; networks, and each change is written to the audit log.</p>';
      autoBody.innerHTML = h;
      autoApply.disabled = !r.items.length;
    }).catch(function (e) { autoBody.innerHTML = '<div class="alert alert-danger small">' + esc(e.message) + '</div>'; });
  }
  autoApply.addEventListener('click', function () {
    var ids = Array.prototype.map.call(autoBody.querySelectorAll('[data-auto-id]:checked'), function (x) { return x.getAttribute('data-auto-id'); });
    autoApply.disabled = true;
    api('POST', '/api/monitor/traffic/autoconfigure', { tz: timeZone(), apply: true, ids: ids }).then(function () {
      window.bootstrap.Modal.getOrCreateInstance(autoModal).hide();
      S.autoFit = true; S.autoHint = true; S.ipHint = true;
      return loadConfig().then(load);
    }).catch(function (e) { autoApply.disabled = false; autoBody.insertAdjacentHTML('afterbegin', '<div class="alert alert-danger small">' + esc(e.message) + '</div>'); });
  });
  $('trf-auto-btn').addEventListener('click', openAuto);

  // ------------------------------------------------------------------ side list of sources
  function renderSources() {
    var d = S.data, total = val(d.totals);
    var list = d.sources.filter(function (s) { return val(s.totals) > 0; }).sort(function (a, b) { return val(b.totals) - val(a.totals); });
    if (!list.length) { $('trf-sources').innerHTML = '<div class="trf-empty">No sources in this period.</div>'; return; }
    var max = val(list[0].totals);
    $('trf-sources').innerHTML = '<div class="trf-bars">' + list.slice(0, 30).map(function (s) {
      var name = sourceLabel(s), tag = s.kind === 'geo' ? s.iso : s.kind === 'network' ? (s.iso || 'NET') : s.kind === 'local' ? 'SRV' : s.kind === 'private' ? 'LAN' : '?';
      var ti = addTip('<div class="h">' + esc(name) + '</div><div class="text-muted mb-1">' + esc(s.clients + ' client' + (s.clients === 1 ? '' : 's') + ' · ' + pct(val(s.totals), total) + '%') + '</div>' + tipRows(s.totals));
      return '<div class="row-hit" data-tip="' + ti + '"><div class="n"><span class="trf-iso">' + esc(tag) + '</span>' + esc(name) + '</div><div class="b"><i style="width:' + Math.max(1, val(s.totals) * 100 / max).toFixed(1) + '%"></i></div><div class="v">' + esc(metric().fmt(val(s.totals))) + '</div></div>';
    }).join('') + '</div>' + (list.length > 30 ? '<div class="small text-muted mt-2">' + (list.length - 30) + ' more in the table below.</div>' : '');
  }

  // ------------------------------------------------------------------ timeline (stacked area by country)
  function renderTimeline() {
    var d = S.data, el = $('trf-timeline');
    var step = d.stepMinutes * 60000, from = new Date(d.fromUtc).getTime(), to = new Date(d.toUtc).getTime();
    var times = []; for (var t = from; t <= to; t += step) times.push(t);
    var totals = {}; d.timeline.forEach(function (p) { totals[p.k] = (totals[p.k] || 0) + (Number(p[S.metric]) || 0); });
    var keys = Object.keys(totals).filter(function (k) { return totals[k] > 0; }).sort(function (a, b) { return totals[b] - totals[a]; });
    var top = keys.slice(0, 5), hasOther = keys.length > 5;
    var series = top.concat(hasOther ? ['__other'] : []);
    var idx = {}; times.forEach(function (x, i) { idx[x] = i; });
    var m = series.map(function () { return times.map(function () { return 0; }); });
    d.timeline.forEach(function (p) {
      var i = idx[new Date(p.t).getTime()]; if (i === undefined) return;
      var s = top.indexOf(p.k); if (s < 0) s = hasOther ? series.length - 1 : -1; if (s < 0) return;
      m[s][i] += Number(p[S.metric]) || 0;
    });
    var color = function (i) { return series[i] === '__other' ? 'var(--trf-other)' : SERIES[i]; };
    var name = function (i) { return series[i] === '__other' ? 'Other' : groupName(series[i]); };
    var fmtT = function (x) { var dt = new Date(x); return d.stepMinutes >= 1440 ? dt.toLocaleDateString() : d.stepMinutes >= 360 ? dt.toLocaleDateString() + ' ' + dt.getHours() + ':00' : dt.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }); };
    var legend = '<div class="trf-series-legend">' + series.map(function (s, i) { return '<span><span class="sw" style="background:' + color(i) + '"></span>' + esc(name(i)) + '</span>'; }).join('') + '</div>';
    if (!series.length) { el.innerHTML = '<div class="trf-empty">Nothing to draw yet.</div>'; return; }
    if (S.tlTable) {
      el.innerHTML = '<div class="table-responsive" style="max-height:320px"><table class="table table-sm mb-0"><thead><tr><th>Time</th>' + series.map(function (s, i) { return '<th class="text-end">' + esc(name(i)) + '</th>'; }).join('') + '</tr></thead><tbody>' +
        times.map(function (x, ti) { return '<tr><td>' + esc(fmtT(x)) + '</td>' + series.map(function (s, si) { return '<td class="text-end" data-sort="' + m[si][ti] + '">' + esc(metric().fmt(m[si][ti])) + '</td>'; }).join('') + '</tr>'; }).join('') + '</tbody></table></div>';
      return;
    }
    var W = 760, H = 240, L = 54, R = 10, T = 8, B = 24, iw = W - L - R, ih = H - T - B;
    var stack = times.map(function (x, i) { return m.reduce(function (a, s) { return a + s[i]; }, 0); });
    var ymax = niceMax(Math.max.apply(null, stack.concat([1])));
    var X = function (i) { return L + (times.length < 2 ? iw / 2 : i * iw / (times.length - 1)); };
    var Y = function (v) { return T + ih - v / ymax * ih; };
    var svg = '<svg viewBox="0 0 ' + W + ' ' + H + '" role="img" aria-label="' + esc(metric().label) + ' over time by country">';
    for (var g = 0; g <= 4; g++) { var gv = ymax * g / 4, gy = Y(gv); svg += '<g class="trf-axis"><line x1="' + L + '" x2="' + (W - R) + '" y1="' + gy.toFixed(1) + '" y2="' + gy.toFixed(1) + '"/><text x="' + (L - 6) + '" y="' + (gy + 3).toFixed(1) + '" text-anchor="end">' + esc(metric().fmt(gv)) + '</text></g>'; }
    var every = Math.max(1, Math.ceil(times.length / 6));
    times.forEach(function (x, i) { if (i % every === 0) svg += '<g class="trf-axis"><text x="' + X(i).toFixed(1) + '" y="' + (H - 6) + '" text-anchor="middle">' + esc(fmtT(x)) + '</text></g>'; });
    var base = times.map(function () { return 0; });
    series.forEach(function (s, si) {
      var topPts = times.map(function (x, i) { return [X(i), Y(base[i] + m[si][i])]; });
      var botPts = times.map(function (x, i) { return [X(i), Y(base[i])]; }).reverse();
      svg += '<path d="M' + topPts.concat(botPts).map(function (p) { return p[0].toFixed(1) + ' ' + p[1].toFixed(1); }).join('L') + 'Z" fill="' + color(si) + '" stroke="var(--trf-surface)" stroke-width="1"/>';
      times.forEach(function (x, i) { base[i] += m[si][i]; });
    });
    svg += '<line id="trf-tl-x" x1="0" x2="0" y1="' + T + '" y2="' + (T + ih) + '" stroke="var(--trf-text)" stroke-width="1" opacity="0"/>';
    svg += '<rect data-tl="1" x="' + L + '" y="' + T + '" width="' + iw + '" height="' + ih + '" fill="transparent"/></svg>';
    el.innerHTML = legend + '<div class="trf-chart">' + svg + '</div>';
    var hit = el.querySelector('[data-tl]'), line = el.querySelector('#trf-tl-x'), svgEl = el.querySelector('svg');
    hit.addEventListener('mousemove', function (e) {
      var r = svgEl.getBoundingClientRect(), x = (e.clientX - r.left) / r.width * W;
      var i = times.length < 2 ? 0 : Math.max(0, Math.min(times.length - 1, Math.round((x - L) / iw * (times.length - 1))));
      line.setAttribute('x1', X(i)); line.setAttribute('x2', X(i)); line.setAttribute('opacity', '.4');
      showTip(e, '<div class="h">' + esc(fmtT(times[i])) + '</div><table>' + series.map(function (s, si) { return '<tr><td><span class="k" style="background:' + color(si) + '"></span>' + esc(name(si)) + '</td><td>' + esc(metric().fmt(m[si][i])) + '</td></tr>'; }).reverse().join('') +
        '<tr class="fw-bold"><td>Total</td><td>' + esc(metric().fmt(stack[i])) + '</td></tr></table>');
    });
    hit.addEventListener('mouseleave', function () { line.setAttribute('opacity', '0'); hideTip(); });
  }
  function niceMax(v) { if (v <= 0) return 1; var p = Math.pow(10, Math.floor(Math.log10(v))), f = v / p; return (f <= 1 ? 1 : f <= 2 ? 2 : f <= 2.5 ? 2.5 : f <= 5 ? 5 : 10) * p; }

  // ------------------------------------------------------------------ ranked bars
  function bars(el, items, opts) {
    opts = opts || {};
    items = items.filter(function (x) { return x.value > 0; }).sort(function (a, b) { return b.value - a.value; });
    if (!items.length) { el.innerHTML = '<div class="trf-empty">No traffic in this period.</div>'; return; }
    var n = opts.top || 10, shown = items.slice(0, n), rest = items.slice(n);
    if (rest.length) shown.push({ label: 'Other (' + rest.length + ')', value: rest.reduce(function (a, x) { return a + x.value; }, 0), other: true, totals: rest.reduce(function (a, x) { if (x.totals) addT(a, x.totals); return a; }, zero()) });
    var max = Math.max.apply(null, shown.map(function (x) { return x.value; })), total = items.reduce(function (a, x) { return a + x.value; }, 0);
    el.innerHTML = '<div class="trf-bars">' + shown.map(function (x) {
      var ti = addTip('<div class="h">' + esc(x.label) + '</div>' + (x.sub ? '<div class="text-muted mb-1">' + esc(x.sub) + '</div>' : '') + '<div class="mb-1">' + pct(x.value, total) + '% of ' + esc(metric().label.toLowerCase()) + '</div>' + (x.totals ? tipRows(x.totals) : ''));
      return '<div class="row-hit" data-tip="' + ti + '"><div class="n">' + (x.tag ? '<span class="trf-iso">' + esc(x.tag) + '</span>' : '') + esc(x.label) + '</div><div class="b' + (x.other ? ' other' : '') + '"><i style="width:' + Math.max(1, x.value * 100 / max).toFixed(1) + '%"></i></div><div class="v">' + esc(metric().fmt(x.value)) + '</div></div>';
    }).join('') + '</div>';
  }

  function renderRegions() {
    var d = S.data; if (!d) return;
    var g = {};
    d.countries.forEach(function (c) {
      var c2 = country(c.key), key = c.key === 'internal' ? 'Internal networks' : c.key === 'unknown' ? 'Unknown location' : c2 ? (S.region === 's' ? c2.s : c2.c) : c.key;
      var x = g[key] || (g[key] = { label: key, value: 0, totals: zero(), n: 0 }); addT(x.totals, c.totals); x.value += val(c.totals); x.n++;
    });
    bars($('trf-regions'), Object.keys(g).map(function (k) { var x = g[k]; x.sub = x.n + ' countr' + (x.n === 1 ? 'y' : 'ies'); if (k === 'Internal networks' || k === 'Unknown location') x.sub = ''; return x; }), { top: 12 });
  }

  function renderBars() {
    var d = S.data;
    bars($('trf-countries'), d.countries.map(function (c) { return { label: groupName(c.key), tag: c.key.length === 2 ? c.key : c.key === 'internal' ? 'LAN' : '?', value: val(c.totals), totals: c.totals, sub: (country(c.key) || {}).s }; }), { top: 12 });
    bars($('trf-servers'), d.servers.map(function (s) { var sv = serverById(+s.key); return { label: serverName(+s.key), value: val(s.totals), totals: s.totals, sub: sv ? (sv.place.label + (sv.platform ? ' · ' + sv.platform : '')) : '' }; }), { top: 12 });
    bars($('trf-apps'), d.apps.map(function (a) { return { label: a.key, value: val(a.totals), totals: a.totals }; }), { top: 12 });
    bars($('trf-dbs'), d.databases.map(function (x) { return { label: (x.database || '(none)') + ' · ' + serverName(x.targetId), value: val(x.totals), totals: x.totals }; }), { top: 12 });
    bars($('trf-logins'), d.logins.map(function (x) { return { label: x.key, value: val(x.totals), totals: x.totals }; }), { top: 12 });
  }

  // ------------------------------------------------------------------ Sankey: source -> server -> database
  function renderSankey() {
    var d = S.data, el = $('trf-sankey');
    var flows = d.flows.filter(function (f) { return val(f.totals) > 0; });
    if (!flows.length) { el.innerHTML = '<div class="trf-empty">No traffic in this period.</div>'; return; }
    function topKeys(fn, n) {
      var t = {}; flows.forEach(function (f) { var k = fn(f); t[k] = (t[k] || 0) + val(f.totals); });
      var ks = Object.keys(t).sort(function (a, b) { return t[b] - t[a]; }); return { keep: ks.slice(0, n), more: ks.length > n };
    }
    var srcTop = topKeys(function (f) { return f.source; }, 8), srvTop = topKeys(function (f) { return String(f.targetId); }, 8), dbTop = topKeys(function (f) { return f.targetId + '|' + f.database; }, 10);
    function sKey(f) { return srcTop.keep.indexOf(f.source) >= 0 ? f.source : '__other'; }
    function vKey(f) { return srvTop.keep.indexOf(String(f.targetId)) >= 0 ? String(f.targetId) : '__other'; }
    function dKey(f) { var k = f.targetId + '|' + f.database; return dbTop.keep.indexOf(k) >= 0 ? k : '__other'; }
    var cols = [{}, {}, {}], links = {};
    function node(c, k, label, v, t) { var n = cols[c][k] || (cols[c][k] = { key: k, label: label, v: 0, t: zero(), out: 0, inn: 0 }); n.v += v; addT(n.t, t); return n; }
    function link(a, b, v, t) { var k = a.c + ':' + a.n.key + '>' + b.c + ':' + b.n.key; var l = links[k] || (links[k] = { a: a, b: b, v: 0, t: zero() }); l.v += v; addT(l.t, t); }
    flows.forEach(function (f) {
      var v = val(f.totals);
      var sk = sKey(f), vk = vKey(f), dk = dKey(f);
      var s = node(0, sk, sk === '__other' ? 'Other sources' : sourceLabel(sourceById(f.source)), v, f.totals);
      var m = node(1, vk, vk === '__other' ? 'Other servers' : serverName(f.targetId), v, f.totals);
      var e = node(2, dk, dk === '__other' ? 'Other databases' : (f.database || '(none)') + (srvTop.keep.length > 1 ? ' · ' + serverName(f.targetId) : ''), v, f.totals);
      link({ c: 0, n: s }, { c: 1, n: m }, v, f.totals); link({ c: 1, n: m }, { c: 2, n: e }, v, f.totals);
    });
    var lists = cols.map(function (c) { return Object.keys(c).map(function (k) { return c[k]; }).sort(function (a, b) { return (a.key === '__other') - (b.key === '__other') || b.v - a.v; }); });
    var W = 1000, nw = 12, gap = 8, top = 22;
    var maxN = Math.max.apply(null, lists.map(function (l) { return l.length; }));
    var H = Math.max(220, maxN * 30 + top + 10);
    var total = lists[0].reduce(function (a, n) { return a + n.v; }, 0);
    var k = (H - top - 10 - gap * (maxN - 1)) / total;
    var xs = [210, 500 - nw / 2, W - 230];
    lists.forEach(function (l, ci) {
      var used = l.reduce(function (a, n) { return a + Math.max(2, n.v * k); }, 0) + gap * (l.length - 1);
      var y = top + (H - top - 10 - used) / 2;
      l.forEach(function (n) { n.x = xs[ci]; n.y = y; n.h = Math.max(2, n.v * k); y += n.h + gap; });
    });
    var svg = '<svg viewBox="0 0 ' + W + ' ' + H + '" class="trf-sankey" role="img" aria-label="Traffic from sources to servers to databases">';
    ['Source', 'Server', 'Database'].forEach(function (t, i) { svg += '<text class="col-title" x="' + (xs[i] + nw / 2) + '" y="12" text-anchor="middle">' + t + '</text>'; });
    Object.keys(links).map(function (x) { return links[x]; }).sort(function (a, b) { return b.v - a.v; }).forEach(function (l) {
      var a = l.a.n, b = l.b.n, h = Math.max(1, l.v * k);
      var y0 = a.y + a.out + h / 2, y1 = b.y + b.inn + h / 2; a.out += h; b.inn += h;
      var x0 = a.x + nw, x1 = b.x, mx = (x0 + x1) / 2;
      var ti = addTip('<div class="h">' + esc(a.label) + ' → ' + esc(b.label) + '</div>' + tipRows(l.t));
      svg += '<path class="trf-sankey-link" d="M' + x0 + ' ' + y0.toFixed(1) + 'C' + mx + ' ' + y0.toFixed(1) + ' ' + mx + ' ' + y1.toFixed(1) + ' ' + x1 + ' ' + y1.toFixed(1) + '" stroke-width="' + h.toFixed(1) + '" data-tip="' + ti + '"/>';
    });
    var fills = ['var(--trf-flow)', 'var(--trf-server)', 'var(--trf-bar)'];
    lists.forEach(function (l, ci) {
      l.forEach(function (n) {
        var ti = addTip('<div class="h">' + esc(n.label) + '</div><div class="mb-1">' + pct(n.v, total) + '% of ' + esc(metric().label.toLowerCase()) + '</div>' + tipRows(n.t));
        svg += '<rect class="trf-sankey-node" x="' + n.x + '" y="' + n.y.toFixed(1) + '" width="' + nw + '" height="' + n.h.toFixed(1) + '" rx="2" fill="' + (n.key === '__other' ? 'var(--trf-other)' : fills[ci]) + '" data-tip="' + ti + '"/>';
        var right = ci < 2 ? ci === 1 : false, tx = ci === 0 ? n.x - 6 : ci === 2 ? n.x + nw + 6 : n.x + nw + 6;
        var anchor = ci === 0 ? 'end' : 'start';
        var label = n.label.length > 30 ? n.label.slice(0, 29) + '…' : n.label;
        svg += '<text x="' + tx + '" y="' + (n.y + n.h / 2 + 4).toFixed(1) + '" text-anchor="' + anchor + '"' + (right ? ' class="trf-label"' : '') + '>' + esc(label) + ' <tspan fill="var(--trf-muted)">' + esc(metric().fmt(n.v)) + '</tspan></text>';
      });
    });
    svg += '</svg>';
    el.innerHTML = '<div class="trf-chart">' + svg + '</div>';
  }

  // ------------------------------------------------------------------ tables
  function renderClients() {
    var d = S.data, list = d.topClients || [];
    $('trf-clients-sub').textContent = list.length ? ('busiest ' + list.length + (d.clientsTruncated ? ' (' + d.clientsTruncated + ' smaller ones in the CSV only up to the same limit)' : '') + ' · click a header to sort') : '';
    if (!list.length) { $('trf-clients').innerHTML = '<div class="trf-empty">No clients in this period.</div>'; return; }
    var h = '<table class="table table-sm table-hover mb-0 align-middle text-nowrap"><thead><tr><th>Source</th><th>Client address</th><th>Host</th><th>Application</th><th>Login</th><th>Server</th><th>Database</th>' +
      '<th class="text-end">Requests</th><th class="text-end">Responses</th><th class="text-end">Data out ≈</th><th class="text-end">CPU</th><th class="text-end">Reads</th><th class="text-end">Connects</th><th class="text-end">Peak sessions</th></tr></thead><tbody>';
    var sus = suspects();
    list.slice(0, 200).forEach(function (c) {
      var src = sourceById(c.source), tag = c.kind === 'geo' ? c.iso : c.kind === 'network' ? (c.iso || 'NET') : c.kind === 'local' ? 'SRV' : c.kind === 'private' ? 'LAN' : '?';
      var bad = sus[String(c.addr).toLowerCase()];
      var t = c.totals;
      h += '<tr><td><span class="trf-iso">' + esc(tag) + '</span>' + esc(sourceLabel(src)) + '</td><td><code>' + esc(c.addr) + '</code>' + (bad && bad.rank >= 2 ? ' <button type="button" class="btn btn-link p-0 align-baseline" data-open-threat="' + esc(bad.id) + '" title="' + esc(bad.title) + '">' + sevBadge(bad.severity) + '</button>' : '') + '</td><td>' + esc(c.host) + '</td><td class="text-truncate" style="max-width:220px" title="' + esc(c.program) + '">' + esc(c.program) + '</td><td>' + esc(c.login) + '</td>' +
        '<td>' + esc(serverName(c.targetId)) + '</td><td>' + esc(c.database) + '</td>' +
        '<td class="text-end" data-sort="' + t.req + '">' + fmtNum(t.req) + '</td><td class="text-end" data-sort="' + t.resp + '">' + fmtNum(t.resp) + '</td><td class="text-end" data-sort="' + t.bytesOut + '">' + esc(fmtBytes(t.bytesOut)) + '</td>' +
        '<td class="text-end" data-sort="' + t.cpuMs + '">' + esc(fmtMs(t.cpuMs)) + '</td><td class="text-end" data-sort="' + t.reads + '">' + fmtNum(t.reads) + '</td><td class="text-end" data-sort="' + t.connects + '">' + fmtNum(t.connects) + '</td><td class="text-end" data-sort="' + t.sessions + '">' + fmtNum(t.sessions) + '</td></tr>';
    });
    h += '</tbody></table>';
    if (list.length > 200) h += '<div class="small text-muted p-2">Showing 200 of ' + list.length + '. Download the CSV for all of them.</div>';
    $('trf-clients').innerHTML = h;
  }

  function renderStatus() {
    var c = S.cfg; if (!c) return;
    if (!c.servers.length) { $('trf-status').innerHTML = '<div class="trf-empty">No monitored servers. Switch monitoring on for a server under Databases.</div>'; return; }
    var st = {}; (c.status || []).forEach(function (s) { st[s.targetId] = s; });
    $('trf-status').innerHTML = '<table class="table table-sm mb-0 align-middle"><thead><tr><th>Server</th><th>Platform</th><th>State</th><th>Last read</th><th class="text-end">Connections now</th><th>Place on the map</th><th>Failed sign-ins</th><th>Note</th></tr></thead><tbody>' +
      c.servers.map(function (s) {
        var x = st[s.id], state = !x ? '<span class="badge text-bg-secondary">⏳ waiting</span>' : x.error ? '<span class="badge text-bg-danger">✖ cannot read</span>' : '<span class="badge text-bg-success">✔ collecting</span>';
        var place = s.place.source === 'none' ? '<span class="text-muted">not placed</span>' : esc(s.place.label) + ({ ip: ' <span class="text-muted small">(by address)</span>', 'default': ' <span class="text-muted small">(default)</span>', auto: ' <span class="text-muted small">(automatic)</span>', network: ' <span class="text-muted small">(named network)</span>' }[s.place.source] || '');
        return '<tr><td>' + esc(s.name) + '<div class="small text-muted">' + esc(s.server) + '</div></td><td>' + esc((x && x.platform) || s.platform || '') + '</td><td>' + state + '</td><td title="' + esc(x ? when(x.lastOkUtc) : '') + '">' + esc(x ? ago(x.lastOkUtc) : '–') + '</td>' +
          '<td class="text-end">' + (x && !x.error ? x.connections + (x.databasesRead > 1 ? ' <span class="small text-muted">(' + x.databasesRead + ' dbs)</span>' : '') : '–') + '</td><td>' + place + '</td><td class="small">' + esc(x && x.logins ? x.logins.replace(/^Failed sign-ins: /, '') : '–') + '</td><td class="small">' + esc(x && x.error ? x.error : '') + '</td></tr>';
      }).join('') + '</tbody></table>';
  }

  function renderAttribution() {
    var c = S.cfg, g = c && c.geo;
    $('trf-attrib').innerHTML = 'Map: NASA Blue Marble and Black Marble (EOSDIS GIBS, public domain), © OpenStreetMap contributors, borders Natural Earth (public domain). ' +
      (g ? 'IP to ' + (g.cities ? 'city' : 'country') + ': ' + esc(g.source) + ' · ' + esc(g.fileName) + ', ' + fmtNum(g.ranges) + ' ranges' + (g.cities ? ', ' + fmtNum(g.places) + ' places' : '') + ', loaded ' + esc(when(g.updatedUtc)) + '.' : 'No IP table loaded.') +
      ' Kept ' + (c ? c.keepDays : 30) + ' days in ' + (c ? c.bucketMinutes : 5) + '-minute buckets.';
  }

  // ------------------------------------------------------------------ settings (places, networks, IP table)
  root.addEventListener('click', function (e) {
    var b = e.target.closest('[data-act]'); if (!b) return;
    var act = b.getAttribute('data-act');
    if (act === 'open-settings') openSettings();
    if (act === 'retry-load') load(true);
    if (act === 'short-range') { S.range = '6h'; S.autoFit = true; save(); buildFilters(); load(); }
    if (act === 'geo-download') geoDownload(b);
    if (act === 'auto') openAuto();
    if (act === 'fix-places') {
      if (!confirm('Move the guessed networks to where the IP table puts them (they stay internal) and remove the guessed default place? This is saved for everyone and audited.')) return;
      api('POST', '/api/monitor/traffic/places/fix', {}).then(function (r) { S.autoFit = true; return loadConfig().then(function () { load(true); }); }).catch(function (e) { alert(e.message); });
    }
    if (act === 'hide-auto') { S.autoHint = true; renderNotices(); }
    if (act === 'hide-ip') { S.ipHint = true; renderNotices(); }
    if (act === 'focus-all') focusDatabase(null, '');
    if (act === 'to-security') $('trf-security-card').scrollIntoView({ behavior: 'smooth', block: 'start' });
    if (act === 'sev') { S.sev = b.getAttribute('data-sev'); renderSecurity(); $('trf-security-card').scrollIntoView({ behavior: 'smooth', block: 'start' }); }
  });
  $('trf-settings-btn').addEventListener('click', openSettings);
  var panel = $('trf-settings'), body = $('trf-settings-body');
  function openSettings() { renderSettings(); window.bootstrap.Offcanvas.getOrCreateInstance(panel).show(); }
  function msg(el, ok, text) { el.innerHTML = '<div class="alert alert-' + (ok ? 'success' : 'danger') + ' small py-1 px-2 mb-2">' + esc(text) + '</div>'; }

  function geoDownload(btn) {
    var city = btn.getAttribute('data-kind') === 'city';
    if (city && !confirm('Download the DB-IP city table (about 85 MB)?\n\nIt places internet addresses in their city on the globe instead of their country. Loading takes one to two minutes and the server keeps about 150 MB of memory for it. It replaces the country table.')) return Promise.resolve();
    btn.disabled = true; var old = btn.textContent; btn.textContent = city ? 'Downloading the city table… (about 85 MB, 1–2 min)' : 'Downloading… (about 5 MB)';
    return api('POST', '/api/monitor/traffic/geoip/download' + (city ? '?kind=city' : ''), {}).then(function (r) {
      btn.textContent = '✔ ' + fmtNum(r.ranges) + ' ranges' + (r.cities ? ', ' + fmtNum(r.places) + ' places' : '') + ' loaded';
      return loadConfig().then(load).then(function () { if (panel.classList.contains('show')) renderSettings(); });
    }).catch(function (e) { btn.disabled = false; btn.textContent = old; alert(e.message); });
  }

  function regionOptions(sel) {
    return '<option value="">Custom place…</option>' + S.cfg.azureRegions.map(function (r) { return '<option value="' + esc(r.name) + '"' + (r.name === sel ? ' selected' : '') + '>Azure ' + esc(r.display) + '</option>'; }).join('');
  }

  function renderSettings() {
    var c = S.cfg; if (!c) return;
    var g = c.geo;
    var h = '<div id="trf-set-msg"></div>';
    h += '<h6>IP table (country or city)</h6><p class="small text-muted mb-2">Used offline to place public addresses on the globe. Nothing is looked up online. The free DB-IP Lite files are updated monthly (licence CC BY 4.0). ' +
      'The <strong>country</strong> table (about 5 MB) puts an address in the middle of its country. The <strong>city</strong> table (about 85 MB download, about 150 MB of server memory) puts it in its city, so zooming in shows the right city: ' +
      'where the provider registers the address block, never a street address.</p>';
    h += '<div class="small mb-2">' + (g ? '✔ <strong>' + esc(g.fileName) + '</strong> · ' + (g.cities ? 'city level · ' + fmtNum(g.places) + ' places · ' : 'country level · ') + fmtNum(g.ranges) + ' ranges · ' + esc(when(g.updatedUtc)) + (g.updatedBy ? ' by ' + esc(g.updatedBy) : '') : '<span class="text-warning">No table loaded.</span>') + '</div>';
    h += '<div class="d-flex flex-wrap gap-2 mb-4"><button type="button" class="btn btn-sm btn-primary" data-set="geo-download">Download country table</button>' +
      '<button type="button" class="btn btn-sm btn-outline-primary" data-set="geo-download" data-kind="city">Download city table</button>' +
      '<label class="btn btn-sm btn-outline-secondary mb-0">Upload CSV or .csv.gz…<input type="file" accept=".csv,.gz,.txt" hidden data-set="geo-upload"></label>' +
      '<span class="small text-muted align-self-center">Formats: first address, last address, country (DB-IP country Lite, IP2Location LITE DB1), or the DB-IP city Lite layout.</span></div>';

    h += '<h6>Where the servers are</h6><p class="small text-muted mb-2">The destination of every arc. Pick the Azure region, or give a latitude and longitude. A server with no place of its own uses a named network that covers its address, else the country of its public address, else the default below, else your time zone. ⚡ Auto-configure fills this in for you.</p>';
    h += '<div class="table-responsive mb-4"><table class="table table-sm"><thead><tr><th>Server</th><th>Now</th><th style="min-width:200px">Region</th><th>Lat</th><th>Lon</th><th>Country</th><th>Name</th><th></th></tr></thead><tbody>';
    var rows = [{ id: -1, name: 'Default for unplaced servers', place: c.defaultSite ? Object.assign({ source: 'set' }, c.defaultSite) : { source: 'none', label: 'none' } }].concat(c.servers);
    rows.forEach(function (s) {
      var p = s.place || {}, set = p.source === 'set';
      h += '<tr data-site="' + s.id + '"><td>' + esc(s.name) + '</td><td class="small">' + esc(p.label || '') + (p.source === 'ip' ? ' (guessed)' : p.source === 'default' ? ' (default)' : '') + '</td>' +
        '<td><select class="form-select form-select-sm" data-f="region">' + regionOptions(set ? p.azureRegion : '') + '</select></td>' +
        '<td><input class="form-control form-control-sm" style="width:80px" data-f="lat" inputmode="decimal" value="' + (set && !p.azureRegion && p.lat !== null && p.lat !== undefined ? p.lat : '') + '"></td>' +
        '<td><input class="form-control form-control-sm" style="width:80px" data-f="lon" inputmode="decimal" value="' + (set && !p.azureRegion && p.lon !== null && p.lon !== undefined ? p.lon : '') + '"></td>' +
        '<td><input class="form-control form-control-sm" style="width:52px" data-f="iso" maxlength="2" value="' + esc(set && !p.azureRegion ? (p.iso || '') : '') + '"></td>' +
        '<td><input class="form-control form-control-sm" style="width:140px" data-f="label" maxlength="100" value="' + esc(set ? p.label || '' : '') + '"></td>' +
        '<td class="text-nowrap"><button type="button" class="btn btn-sm btn-outline-primary" data-set="site-save">Save</button>' + (set ? ' <button type="button" class="btn btn-sm btn-outline-secondary" data-set="site-clear" title="Remove the place">✕</button>' : '') + '</td></tr>';
    });
    h += '</tbody></table></div>';

    h += '<h6>Named networks</h6><p class="small text-muted mb-2">Give your own address ranges a name and a place: application servers, offices, VPN, partners. A named network wins over the IP table, and it is the only way private addresses (10.x, 172.16-31.x, 192.168.x) get a place. Kind <strong>blocked</strong> marks addresses that must never connect: any traffic or sign-in from them is a critical finding.</p>';
    var priv = {}; (S.data ? S.data.topClients : []).forEach(function (x) { if (x.kind === 'private' || x.kind === 'local') { var k = x.addr; if (!priv[k]) priv[k] = { addr: x.addr, host: x.host, v: 0 }; priv[k].v += x.totals.req; } });
    var suggest = Object.keys(priv).map(function (k) { return priv[k]; }).filter(function (x) { return /^\d+\.\d+\.\d+\.\d+$/.test(x.addr) && x.addr.indexOf('127.') !== 0; }).sort(function (a, b) { return b.v - a.v; }).slice(0, 6);
    if (suggest.length) h += '<div class="small mb-2">Busy private addresses without a name: ' + suggest.map(function (x) { var cidr = x.addr.replace(/\.\d+$/, '.0/24'); return '<button type="button" class="btn btn-sm btn-link p-0 me-2" data-set="net-prefill" data-cidr="' + esc(cidr) + '" data-label="' + esc(x.host || '') + '">' + esc(x.addr) + (x.host ? ' (' + esc(x.host) + ')' : '') + '</button>'; }).join('') + '</div>';
    h += '<div class="table-responsive"><table class="table table-sm"><thead><tr><th>Range</th><th>Name</th><th>Kind</th><th>Country</th><th>City</th><th>Lat</th><th>Lon</th><th></th></tr></thead><tbody>';
    c.networks.forEach(function (n) {
      h += '<tr><td><code>' + esc(n.cidr) + '</code></td><td>' + esc(n.label) + '</td><td>' + esc(n.kind) + '</td><td>' + esc(n.iso || '') + '</td><td>' + esc(n.city || '') + '</td><td>' + (n.lat === null || n.lat === undefined ? '' : n.lat) + '</td><td>' + (n.lon === null || n.lon === undefined ? '' : n.lon) + '</td>' +
        '<td class="text-nowrap"><button type="button" class="btn btn-sm btn-outline-secondary" data-set="net-edit" data-id="' + n.id + '">Edit</button> <button type="button" class="btn btn-sm btn-outline-danger" data-set="net-del" data-id="' + n.id + '" title="Remove">✕</button></td></tr>';
    });
    h += '<tr id="trf-net-form"><td><input class="form-control form-control-sm" data-n="cidr" placeholder="10.20.0.0/16" style="width:140px"></td><td><input class="form-control form-control-sm" data-n="label" placeholder="Web tier – East US" maxlength="100"></td>' +
      '<td><select class="form-select form-select-sm" data-n="kind">' + c.networkKinds.map(function (k) { return '<option>' + esc(k) + '</option>'; }).join('') + '</select></td>' +
      '<td><input class="form-control form-control-sm" data-n="iso" maxlength="2" style="width:52px" placeholder="US"></td><td><input class="form-control form-control-sm" data-n="city" style="width:100px"></td>' +
      '<td><input class="form-control form-control-sm" data-n="lat" style="width:70px" inputmode="decimal"></td><td><input class="form-control form-control-sm" data-n="lon" style="width:70px" inputmode="decimal"></td>' +
      '<td class="text-nowrap"><input type="hidden" data-n="id" value=""><button type="button" class="btn btn-sm btn-primary" data-set="net-save">Add</button></td></tr>';
    h += '</tbody></table></div><p class="small text-muted">Tip: for an Azure-hosted application, enter the region\'s city and its latitude/longitude, or pick the country only and it is drawn at the country\'s centre.</p>';
    body.innerHTML = h;
  }
  function num(v) { v = String(v || '').trim().replace(',', '.'); return v === '' ? null : Number(v); }
  function after() { return loadConfig().then(load).then(renderSettings); }

  body.addEventListener('click', function (e) {
    var b = e.target.closest('[data-set]'); if (!b) return;
    var act = b.getAttribute('data-set'), out = $('trf-set-msg');
    if (act === 'geo-download') geoDownload(b);
    if (act === 'site-save' || act === 'site-clear') {
      var tr = b.closest('tr'), id = +tr.getAttribute('data-site');
      var f = function (n) { return tr.querySelector('[data-f="' + n + '"]').value; };
      var p = act === 'site-clear' ? api('POST', '/api/monitor/traffic/sites/clear', { id: id })
        : api('POST', '/api/monitor/traffic/sites', { targetId: id, azureRegion: f('region') || null, lat: num(f('lat')), lon: num(f('lon')), iso: f('iso') || null, label: f('label') || null });
      b.disabled = true;
      p.then(after).catch(function (er) { b.disabled = false; msg(out, false, er.message); });
    }
    if (act === 'net-prefill') {
      var form = $('trf-net-form'); form.querySelector('[data-n="cidr"]').value = b.getAttribute('data-cidr'); form.querySelector('[data-n="label"]').value = b.getAttribute('data-label'); form.querySelector('[data-n="label"]').focus();
    }
    if (act === 'net-edit') {
      var n = S.cfg.networks.find(function (x) { return x.id === +b.getAttribute('data-id'); }); if (!n) return;
      var fm = $('trf-net-form');
      [['cidr', n.cidr], ['label', n.label], ['kind', n.kind], ['iso', n.iso || ''], ['city', n.city || ''], ['lat', n.lat === null || n.lat === undefined ? '' : n.lat], ['lon', n.lon === null || n.lon === undefined ? '' : n.lon], ['id', n.id]]
        .forEach(function (x) { fm.querySelector('[data-n="' + x[0] + '"]').value = x[1]; });
      fm.querySelector('[data-set="net-save"]').textContent = 'Save';
    }
    if (act === 'net-del') {
      if (!confirm('Remove this named network? Its addresses fall back to the IP table.')) return;
      api('POST', '/api/monitor/traffic/networks/delete', { id: +b.getAttribute('data-id') }).then(after).catch(function (er) { msg(out, false, er.message); });
    }
    if (act === 'net-save') {
      var fm2 = $('trf-net-form'), g = function (k) { return fm2.querySelector('[data-n="' + k + '"]').value; };
      b.disabled = true;
      api('POST', '/api/monitor/traffic/networks', { id: g('id') ? +g('id') : null, cidr: g('cidr'), label: g('label'), kind: g('kind'), iso: g('iso') || null, city: g('city') || null, lat: num(g('lat')), lon: num(g('lon')) })
        .then(after).catch(function (er) { b.disabled = false; msg(out, false, er.message); });
    }
  });
  body.addEventListener('change', function (e) {
    var inp = e.target.closest('[data-set="geo-upload"]'); if (!inp || !inp.files || !inp.files[0]) return;
    var file = inp.files[0], out = $('trf-set-msg');
    msg(out, true, 'Uploading ' + file.name + '…');
    api('POST', '/api/monitor/traffic/geoip/upload?name=' + encodeURIComponent(file.name), undefined, file)
      .then(function (r) { msg(out, true, fmtNum(r.ranges) + ' ranges' + (r.cities ? ' (city level, ' + fmtNum(r.places) + ' places)' : '') + ' loaded from ' + r.fileName + '.'); return loadConfig().then(load); })
      .catch(function (er) { msg(out, false, er.message); });
  });

  document.addEventListener('visibilitychange', function () { if (!document.hidden && S.data && Date.now() - (S.loadedAt || 0) > 60000) load(); });

  buildFilters();
  loadConfig().then(load).catch(function (e) { $('trf-notices').innerHTML = '<div class="alert alert-danger small">Could not load the traffic settings: ' + esc(e.message) + '</div>'; });
})();
