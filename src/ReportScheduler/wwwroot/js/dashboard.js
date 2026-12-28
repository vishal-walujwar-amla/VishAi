/* Dashboard: reads /api/dashboard and renders the sections this person may see. Every value is text (never HTML), every section has
   loading, empty, unavailable and error states, and nothing is shown that the server did not report. Refreshes every minute while visible. */
(function () {
  'use strict';
  var kpis = document.getElementById('db-kpis'), cards = document.getElementById('db-cards');
  var updated = document.getElementById('db-updated'), refresh = document.getElementById('db-refresh'), errBox = document.getElementById('db-error');
  if (!kpis || !cards) return;
  var busy = false, lastOk = null, timer = null;

  function el(tag, cls, text) { var e = document.createElement(tag); if (cls) e.className = cls; if (text !== undefined && text !== null) e.textContent = String(text); return e; }
  function n(v) { return (v || 0).toLocaleString(); }
  function ago(iso) {
    if (!iso) return '';
    var s = Math.round((Date.now() - new Date(iso).getTime()) / 1000);
    if (s < 0) { s = -s; return s < 60 ? 'in ' + s + ' s' : s < 3600 ? 'in ' + Math.round(s / 60) + ' min' : s < 172800 ? 'in ' + Math.round(s / 3600) + ' h' : 'in ' + Math.round(s / 86400) + ' days'; }
    return s < 60 ? s + ' s ago' : s < 3600 ? Math.round(s / 60) + ' min ago' : s < 172800 ? Math.round(s / 3600) + ' h ago' : Math.round(s / 86400) + ' days ago';
  }
  function when(iso) { var d = new Date(iso); return isNaN(d) ? '' : d.toLocaleString([], { day: '2-digit', month: 'short', hour: '2-digit', minute: '2-digit' }); }

  function kpi(label, value, sub, tone, href) {
    var k = el(href ? 'a' : 'div', 'db-kpi' + (tone ? ' ' + tone : '')); if (href) k.href = href;
    k.appendChild(el('div', 'k', label)); k.appendChild(el('div', 'v', value)); if (sub) k.appendChild(el('div', 's', sub));
    return k;
  }
  function card(title, link, linkText) {
    var c = el('section', 'db-card'), h = el('header'); h.appendChild(el('span', null, title));
    if (link) { var a = el('a', null, linkText || 'Open →'); a.href = link; h.appendChild(a); }
    c.appendChild(h); var b = el('div', 'db-body'); c.appendChild(b); c.body = b; return c;
  }
  function state(container, text, isErr) { container.appendChild(el('div', 'va-state' + (isErr ? ' err' : ''), text)); }
  function list(container, rows, render, emptyText) {
    if (!rows || rows.length === 0) { state(container, emptyText); return; }
    var ul = el('ul', 'db-list'); rows.forEach(function (r) { ul.appendChild(render(r)); }); container.appendChild(ul);
  }
  function item(dot, text, side, href) {
    var li = el('li'); li.appendChild(el('span', 'db-dot ' + (dot || ''))); li.firstChild.setAttribute('aria-hidden', 'true');
    var t = el(href ? 'a' : 'span', 't', text); if (href) t.href = href; li.appendChild(t);
    if (side) li.appendChild(el('span', 'w', side)); return li;
  }
  function tone(st) { st = (st || '').toLowerCase(); return st === 'success' ? 'ok' : st === 'failed' || st === 'interrupted' || st === 'crit' || st === 'critical' || st === 'emergency' || st === 'offline' ? 'crit' : st === 'running' ? 'run' : st === 'warn' || st === 'warning' || st === 'skipped' ? 'warn' : st === 'ok' ? 'ok' : ''; }
  function sectionError(c, s) { if (s && s.status === 'error') { state(c.body, s.message || 'This section could not be loaded.', true); return true; } if (s && s.status === 'unavailable') { state(c.body, s.message || 'Not available yet.'); return true; } return false; }

  function render(d) {
    kpis.innerHTML = ''; cards.innerHTML = '';
    var m = d.monitoring, a = d.alerts, r = d.reports, b = d.backups, x = d.dba, sv = d.servers;

    if (m) {
      if (m.status === 'ok' && m.vpn) kpis.appendChild(kpi('VPN not connected', n(m.vpn) + ' server(s)', (m.vpnZones || []).join(', ') + ' network: connect the VPN to see these servers', 'warn', '/Monitor'));
      if (m.status === 'ok') kpis.appendChild(kpi('Servers healthy', n(m.ok) + ' / ' + n(m.servers - (m.vpn || 0)), (m.crit + m.offline) ? n(m.crit + m.offline) + ' critical or offline' + (m.warn ? ', ' + n(m.warn) + ' warning' : '') : m.warn ? n(m.warn) + ' with warnings' : 'All monitored servers healthy', (m.crit + m.offline) ? 'crit' : m.warn ? 'warn' : 'ok', '/Monitor'));
      else kpis.appendChild(kpi('Servers', m.status === 'error' ? 'Error' : '—', m.message, m.status === 'error' ? 'crit' : '', '/Monitor'));
    }
    if (a) {
      if (a.status === 'ok') kpis.appendChild(kpi('Open alerts', n(a.open), a.open ? n(a.crit) + ' critical · ' + n(a.unacked) + ' not acknowledged' : 'No open alerts', a.crit ? 'crit' : a.open ? 'warn' : 'ok', '/Monitor/Alerts'));
      else kpis.appendChild(kpi('Open alerts', 'Error', a.message, 'crit', '/Monitor/Alerts'));
    }
    if (r) {
      if (r.status === 'ok') kpis.appendChild(kpi('Report runs (24 h)', n(r.succeeded24h + r.failed24h), r.failed24h ? n(r.failed24h) + ' failed' : n(r.enabled) + ' of ' + n(r.total) + ' reports scheduled', r.failed24h ? 'crit' : '', '/Reports/History'));
      else kpis.appendChild(kpi('Report runs (24 h)', 'Error', r.message, 'crit', '/Reports/History'));
    }
    if (b) {
      if (b.status === 'ok') kpis.appendChild(kpi('Backups (24 h)', n(b.succeeded24h), b.failed24h ? n(b.failed24h) + ' failed' : b.running ? n(b.running) + ' running now' : b.lastSuccess ? 'Last success ' + ago(b.lastSuccess.startedUtc) : 'No successful backup yet', b.failed24h ? 'crit' : b.succeeded24h ? 'ok' : '', '/Backups'));
      else kpis.appendChild(kpi('Backups (24 h)', 'Error', b.message, 'crit', '/Backups'));
    }
    if (x) {
      if (x.status === 'ok') kpis.appendChild(kpi('DBA incidents', n(x.open), x.open ? n(x.critical) + ' critical' : 'No open incidents', x.critical ? 'crit' : x.open ? 'warn' : 'ok', '/Dba/Incidents'));
      else kpis.appendChild(kpi('DBA incidents', 'Error', x.message, 'crit', '/Dba/Incidents'));
    }
    if (sv && sv.status === 'ok') kpis.appendChild(kpi('Registered servers', n(sv.registered), sv.registered ? null : 'Register a server to start', '', null));
    if (!kpis.children.length) state(kpis, 'Your role does not include any module with live numbers. Use the tools below.');

    if (m) {
      var c = card('Servers needing attention', '/Monitor', 'Command center →');
      if (!sectionError(c, m)) {
        list(c.body, m.attention, function (s) { return item(tone(s.state), s.name + (s.reason ? ' — ' + s.reason : ''), s.state === 'offline' ? 'offline' : s.state === 'crit' ? 'critical' : 'warning', '/Monitor/Instance?id=' + encodeURIComponent(s.id)); }, 'Every monitored server is healthy.');
        if (m.lastPollUtc) c.body.appendChild(el('div', 'va-state', 'Last health poll ' + ago(m.lastPollUtc) + (m.pending ? ' · ' + n(m.pending) + ' waiting for first poll' : '')));
      }
      cards.appendChild(c);
    }
    if (a) {
      var ca = card('Open alerts', '/Monitor/Alerts', 'All alerts →');
      if (!sectionError(ca, a)) list(ca.body, a.recent, function (al) { return item(tone(al.severity), al.target + ': ' + al.title, (al.acked ? 'acknowledged · ' : '') + ago(al.openedUtc), '/Monitor/Alerts'); }, 'No open alerts.');
      cards.appendChild(ca);
    }
    if (x) {
      var cx = card('DBA incidents', '/Dba/Incidents', 'Incident desk →');
      if (!sectionError(cx, x)) list(cx.body, x.recent, function (i) { return item(tone(i.severity), i.title + (i.databaseName ? ' (' + i.databaseName + ')' : ''), i.status + ' · ' + ago(i.lastSeenUtc), '/Dba/Incident?id=' + encodeURIComponent(i.id)); }, 'No open incidents.');
      cards.appendChild(cx);
    }
    if (r) {
      var cr = card('Recent report runs', '/Reports/History', 'Run history →');
      if (!sectionError(cr, r)) list(cr.body, r.recent, function (run) { return item(tone(run.status), run.name, run.status + ' · ' + n(run.rowsReturned) + ' rows · ' + when(run.startedUtc)); }, r.total ? 'No report has run yet.' : 'No reports yet. Create one to schedule a query by e-mail.');
      cards.appendChild(cr);
      var cu = card('Upcoming report runs', '/Reports', 'Reports →');
      if (!sectionError(cu, r)) list(cu.body, r.upcoming, function (u) { return item('', u.name + (u.database ? ' · ' + u.database : ''), ago(u.nextUtc)); }, r.enabled ? 'No upcoming run is scheduled.' : 'No report is scheduled.');
      cards.appendChild(cu);
    }
    if (b) {
      var cb = card('Recent backups', '/Backups', 'Backups →');
      if (!sectionError(cb, b)) list(cb.body, b.recent, function (br) { return item(tone(br.status), br.job + (br.databaseName ? ' · ' + br.databaseName : ''), br.status + ' · ' + when(br.startedUtc)); }, b.jobs ? 'No backup has run yet.' : 'No backup jobs yet.');
      cards.appendChild(cb);
    }
    if (!cards.children.length) state(cards, 'Nothing to report for your role.');
  }

  function stamp() { if (lastOk) updated.textContent = 'Updated ' + lastOk.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' }); }

  function load() {
    if (busy) return; busy = true;
    refresh.disabled = true; refresh.setAttribute('aria-busy', 'true'); updated.textContent = lastOk ? 'Refreshing…' : 'Loading…';
    fetch('/api/dashboard', { credentials: 'same-origin', headers: { 'Accept': 'application/json' }, vaLabel: 'Loading the dashboard' })
      .then(function (res) { if (!res.ok) throw new Error(res.status === 403 ? 'Your account cannot read the dashboard.' : 'The server answered ' + res.status + '.'); return res.json(); })
      .then(function (d) { render(d); lastOk = new Date(); stamp(); errBox.classList.add('d-none'); })
      .catch(function (e) {
        errBox.textContent = 'The dashboard could not be loaded: ' + (e && e.message ? e.message : 'network error') + (lastOk ? ' The figures below are from the last successful refresh.' : ' Try Refresh.');
        errBox.classList.remove('d-none');
        if (!lastOk) { kpis.innerHTML = ''; cards.innerHTML = ''; state(cards, 'No data could be loaded.', true); }
        updated.textContent = lastOk ? 'Last updated ' + lastOk.toLocaleTimeString() : 'Not loaded';
      })
      .finally(function () { busy = false; refresh.disabled = false; refresh.removeAttribute('aria-busy'); kpis.removeAttribute('aria-busy'); cards.removeAttribute('aria-busy'); });
  }

  refresh.addEventListener('click', load);
  function schedule() { clearInterval(timer); timer = setInterval(function () { if (!document.hidden) load(); }, 60000); }
  document.addEventListener('visibilitychange', function () { if (!document.hidden && lastOk && Date.now() - lastOk.getTime() > 60000) load(); });
  load(); schedule();
})();
