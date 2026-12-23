/* VishAi Mobile (PWA). One page, hash routes: #/home #/alerts #/servers #/server/<id> #/ask #/more.
 * The phone only talks to this server's API. Every fix is previewed, confirmed and then RUN BY THE SERVER, which holds the VPN and the SQL logins. */
(function () {
  'use strict';
  var HDR = { 'X-VishAi-Request': '1' };
  var $ = function (s, r) { return (r || document).querySelector(s); };
  var view = $('#m-view'), sheet = $('#m-sheet'), sheetBody = $('#m-sheet-body'), titleEl = $('#m-title');
  var isAdmin = window.VA.role === 'Admin', perms = (window.VA.perms || '').split(',');
  var canAct = isAdmin || perms.indexOf('monitor.actions') >= 0;
  var canAlert = isAdmin || perms.indexOf('monitor.alerts') >= 0 || window.VA.role === 'Operator';
  var canServers = isAdmin || perms.indexOf('servers.manage') >= 0;
  var S = { fleet: null, alerts: [], alertFilter: 'active', serverQ: '', serverFilter: '', timer: null, installEvt: null, ask: null, loadedAt: 0 };

  function esc(s) { return String(s === null || s === undefined ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function num(v) { return v === null || v === undefined || v === '' || isNaN(Number(v)) ? null : Number(v); }
  function ago(iso) { if (!iso) return ''; var s = (Date.now() - Date.parse(/Z|[+-]\d\d:?\d\d$/.test(iso) ? iso : iso + 'Z')) / 1000; if (s < 60) return 'just now'; if (s < 3600) return Math.round(s / 60) + ' min ago'; if (s < 86400) return Math.round(s / 3600) + ' h ago'; return Math.round(s / 86400) + ' d ago'; }
  function toast(t) { var el = $('#m-toast'); el.textContent = t; el.classList.remove('d-none'); clearTimeout(toast.t); toast.t = setTimeout(function () { el.classList.add('d-none'); }, 2600); }

  async function api(path, body, method) {
    var opt = { credentials: 'same-origin', headers: Object.assign({}, HDR, body === undefined ? {} : { 'Content-Type': 'application/json' }) };
    if (body !== undefined) { opt.method = method || 'POST'; opt.body = JSON.stringify(body); }
    var r = await fetch('/api/monitor' + path, opt);
    if (r.redirected && /\/Login/i.test(r.url)) { location.href = '/Login?ReturnUrl=/m'; throw new Error('Signed out'); }
    var d = null; try { d = await r.json(); } catch (e) { /* not json */ }
    if (!r.ok) throw new Error((d && (d.error || d.title)) || (r.status === 403 ? 'Your account does not allow this.' : r.status + ' ' + r.statusText));
    return d;
  }

  // ------------------------------------------------------------------ sheet
  function openSheet(html) { sheetBody.innerHTML = html; sheet.classList.remove('d-none'); document.body.style.overflow = 'hidden'; }
  function closeSheet() { sheet.classList.add('d-none'); document.body.style.overflow = ''; sheetBody.innerHTML = ''; }
  sheet.addEventListener('click', function (e) { if (e.target.closest('[data-close]')) closeSheet(); });
  document.addEventListener('keydown', function (e) { if (e.key === 'Escape' && !sheet.classList.contains('d-none')) closeSheet(); });

  // ------------------------------------------------------------------ data
  async function loadFleet() { S.fleet = await api('/fleet'); S.loadedAt = Date.now(); }
  async function loadAlerts() {
    S.alerts = await api('/alerts?state=' + S.alertFilter + '&take=60');
    var s = await api('/alerts/summary'); var n = (s.crit || 0) + (s.warn || 0), b = $('#m-badge');
    b.textContent = n > 99 ? '99+' : n; b.classList.toggle('d-none', n === 0);
    try { if ('setAppBadge' in navigator) navigator.setAppBadge(n); } catch (e) { /* not supported */ }
  }
  function byState(items) { var c = { ok: 0, warn: 0, crit: 0, offline: 0 }; items.forEach(function (s) { if (c[s.state] !== undefined) c[s.state]++; }); return c; }
  function mem(s) { var m = s.metrics || {}; return num(m.mem_used_pct) !== null ? num(m.mem_used_pct) : num(m.os_mem_used_pct) !== null ? num(m.os_mem_used_pct) : num(m.memory_pct); }
  function bar(v, warn, crit) { v = num(v); if (v === null) return '<div class="m-bar"></div>'; return '<div class="m-bar"><i class="' + (v >= crit ? 'crit' : v >= warn ? 'warn' : '') + '" style="width:' + Math.min(100, v) + '%"></i></div>'; }

  // ------------------------------------------------------------------ views
  function alertCard(a) {
    return '<div class="m-card tap" data-alert="' + a.id + '"><div class="m-row"><div class="m-sev ' + esc(a.severity) + '"></div><div class="m-grow"><div class="m-t">' + esc(a.title) + '</div>' +
      '<div class="m-s m-clip">' + esc(a.targetName) + ' · ' + esc(ago(a.openedUtc)) + (a.ackedUtc ? ' · acknowledged' : '') + (a.clearedUtc ? ' · cleared' : '') + '</div></div><div class="m-s">›</div></div></div>';
  }

  function home() {
    titleEl.textContent = 'Home';
    var f = S.fleet || { items: [] }, c = byState(f.items), act = S.alerts.filter(function (a) { return !a.ackedUtc && !a.clearedUtc; }).slice(0, 5);
    view.innerHTML = '<div class="m-stats"><div class="m-stat ok"><b>' + c.ok + '</b><small>Healthy</small></div><div class="m-stat warn"><b>' + c.warn + '</b><small>Warning</small></div><div class="m-stat crit"><b>' + c.crit + '</b><small>Critical</small></div><div class="m-stat off"><b>' + c.offline + '</b><small>Unreachable</small></div></div>' +
      '<div class="m-h"><span>Needs attention</span><a href="#/alerts">All alerts ›</a></div>' + (act.length ? act.map(alertCard).join('') : '<div class="m-card m-empty">Nothing needs attention 🎉</div>') +
      '<div class="m-h"><span>Quick actions</span></div><div class="m-btns"><a class="m-btn alt" href="#/ask" style="text-decoration:none;text-align:center">🤖 Ask VishAI</a><a class="m-btn alt" href="#/servers" style="text-decoration:none;text-align:center">🗄️ Servers</a>' +
      (canServers ? '<button class="m-btn alt" data-conncheck>🔌 Check all connections</button>' : '') + '</div>' +
      '<div class="m-s" style="text-align:center;margin-top:1rem">Updated ' + (S.loadedAt ? ago(new Date(S.loadedAt).toISOString()) : '–') + ' · pull ⟳ to refresh</div>';
  }

  function alerts() {
    titleEl.textContent = 'Alerts';
    var chips = [['active', 'Active'], ['acked', 'Acknowledged'], ['cleared', 'Cleared'], ['resolved', 'Resolved']].map(function (x) { return '<button class="m-chip' + (S.alertFilter === x[0] ? ' on' : '') + '" data-af="' + x[0] + '">' + x[1] + '</button>'; }).join('');
    view.innerHTML = '<div class="m-chips">' + chips + '</div>' + (canAlert && S.alertFilter === 'active' && S.alerts.length ? '<div class="m-btns" style="margin:0 0 .6rem"><button class="m-btn alt sm" data-ack-all>Acknowledge all</button><button class="m-btn alt sm" data-clear-all>Clear all</button></div>' : '') +
      (S.alerts.length ? S.alerts.map(alertCard).join('') : '<div class="m-card m-empty">Nothing here 🎉</div>');
  }

  function servers() {
    titleEl.textContent = 'Servers';
    var f = S.fleet || { items: [] }, q = S.serverQ.toLowerCase(), th = f.thresholds || {};
    var list = f.items.filter(function (s) { return (!S.serverFilter || (S.serverFilter === 'problem' ? s.state !== 'ok' : s.state === S.serverFilter)) && (!q || (s.name + ' ' + s.group).toLowerCase().indexOf(q) >= 0); })
      .sort(function (a, b) { var o = { offline: 4, crit: 3, warn: 2, ok: 1 }; return (o[b.state] || 0) - (o[a.state] || 0) || a.name.localeCompare(b.name); });
    view.innerHTML = '<input class="m-input" id="m-sq" type="search" placeholder="Search servers…" value="' + esc(S.serverQ) + '">' +
      '<div class="m-chips">' + [['', 'All'], ['problem', 'Problems'], ['crit', 'Critical'], ['offline', 'Unreachable'], ['ok', 'Healthy']].map(function (x) { return '<button class="m-chip' + (S.serverFilter === x[0] ? ' on' : '') + '" data-sf="' + x[0] + '">' + x[1] + '</button>'; }).join('') + '</div>' +
      (list.length ? list.map(function (s) {
        var m = s.metrics || {}, a = (f.alerts || {})[s.id] || {}, n = (a.warn || 0) + (a.crit || 0);
        return '<div class="m-card tap" data-server="' + s.id + '"><div class="m-row"><div class="m-sev ' + esc(s.state) + '"></div><div class="m-grow"><div class="m-t m-clip">' + esc(s.name) + '</div><div class="m-s m-clip">' + esc(s.group || '') + ' · ' + esc(s.platform || '') + (n ? ' · 🔔 ' + n : '') + '</div>' +
          (s.state === 'offline' ? '<div class="m-s text-danger">' + esc((s.error || 'Unreachable').slice(0, 90)) + '</div>' : '<div class="row g-2" style="margin-top:.3rem"><div class="col-6"><div class="m-s">CPU ' + (num(m.cpu_pct) !== null ? Math.round(m.cpu_pct) + '%' : '–') + '</div>' + bar(m.cpu_pct, th.cpuWarn || 80, th.cpuCrit || 95) + '</div><div class="col-6"><div class="m-s">Memory ' + (mem(s) !== null ? Math.round(mem(s)) + '%' : '–') + '</div>' + bar(mem(s), th.osMemWarn || 85, th.osMemCrit || 95) + '</div></div>') + '</div></div></div>';
      }).join('') : '<div class="m-card m-empty">No servers match.</div>');
  }

  function more() {
    titleEl.textContent = 'More';
    var dark = document.documentElement.getAttribute('data-bs-theme') === 'dark';
    view.innerHTML = '<div class="m-card"><div class="m-t">' + esc(window.VA.user) + '</div><div class="m-s">' + esc(window.VA.role) + (S.loadedAt ? ' · data from ' + new Date(S.loadedAt).toLocaleTimeString() : '') + '</div></div>' +
      '<div class="m-card"><div class="m-install"><div class="m-grow"><div class="m-t">Install this app</div><div class="m-s" id="m-install-hint">Add VishAi to your home screen to open it like an app.</div></div><button class="m-btn sm" id="m-install" hidden>Install</button></div></div>' +
      (canServers ? '<div class="m-card tap" data-conncheck><div class="m-t">🔌 Check all SQL connections</div><div class="m-s">Tests every registered server from the server and shows what failed and why.</div></div>' : '') +
      '<div class="m-card tap" data-theme><div class="m-t">' + (dark ? '☀️ Light theme' : '🌙 Dark theme') + '</div></div>' +
      '<a class="m-card tap d-block text-decoration-none" style="color:inherit" href="/Dashboard"><div class="m-t">🖥️ Open the full console</div><div class="m-s">The desktop site: reports, backups, DBA tools.</div></a>' +
      '<div class="m-card tap" data-logout><div class="m-t text-danger">Sign out</div></div>' +
      '<div class="m-note">🔒 This app never connects to your SQL servers. It sends requests to the VishAi server, which runs them over its own VPN and logs every action.</div>';
    refreshInstall();
  }
  function refreshInstall() {
    var b = $('#m-install'), h = $('#m-install-hint'); if (!b) return;
    var standalone = window.matchMedia('(display-mode: standalone)').matches || navigator.standalone;
    if (standalone) { h.textContent = 'Installed ✔ You are using the app.'; return; }
    if (S.installEvt) { b.hidden = false; return; }
    var ios = /iphone|ipad|ipod/i.test(navigator.userAgent);
    h.textContent = ios ? 'On iPhone/iPad: tap Share, then “Add to Home Screen”.' : 'In your browser menu choose “Install app” or “Add to Home screen”. It needs HTTPS.';
  }
  window.addEventListener('beforeinstallprompt', function (e) { e.preventDefault(); S.installEvt = e; refreshInstall(); });

  function ask() {
    titleEl.textContent = 'VishAI';
    view.innerHTML = '<div id="m-ask-host"></div>';
    S.ask = VishAiChat.mount($('#m-ask-host'), { getPage: function () { return { path: '/m', title: 'VishAi Mobile', heading: null, serverId: null, selection: null }; }, onUnavailable: function (e) { $('#m-ask-host').innerHTML = '<div class="m-empty">VishAI is not available for your account.<br><small>' + esc(e.message) + '</small></div>'; } });
    var q = sessionStorage.getItem('m-ask'); if (q) { sessionStorage.removeItem('m-ask'); setTimeout(function () { S.ask.ask(q); }, 600); }
  }

  // ------------------------------------------------------------------ run an action on the server (preview -> confirm -> run -> result)
  async function actionFlow(targetId, key, values, title, explain) {
    openSheet('<h6 class="mb-1">' + esc(title) + '</h6><div class="m-s">' + esc(explain || '') + '</div><div class="m-note">Runs on the server, not on your phone.</div><div id="m-act"><div class="m-empty"><span class="spinner-border spinner-border-sm"></span> Preparing…</div></div>');
    var box = $('#m-act');
    try {
      var cat = await api('/actions?targetId=' + targetId);
      var pv = await api('/actions/preview', { targetId: targetId, key: key, values: values || {}, database: (values || {}).database || null, confirm: false, confirmName: null });
      if (pv.error) { box.innerHTML = '<div class="m-note text-danger">' + esc(pv.error) + '</div><div class="m-btns"><button class="m-btn alt" data-close>Close</button></div>'; return; }
      var def = (cat.actions || []).filter(function (a) { return a.key === key; })[0] || {}, disrupt = !!def.destructive;
      box.innerHTML = '<div class="m-s" style="margin:.4rem 0 .2rem">T-SQL that will run on <b>' + esc(cat.serverName) + '</b></div><pre class="m-sql">' + esc(pv.sql) + '</pre>' +
        (pv.warnings || []).map(function (w) { return '<div class="m-note">⚠ ' + esc(w) + '</div>'; }).join('') +
        (cat.allowChanges ? '<label class="d-flex gap-2 align-items-start m-s" style="margin:.5rem 0"><input type="checkbox" id="m-rev" style="margin-top:3px"><span>I reviewed the SQL and want the server to run it on <b>' + esc(cat.serverName) + '</b></span></label>' +
          (disrupt ? '<div class="m-s">Disruptive. Type the server name to confirm:</div><input class="m-input" id="m-typed" autocomplete="off" placeholder="' + esc(cat.serverName) + '">' : '') +
          '<div class="m-btns"><button class="m-btn alt" data-close>Cancel</button><button class="m-btn go" id="m-run" disabled>▶ Run on server</button></div>'
          : '<div class="m-note text-danger">Changes are switched off for this server. An administrator can allow them on the Databases page.</div><div class="m-btns"><button class="m-btn alt" data-close>Close</button></div>');
      if (!cat.allowChanges) return;
      var upd = function () { $('#m-run').disabled = !($('#m-rev').checked && (!disrupt || ($('#m-typed').value || '').trim() === cat.serverName)); };
      $('#m-rev').addEventListener('change', upd); if (disrupt) $('#m-typed').addEventListener('input', upd);
      $('#m-run').addEventListener('click', async function () {
        this.disabled = true; this.textContent = 'Sending to server…';
        try {
          var r = await api('/actions/run', { targetId: targetId, key: key, values: values || {}, database: (values || {}).database || null, confirm: true, confirmName: ($('#m-typed') || {}).value || null });
          if (r.error || r.blocked) { box.insertAdjacentHTML('beforeend', '<div class="m-note text-danger">' + esc(r.error || r.blocked) + '</div>'); return; }
          await follow(r.runId, box);
        } catch (e) { box.insertAdjacentHTML('beforeend', '<div class="m-note text-danger">' + esc(e.message) + '</div>'); }
      });
    } catch (e) { box.innerHTML = '<div class="m-note text-danger">' + esc(e.message) + '</div><div class="m-btns"><button class="m-btn alt" data-close>Close</button></div>'; }
  }
  async function follow(runId, box) {
    for (var i = 0; i < 200; i++) {
      var r = await api('/actions/run/' + runId), done = r.status === 'Succeeded' || r.status === 'Failed';
      box.innerHTML = '<div class="m-card"><div class="m-t">' + (done ? (r.status === 'Succeeded' ? '✅ Succeeded' : '❌ Failed') : '<span class="spinner-border spinner-border-sm"></span> Running on the server…') + '</div>' +
        '<div class="m-s">' + esc(r.summary || '') + (done ? ' · ' + (r.durationMs / 1000).toFixed(1) + ' s' : '') + '</div>' + (r.error ? '<div class="text-danger m-s">' + esc(r.error) + '</div>' : '') +
        (r.messages ? '<pre class="m-sql" style="margin-top:.4rem">' + esc(String(r.messages).slice(0, 2500)) + '</pre>' : '') + '</div>' + (done ? '<div class="m-btns"><button class="m-btn" data-close>Done</button></div>' : '<div class="m-s">You can close this: it keeps running.</div>');
      if (done) { refresh(true); return; }
      await new Promise(function (res) { setTimeout(res, 1500); });
    }
  }

  // ------------------------------------------------------------------ alert sheet + one-click fix
  function alertSheet(id) {
    var a = S.alerts.filter(function (x) { return x.id === id; })[0]; if (!a) return;
    openSheet('<div class="m-row"><div class="m-sev ' + esc(a.severity) + '"></div><div class="m-grow"><h6 class="mb-1">' + esc(a.title) + '</h6><div class="m-s">' + esc(a.targetName) + ' · opened ' + esc(ago(a.openedUtc)) + ' · seen ' + esc(ago(a.lastSeenUtc)) + (a.occurrences > 1 ? ' · ' + a.occurrences + '×' : '') + '</div></div></div>' +
      '<p class="m-s" style="margin:.6rem 0">' + esc(a.detail || '') + '</p><div id="m-fixbox"></div>' +
      '<div class="m-btns">' + (canAct && !a.closedUtc ? '<button class="m-btn go" data-fix="' + a.id + '">⚡ Fix it</button>' : '') +
      (canAlert && !a.ackedUtc && !a.closedUtc ? '<button class="m-btn alt" data-ack="' + a.id + '">Acknowledge</button>' : '') +
      (canAlert && !a.closedUtc ? (a.clearedUtc ? '<button class="m-btn alt" data-restore="' + a.id + '">Restore</button>' : '<button class="m-btn alt" data-clear="' + a.id + '">Clear</button>') : '') +
      '<button class="m-btn alt" data-askalert="' + a.id + '">🤖 Ask VishAI</button><button class="m-btn alt" data-close>Close</button></div>');
  }
  async function fixAlert(id) {
    var a = S.alerts.filter(function (x) { return x.id === id; })[0]; var box = $('#m-fixbox'); box.innerHTML = '<div class="m-empty"><span class="spinner-border spinner-border-sm"></span> Finding the right fix on the server…</div>';
    try {
      var f = await api('/fix/' + id);
      if (f.type === 'none') { box.innerHTML = '<div class="m-note"><b>' + esc(f.title) + '</b><br>' + esc(f.explain || '') + '</div>'; return; }
      if (f.type === 'kill') {
        box.innerHTML = '<div class="m-note"><b>' + esc(f.title) + '</b><br>' + esc(f.explain || '') + '</div><div class="m-btns"><button class="m-btn danger" id="m-kill">Kill session ' + f.sessionId + ' (run on server)</button></div>';
        $('#m-kill').addEventListener('click', async function () { this.disabled = true; try { var r = await api('/kill', { targetId: a.targetId, sessionId: f.sessionId }); box.innerHTML = '<div class="m-note">' + (r.changed ? '✅ Session ended. The alert clears once the problem is gone.' : '⚠ ' + esc(r.blocked || r.error || 'Nothing changed.')) + '</div>'; refresh(true); } catch (e) { box.innerHTML = '<div class="m-note text-danger">' + esc(e.message) + '</div>'; } });
        return;
      }
      actionFlow(a.targetId, f.actionKey, f.values || {}, f.title, f.explain);
    } catch (e) { box.innerHTML = '<div class="m-note text-danger">' + esc(e.message) + '</div>'; }
  }

  // ------------------------------------------------------------------ server sheet + jobs
  function serverSheet(id) {
    var s = (S.fleet.items || []).filter(function (x) { return x.id === id; })[0]; if (!s) return;
    var m = s.metrics || {};
    openSheet('<div class="m-row"><div class="m-sev ' + esc(s.state) + '"></div><div class="m-grow"><h6 class="mb-0">' + esc(s.name) + '</h6><div class="m-s">' + esc(s.platform || '') + ' · ' + esc(s.group || '') + ' · polled ' + esc(ago(s.lastPolledUtc)) + '</div></div></div>' +
      (s.state === 'offline' ? '<div class="m-note text-danger">' + esc(s.error || 'Unreachable') + '</div>' :
        '<div class="m-kv"><div><b>' + (num(m.cpu_pct) !== null ? Math.round(m.cpu_pct) + '%' : '–') + '</b><small>CPU</small></div><div><b>' + (mem(s) !== null ? Math.round(mem(s)) + '%' : '–') + '</b><small>Memory</small></div><div><b>' + (num(m.rpm) !== null ? Math.round(m.rpm).toLocaleString() : '–') + '</b><small>Req/min</small></div>' +
        '<div><b>' + (num(m.user_sessions) !== null ? m.user_sessions : '–') + '</b><small>Sessions</small></div><div><b>' + (num(m.blocked_requests) || 0) + '</b><small>Blocked</small></div><div><b>' + (num(m.min_disk_free_pct) !== null ? Math.round(m.min_disk_free_pct) + '%' : '–') + '</b><small>Disk free</small></div></div>') +
      ((s.findings || []).length ? '<div class="m-h" style="margin-top:.4rem">Findings</div>' + s.findings.map(function (f) { return '<div class="m-s" style="margin:.15rem 0">' + (f.severity >= 2 ? '🔴' : '🟠') + ' ' + esc(f.title) + '</div>'; }).join('') : '') +
      '<div class="m-btns">' + (canAct && s.state !== 'offline' && s.platform && s.platform !== 'Azure SQL Database' ? '<button class="m-btn alt" data-jobs="' + s.id + '">🗓 SQL jobs</button>' : '') + '<button class="m-btn alt" data-askserver="' + s.id + '">🤖 Ask VishAI</button><button class="m-btn alt" data-close>Close</button></div><div id="m-jobs"></div>');
  }
  async function jobs(id) {
    var box = $('#m-jobs'); box.innerHTML = '<div class="m-empty"><span class="spinner-border spinner-border-sm"></span> Reading jobs from the server…</div>';
    try {
      var p = await api('/panel?targetId=' + id + '&panel=agentJobsFull');
      if (p.error) { box.innerHTML = '<div class="m-note text-danger">' + esc(p.error) + '</div>'; return; }
      if (p.notApplicable) { box.innerHTML = '<div class="m-note">' + esc(p.notApplicable) + '</div>'; return; }
      var cols = p.data.columns, rows = p.data.rows.map(function (r) { var o = {}; cols.forEach(function (c, i) { o[c] = r[i]; }); return o; });
      box.innerHTML = '<div class="m-h">SQL Agent jobs (' + rows.length + ')</div>' + (rows.length ? rows.map(function (j) {
        return '<div class="m-card"><div class="m-row"><div class="m-grow"><div class="m-t m-clip">' + esc(j.job_name) + '</div><div class="m-s">' + esc(j.status || '') + (j.last_run ? ' · last ' + esc(ago(String(j.last_run).replace(' ', 'T'))) : '') + (j.enabled ? '' : ' · disabled') + '</div></div>' +
          '<button class="m-btn sm" data-runjob="' + esc(j.job_name) + '" data-jobserver="' + id + '"' + (j.status === 'Running' ? ' disabled' : '') + '>▶ Run</button></div></div>';
      }).join('') : '<div class="m-empty">No jobs.</div>');
    } catch (e) { box.innerHTML = '<div class="m-note text-danger">' + esc(e.message) + '</div>'; }
  }

  async function connCheck() {
    openSheet('<h6>Checking every connection…</h6><div class="m-note">The server tests each registered SQL connection. This can take up to half a minute.</div><div id="m-cc"><div class="m-empty"><span class="spinner-border spinner-border-sm"></span></div></div>');
    try {
      var out = await api('/connections/check', { ids: [] }), bad = out.filter(function (r) { return !r.ok; });
      $('#m-cc').innerHTML = '<div class="m-card"><b>' + (out.length - bad.length) + '</b> connected · <b class="' + (bad.length ? 'text-danger' : '') + '">' + bad.length + '</b> failed</div>' +
        out.map(function (r) { return '<div class="m-card"><div class="m-row"><div class="m-sev ' + (r.ok ? 'ok' : 'crit') + '"></div><div class="m-grow"><div class="m-t m-clip">' + esc(r.name) + '</div><div class="m-s">' + (r.ok ? 'Connected · ' + (r.connectMs + r.queryMs) + ' ms' : esc(r.message)) + '</div></div></div></div>'; }).join('') + '<div class="m-btns"><button class="m-btn alt" data-close>Close</button></div>';
    } catch (e) { $('#m-cc').innerHTML = '<div class="m-note text-danger">' + esc(e.message) + '</div>'; }
  }

  // ------------------------------------------------------------------ events
  document.addEventListener('click', async function (e) {
    var t;
    if ((t = e.target.closest('[data-alert]'))) return alertSheet(Number(t.getAttribute('data-alert')));
    if ((t = e.target.closest('[data-server]'))) return serverSheet(Number(t.getAttribute('data-server')));
    if ((t = e.target.closest('[data-af]'))) { S.alertFilter = t.getAttribute('data-af'); await loadAlerts(); return render(); }
    if ((t = e.target.closest('[data-sf]'))) { S.serverFilter = t.getAttribute('data-sf'); return servers(); }
    if ((t = e.target.closest('[data-fix]')) && sheet.contains(t)) return fixAlert(Number(t.getAttribute('data-fix')));
    if ((t = e.target.closest('[data-ack]'))) { try { await api('/alerts/ack', { id: Number(t.getAttribute('data-ack')) }); closeSheet(); toast('Acknowledged'); refresh(true); } catch (x) { toast(x.message); } return; }
    if ((t = e.target.closest('[data-clear]'))) { try { await api('/alerts/dismiss', { id: Number(t.getAttribute('data-clear')) }); closeSheet(); toast('Cleared'); refresh(true); } catch (x) { toast(x.message); } return; }
    if ((t = e.target.closest('[data-restore]'))) { try { await api('/alerts/dismiss', { id: Number(t.getAttribute('data-restore')), restore: true }); closeSheet(); toast('Restored'); refresh(true); } catch (x) { toast(x.message); } return; }
    if (e.target.closest('[data-ack-all]')) { if (confirm('Acknowledge every active alert?')) { await api('/alerts/ack', { all: true }); toast('Acknowledged'); refresh(true); } return; }
    if (e.target.closest('[data-clear-all]')) { if (confirm('Clear all open alerts? They close by themselves when the problems end.')) { await api('/alerts/dismiss', { all: true }); toast('Cleared'); refresh(true); } return; }
    if ((t = e.target.closest('[data-askalert]'))) { var a = S.alerts.filter(function (x) { return x.id === Number(t.getAttribute('data-askalert')); })[0]; sessionStorage.setItem('m-ask', 'Explain this alert on ' + a.targetName + ' and what I should check or do: ' + a.title + '. ' + (a.detail || '')); closeSheet(); location.hash = '#/ask'; return; }
    if ((t = e.target.closest('[data-askserver]'))) { var sv = (S.fleet.items || []).filter(function (x) { return x.id === Number(t.getAttribute('data-askserver')); })[0]; sessionStorage.setItem('m-ask', 'Review the current state of the server ' + sv.name + ' (' + sv.state + ') and tell me what to look at first.'); closeSheet(); location.hash = '#/ask'; return; }
    if ((t = e.target.closest('[data-jobs]'))) return jobs(Number(t.getAttribute('data-jobs')));
    if ((t = e.target.closest('[data-runjob]'))) return actionFlow(Number(t.getAttribute('data-jobserver')), 'job_start', { job: t.getAttribute('data-runjob') }, 'Run job “' + t.getAttribute('data-runjob') + '”', 'Starts the SQL Agent job now.');
    if (e.target.closest('[data-conncheck]')) return connCheck();
    if (e.target.closest('[data-theme]')) { var d = document.documentElement.getAttribute('data-bs-theme') === 'dark' ? 'light' : 'dark'; if (window.VATheme) window.VATheme.apply(d); else { document.documentElement.setAttribute('data-bs-theme', d); try { localStorage.setItem('vishai-theme', d); } catch (x) { /* ignore */ } } return more(); }
    if (e.target.closest('[data-logout]')) return $('#m-logout').submit();
    if (e.target.closest('#m-install') && S.installEvt) { S.installEvt.prompt(); await S.installEvt.userChoice; S.installEvt = null; refreshInstall(); }
  });
  view.addEventListener('input', function (e) { if (e.target.id === 'm-sq') { S.serverQ = e.target.value; var pos = e.target.selectionStart; servers(); var q = $('#m-sq'); q.focus(); q.setSelectionRange(pos, pos); } });
  $('#m-refresh').addEventListener('click', function () { refresh(true); });

  // ------------------------------------------------------------------ routing + refresh
  function tab() { var h = location.hash.replace(/^#\/?/, '').split('/')[0] || 'home'; return ['home', 'alerts', 'servers', 'ask', 'more'].indexOf(h) >= 0 ? h : 'home'; }
  function render() {
    var t = tab(); document.querySelectorAll('.m-nav a').forEach(function (a) { a.classList.toggle('on', a.getAttribute('data-tab') === t); });
    if (t !== 'ask') S.ask = null;
    ({ home: home, alerts: alerts, servers: servers, ask: ask, more: more })[t]();
  }
  async function refresh(force) {
    var b = $('#m-refresh'); b.classList.add('spin');
    try { await Promise.all([loadFleet(), loadAlerts()]); $('#m-offline').classList.add('d-none'); if (tab() !== 'ask' && (force || sheet.classList.contains('d-none'))) render(); }
    catch (e) { if (!navigator.onLine || /Failed to fetch|NetworkError/i.test(e.message)) $('#m-offline').classList.remove('d-none'); else toast(e.message); }
    b.classList.remove('spin');
  }
  window.addEventListener('hashchange', function () { closeSheet(); render(); window.scrollTo(0, 0); });
  window.addEventListener('online', function () { refresh(true); }); window.addEventListener('offline', function () { $('#m-offline').classList.remove('d-none'); });
  document.addEventListener('visibilitychange', function () { if (!document.hidden) refresh(false); });

  if ('serviceWorker' in navigator) navigator.serviceWorker.register('/sw.js').catch(function () { /* the app still works online */ });
  render(); refresh(true);
  S.timer = setInterval(function () { if (!document.hidden && sheet.classList.contains('d-none') && tab() !== 'ask') refresh(false); }, 25000);
  window.VAMobile = { state: S, refresh: refresh };
})();
