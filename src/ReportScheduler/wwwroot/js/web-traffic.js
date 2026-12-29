/* VishAi Website traffic (Pages/Monitor/WebTraffic.cshtml): who browses the production webstores, from where, which pages, and attacks or
 * phishing signs. Data comes from /api/monitor/web (stored in the application database; nothing here touches a client database).
 * The globe is the Database traffic globe (traffic-globe.js, window.VAGlobe). Every text from the server is escaped before it is shown. */
(function () {
  'use strict';
  var root = document.getElementById('wt-root');
  if (!root) return;
  function $(id) { return document.getElementById(id); }
  function esc(s) { return String(s === null || s === undefined ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  var canEdit = root.getAttribute('data-can-edit') === '1';
  // Bootstrap's backdrop sits under <body>; a dialog left inside the page's stacking context would be covered by it and could not be clicked.
  ['wt-visitor', 'wt-manage'].forEach(function (id) { var m = document.getElementById(id); if (m && m.parentElement !== document.body) { m.classList.add('trf', 'wt'); document.body.appendChild(m); } });
  var KEY = 'vishai-web-traffic';
  var RANGES = ['1h', '6h', '24h', '7d', '30d'];
  var SOURCES = [{ k: 'cf', n: 'Cloudflare' }, { k: 'logs', n: 'Logs' }, { k: 'beacon', n: 'Script' }, { k: 'ga', n: 'Analytics' }];
  var METRICS = [
    { k: 'req', n: 'Requests', f: function (t) { return t.req; }, fmt: num },
    { k: 'visitors', n: 'Visitors', f: function (t) { return t.visitors; }, fmt: num },
    { k: 'bytes', n: 'Data', f: function (t) { return t.bytes; }, fmt: bytes },
    { k: 'err', n: 'Errors', f: function (t) { return t.err4 + t.err5; }, fmt: num },
    { k: 'blocked', n: 'Blocked', f: function (t) { return t.blocked; }, fmt: num },
    { k: 'attacks', n: 'Attacks', f: function (t) { return t.attacks; }, fmt: num }
  ];
  var S = (function () {
    var d = { range: '24h', hide: [], hideSrc: [], bots: true, metric: 'req', base: 'day', proj: 'globe', motion: true, mode: 'all', tab: 'findings' };
    try { var s = JSON.parse(localStorage.getItem(KEY) || '{}'); Object.keys(d).forEach(function (k) { if (s[k] !== undefined) d[k] = s[k]; }); } catch (e) { }
    if (RANGES.indexOf(d.range) < 0) d.range = '24h';
    if (!Array.isArray(d.hide)) d.hide = [];
    if (!Array.isArray(d.hideSrc)) d.hideSrc = [];
    return d;
  })();
  var D = { cfg: null, data: null, world: null, servers: {}, home: null, at: null, findFilter: '', visFilter: '', findSev: 'all', pickFind: '' };
  function save() {
    try { localStorage.setItem(KEY, JSON.stringify({ range: S.range, hide: S.hide, hideSrc: S.hideSrc, bots: S.bots, metric: S.metric, base: S.base, proj: S.proj, motion: S.motion, mode: S.mode, tab: S.tab })); } catch (e) { }
  }

  // ------------------------------------------------------------------ formatting
  function num(n) {
    n = +n || 0;
    if (Math.abs(n) >= 1e9) return (n / 1e9).toFixed(1).replace(/\.0$/, '') + 'B';
    if (Math.abs(n) >= 1e6) return (n / 1e6).toFixed(1).replace(/\.0$/, '') + 'M';
    if (Math.abs(n) >= 1e4) return (n / 1e3).toFixed(0) + 'k';
    if (Math.abs(n) >= 1e3) return (n / 1e3).toFixed(1).replace(/\.0$/, '') + 'k';
    return String(Math.round(n));
  }
  function bytes(n) {
    n = +n || 0; var u = ['B', 'KB', 'MB', 'GB', 'TB'], i = 0;
    while (n >= 1024 && i < u.length - 1) { n /= 1024; i++; }
    return (i === 0 ? Math.round(n) : n.toFixed(n >= 100 ? 0 : 1)) + ' ' + u[i];
  }
  function metric() { return METRICS.filter(function (m) { return m.k === S.metric; })[0] || METRICS[0]; }
  function val(t) { return t ? metric().f(t) : 0; }
  function ago(t) {
    if (!t) return 'never';
    var s = Math.max(0, (Date.now() - Date.parse(t)) / 1000);
    if (s < 60) return 'just now';
    if (s < 3600) return Math.round(s / 60) + ' min ago';
    if (s < 86400) return Math.round(s / 3600) + ' h ago';
    return Math.round(s / 86400) + ' d ago';
  }
  function when(t) { if (!t) return ''; var d = new Date(t); return d.toLocaleString(undefined, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' }); }
  function sev(s) { return '<span class="trf-sev trf-sev-' + esc(s) + '">' + esc(s) + '</span>'; }
  function rangeWords() { return { '1h': 'the last hour', '6h': 'the last 6 hours', '24h': 'the last 24 hours', '7d': 'the last 7 days', '30d': 'the last 30 days' }[S.range]; }
  function countryName(iso) { var c = D.world && iso ? D.world.by[iso] : null; return c ? c.n : (iso || 'Unknown'); }
  function siteById(id) { return D.cfg ? D.cfg.sites.filter(function (s) { return s.id === id; })[0] : null; }
  function siteName(id) { var s = siteById(id); return s ? s.domain : (id ? '#' + id : ''); }

  function api(url, init) {
    init = init || {};
    init.credentials = 'same-origin';
    init.headers = Object.assign({ 'X-VishAi-Request': '1', 'Accept': 'application/json' }, init.headers || {});
    return fetch(url, init).then(function (r) {
      var ct = r.headers.get('content-type') || '';
      if (ct.indexOf('json') < 0) { if (!r.ok) throw new Error('HTTP ' + r.status); return {}; }
      return r.json().then(function (j) { if (!r.ok) throw new Error((j && j.error) || ('HTTP ' + r.status)); return j; });
    });
  }
  function jsonInit(method, body) { return { method: method, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body || {}) }; }

  // ------------------------------------------------------------------ tooltip
  var tip = $('wt-tip'), TIPS = [];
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
    if (el && root.contains(el)) showTip(e, TIPS[+el.getAttribute('data-tip')] || ''); else if (!e.target.closest('.trf-globe')) hideTip();
  });
  root.addEventListener('mouseleave', hideTip);
  function tipRows(t) {
    return '<table>' + METRICS.map(function (m) { return '<tr' + (m.k === S.metric ? ' class="fw-bold"' : '') + '><td>' + esc(m.n) + '</td><td>' + esc(m.fmt(m.f(t))) + '</td></tr>'; }).join('') +
      (t.logins ? '<tr><td>Sign-in POSTs</td><td>' + esc(num(t.logins)) + '</td></tr>' : '') + (t.checkouts ? '<tr><td>Checkout POSTs</td><td>' + esc(num(t.checkouts)) + '</td></tr>' : '') + '</table>';
  }

  // ------------------------------------------------------------------ filters
  function visibleSites() { return (D.cfg ? D.cfg.sites : []).filter(function (s) { return S.hide.indexOf(s.id) < 0; }); }
  function query() {
    var p = ['range=' + encodeURIComponent(S.range), 'bots=' + (S.bots ? 'true' : 'false')];
    if (S.hide.length && D.cfg) p.push('sites=' + visibleSites().map(function (s) { return s.id; }).join(','));
    if (S.hideSrc.length) p.push('sources=' + SOURCES.filter(function (x) { return S.hideSrc.indexOf(x.k) < 0; }).map(function (x) { return x.k; }).join(','));
    return p.join('&');
  }
  function buildFilters() {
    $('wt-range').innerHTML = RANGES.map(function (r) { return '<button type="button" class="btn btn-outline-secondary' + (r === S.range ? ' active' : '') + '" data-range="' + r + '" aria-pressed="' + (r === S.range) + '">' + r + '</button>'; }).join('');
    $('wt-sources').innerHTML = SOURCES.map(function (x) { var on = S.hideSrc.indexOf(x.k) < 0; return '<button type="button" class="btn btn-outline-secondary' + (on ? ' active' : '') + '" data-src="' + x.k + '" aria-pressed="' + on + '" title="Show hits from ' + esc(x.n) + '">' + esc(x.n) + '</button>'; }).join('');
    $('wt-metric').innerHTML = METRICS.map(function (m) { return '<option value="' + m.k + '"' + (m.k === S.metric ? ' selected' : '') + '>Size by: ' + esc(m.n) + '</option>'; }).join('');
    $('wt-bots').checked = !!S.bots;
    syncMapButtons();
    renderPick();
  }
  function renderPick() {
    var sites = D.cfg ? D.cfg.sites : [];
    var vis = visibleSites().length;
    $('wt-pick-btn').textContent = 'Webstores: ' + (!sites.length ? 'none yet' : vis === sites.length ? 'All (' + sites.length + ')' : vis + ' of ' + sites.length);
    var f = D.pickFind.toLowerCase();
    var groups = {};
    sites.forEach(function (s) { if (f && (s.domain + ' ' + s.client).toLowerCase().indexOf(f) < 0) return; (groups[s.client] = groups[s.client] || []).push(s); });
    var tot = {}; if (D.data) D.data.sites.forEach(function (s) { tot[s.id] = s.totals; });
    var html = Object.keys(groups).sort().map(function (c) {
      var list = groups[c], on = list.filter(function (s) { return S.hide.indexOf(s.id) < 0; }).length;
      return '<div class="trf-pick-srv"><label class="form-check"><input class="form-check-input" type="checkbox" data-wclient="' + esc(c) + '"' + (on === list.length ? ' checked' : '') + (on > 0 && on < list.length ? ' data-half="1"' : '') + '> <strong>' + esc(c) + '</strong></label>' +
        list.map(function (s) {
          var t = tot[s.id];
          return '<label class="form-check trf-pick-db"><input class="form-check-input" type="checkbox" data-wsite="' + s.id + '"' + (S.hide.indexOf(s.id) < 0 ? ' checked' : '') + '> ' + esc(s.domain) +
            (s.isActive ? '' : ' <span class="badge text-bg-secondary">inactive</span>') + (t ? ' <span class="text-muted small">' + esc(num(t.req)) + ' req · ' + esc(num(t.visitors)) + ' visitors</span>' : '') + '</label>';
        }).join('') + '</div>';
    }).join('');
    $('wt-pick-list').innerHTML = html || '<div class="text-muted small p-2">' + (sites.length ? 'No webstore matches.' : 'No webstore found yet.') + '</div>';
    Array.prototype.forEach.call($('wt-pick-list').querySelectorAll('[data-half]'), function (i) { i.indeterminate = true; });
    $('wt-pick-match').hidden = !f;
  }
  function setHide(ids) { S.hide = ids; save(); renderPick(); load(false); }

  // ------------------------------------------------------------------ loading
  var timer = null, busy = false;
  function loadWorld() {
    if (D.world) return Promise.resolve(D.world);
    return fetch(root.getAttribute('data-world'), { credentials: 'same-origin' }).then(function (r) { return r.json(); }).then(function (w) {
      var by = {}; w.countries.forEach(function (c) { by[c.i] = c; }); w.by = by; D.world = w; return w;
    });
  }
  function loadConfig() {
    var tz = ''; try { tz = Intl.DateTimeFormat().resolvedOptions().timeZone || ''; } catch (e) { }
    return Promise.all([
      api('/api/monitor/web/config'),
      api('/api/monitor/traffic/config?tz=' + encodeURIComponent(tz)).catch(function () { return { servers: [] }; })
    ]).then(function (r) {
      D.cfg = r[0];
      D.servers = {}; (r[1].servers || []).forEach(function (s) { D.servers[s.id] = s; });
      D.home = r[1].home || null;
      var ids = D.cfg.sites.map(function (s) { return s.id; });
      S.hide = S.hide.filter(function (id) { return ids.indexOf(id) >= 0; });
      $('wt-keep').textContent = D.cfg.keepDays;
      $('wt-manage-btn').classList.toggle('d-none', !D.cfg.canEdit);
    });
  }
  function load(fresh) {
    if (busy) return;
    if (D.cfg && D.cfg.sites.length && !visibleSites().length) { D.data = null; render(); return; }
    busy = true;
    $('wt-updated').textContent = 'Loading…';
    api('/api/monitor/web?' + query() + (fresh ? '&fresh=true' : ''), { vaLabel: 'Adding up website traffic' }).then(function (j) {
      D.data = j.report; D.at = j.generatedUtc; D.trusted = j.trustedFindings || 0; $('wt-notices').innerHTML = ''; render();
    }).catch(function (e) {
      $('wt-notices').innerHTML = '<div class="alert alert-warning small">Could not load the website traffic: ' + esc(e.message) + (D.data ? ' The figures below are from the last load.' : '') + '</div>';
    }).then(function () {
      busy = false;
      $('wt-updated').textContent = D.at ? 'Updated ' + new Date(D.at).toLocaleTimeString() : '';
    });
  }
  function schedule() { clearInterval(timer); timer = setInterval(function () { if (!document.hidden && !document.querySelector('.modal.show')) load(false); }, 60000); }

  // ------------------------------------------------------------------ render
  // Pain points of the webstore databases (traffic-rca.js) and the website findings that are not on the trusted list.
  function renderRca() {
    var el = $('wt-rca'); if (!el || !window.VARca) return;
    if (!el._rca) window.VARca.mount(el, { scope: 'webstores', canEdit: canEdit, onTrusted: function () { load(true); } });
    var f = D.data ? D.data.findings : [];
    window.VARca.refresh(el, { trusted: D.trusted || 0, threats: f.map(function (x) {
      return { id: x.id, severity: x.severity, title: x.title + (x.domain ? ' · ' + x.domain : ''), detail: x.detail, advice: x.advice, evidence: x.evidence, addr: x.ip, server: x.domain || '', database: '' };
    }) });
  }
  function render() {
    TIPS = [];
    renderRca();
    renderSetup();
    renderPick();
    var d = D.data;
    if (!d) {
      $('wt-story').textContent = D.cfg && D.cfg.sites.length && !visibleSites().length ? 'No webstore is ticked.' : '';
      ['wt-kpis', 'wt-side', 'wt-timeline', 'wt-findings', 'wt-visitors', 'wt-pages', 'wt-mix', 'wt-events', 'wt-sites'].forEach(function (id) { $(id).innerHTML = ''; });
      renderGlobe(); return;
    }
    renderStory(); renderKpis(); renderGlobe(); renderSide(); renderTimeline(); renderTabs();
  }

  function renderSetup() {
    var c = D.cfg; if (!c) return;
    var parts = [];
    if (!c.sites.length) {
      parts.push('<strong>No webstore found yet.</strong> ' + (c.discovering ? 'The list is being read from the client databases now…' :
        c.discovery ? 'The last refresh (' + esc(ago(c.discovery.atUtc)) + ') read ' + esc(c.discovery.databases) + ' production database(s) on ' + esc(c.discovery.servers) + ' server(s) and found no active WebStore domain.' +
          (c.discovery.errors.length ? ' Problems: ' + esc(c.discovery.errors.slice(0, 3).join('; ')) : '') :
        'The list is read from every <code>wbst_&lt;client&gt;_pr</code> database of the monitored servers shortly after start-up.'));
    }
    if (!c.sources.length) {
      parts.push('<strong>No hit source is connected.</strong> The webstores are known, but their visitors only show once Cloudflare, the web server logs, the tracking script or Google Analytics is connected' +
        (c.canEdit ? ' under <a href="#" data-open="manage">⚙ Sources &amp; webstores</a>.' : '. Ask an administrator.'));
    } else {
      var bad = c.sources.filter(function (s) { return s.enabled && s.lastError; });
      if (bad.length) parts.push('<strong>' + bad.length + ' source(s) could not be read:</strong> ' + bad.map(function (s) { return esc(s.name) + ': ' + esc(s.lastError); }).join(' · '));
    }
    $('wt-setup').innerHTML = parts.length ? '<div class="alert alert-secondary small">' + parts.join('<br>') + '</div>' : '';
  }

  function renderStory() {
    var d = D.data, t = d.totals, f = d.findings, worst = f.filter(function (x) { return x.rank >= 3; });
    var top = d.countries.filter(function (c) { return /^[A-Z]{2}$/.test(c.name || '') && D.world && D.world.by[c.name]; }).slice(0, 3).map(function (c) { return countryName(c.name); });
    var site = d.sites.filter(function (s) { return S.hide.indexOf(s.id) < 0; }).sort(function (a, b) { return b.totals.req - a.totals.req; })[0];
    var s = !d.hasData ? 'No browsing data in ' + rangeWords() + ' for the ticked webstores and sources.' :
      num(t.visitors) + ' visitors made ' + num(t.req) + ' requests in ' + rangeWords() + (site && site.totals.req ? ', most to ' + site.domain : '') + (top.length ? ', mostly from ' + top.join(', ') : '') + '. ' +
      (worst.length ? worst.length + ' finding(s) need attention: ' + worst.slice(0, 2).map(function (x) { return x.title.toLowerCase() + (x.ip ? ' from ' + x.ip : ''); }).join('; ') + '.' : f.length ? 'Nothing serious; ' + f.length + ' minor finding(s).' : 'No attack or phishing sign.');
    $('wt-story').textContent = s;
  }

  function renderKpis() {
    var t = D.data.totals, f = D.data.findings;
    var hi = f.filter(function (x) { return x.rank >= 3; }).length, ph = f.filter(function (x) { return x.category === 'phishing'; }).length;
    var k = [
      ['Visitors', num(t.visitors), 'distinct addresses (+ GA users)'],
      ['Requests', num(t.req), num(t.botReq) + ' by bots'],
      ['Data sent', bytes(t.bytes), 'by the webstores'],
      ['Errors', num(t.err4 + t.err5), num(t.err5) + ' server errors (5xx)'],
      ['Blocked', num(t.blocked), 'by the firewall'],
      ['Attack requests', num(t.attacks), 'payloads, probes, attack tools', t.attacks ? 'trf-kpi-suspicious' : ''],
      ['Findings', String(f.length), hi + ' high or critical · ' + ph + ' phishing', hi ? 'trf-kpi-attack' : f.length ? 'trf-kpi-review' : 'trf-kpi-clear']
    ];
    $('wt-kpis').innerHTML = k.map(function (x) { return '<div class="trf-kpi ' + (x[3] || '') + '"><div class="l">' + esc(x[0]) + '</div><div class="v">' + esc(x[1]) + '</div><div class="s">' + esc(x[2]) + '</div></div>'; }).join('');
  }

  // ------------------------------------------------------------------ globe
  var G = { globe: null, failed: /[?&]map=flat\b/.test(location.search), waiting: false, fitted: false };
  function mapCfg() { try { return JSON.parse(root.getAttribute('data-map') || '{}'); } catch (e) { return {}; } }
  function centroid(iso) { var c = D.world && iso ? D.world.by[iso] : null; return c ? [c.x, c.y] : null; }
  function placeLL(p) { if (p.lat !== null && p.lat !== undefined && p.lon !== null && p.lon !== undefined) return [p.lon, p.lat]; return p.iso ? centroid(p.iso) : null; }
  /** Where a webstore is drawn: its own setting, else where its domain is hosted (DNS + IP table), else its database server when that
   *  server's place is known from evidence. Never the viewer's own location: a webstore with no known place is listed, not mapped. */
  function siteWhere(s) {
    if (!s) return null;
    if (s.lat !== null && s.lat !== undefined && s.lon !== null && s.lon !== undefined) return { ll: [s.lon, s.lat], label: s.placeLabel || 'set by hand', how: 'set' };
    var c = siteById(s.id), h = c && c.hosted;
    if (h && (h.lat !== null && h.lat !== undefined || h.iso)) return { ll: h.lat !== null && h.lat !== undefined ? [h.lon, h.lat] : centroid(h.iso), label: h.label, how: 'dns' };
    var sv = s.targetId ? D.servers[s.targetId] : null, p = sv && sv.place;
    if (p && /^(set|ip|network)$/.test(p.source)) { var ll = p.lat !== null && p.lat !== undefined ? [p.lon, p.lat] : centroid(p.iso); if (ll) return { ll: ll, label: 'At its database server: ' + p.label, how: 'server' }; }
    return null;
  }
  function siteLL(s) { var w = siteWhere(s); return w ? w.ll : null; }
  function startGlobe() {
    if (G.globe) return true;
    var wrap = $('wt-map');
    if (G.failed) { wrap.innerHTML = '<div class="trf-g-wait">The globe needs WebGL, which this browser does not offer. The tables below have every figure.</div>'; return false; }
    if (!window.VAGlobe) {
      if (!G.waiting) {
        G.waiting = true;
        window.addEventListener('va-globe-ready', function () { renderGlobe(); }, { once: true });
        setTimeout(function () { if (!window.VAGlobe) { G.failed = true; renderGlobe(); } }, 8000);
      }
      wrap.innerHTML = '<div class="trf-g-wait">Loading the globe…</div>';
      return false;
    }
    if (!window.VAGlobe.supported) { G.failed = true; return startGlobe(); }
    try {
      wrap.innerHTML = ''; wrap.classList.add('is-globe');
      var div = document.createElement('div'); div.className = 'trf-globe'; wrap.appendChild(div);
      G.globe = window.VAGlobe.create(div, {
        tiles: mapCfg(), world: D.world, center: undefined, fullscreenEl: $('wt-map-card'),
        onTip: function (html, e) { showTip(e, html); }, onHideTip: hideTip,
        onServer: function (id) { setHide(D.cfg.sites.filter(function (s) { return s.id !== id; }).map(function (s) { return s.id; })); },
        onThreat: function (addr) { D.findFilter = addr; openTab('findings'); $('wt-findings').scrollIntoView({ behavior: 'smooth', block: 'start' }); },
        onRoute: function (id) { var p = id.split('|')[0]; D.visFilter = p; openTab('visitors'); },
        onSource: function (key) { D.visFilter = key; openTab('visitors'); },
        onMove: function () { G.fitted = true; },
        onLiveFailed: function () { var n = $('wt-globe-note'); n.hidden = false; n.textContent = 'The live NASA and street tiles could not be loaded by this browser: showing the built-in NASA globe (city level).'; }
      });
      G.globe.setBase(S.base); if (S.proj === 'flat') G.globe.setProjection('flat'); G.globe.setMotion(S.motion !== false);
      return true;
    } catch (e) { G.failed = true; G.globe = null; return startGlobe(); }
  }
  function syncMapButtons() {
    Array.prototype.forEach.call(document.querySelectorAll('#wt-base [data-base]'), function (b) { b.classList.toggle('active', b.getAttribute('data-base') === S.base); });
    Array.prototype.forEach.call(document.querySelectorAll('#wt-proj [data-proj]'), function (b) { b.classList.toggle('active', b.getAttribute('data-proj') === S.proj); });
    Array.prototype.forEach.call(document.querySelectorAll('#wt-map-mode [data-mode]'), function (b) { b.classList.toggle('active', b.getAttribute('data-mode') === S.mode); });
    var m = $('wt-motion'); m.textContent = S.motion !== false ? '⏸ Packets' : '▶ Packets'; m.setAttribute('aria-pressed', String(S.motion !== false));
  }
  function renderGlobe() {
    if (!D.world) return;
    if (!G.globe && !startGlobe()) return;
    var d = D.data, model = { servers: [], routes: [], sources: [], threats: [], countries: {} };
    if (!d) { G.globe.setData(model); return; }
    var threatsOnly = S.mode === 'threats', mx = metric();
    var bad = {}; d.findings.forEach(function (f) { if (f.ip && f.rank >= 3) bad[f.ip] = Math.max(bad[f.ip] || 0, f.rank); });
    var badSite = {}; d.findings.forEach(function (f) { if (f.siteId && f.rank >= 3) badSite[f.siteId] = (badSite[f.siteId] || 0) < f.rank ? f : badSite[f.siteId]; });
    var ipPlace = {}; d.visitors.forEach(function (v) { ipPlace[v.placeKey] = ipPlace[v.placeKey] || []; ipPlace[v.placeKey].push(v.ip); });
    var placeBad = {}; Object.keys(ipPlace).forEach(function (k) { if (ipPlace[k].some(function (ip) { return bad[ip]; })) placeBad[k] = true; });

    // Webstores: at their own place, else their database server's; webstores sharing a spot sit on a small ring.
    var LL = {}, spots = {};
    d.sites.forEach(function (s) { if (S.hide.indexOf(s.id) >= 0) return; var p = siteLL(s); if (p) { LL[s.id] = p.slice(); var k = p[0].toFixed(2) + '|' + p[1].toFixed(2); (spots[k] = spots[k] || []).push(s.id); } });
    Object.keys(spots).forEach(function (k) { var ids = spots[k]; if (ids.length < 2) return; ids.forEach(function (id, i) { var a = 2 * Math.PI * i / ids.length, r = 0.05 + 0.01 * ids.length; LL[id] = [LL[id][0] + r * Math.cos(a), LL[id][1] + r * 0.75 * Math.sin(a)]; }); });

    var places = d.places.filter(function (p) { return val(p.totals) > 0 && LL[p.siteId]; });
    var pmax = places.length ? Math.max.apply(null, places.map(function (p) { return val(p.totals); })) : 1;
    var agg = {};
    if (!threatsOnly) places.slice(0, 300).forEach(function (p, i) {
      var from = placeLL(p), to = LL[p.siteId]; if (!from) return;
      var w = Math.sqrt(val(p.totals) / (pmax || 1)), q = Math.max(1, Math.min(6, Math.round(1 + 5 * w)));
      var approx = !p.city && (p.lat === null || p.lat === undefined);
      model.routes.push({ id: p.key + '|' + p.siteId, from: from, to: to, w: w, bad: !!placeBad[p.key], approx: approx, q: i < 40 ? q : 0, p: i < 40 ? Math.max(1, Math.round(q * 0.8)) : 0, seed: (i * 0.137) % 1,
        tip: '<div class="h">' + esc(p.label || countryName(p.iso)) + ' → ' + esc(siteName(p.siteId)) + '</div>' + tipRows(p.totals) + '<div class="text-muted small mt-1">Click for these visitors.</div>' });
      var a = agg[p.key] || (agg[p.key] = { p: p, ll: from, approx: approx, t: { req: 0, visitors: 0, bytes: 0, err4: 0, err5: 0, blocked: 0, attacks: 0, logins: 0, checkouts: 0 }, sites: {} });
      ['req', 'visitors', 'bytes', 'err4', 'err5', 'blocked', 'attacks', 'logins', 'checkouts'].forEach(function (k) { a.t[k] += p.totals[k] || 0; });
      a.sites[siteName(p.siteId)] = 1;
    });
    var srcs = Object.keys(agg).map(function (k) { return agg[k]; }).sort(function (a, b) { return val(b.t) - val(a.t); });
    var smax = srcs.length ? val(srcs[0].t) : 1;
    srcs.forEach(function (s, i) {
      model.sources.push({ key: s.p.key, lon: s.ll[0], lat: s.ll[1], r: Math.sqrt(val(s.t) / (smax || 1)), bad: !!placeBad[s.p.key], prio: 200 - i, approx: s.approx,
        label: i < 14 ? (s.p.label || countryName(s.p.iso)) : '', sub: i < 14 ? mx.fmt(val(s.t)) + ' ' + mx.n.toLowerCase() : '',
        tip: '<div class="h">' + esc(s.p.label || countryName(s.p.iso)) + '</div><div class="text-muted mb-1">to ' + esc(Object.keys(s.sites).slice(0, 4).join(', ')) + '</div>' + tipRows(s.t) });
    });
    var seen = {};
    d.findings.forEach(function (f) {
      if (!f.ip || seen[f.ip]) return;
      var ll = placeLL({ lat: f.lat, lon: f.lon, iso: f.iso }); if (!ll) return;
      seen[f.ip] = 1;
      var all = d.findings.filter(function (x) { return x.ip === f.ip; });
      model.threats.push({ addr: f.ip, lon: ll[0], lat: ll[1], sev: f.severity, rank: f.rank, label: f.ip,
        tip: '<div class="h">⚠ ' + esc(f.ip) + '</div><div class="text-muted mb-1">' + esc(f.placeLabel || countryName(f.iso)) + '</div>' + all.slice(0, 4).map(function (x) { return '<div>' + sev(x.severity) + ' ' + esc(x.title) + '</div>'; }).join('') + '<div class="text-muted small mt-1">Click for the findings.</div>' });
      if (f.siteId && LL[f.siteId] && f.rank >= 2) model.routes.push({ id: 't|' + f.ip + '|' + f.siteId, from: ll, to: LL[f.siteId], threat: true, bad: true, w: 0 });
    });
    var idle = 0;
    d.sites.slice().sort(function (a, b) { return val(b.totals) - val(a.totals); }).forEach(function (s, i) {
      var p = LL[s.id]; if (!p) return;
      var b = badSite[s.id];
      if (threatsOnly && !b) return;
      // An idle webstore (no request in the period, nothing suspicious) is left off the map: the globe shows traffic only (2026-12-29).
      if (!s.totals.req && !b) { idle++; return; }
      model.servers.push({ id: s.id, name: s.domain, lon: p[0], lat: p[1], prio: 100 - i, bad: b ? b.severity : null, dim: !s.totals.req, quiet: !s.totals.req && !b, halo: 0,
        sub: s.client + (s.totals.req ? ' · ' + mx.fmt(val(s.totals)) + ' ' + mx.n.toLowerCase() : ' · no traffic'),
        tip: '<div class="h">🛒 ' + esc(s.domain) + '</div><div class="text-muted mb-1">' + esc(s.client) + (s.database ? ' · ' + esc(s.database) : '') + '<br>' + esc((siteWhere(s) || {}).label || '') + '</div>' + (s.totals.req ? tipRows(s.totals) : '<div>No traffic in this period.</div>') +
          (b ? '<div class="mt-1">' + sev(b.severity) + ' ' + esc(b.title) + '</div>' : '') + '<div class="text-muted small mt-1">Click to show only this webstore.</div>' });
    });
    if (!threatsOnly) {
      var cmax = 0; d.countries.forEach(function (c) { cmax = Math.max(cmax, c.req); });
      d.countries.forEach(function (c) { if (c.name && c.req > 0) model.countries[c.name] = Math.max(1, Math.min(6, Math.ceil(6 * Math.sqrt(c.req / (cmax || 1))))); });
    }
    G.globe.setData(model);
    var unplaced = d.sites.filter(function (s) { return S.hide.indexOf(s.id) < 0 && !LL[s.id]; }).length;
    $('wt-map-sub').textContent = model.servers.length + ' webstore(s) with traffic · ' + model.sources.length + ' visitor place(s)' + (model.threats.length ? ' · ' + model.threats.length + ' suspicious address(es)' : '') +
      (idle ? ' · ' + idle + ' idle webstore(s) not drawn' : '') +
      (unplaced ? ' · ' + unplaced + ' webstore(s) with no known hosting place (not drawn' + (D.cfg && !D.cfg.hostsLookedUpUtc ? '; still being looked up' : '') + ')' : '');
    if (!G.fitted) {
      var pts = model.servers.map(function (s) { return [s.lon, s.lat]; }).concat(model.sources.slice(0, 60).map(function (s) { return [s.lon, s.lat]; }));
      if (pts.length) { G.globe.fit(pts, true); G.fitted = true; }
    }
  }

  // ------------------------------------------------------------------ side list and timeline
  function renderSide() {
    var d = D.data, mx = metric();
    var byFind = {}; d.findings.forEach(function (f) { if (f.siteId) byFind[f.siteId] = (byFind[f.siteId] || 0) + 1; });
    var ticked = d.sites.filter(function (s) { return S.hide.indexOf(s.id) < 0; });
    // Idle webstores (no request, no finding) are counted but listed only on request, so the list shows where traffic is.
    var isIdle = function (s) { return !s.totals.req && !byFind[s.id]; };
    var idleN = ticked.filter(isIdle).length;
    var list = ticked.filter(function (s) { return S.showIdle || !isIdle(s); }).sort(function (a, b) { return val(b.totals) - val(a.totals); });
    var max = list.length ? Math.max(1, val(list[0].totals)) : 1;
    var idleRow = idleN ? '<div class="small text-muted p-2 d-flex justify-content-between gap-2"><span>' + idleN + ' idle webstore(s): no request in ' + esc(S.range || 'this period') + '</span>' +
      '<button type="button" class="btn btn-link btn-sm p-0" data-wt-idle>' + (S.showIdle ? 'Hide them' : 'Show them') + '</button></div>' : '';
    $('wt-side').innerHTML = list.length ? list.map(function (s) {
      var v = val(s.totals), w = Math.round(100 * v / max);
      var srcs = Object.keys(s.lastHit || {}).map(function (k) { return k; });
      return '<button type="button" class="wt-site" data-site="' + s.id + '" data-tip="' + addTip('<div class="h">' + esc(s.domain) + '</div>' + tipRows(s.totals)) + '">' +
        '<span class="d-flex justify-content-between gap-2"><strong class="text-truncate">' + esc(s.domain) + '</strong><span class="text-nowrap">' + esc(mx.fmt(v)) + '</span></span>' +
        '<span class="wt-bar"><i style="width:' + w + '%"></i></span>' +
        '<span class="small text-muted d-flex justify-content-between gap-2"><span class="text-truncate">' + esc(s.client) + (srcs.length ? ' · ' + esc(srcs.map(function (k) { return (SOURCES.filter(function (x) { return x.k === k; })[0] || { n: k }).n; }).join(', ')) : ' · no source yet') + '</span>' +
        (byFind[s.id] ? '<span class="text-danger-emphasis text-nowrap">⚠ ' + byFind[s.id] + '</span>' : '') + '</span></button>';
    }).join('') + idleRow : (idleN ? '<div class="text-muted small p-2">No ticked webstore had traffic in this period.</div>' + idleRow : '<div class="text-muted small p-2">No webstore ticked.</div>');
  }

  function renderTimeline() {
    var d = D.data, pts = d.timeline, el = $('wt-timeline');
    $('wt-tl-sub').textContent = 'every ' + (d.stepMinutes >= 60 ? (d.stepMinutes / 60) + ' h' : d.stepMinutes + ' min') + ' · bars: requests, red: errors, dark red: attacks';
    if (!pts.length) { el.innerHTML = '<div class="text-muted small">No data in this period.</div>'; return; }
    var W = 1000, H = 150, from = Date.parse(d.fromUtc), to = Date.parse(d.toUtc), step = d.stepMinutes * 60000, n = Math.max(1, Math.round((to - from) / step));
    var max = Math.max.apply(null, pts.map(function (p) { return p.req; }).concat([1])), bw = Math.max(1, W / n - 1);
    var bars = pts.map(function (p) {
      var x = (Date.parse(p.t) - from) / (to - from) * W, h = p.req / max * (H - 18), he = Math.min(h, p.err / max * (H - 18)), ha = Math.min(h, p.attacks / max * (H - 18));
      var t = addTip('<div class="h">' + esc(when(p.t)) + '</div><table><tr><td>Requests</td><td>' + esc(num(p.req)) + '</td></tr><tr><td>Visitors</td><td>' + esc(num(p.visitors)) + '</td></tr><tr><td>Errors</td><td>' + esc(num(p.err)) + '</td></tr><tr><td>Blocked</td><td>' + esc(num(p.blocked)) + '</td></tr><tr><td>Attacks</td><td>' + esc(num(p.attacks)) + '</td></tr></table>');
      return '<g data-tip="' + t + '"><rect class="wt-tl-req" x="' + x.toFixed(1) + '" y="' + (H - h).toFixed(1) + '" width="' + bw.toFixed(1) + '" height="' + Math.max(0.5, h).toFixed(1) + '"></rect>' +
        (he > 0 ? '<rect class="wt-tl-err" x="' + x.toFixed(1) + '" y="' + (H - he).toFixed(1) + '" width="' + bw.toFixed(1) + '" height="' + he.toFixed(1) + '"></rect>' : '') +
        (ha > 0 ? '<rect class="wt-tl-att" x="' + x.toFixed(1) + '" y="' + (H - ha).toFixed(1) + '" width="' + bw.toFixed(1) + '" height="' + Math.max(1.5, ha).toFixed(1) + '"></rect>' : '') + '</g>';
    }).join('');
    el.innerHTML = '<svg viewBox="0 0 ' + W + ' ' + (H + 16) + '" preserveAspectRatio="none" role="img" aria-label="Requests over time"><text class="wt-tl-lbl" x="2" y="11">' + esc(num(max)) + '</text>' + bars +
      '<text class="wt-tl-lbl" x="2" y="' + (H + 14) + '">' + esc(when(d.fromUtc)) + '</text><text class="wt-tl-lbl" x="' + W + '" y="' + (H + 14) + '" text-anchor="end">now</text></svg>';
  }

  // ------------------------------------------------------------------ tabs
  function openTab(t) {
    S.tab = t; save();
    Array.prototype.forEach.call(document.querySelectorAll('#wt-tabs [data-tab]'), function (b) { var on = b.getAttribute('data-tab') === t; b.classList.toggle('active', on); b.setAttribute('aria-selected', String(on)); });
    Array.prototype.forEach.call(root.querySelectorAll('[data-pane]'), function (p) { p.hidden = p.getAttribute('data-pane') !== t; });
    renderTabs();
  }
  function renderTabs() {
    if (!D.data) return;
    $('wt-find-count').textContent = D.data.findings.length ? String(D.data.findings.length) : '';
    $('wt-find-count').className = 'badge rounded-pill ' + (D.data.findings.some(function (f) { return f.rank >= 3; }) ? 'text-bg-danger' : 'text-bg-secondary');
    ({ findings: renderFindings, visitors: renderVisitors, pages: renderPages, mix: renderMix, events: renderEvents, sites: renderSites }[S.tab] || renderFindings)();
  }
  function searchBox(id, value, ph) { return '<input type="search" class="form-control form-control-sm wt-find" id="' + id + '" value="' + esc(value) + '" placeholder="' + esc(ph) + '" aria-label="' + esc(ph) + '" autocomplete="off">'; }
  function ipBtn(ip) { return ip ? '<button type="button" class="btn btn-link btn-sm p-0 wt-ip" data-ip="' + esc(ip) + '">' + esc(ip) + '</button>' : '<span class="text-muted">—</span>'; }

  function renderFindings() {
    var all = D.data.findings, f = D.findFilter.toLowerCase();
    var cats = [['all', 'All'], ['high', 'High & critical'], ['attack', 'Attacks'], ['phishing', 'Phishing'], ['abuse', 'Abuse'], ['bot', 'Bots'], ['firewall', 'Firewall']];
    var list = all.filter(function (x) {
      if (D.findSev === 'high' && x.rank < 3) return false;
      if (D.findSev !== 'all' && D.findSev !== 'high' && x.category !== D.findSev) return false;
      return !f || [x.title, x.detail, x.ip, x.domain, x.placeLabel, x.iso, x.kind].join(' ').toLowerCase().indexOf(f) >= 0;
    });
    $('wt-findings').innerHTML = '<div class="d-flex flex-wrap gap-2 align-items-center mb-2"><div class="btn-group btn-group-sm" role="group" aria-label="Kind of finding">' +
      cats.map(function (c) { var n = c[0] === 'all' ? all.length : c[0] === 'high' ? all.filter(function (x) { return x.rank >= 3; }).length : all.filter(function (x) { return x.category === c[0]; }).length;
        return '<button type="button" class="btn btn-outline-secondary' + (D.findSev === c[0] ? ' active' : '') + '" data-fsev="' + c[0] + '">' + esc(c[1]) + ' <span class="wt-count">' + n + '</span></button>'; }).join('') + '</div>' +
      searchBox('wt-find-q', D.findFilter, 'Filter: address, webstore, country, kind') + '</div>' +
      (list.length ? list.map(function (x) {
        return '<div class="wt-finding sev-' + esc(x.severity) + '"><div class="d-flex flex-wrap gap-2 align-items-baseline">' + sev(x.severity) + ' <strong>' + esc(x.title) + '</strong>' +
          '<span class="text-muted small">' + esc(x.domain || '') + '</span><span class="ms-auto small text-muted text-nowrap">' + esc(ago(x.lastUtc)) + ' · ' + esc(num(x.count)) + '×</span></div>' +
          '<div class="small mt-1">' + esc(x.detail) + '</div>' +
          '<div class="small mt-1 d-flex flex-wrap gap-3">' + (x.ip ? '<span>Address: ' + ipBtn(x.ip) + (x.placeLabel || x.iso ? ' <span class="text-muted">' + esc(x.placeLabel || countryName(x.iso)) + '</span>' : '') + '</span>' : '') +
          (x.ip && canEdit && window.VARca ? '<button type="button" class="btn btn-sm btn-outline-success py-0" data-trust-addr="' + esc(x.ip) + '" title="This machine is known and safe: leave its findings out from now on">✓ Trust</button>' : '') +
          '<span class="text-muted">' + esc(x.tag) + '</span><span class="text-muted">' + esc(when(x.firstUtc)) + ' – ' + esc(when(x.lastUtc)) + '</span></div>' +
          (x.evidence && x.evidence.length ? '<ul class="small mb-0 mt-1 wt-evidence">' + x.evidence.map(function (e) { return '<li><code>' + esc(e) + '</code></li>'; }).join('') + '</ul>' : '') +
          '<details class="small mt-1"><summary>What to do</summary><div class="mt-1">' + esc(x.advice) + '</div></details></div>';
      }).join('') : '<div class="text-muted small">' + (all.length ? 'No finding matches the filter.' : D.data.hasData ? '✅ No attack, abuse or phishing sign in ' + esc(rangeWords()) + '.' : 'No data yet.') + '</div>');
  }

  function table(head, rows, empty) {
    return rows.length ? '<div class="table-responsive"><table class="table table-sm table-hover align-middle wt-table"><thead><tr>' + head.map(function (h) { return '<th' + (h[1] ? ' class="text-end"' : '') + '>' + esc(h[0]) + '</th>'; }).join('') + '</tr></thead><tbody>' + rows.join('') + '</tbody></table></div>'
      : '<div class="text-muted small">' + esc(empty) + '</div>';
  }
  function td(v, right) { return '<td' + (right ? ' class="text-end"' : '') + '>' + v + '</td>'; }

  function renderVisitors() {
    var f = D.visFilter.toLowerCase();
    var list = D.data.visitors.filter(function (v) { return !f || v.placeKey.toLowerCase() === f || [v.ip, v.placeLabel, v.iso, v.agent, siteName(v.siteId)].join(' ').toLowerCase().indexOf(f) >= 0; });
    $('wt-visitors').innerHTML = '<div class="d-flex gap-2 align-items-center mb-2">' + searchBox('wt-vis-q', D.visFilter, 'Filter: address, place, browser, webstore') +
      '<span class="small text-muted">The 300 busiest addresses, suspicious ones first. Click an address for the pages it opened.</span></div>' +
      table([['Address'], ['Place'], ['Browser'], ['Webstore'], ['Requests', 1], ['Data', 1], ['Errors', 1], ['Sign-ins', 1], ['Checkouts', 1], ['Attacks', 1], ['Blocked', 1], ['Last seen']],
        list.map(function (v) {
          var t = v.totals;
          return '<tr' + (t.attacks || t.blocked ? ' class="wt-row-bad"' : '') + '>' + td(ipBtn(v.ip)) + td(esc(v.placeLabel || countryName(v.iso))) + td(esc(v.agent) + (v.bot ? ' <span class="badge text-bg-secondary">bot</span>' : '')) +
            td(esc(siteName(v.siteId)) + (v.sites > 1 ? ' <span class="text-muted">+' + (v.sites - 1) + '</span>' : '')) + td(esc(num(t.req)), 1) + td(esc(bytes(t.bytes)), 1) + td(esc(num(t.err4 + t.err5)), 1) +
            td(esc(num(t.logins)), 1) + td(esc(num(t.checkouts)), 1) + td(esc(num(t.attacks)), 1) + td(esc(num(t.blocked)), 1) + td('<span class="text-nowrap">' + esc(ago(v.lastUtc)) + '</span>') + '</tr>';
        }), D.data.hasData ? 'No visitor matches.' : 'No visitor addresses yet (Google Analytics gives none).');
  }

  function renderPages() {
    $('wt-pages').innerHTML = table([['Webstore'], ['Page'], ['Requests', 1], ['Visitors', 1], ['Errors', 1], ['Data', 1], ['Attacks', 1]],
      D.data.pages.map(function (p) {
        return '<tr' + (p.attacks ? ' class="wt-row-bad"' : '') + '>' + td(esc(siteName(p.siteId))) + td('<code class="wt-path">' + esc(p.path) + '</code>') + td(esc(num(p.req)), 1) + td(esc(num(p.visitors)), 1) +
          td(esc(num(p.errors)), 1) + td(esc(bytes(p.bytes)), 1) + td(esc(num(p.attacks)), 1) + '</tr>';
      }), 'No pages yet.');
  }

  function bars(list, label) {
    var max = list.length ? Math.max(1, list[0].req) : 1;
    return list.map(function (x) { return '<div class="wt-mixrow"><span class="text-truncate">' + label(x) + '</span><span class="wt-bar"><i style="width:' + Math.round(100 * x.req / max) + '%"></i></span><span class="text-end text-nowrap">' + esc(num(x.req)) + '</span><span class="text-end text-nowrap text-muted">' + esc(num(x.visitors)) + '</span></div>'; }).join('');
  }
  /** Who visits which webstore from which country: one row per domain and country, busiest first. */
  function domainCountries() {
    var by = {};
    D.data.places.forEach(function (p) {
      var k = p.siteId + '|' + (p.iso || '??'), r = by[k] || (by[k] = { siteId: p.siteId, iso: p.iso, req: 0, visitors: 0, attacks: 0, blocked: 0, cities: {} });
      r.req += p.totals.req; r.visitors += p.totals.visitors; r.attacks += p.totals.attacks; r.blocked += p.totals.blocked; if (p.city) r.cities[p.city] = (r.cities[p.city] || 0) + p.totals.req;
    });
    return Object.keys(by).map(function (k) { return by[k]; }).sort(function (a, b) { return b.req - a.req; });
  }
  function renderMix() {
    var d = D.data;
    var dc = domainCountries();
    $('wt-mix').innerHTML = '<h6>Webstore × country</h6><div class="small text-muted mb-1">Which country visits which webstore: visitors are distinct addresses (Google Analytics: users), requests are page and file requests.</div>' +
      table([['Webstore'], ['Country'], ['Top cities'], ['Visitors', 1], ['Requests', 1], ['Attacks', 1], ['Blocked', 1]], dc.slice(0, 300).map(function (r) {
        var cities = Object.keys(r.cities).sort(function (a, b) { return r.cities[b] - r.cities[a]; }).slice(0, 3).join(', ');
        return '<tr' + (r.attacks ? ' class="wt-row-bad"' : '') + '>' + td(esc(siteName(r.siteId))) + td(esc(countryName(r.iso))) + td('<span class="small">' + esc(cities) + '</span>') + td(esc(num(r.visitors)), 1) + td(esc(num(r.req)), 1) + td(esc(num(r.attacks)), 1) + td(esc(num(r.blocked)), 1) + '</tr>';
      }), 'No visitors in this period.') +
      '<div class="row g-3 mt-1"><div class="col-lg-4"><h6>Countries</h6><div class="small text-muted mb-1">requests · visitors</div>' + bars(d.countries.slice(0, 30), function (c) { return esc(countryName(c.name)); }) + '</div>' +
      '<div class="col-lg-5"><h6>Browsers and bots</h6><div class="small text-muted mb-1">requests · visitors</div>' + bars(d.agents.slice(0, 30), function (a) { return esc(a.name) + (a.bot ? ' <span class="badge text-bg-secondary">bot</span>' : ''); }) + '</div>' +
      '<div class="col-lg-3"><h6>Sources</h6><div class="small text-muted mb-1">requests · visitors</div>' + bars(d.sources, function (s) { return esc((SOURCES.filter(function (x) { return x.k === s.name; })[0] || { n: s.name }).n); }) + '</div></div>';
  }

  function renderEvents() {
    $('wt-events').innerHTML = '<div class="small text-muted mb-2">The most serious suspicious requests of the period, newest first within each level. Query values are shown to administrators only.</div>' +
      table([['When'], ['Level'], ['Kind'], ['Address'], ['Webstore'], ['Request'], ['Status', 1], ['Count', 1], ['Why']],
        D.data.events.map(function (e) {
          return '<tr>' + td('<span class="text-nowrap">' + esc(when(e.utc)) + '</span>') + td(sev(e.severity)) + td(esc(e.kind)) + td(ipBtn(e.ip) + (e.iso ? ' <span class="text-muted">' + esc(e.iso) + '</span>' : '')) +
            td(esc(siteName(e.siteId) || e.host)) + td('<code class="wt-path">' + esc(e.method + ' ' + e.path + (e.query ? '?' + e.query : '')) + '</code>') + td(esc(e.status || ''), 1) + td(esc(num(e.count)), 1) + td('<span class="small">' + esc(e.detail) + '</span>') + '</tr>';
        }), 'No suspicious request in this period.');
  }

  function renderSites() {
    var d = D.data;
    $('wt-sites').innerHTML = '<div class="small text-muted mb-2">Every production webstore found in the client databases' + (D.cfg && D.cfg.discovery ? ' (list refreshed ' + esc(ago(D.cfg.discovery.atUtc)) + ')' : '') + '. "Last hit" shows which sources sent data in the last 7 days.</div>' +
      table([['Webstore'], ['Client'], ['Database'], ['Hosted at'], ['Top countries'], ['Requests', 1], ['Visitors', 1], ['Attacks', 1], ['Last hit']],
        d.sites.map(function (s) {
          var top = domainCountries().filter(function (r) { return r.siteId === s.id; }).slice(0, 3).map(function (r) { return countryName(r.iso) + ' ' + num(r.visitors); }).join(', ');
          var where = siteWhere(s);
          var lh = Object.keys(s.lastHit || {}).map(function (k) { return esc((SOURCES.filter(function (x) { return x.k === k; })[0] || { n: k }).n) + ' ' + esc(ago(s.lastHit[k])); }).join('<br>');
          return '<tr' + (s.active ? '' : ' class="text-muted"') + '>' + td('<a href="https://' + esc(s.domain) + '/" target="_blank" rel="noopener noreferrer">' + esc(s.domain) + '</a>' + (s.active ? '' : ' <span class="badge text-bg-secondary">inactive</span>') + (s.manual ? ' <span class="badge text-bg-light">added by hand</span>' : '')) +
            td(esc(s.client)) + td(esc(s.database || '')) + td('<span class="small">' + esc(where ? where.label : 'unknown') + '</span>') + td('<span class="small">' + esc(top) + '</span>') + td(esc(num(s.totals.req)), 1) + td(esc(num(s.totals.visitors)), 1) + td(esc(num(s.totals.attacks)), 1) + td('<span class="small">' + (lh || '<span class="text-muted">none</span>') + '</span>') + '</tr>';
        }), 'No webstore yet.');
  }

  // ------------------------------------------------------------------ visitor journey
  function openVisitor(ip) {
    var body = $('wt-visitor-body');
    $('wt-visitor-title').textContent = 'Visitor ' + ip;
    body.innerHTML = '<div class="text-muted">Loading…</div>';
    bootstrap.Modal.getOrCreateInstance($('wt-visitor')).show();
    var v = D.data ? D.data.visitors.filter(function (x) { return x.ip === ip; })[0] : null;
    var finds = D.data ? D.data.findings.filter(function (x) { return x.ip === ip; }) : [];
    api('/api/monitor/web/visitor?ip=' + encodeURIComponent(ip) + '&range=' + encodeURIComponent(S.range)).then(function (j) {
      var head = v ? '<div class="trf-kpis mb-3">' + [['Place', v.placeLabel || countryName(v.iso)], ['Browser', v.agent + (v.bot ? ' (bot)' : '')], ['Requests', num(v.totals.req)], ['Data', bytes(v.totals.bytes)], ['Errors', num(v.totals.err4 + v.totals.err5)], ['First / last', when(v.firstUtc) + ' – ' + when(v.lastUtc)]]
        .map(function (k) { return '<div class="trf-kpi"><div class="l">' + esc(k[0]) + '</div><div class="v wt-kv">' + esc(k[1]) + '</div></div>'; }).join('') + '</div>' : '';
      var fh = finds.length ? '<h6>Findings</h6>' + finds.map(function (x) { return '<div class="small mb-1">' + sev(x.severity) + ' <strong>' + esc(x.title) + '</strong> · ' + esc(x.detail) + '</div>'; }).join('') : '';
      var pages = table([['Hour'], ['Webstore'], ['Source'], ['Page'], ['Requests', 1], ['Errors', 1], ['Data', 1], ['Attacks', 1]], j.pages.map(function (p) {
        return '<tr' + (p.attacks ? ' class="wt-row-bad"' : '') + '>' + td('<span class="text-nowrap">' + esc(when(p.hourUtc)) + '</span>') + td(esc(siteName(p.siteId))) + td(esc(p.source)) + td('<code class="wt-path">' + esc(p.path) + '</code>') +
          td(esc(num(p.req)), 1) + td(esc(num(p.errors)), 1) + td(esc(bytes(p.bytes)), 1) + td(esc(num(p.attacks)), 1) + '</tr>';
      }), 'No page recorded for this address in the period.');
      var ev = j.events.length ? '<h6 class="mt-3">Suspicious requests</h6>' + table([['When'], ['Level'], ['Request'], ['Status', 1], ['Why']], j.events.map(function (e) {
        return '<tr>' + td('<span class="text-nowrap">' + esc(when(e.utc)) + '</span>') + td(sev(e.severity)) + td('<code class="wt-path">' + esc(e.method + ' ' + e.path + (e.query ? '?' + e.query : '')) + '</code>') + td(esc(e.status), 1) + td('<span class="small">' + esc(e.detail) + '</span>') + '</tr>';
      }), '') : '';
      body.innerHTML = head + fh + '<h6 class="mt-2">Pages opened</h6>' + pages + ev;
    }).catch(function (e) { body.innerHTML = '<div class="alert alert-warning">' + esc(e.message) + '</div>'; });
  }

  // ------------------------------------------------------------------ management (administrators / "Alert and AI settings")
  var M = { form: null, msg: '' };
  function siteOptions(sel, emptyText) {
    return '<option value="">' + esc(emptyText) + '</option>' + (D.cfg ? D.cfg.sites : []).map(function (s) { return '<option value="' + s.id + '"' + (String(sel) === String(s.id) ? ' selected' : '') + '>' + esc(s.client + ' · ' + s.domain) + '</option>'; }).join('');
  }
  function sourceForm(kind, src) {
    var c = (src && src.config) || {};
    var name = '<div class="col-md-4"><label class="form-label small">Name</label><input class="form-control form-control-sm" name="name" maxlength="100" value="' + esc(src ? src.name : { cf: 'Cloudflare', logs: 'Web server logs', beacon: 'Tracking script', ga: 'Google Analytics' }[kind]) + '"></div>';
    var keep = src && src.hasSecret ? ' <span class="text-muted">(saved ' + esc(src.secretHint || '') + '; leave empty to keep it)</span>' : '';
    var f = '';
    if (kind === 'cf') f = name + '<div class="col-md-8"><label class="form-label small">API token' + keep + '</label><input class="form-control form-control-sm" name="secret" type="password" autocomplete="off" placeholder="Read-only token: Zone Analytics Read, Zone Read, Firewall Services Read"></div>' +
      '<div class="col-12"><label class="form-label small">Zones (optional, comma separated; empty = every zone holding a webstore)</label><input class="form-control form-control-sm" name="zones" value="' + esc((c.zones || []).join(', ')) + '"></div>';
    if (kind === 'logs') f = name + '<div class="col-md-8"><label class="form-label small">Container address</label><input class="form-control form-control-sm" name="containerUrl" placeholder="https://account.blob.core.windows.net/insights-logs" value="' + esc(c.containerUrl || '') + '"></div>' +
      '<div class="col-md-6"><label class="form-label small">SAS token (Read + List) or storage connection string' + keep + '</label><input class="form-control form-control-sm" name="secret" type="password" autocomplete="off"></div>' +
      '<div class="col-md-3"><label class="form-label small">Folder (optional)</label><input class="form-control form-control-sm" name="prefix" value="' + esc(c.prefix || '') + '"></div>' +
      '<div class="col-md-3"><label class="form-label small">Webstore of lines without a host</label><select class="form-select form-select-sm" name="siteId">' + siteOptions(c.siteId, 'by host name') + '</select></div>';
    if (kind === 'ga') f = name + '<div class="col-md-8"><label class="form-label small">GA4 property ids (comma separated)</label><input class="form-control form-control-sm" name="properties" placeholder="123456789" value="' + esc((c.properties || []).join(', ')) + '"></div>' +
      '<div class="col-md-8"><label class="form-label small">Service account key (JSON)' + keep + '</label><textarea class="form-control form-control-sm font-monospace" name="secret" rows="3" autocomplete="off" placeholder="{ &quot;type&quot;: &quot;service_account&quot;, ... } — give it the Viewer role on the properties"></textarea></div>' +
      '<div class="col-md-4"><label class="form-label small">Webstore of rows with an unknown host</label><select class="form-select form-select-sm" name="siteId">' + siteOptions(c.siteId, 'skip them') + '</select></div>';
    if (kind === 'beacon') f = name + '<div class="col-md-8 small text-muted">Switching it on accepts page views from the snippet of each webstore (listed below). Paste the snippet into the store\'s page template, before &lt;/head&gt;. ' +
      'VishAi must be reachable over https from the internet at <code>' + esc(D.cfg && D.cfg.publicBase || '(set WebTraffic:PublicBaseUrl)') + '</code>, and the store\'s Content-Security-Policy must allow that address.</div>';
    return '<form class="row g-2 wt-form" data-kind="' + kind + '"' + (src ? ' data-id="' + src.id + '"' : '') + '>' + f +
      '<div class="col-12 d-flex gap-2 align-items-center"><div class="form-check form-switch mb-0"><input class="form-check-input" type="checkbox" name="enabled" id="wt-f-en"' + (!src || src.enabled ? ' checked' : '') + '><label class="form-check-label small" for="wt-f-en">On</label></div>' +
      '<button type="submit" class="btn btn-sm btn-primary">' + (src ? 'Save' : 'Add source') + '</button><button type="button" class="btn btn-sm btn-outline-secondary" data-m="cancel">Cancel</button></div></form>';
  }
  function renderManage() {
    var c = D.cfg, body = $('wt-manage-body');
    if (!c) return;
    var kinds = { cf: 'Cloudflare', logs: 'Web server logs (Blob)', beacon: 'Tracking script', ga: 'Google Analytics 4' };
    var srcRows = c.sources.map(function (s) {
      return '<tr><td><strong>' + esc(s.name) + '</strong><div class="small text-muted">' + esc(s.kindName) + (s.config && s.config.containerUrl ? ' · ' + esc(s.config.containerUrl) : '') + (s.config && s.config.properties ? ' · ' + esc(s.config.properties.join(', ')) : '') + '</div></td>' +
        '<td>' + (s.enabled ? '<span class="badge text-bg-success">on</span>' : '<span class="badge text-bg-secondary">off</span>') + '</td>' +
        '<td class="small">' + (s.kind === 'beacon' ? (c.beaconOn ? 'receiving; ' + esc(c.beaconPending) + ' waiting' + (c.beaconDropped ? ', ' + esc(c.beaconDropped) + ' dropped (flood)' : '') : 'off') :
          (s.lastError ? '<span class="text-danger-emphasis">' + esc(s.lastError) + '</span>' : s.lastOkUtc ? 'read ' + esc(ago(s.lastOkUtc)) + ' · ' + esc(num(s.ingested)) + ' requests so far' : 'not read yet')) +
          (s.note ? '<div class="text-muted">' + esc(s.note) + '</div>' : '') + '</td>' +
        '<td class="text-nowrap text-end">' + (s.kind !== 'beacon' ? '<button type="button" class="btn btn-sm btn-outline-secondary" data-m="test" data-id="' + s.id + '">Test</button> <button type="button" class="btn btn-sm btn-outline-secondary" data-m="poll" data-id="' + s.id + '">Read now</button> ' : '') +
          '<button type="button" class="btn btn-sm btn-outline-secondary" data-m="edit" data-id="' + s.id + '">Edit</button> <button type="button" class="btn btn-sm btn-outline-danger" data-m="del" data-id="' + s.id + '">Remove</button></td></tr>';
    }).join('');
    var disc = c.discovery;
    var siteRows = c.sites.map(function (s) {
      return '<tr' + (s.isActive ? '' : ' class="text-muted"') + '><td>' + esc(s.domain) + (s.isActive ? '' : ' <span class="badge text-bg-secondary">inactive</span>') + '<div class="small text-muted">' + esc(s.client) + (s.server ? ' · ' + esc(s.server) + ' / ' + esc(s.databaseName || '') : ' · added by hand') + '</div></td>' +
        '<td class="small">' + (s.lat !== null && s.lat !== undefined ? esc(s.placeLabel || (s.lat.toFixed(2) + ', ' + s.lon.toFixed(2))) + ' <button type="button" class="btn btn-link btn-sm p-0" data-m="unplace" data-id="' + s.id + '">clear</button>' : '<span class="text-muted">at its database server</span>') +
          ' <button type="button" class="btn btn-link btn-sm p-0" data-m="place" data-id="' + s.id + '">set…</button></td>' +
        '<td class="small">' + (s.snippet ? '<code class="wt-snippet">' + esc(s.snippet) + '</code> <button type="button" class="btn btn-link btn-sm p-0" data-m="copy" data-id="' + s.id + '">copy</button> · <button type="button" class="btn btn-link btn-sm p-0" data-m="key" data-id="' + s.id + '">new key</button>' : '<span class="text-muted">open this page over https to get the snippet</span>') + '</td>' +
        '<td class="text-end">' + (s.manual ? '<button type="button" class="btn btn-sm btn-outline-danger" data-m="delsite" data-id="' + s.id + '">Remove</button>' : '') + '</td></tr>';
    }).join('');
    body.innerHTML = (M.msg ? '<div class="alert alert-info small" role="status">' + M.msg + '</div>' : '') +
      '<h6>Hit sources</h6>' + (srcRows ? '<div class="table-responsive"><table class="table table-sm align-middle"><tbody>' + srcRows + '</tbody></table></div>' : '<p class="small text-muted">None yet. Add one below.</p>') +
      (M.form ? '<div class="card card-body mb-3"><div class="fw-bold small mb-2">' + esc(M.form.src ? 'Edit ' + M.form.src.name : 'Add: ' + kinds[M.form.kind]) + '</div>' + sourceForm(M.form.kind, M.form.src) + '</div>' :
        '<div class="d-flex flex-wrap gap-2 mb-3">' + Object.keys(kinds).filter(function (k) { return k !== 'beacon' || !c.sources.some(function (s) { return s.kind === 'beacon'; }); }).map(function (k) { return '<button type="button" class="btn btn-sm btn-outline-primary" data-m="add" data-kind="' + k + '">+ ' + esc(kinds[k]) + '</button>'; }).join('') + '</div>') +
      '<h6>Upload a log file</h6><div class="row g-2 align-items-end mb-3"><div class="col-md-5"><input type="file" class="form-control form-control-sm" id="wt-up-file" accept=".log,.txt,.json,.gz,.csv"></div>' +
      '<div class="col-md-4"><select class="form-select form-select-sm" id="wt-up-site" aria-label="Webstore of the log">' + siteOptions('', 'Webstore: by host name in the file') + '</select></div>' +
      '<div class="col-md-3"><button type="button" class="btn btn-sm btn-primary w-100" data-m="upload">Read the file</button></div>' +
      '<div class="col-12 small text-muted">IIS / App Service (W3C), Azure Front Door or Application Gateway (JSON), Apache / nginx (combined); .gz accepted. IIS logs often have no host name: pick the webstore.</div></div>' +
      '<h6 class="d-flex align-items-center gap-2">Webstores <button type="button" class="btn btn-sm btn-outline-secondary" data-m="discover"' + (c.discovering ? ' disabled' : '') + '>⟳ Refresh the list from the client databases</button></h6>' +
      '<div class="small text-muted mb-2">' + (disc ? 'Last refresh ' + esc(ago(disc.atUtc)) + ': ' + esc(disc.found) + ' address(es) in ' + esc(disc.databases) + ' database(s) on ' + esc(disc.servers) + ' server(s), ' + esc(disc.added) + ' new, ' + esc(disc.deactivated) + ' switched off.' +
        (disc.errors.length ? '<details><summary>' + disc.errors.length + ' problem(s)</summary><ul class="mb-0">' + disc.errors.map(function (e) { return '<li>' + esc(e) + '</li>'; }).join('') + '</ul></details>' : '') : 'Not refreshed since the app started.') + '</div>' +
      (siteRows ? '<div class="table-responsive"><table class="table table-sm align-middle"><thead><tr><th>Webstore</th><th>Place on the globe</th><th>Tracking snippet</th><th></th></tr></thead><tbody>' + siteRows + '</tbody></table></div>' : '<p class="small text-muted">No webstore yet.</p>') +
      '<form class="row g-2 align-items-end" id="wt-add-site"><div class="col-md-5"><label class="form-label small">Add a webstore by hand</label><input class="form-control form-control-sm" name="domain" placeholder="www.example.com" maxlength="253"></div>' +
      '<div class="col-md-4"><input class="form-control form-control-sm" name="client" placeholder="Client" maxlength="128" aria-label="Client"></div><div class="col-md-3"><button class="btn btn-sm btn-outline-primary w-100" type="submit">Add</button></div></form>';
  }
  function refreshAll(msg) {
    M.msg = msg || '';
    return loadConfig().then(function () { renderManage(); renderPick(); load(true); });
  }
  function readForm(form) {
    var g = function (n) { var el = form.querySelector('[name="' + n + '"]'); return el ? el.value.trim() : ''; };
    var list = function (s) { return s ? s.split(/[\s,;]+/).filter(Boolean) : null; };
    var kind = form.getAttribute('data-kind');
    var cfg = {};
    if (kind === 'cf') cfg.zones = list(g('zones'));
    if (kind === 'logs') { cfg.containerUrl = g('containerUrl'); cfg.prefix = g('prefix') || null; cfg.siteId = g('siteId') ? +g('siteId') : null; }
    if (kind === 'ga') { cfg.properties = list(g('properties')); cfg.siteId = g('siteId') ? +g('siteId') : null; }
    return { kind: kind, name: g('name'), enabled: form.querySelector('[name="enabled"]').checked, config: cfg, secret: g('secret') || null };
  }

  // ------------------------------------------------------------------ events
  root.addEventListener('click', function (e) {
    var tr = e.target.closest('[data-trust-addr]'); if (tr) { window.VARca.manage({ canEdit: true, addr: tr.getAttribute('data-trust-addr'), onChange: function () { load(true); } }); return; }
    var t = e.target;
    var b;
    if ((b = t.closest('[data-range]'))) { S.range = b.getAttribute('data-range'); save(); buildFilters(); load(false); return; }
    if ((b = t.closest('[data-src]'))) { var k = b.getAttribute('data-src'), i = S.hideSrc.indexOf(k); if (i >= 0) S.hideSrc.splice(i, 1); else S.hideSrc.push(k); save(); buildFilters(); load(false); return; }
    if ((b = t.closest('[data-wpick]'))) {
      var w = b.getAttribute('data-wpick'), sites = D.cfg ? D.cfg.sites : [];
      if (w === 'all') setHide([]);
      if (w === 'none') setHide(sites.map(function (s) { return s.id; }));
      if (w === 'match') { var f = D.pickFind.toLowerCase(); setHide(sites.filter(function (s) { return (s.domain + ' ' + s.client).toLowerCase().indexOf(f) < 0; }).map(function (s) { return s.id; })); }
      return;
    }
    if ((b = t.closest('[data-tab]'))) { openTab(b.getAttribute('data-tab')); return; }
    if ((b = t.closest('[data-fsev]'))) { D.findSev = b.getAttribute('data-fsev'); renderFindings(); return; }
    if ((b = t.closest('.wt-ip'))) { openVisitor(b.getAttribute('data-ip')); return; }
    if (t.closest('[data-wt-idle]')) { S.showIdle = !S.showIdle; renderSide(); return; }
    if ((b = t.closest('.wt-site'))) { var id = +b.getAttribute('data-site'); setHide(D.cfg.sites.filter(function (s) { return s.id !== id; }).map(function (s) { return s.id; })); return; }
    if ((b = t.closest('[data-csv]'))) { b.setAttribute('href', '/api/monitor/web/' + b.getAttribute('data-csv') + '.csv?' + query()); return; }
    if ((b = t.closest('[data-open="manage"]')) || t.closest('#wt-manage-btn')) { e.preventDefault(); M.form = null; M.msg = ''; renderManage(); bootstrap.Modal.getOrCreateInstance($('wt-manage')).show(); return; }
    if ((b = t.closest('[data-base]')) && G.globe) { S.base = b.getAttribute('data-base'); save(); G.globe.setBase(S.base); syncMapButtons(); return; }
    if ((b = t.closest('[data-proj]')) && G.globe) { S.proj = b.getAttribute('data-proj'); save(); G.globe.setProjection(S.proj); syncMapButtons(); return; }
    if ((b = t.closest('[data-mode]'))) { S.mode = b.getAttribute('data-mode'); save(); syncMapButtons(); renderGlobe(); return; }
    if (t.closest('#wt-motion') && G.globe) { S.motion = !(S.motion !== false); save(); G.globe.setMotion(S.motion); syncMapButtons(); return; }
    if (t.closest('#wt-zoom-in') && G.globe) { G.globe.zoomIn(); return; }
    if (t.closest('#wt-zoom-out') && G.globe) { G.globe.zoomOut(); return; }
    if (t.closest('#wt-zoom-fit') && G.globe) { G.fitted = false; renderGlobe(); return; }
    if (t.closest('#wt-refresh')) { loadConfig().then(function () { load(true); }); return; }
    if (t.closest('#wt-help-btn')) { var h = $('wt-help'), open = h.classList.toggle('d-none'); $('wt-help-btn').setAttribute('aria-expanded', String(!open)); return; }
  });
  root.addEventListener('change', function (e) {
    var t = e.target;
    if (t.id === 'wt-metric') { S.metric = t.value; save(); render(); return; }
    if (t.id === 'wt-bots') { S.bots = t.checked; save(); load(false); return; }
    if (t.hasAttribute('data-wsite')) { var id = +t.getAttribute('data-wsite'), h = S.hide.filter(function (x) { return x !== id; }); if (!t.checked) h.push(id); setHide(h); return; }
    if (t.hasAttribute('data-wclient')) {
      var c = t.getAttribute('data-wclient'), ids = D.cfg.sites.filter(function (s) { return s.client === c; }).map(function (s) { return s.id; });
      var h2 = S.hide.filter(function (x) { return ids.indexOf(x) < 0; }); if (!t.checked) h2 = h2.concat(ids); setHide(h2); return;
    }
  });
  root.addEventListener('input', function (e) {
    var t = e.target;
    if (t.id === 'wt-pick-find') { D.pickFind = t.value; renderPick(); return; }
    if (t.id === 'wt-find-q') { D.findFilter = t.value; var p = t.selectionStart; renderFindings(); var n = $('wt-find-q'); n.focus(); n.setSelectionRange(p, p); return; }
    if (t.id === 'wt-vis-q') { D.visFilter = t.value; var p2 = t.selectionStart; renderVisitors(); var n2 = $('wt-vis-q'); n2.focus(); n2.setSelectionRange(p2, p2); return; }
  });

  // management dialog
  var mb = $('wt-manage-body');
  function busyBtn(b, on) { if (b) { b.disabled = on; } }
  mb.addEventListener('click', function (e) {
    var b = e.target.closest('[data-m]'); if (!b) return;
    var m = b.getAttribute('data-m'), id = +b.getAttribute('data-id'), c = D.cfg;
    var src = c.sources.filter(function (s) { return s.id === id; })[0], site = c.sites.filter(function (s) { return s.id === id; })[0];
    if (m === 'add') { M.form = { kind: b.getAttribute('data-kind') }; M.msg = ''; renderManage(); return; }
    if (m === 'edit' && src) { M.form = { kind: src.kind, src: src }; M.msg = ''; renderManage(); return; }
    if (m === 'cancel') { M.form = null; renderManage(); return; }
    if (m === 'test' || m === 'poll') {
      busyBtn(b, true);
      api('/api/monitor/web/sources/' + id + '/' + m, { method: 'POST', vaLabel: m === 'test' ? 'Testing the source' : 'Reading the source' }).then(function (j) {
        refreshAll(m === 'test' ? (j.ok ? '✅ ' : '⚠ ') + esc(j.message) : j.ok ? '✅ Read. ' + esc(num(j.ingested)) + ' requests so far.' + (j.note ? ' ' + esc(j.note) : '') : '⚠ ' + esc(j.error));
      }).catch(function (er) { M.msg = '⚠ ' + esc(er.message); renderManage(); });
      return;
    }
    if (m === 'del' && src) { if (!confirm('Remove the source "' + src.name + '"? The traffic already read stays.')) return; api('/api/monitor/web/sources/' + id, { method: 'DELETE' }).then(function () { refreshAll('Source removed.'); }).catch(function (er) { M.msg = '⚠ ' + esc(er.message); renderManage(); }); return; }
    if (m === 'discover') {
      busyBtn(b, true); b.textContent = 'Reading the client databases…';
      api('/api/monitor/web/discover', { method: 'POST', vaLabel: 'Reading the webstore list from the client databases' }).then(function (r) {
        refreshAll('✅ ' + esc(r.found) + ' webstore address(es) in ' + esc(r.databases) + ' production database(s); ' + esc(r.added) + ' new.' + (r.errors.length ? ' ' + r.errors.length + ' problem(s), see below.' : ''));
      }).catch(function (er) { M.msg = '⚠ ' + esc(er.message); renderManage(); });
      return;
    }
    if (m === 'copy' && site && site.snippet) { (navigator.clipboard ? navigator.clipboard.writeText(site.snippet) : Promise.reject()).then(function () { b.textContent = 'copied'; }, function () { b.textContent = 'select it and copy'; }); return; }
    if (m === 'key' && site) { if (!confirm('Give ' + site.domain + ' a new tracking key? The old snippet stops counting; paste the new one into the store.')) return; api('/api/monitor/web/sites/' + id, jsonInit('PUT', { newKey: true })).then(function () { refreshAll('New key for ' + esc(site.domain) + '.'); }); return; }
    if (m === 'unplace' && site) { api('/api/monitor/web/sites/' + id, jsonInit('PUT', { clearPlace: true })).then(function () { refreshAll(''); }); return; }
    if (m === 'place' && site) {
      var v = prompt('Where is ' + site.domain + ' hosted? Type "latitude, longitude, name", e.g. 52.37, 4.90, Azure West Europe', site.lat !== null && site.lat !== undefined ? site.lat + ', ' + site.lon + ', ' + (site.placeLabel || '') : '');
      if (!v) return;
      var p = v.split(','), lat = parseFloat(p[0]), lon = parseFloat(p[1]);
      if (isNaN(lat) || isNaN(lon)) { alert('Type two numbers: latitude, longitude.'); return; }
      api('/api/monitor/web/sites/' + id, jsonInit('PUT', { lat: lat, lon: lon, placeLabel: p.slice(2).join(',').trim() })).then(function () { refreshAll('Place saved.'); }).catch(function (er) { M.msg = '⚠ ' + esc(er.message); renderManage(); });
      return;
    }
    if (m === 'delsite' && site) { if (!confirm('Remove ' + site.domain + '?')) return; api('/api/monitor/web/sites/' + id, { method: 'DELETE' }).then(function () { refreshAll('Removed.'); }).catch(function (er) { M.msg = '⚠ ' + esc(er.message); renderManage(); }); return; }
    if (m === 'upload') {
      var file = $('wt-up-file').files[0]; if (!file) { M.msg = 'Choose a file first.'; renderManage(); return; }
      var sid = $('wt-up-site').value;
      busyBtn(b, true); b.textContent = 'Reading…';
      api('/api/monitor/web/logs/upload?name=' + encodeURIComponent(file.name) + (sid ? '&siteId=' + sid : ''), { method: 'POST', body: file, headers: { 'Content-Type': 'application/octet-stream' }, vaLabel: 'Reading the log file' }).then(function (r) {
        refreshAll('✅ ' + esc(num(r.lines)) + ' line(s) read, ' + esc(num(r.stored)) + ' request(s) stored' + (r.skipped ? ', ' + esc(num(r.skipped)) + ' for hosts that are not a registered webstore' : '') + (r.unreadable ? ', ' + esc(num(r.unreadable)) + ' unreadable' : '') + '.' +
          (r.hint ? ' ' + esc(r.hint) : '') + (r.unmatched && r.unmatched.length ? ' Other hosts: ' + r.unmatched.slice(0, 5).map(function (u) { return esc(u.host) + ' (' + esc(num(u.requests)) + ')'; }).join(', ') : ''));
      }).catch(function (er) { M.msg = '⚠ ' + esc(er.message); renderManage(); });
    }
  });
  mb.addEventListener('submit', function (e) {
    e.preventDefault();
    var form = e.target;
    if (form.id === 'wt-add-site') {
      var d = form.querySelector('[name="domain"]').value.trim(), c = form.querySelector('[name="client"]').value.trim();
      api('/api/monitor/web/sites', jsonInit('POST', { domain: d, client: c })).then(function () { refreshAll('Added ' + esc(d) + '.'); }).catch(function (er) { M.msg = '⚠ ' + esc(er.message); renderManage(); });
      return;
    }
    if (!form.classList.contains('wt-form')) return;
    var body = readForm(form), id = form.getAttribute('data-id');
    api(id ? '/api/monitor/web/sources/' + id : '/api/monitor/web/sources', jsonInit(id ? 'PUT' : 'POST', body)).then(function () {
      M.form = null; refreshAll('✅ Saved. ' + (body.kind === 'beacon' ? 'Paste each webstore\'s snippet (below) into its pages.' : 'It is read within a minute; use Test to check it now.'));
    }).catch(function (er) { M.msg = '⚠ ' + esc(er.message); renderManage(); });
  });

  // ------------------------------------------------------------------ audit report: one self-contained HTML file of what the page shows
  function auditReport() {
    var d = D.data; if (!d) { alert('Nothing loaded yet.'); return; }
    var t = d.totals;
    function tb(head, rows) { return rows.length ? '<table><thead><tr>' + head.map(function (h) { return '<th>' + esc(h) + '</th>'; }).join('') + '</tr></thead><tbody>' + rows.map(function (r) { return '<tr>' + r.map(function (c) { return '<td>' + esc(c) + '</td>'; }).join('') + '</tr>'; }).join('') + '</tbody></table>' : '<p class="m">None.</p>'; }
    var shown = d.sites.filter(function (s) { return S.hide.indexOf(s.id) < 0; });
    var srcs = SOURCES.filter(function (x) { return S.hideSrc.indexOf(x.k) < 0; }).map(function (x) { return x.n; });
    var html = '<!DOCTYPE html><html lang="en"><head><meta charset="utf-8"><title>Website traffic report</title><style>' +
      'body{font:14px/1.45 Segoe UI,Arial,sans-serif;color:#111;margin:24px;max-width:1200px}h1{font-size:22px;margin:0 0 4px}h2{font-size:16px;margin:22px 0 6px;border-bottom:1px solid #ccc;padding-bottom:3px}' +
      'table{border-collapse:collapse;width:100%;font-size:12px}th,td{border:1px solid #ddd;padding:3px 6px;text-align:left;vertical-align:top}th{background:#f2f2f2}.m{color:#555}.k{display:inline-block;margin:0 18px 8px 0}.k b{display:block;font-size:18px}' +
      '.sev-critical,.sev-high{color:#a40000;font-weight:600}</style></head><body>' +
      '<h1>Website traffic report</h1><div class="m">Period: ' + esc(new Date(d.fromUtc).toLocaleString()) + ' – ' + esc(new Date(d.toUtc).toLocaleString()) + ' (' + esc(rangeWords()) + ') · generated ' + esc(new Date().toLocaleString()) + ' by VishAi</div>' +
      '<p>Webstores included: ' + esc(shown.map(function (s) { return s.domain; }).join(', ') || 'none') + '<br>Sources: ' + esc(srcs.join(', ')) + ' · bots ' + (S.bots ? 'included' : 'left out') + '</p>' +
      '<h2>Summary</h2>' + [['Visitors', num(t.visitors)], ['Requests', num(t.req)], ['Data sent', bytes(t.bytes)], ['Client errors (4xx)', num(t.err4)], ['Server errors (5xx)', num(t.err5)], ['Blocked by the firewall', num(t.blocked)], ['Attack requests', num(t.attacks)], ['Findings', String(d.findings.length)]]
        .map(function (k) { return '<span class="k">' + esc(k[0]) + '<b>' + esc(k[1]) + '</b></span>'; }).join('') +
      '<h2>Webstores</h2>' + tb(['Webstore', 'Client', 'Database', 'Hosted at', 'Visitors', 'Requests', 'Errors', 'Blocked', 'Attacks'], shown.map(function (s) { var w = siteWhere(s); return [s.domain, s.client, s.database || '', w ? w.label : 'unknown', num(s.totals.visitors), num(s.totals.req), num(s.totals.err4 + s.totals.err5), num(s.totals.blocked), num(s.totals.attacks)]; })) +
      '<h2>Countries per webstore</h2>' + tb(['Webstore', 'Country', 'Top cities', 'Visitors', 'Requests', 'Attacks', 'Blocked'], domainCountries().map(function (r) { return [siteName(r.siteId), countryName(r.iso), Object.keys(r.cities).slice(0, 3).join(', '), num(r.visitors), num(r.req), num(r.attacks), num(r.blocked)]; })) +
      '<h2>Visitors (busiest 300)</h2>' + tb(['Address', 'Place', 'Browser', 'Webstore', 'Requests', 'Errors', 'Sign-in POSTs', 'Checkout POSTs', 'Attacks', 'Blocked', 'First seen', 'Last seen'], d.visitors.map(function (v) { var x = v.totals; return [v.ip, v.placeLabel || countryName(v.iso), v.agent + (v.bot ? ' (bot)' : ''), siteName(v.siteId), num(x.req), num(x.err4 + x.err5), num(x.logins), num(x.checkouts), num(x.attacks), num(x.blocked), new Date(v.firstUtc).toLocaleString(), new Date(v.lastUtc).toLocaleString()]; })) +
      '<h2>Pages</h2>' + tb(['Webstore', 'Page', 'Requests', 'Visitors', 'Errors', 'Attacks'], d.pages.map(function (p) { return [siteName(p.siteId), p.path, num(p.req), num(p.visitors), num(p.errors), num(p.attacks)]; })) +
      '<h2>Security findings</h2>' + (d.findings.length ? '<table><thead><tr><th>Severity</th><th>Finding</th><th>Address / place</th><th>Webstore</th><th>First – last seen</th><th>Count</th><th>Reference</th></tr></thead><tbody>' + d.findings.map(function (f) {
          return '<tr><td class="sev-' + esc(f.severity) + '">' + esc(f.severity) + '</td><td><b>' + esc(f.title) + '</b><br>' + esc(f.detail) + (f.evidence && f.evidence.length ? '<br><code>' + f.evidence.map(esc).join('<br>') + '</code>' : '') + '<br><i>' + esc(f.advice) + '</i></td><td>' + esc((f.ip || '') + ' ' + (f.placeLabel || countryName(f.iso))) + '</td><td>' + esc(f.domain || '') + '</td><td>' + esc(new Date(f.firstUtc).toLocaleString() + ' – ' + new Date(f.lastUtc).toLocaleString()) + '</td><td>' + esc(f.count) + '</td><td>' + esc(f.tag) + '</td></tr>'; }).join('') + '</tbody></table>' : '<p>No attack, abuse or phishing sign in this period.</p>') +
      '<h2>Suspicious requests</h2>' + tb(['When', 'Level', 'Kind', 'Address', 'Webstore', 'Request', 'Status', 'Count', 'Why'], d.events.map(function (e) { return [new Date(e.utc).toLocaleString(), e.severity, e.kind, e.ip + (e.iso ? ' ' + e.iso : ''), siteName(e.siteId) || e.host, e.method + ' ' + e.path + (e.query ? '?' + e.query : ''), e.status || '', e.count, e.detail]; })) +
      '<h2>How this was measured</h2><p class="m">Webstores are the active WebStore domains of every production (wbst_&lt;client&gt;_pr) database, read every few hours. Visits come only from the connected sources (' + esc(srcs.join(', ')) + '): ' +
      'Cloudflare analytics and firewall events, the web servers\' access logs, the VishAi tracking script on the store pages, and Google Analytics (no addresses). Places come from an offline IP table; a webstore is drawn where its domain is hosted (a CDN edge when it sits behind one). ' +
      'VishAi itself sends no requests to the webstores, so nothing here is its own traffic. Query values are shown to administrators only.</p></body></html>';
    var a = document.createElement('a');
    a.href = URL.createObjectURL(new Blob([html], { type: 'text/html' }));
    a.download = 'website-traffic-report-' + S.range + '-' + new Date().toISOString().slice(0, 16).replace(/[:T]/g, '') + '.html';
    document.body.appendChild(a); a.click(); setTimeout(function () { URL.revokeObjectURL(a.href); a.remove(); }, 1000);
  }
  $('wt-audit-btn').addEventListener('click', auditReport);

  // ------------------------------------------------------------------ start
  buildFilters();
  openTab(S.tab);
  loadWorld().catch(function () { }).then(loadConfig).then(function () { buildFilters(); load(false); schedule(); }).catch(function (e) {
    $('wt-notices').innerHTML = '<div class="alert alert-warning small">Could not load the page settings: ' + esc(e.message) + '</div>';
  });
  document.addEventListener('visibilitychange', function () { if (!document.hidden && D.cfg) load(false); });
})();
