/* Webstore health (Website traffic page): GET /api/monitor/web/health = each webstore's load on its database against its usual level;
 * POST /api/monitor/web/health/ai = the VishAI brief (administrators / "Alert and AI settings"). Text only from the server, everything escaped. */
(function () {
  'use strict';
  var card = document.getElementById('wh-card'); if (!card) return;
  var $ = function (id) { return document.getElementById(id); };
  var esc = function (s) { return String(s === null || s === undefined ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); };
  var num = function (v) { v = Number(v) || 0; return v >= 1e6 ? (v / 1e6).toFixed(1) + 'M' : v >= 1e4 ? Math.round(v / 1e3) + 'k' : v.toLocaleString(); };
  var KEY = 'va-wh-state';
  var S = { show: 'attention', find: '', open: {} };
  try { var saved = JSON.parse(localStorage.getItem(KEY) || '{}'); if (saved.show) S.show = saved.show; } catch (e) { }
  var D = null, timer = null, canAi = card.getAttribute('data-can-ai') === '1';
  if (!canAi) $('wh-ai').hidden = true;
  $('wh-show').value = S.show;

  var LVL = { crit: ['Critical', 'wh-crit'], warn: ['Check', 'wh-warn'], info: ['Info', 'wh-info'], ok: ['Normal', 'wh-ok'] };
  function key(r) { return r.targetId + '|' + r.database.toLowerCase(); }

  function load(fresh) {
    $('wh-updated').textContent = 'loading…';
    return fetch('/api/monitor/web/health' + (fresh ? '?fresh=true' : ''), { headers: { Accept: 'application/json' }, vaLabel: 'Reading webstore health' })
      .then(function (r) { return r.json().then(function (j) { if (!r.ok) throw new Error(j.error || ('HTTP ' + r.status)); return j; }); })
      .then(function (j) { D = j.report; $('wh-updated').textContent = 'updated ' + new Date(j.generatedUtc).toLocaleTimeString(); render(); })
      .catch(function (e) { $('wh-updated').textContent = ''; if (!D) $('wh-list').innerHTML = '<div class="alert alert-warning small mb-0">Could not read webstore health: ' + esc(e.message) + '</div>'; });
  }

  function kpis() {
    var k = [
      ['Webstores', num(D.stores), 'production databases (wbst_…_pr)', ''],
      ['Busy now', num(D.active), 'with requests in the last hour', ''],
      ['Need attention', num(D.attention), 'critical or worth a check', D.attention ? 'trf-kpi-review' : 'trf-kpi-clear'],
      ['Down or unreachable', num(D.down), 'site silent, or server/VPN down', D.down ? 'trf-kpi-attack' : 'trf-kpi-clear'],
      ['No data yet', num(D.noData), 'collector has not read the server', '']
    ];
    $('wh-kpis').innerHTML = k.map(function (x) { return '<div class="trf-kpi ' + x[3] + '"><div class="l">' + esc(x[0]) + '</div><div class="v">' + esc(x[1]) + '</div><div class="s">' + esc(x[2]) + '</div></div>'; }).join('');
  }

  /** 24 bars (requests per hour) with the usual level as a line: shape at a glance. */
  function spark(r) {
    var w = 120, h = 28, n = r.series.length || 24, max = 1;
    r.series.concat(r.usualSeries).forEach(function (v) { if (v > max) max = v; });
    var bw = w / n, bars = r.series.map(function (v, i) { var bh = Math.max(v ? 1 : 0, Math.round((h - 2) * v / max)); return '<rect x="' + (i * bw + 0.5).toFixed(1) + '" y="' + (h - bh) + '" width="' + (bw - 1).toFixed(1) + '" height="' + bh + '"/>'; }).join('');
    var line = r.usualSeries.some(function (v) { return v > 0; }) ? '<polyline points="' + r.usualSeries.map(function (v, i) { return (i * bw + bw / 2).toFixed(1) + ',' + (h - (h - 2) * v / max).toFixed(1); }).join(' ') + '"/>' : '';
    return '<svg class="wh-spark" viewBox="0 0 ' + w + ' ' + h + '" width="' + w + '" height="' + h + '" role="img" aria-label="Requests per hour, last 24 hours; the line is the usual level">' + bars + line + '</svg>';
  }

  function vs(now, usual) {
    if (!usual) return '<span class="text-muted">no history</span>';
    var pct = Math.round(100 * (now - usual) / usual), cls = Math.abs(pct) < 30 ? 'text-muted' : pct > 0 ? 'wh-up' : 'wh-down';
    return '<span class="' + cls + '">' + (pct > 0 ? '+' : '') + pct + '%</span> <span class="text-muted">vs ' + num(usual) + '</span>';
  }

  function visible() {
    var q = S.find.trim().toLowerCase();
    var rows = D.rows.filter(function (r) {
      if (q && (r.client + ' ' + r.database + ' ' + r.server + ' ' + r.domains.join(' ')).toLowerCase().indexOf(q) < 0) return false;
      if (S.show === 'attention') return r.level === 'crit' || r.level === 'warn';
      if (S.show === 'quiet') return r.reqHour === 0 || r.findings.some(function (f) { return f.code === 'nodata'; });
      return true;
    });
    if (S.show === 'busy') rows = rows.slice().sort(function (a, b) { return b.req24 - a.req24; });
    return rows;
  }

  function detail(r) {
    var f = r.findings.length ? '<ul class="mb-2 ps-3">' + r.findings.map(function (x) { return '<li><span class="wh-pill ' + LVL[x.level][1] + '">' + esc(LVL[x.level][0]) + '</span> <strong>' + esc(x.title) + '.</strong> ' + esc(x.detail) + '</li>'; }).join('') + '</ul>'
      : '<p class="mb-2">Within its usual range: nothing to do.</p>';
    var hosts = r.hosts.length ? '<table class="table table-sm mb-2 wh-hosts" data-no-sort><thead><tr><th>Client machine (app server)</th><th>Address</th><th>Program</th><th class="text-end">Requests 24 h</th><th></th></tr></thead><tbody>' +
      r.hosts.map(function (h) { return '<tr><td>' + esc(h.host || '–') + '</td><td>' + esc(h.addr) + '</td><td>' + esc(h.program || '–') + '</td><td class="text-end">' + num(h.req) + '</td><td>' + (h.isNew ? '<span class="wh-pill wh-warn">new</span>' : '') + '</td></tr>'; }).join('') + '</tbody></table>'
      : '<p class="text-muted small mb-2">No client machines in the last 24 hours.</p>';
    var nums = '<div class="wh-facts small mb-2">' + [
      ['Requests 24 h', num(r.req24) + (r.usual24 ? ' (usual ' + num(r.usual24) + ')' : '')],
      ['CPU 24 h', num(Math.round(r.cpu24Ms / 1000)) + ' s'],
      ['CPU per 1000 requests', r.cpuPerK === null ? '–' : r.cpuPerK + ' ms' + (r.usualCpuPerK !== null ? ' (usual ' + r.usualCpuPerK + ')' : '')],
      ['Reads / writes 24 h', num(r.reads24) + ' / ' + num(r.writes24)],
      ['Peak sessions', num(r.peakSessions)],
      ['History', r.historyDays + ' day(s)']
    ].map(function (x) { return '<span><span class="text-muted">' + esc(x[0]) + ':</span> ' + esc(x[1]) + '</span>'; }).join('') + '</div>';
    return '<div class="wh-detail">' + nums + f +
      '<div class="small mb-1"><strong>Domains (' + r.domains.length + '):</strong> ' + r.domains.map(esc).join(', ') + '</div>' + hosts +
      '<div class="d-flex flex-wrap gap-2">' +
      (window.VADbCpu ? '<button type="button" class="btn btn-sm btn-outline-primary" data-wh-cpu="' + esc(key(r)) + '">⚡ CPU &amp; activity now</button>' : '') +
      '<a class="btn btn-sm btn-outline-secondary" href="/Monitor/Traffic">🌍 Database traffic</a>' +
      '<a class="btn btn-sm btn-outline-secondary" href="/Monitor/Instance?id=' + encodeURIComponent(r.targetId) + '">🖥 Server ' + esc(r.server) + '</a>' +
      '</div></div>';
  }

  function render() {
    if (!D) return;
    kpis();
    var rows = visible();
    if (!D.rows.length) { $('wh-list').innerHTML = '<div class="alert alert-info small mb-0">No webstores found yet. They are read from every <code>wbst_&lt;client&gt;_pr</code> database on the monitored servers every few hours.</div>'; return; }
    if (!rows.length) { $('wh-list').innerHTML = '<div class="alert alert-success small mb-0">' + (S.show === 'attention' && !S.find ? '✓ No webstore needs attention: every one is within its usual range.' : 'No webstore matches.') + '</div>'; return; }
    var html = '<table class="table table-sm table-hover align-middle mb-0 wh-table" data-no-sort><thead><tr>' +
      '<th>Status</th><th>Webstore</th><th>Database · server</th><th class="text-end">Last hour</th><th>24 h (bars) vs usual (line)</th><th class="text-end">CPU / 1000 req</th><th>What VishAi sees</th><th></th></tr></thead><tbody>';
    rows.slice(0, 200).forEach(function (r) {
      var k = key(r), open = !!S.open[k], l = LVL[r.level];
      html += '<tr class="wh-row" data-wh-row="' + esc(k) + '" tabindex="0" aria-expanded="' + open + '">' +
        '<td><span class="wh-pill ' + l[1] + '">' + esc(l[0]) + '</span></td>' +
        '<td><div class="fw-semibold">' + esc(r.client) + '</div><div class="small text-muted text-truncate wh-dom">' + esc(r.domains[0] || '') + (r.domains.length > 1 ? ' +' + (r.domains.length - 1) : '') + '</div></td>' +
        '<td><div>' + esc(r.database) + '</div><div class="small text-muted">' + esc(r.server) + (r.serverState && r.serverState !== 'ok' ? ' · ' + esc(r.serverState) : '') + '</div></td>' +
        '<td class="text-end"><div>' + num(r.reqHour) + '</div><div class="small">' + vs(r.reqHour, r.usualHour) + '</div></td>' +
        '<td>' + spark(r) + '</td>' +
        '<td class="text-end">' + (r.cpuPerK === null ? '–' : esc(r.cpuPerK)) + '<div class="small text-muted">' + (r.usualCpuPerK !== null ? 'usual ' + esc(r.usualCpuPerK) : '') + '</div></td>' +
        '<td class="small">' + (r.findings.length ? r.findings.map(function (f) { return esc(f.title); }).join('<br>') : '<span class="text-muted">normal</span>') + '</td>' +
        '<td class="text-end"><span class="wh-caret" aria-hidden="true">' + (open ? '▾' : '▸') + '</span></td></tr>';
      if (open) html += '<tr class="wh-detail-row"><td colspan="8">' + detail(r) + '</td></tr>';
    });
    html += '</tbody></table>' + (rows.length > 200 ? '<div class="small text-muted p-2">Showing 200 of ' + rows.length + '; use the search box.</div>' : '');
    $('wh-list').innerHTML = html;
  }

  function brief(fresh) {
    var box = $('wh-brief'); box.hidden = false;
    box.innerHTML = '<div class="small text-muted">🤖 VishAI is reading the numbers of ' + num(D ? D.stores : 0) + ' webstores…</div>';
    $('wh-ai').disabled = true;
    fetch('/api/monitor/web/health/ai' + (fresh ? '?fresh=true' : ''), { method: 'POST', headers: { Accept: 'application/json' }, vaLabel: 'VishAI is analysing webstore health' })
      .then(function (r) { return r.json().then(function (j) { if (!r.ok) throw new Error(j.error || ('HTTP ' + r.status)); return j; }); })
      .then(function (b) {
        box.innerHTML = '<div class="d-flex align-items-center gap-2 mb-1"><strong>' + (b.ai ? '🤖 VishAI brief' : '📋 VishAi summary') + '</strong>' +
          '<span class="small text-muted">' + esc(b.ai ? (b.model || '') : '') + ' · ' + new Date(b.utc).toLocaleTimeString() + '</span>' +
          '<button type="button" class="btn btn-sm btn-link ms-auto p-0" data-wh-brief="again">Ask again</button><button type="button" class="btn btn-sm btn-link p-0" data-wh-brief="copy">Copy</button><button type="button" class="btn-close btn-sm" data-wh-brief="close" aria-label="Close the brief"></button></div>' +
          (b.note ? '<div class="small text-muted mb-1">' + esc(b.note) + '</div>' : '') +
          '<div class="wh-brief-text">' + esc(b.text) + '</div>';
        box.setAttribute('data-text', b.text);
      })
      .catch(function (e) { box.innerHTML = '<div class="alert alert-warning small mb-0">VishAI brief failed: ' + esc(e.message) + '</div>'; })
      .then(function () { $('wh-ai').disabled = false; });
  }

  function save() { try { localStorage.setItem(KEY, JSON.stringify({ show: S.show })); } catch (e) { } }

  card.addEventListener('click', function (e) {
    var t = e.target, b;
    if ((b = t.closest('[data-wh-cpu]'))) {
      var r = D.rows.filter(function (x) { return key(x) === b.getAttribute('data-wh-cpu'); })[0];
      if (r && window.VADbCpu) window.VADbCpu.open({ targetId: r.targetId, database: r.database, server: r.server });
      return;
    }
    if ((b = t.closest('[data-wh-brief]'))) {
      var a = b.getAttribute('data-wh-brief');
      if (a === 'close') $('wh-brief').hidden = true;
      else if (a === 'again') brief(true);
      else if (a === 'copy' && navigator.clipboard) navigator.clipboard.writeText($('wh-brief').getAttribute('data-text') || '');
      return;
    }
    if (t.closest('a,button,.wh-detail')) return;
    if ((b = t.closest('[data-wh-row]'))) { var k = b.getAttribute('data-wh-row'); S.open[k] = !S.open[k]; render(); }
  });
  card.addEventListener('keydown', function (e) {
    var b = e.target.closest && e.target.closest('[data-wh-row]');
    if (b && (e.key === 'Enter' || e.key === ' ')) { e.preventDefault(); var k = b.getAttribute('data-wh-row'); S.open[k] = !S.open[k]; render(); var again = card.querySelector('[data-wh-row="' + CSS.escape(k) + '"]'); if (again) again.focus(); }
  });
  $('wh-show').addEventListener('change', function () { S.show = this.value; save(); render(); });
  $('wh-find').addEventListener('input', function () { S.find = this.value; render(); });
  $('wh-refresh').addEventListener('click', function () { load(true); });
  $('wh-ai').addEventListener('click', function () { brief(false); });

  load(false);
  timer = setInterval(function () { if (!document.hidden) load(false); }, 120000);
})();
