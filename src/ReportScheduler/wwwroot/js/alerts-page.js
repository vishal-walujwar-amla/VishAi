/* Alerts page, the per-server alerts tab and the alert settings form. */
(function () {
  'use strict';
  var M = window.VAMon; if (!M) return;
  var esc = M.esc, api = M.api, $ = M.$;

  function fmt(iso) { return iso ? String(iso).replace('T', ' ').slice(0, 19) : ''; }
  // ------------------------------------------------------------ what a DBA needs to act: which objects, why it matters, the steps and their T-SQL
  function parseEv(a) { try { return a.evidenceJson ? JSON.parse(a.evidenceJson) : null; } catch (e) { return null; } }
  function affected(a) {
    var ev = parseEv(a); if (!ev || !ev.rowTargets || !ev.rowTargets.length) return '';
    var names = ev.rowTargets.map(function (t) { return String(t || '').replace(/^db:/, '').replace(/^session:/, 'session '); });
    return '<div class="small mt-1"><b>' + (/^db:/.test(ev.rowTargets[0] || '') ? 'Databases' : 'Sessions') + ':</b> ' + esc(names.slice(0, 6).join(', ')) + (names.length > 6 ? ' (+' + (names.length - 6) + ' more)' : '') + '</div>';
  }
  function fixLabel(a, target) {
    if (/^session:/.test(target)) return 'End session ' + target.slice(8);
    return a.kind === 'backup' ? 'Back up now' : 'Fix';
  }
  function evidenceHtml(a) {
    var ev = parseEv(a); if (!ev) return '';
    var h = '<div class="al-ev">';
    if (ev.what) h += '<div class="al-what">' + esc(ev.what) + '</div>';
    if (ev.why) h += '<div class="small text-muted mt-1"><b>Why it matters:</b> ' + esc(ev.why) + '</div>';
    if (ev.rows && ev.rows.length) {
      var canFix = !a.closedUtc && a.kind !== 'backup' ? (a.kind === 'opentran' || a.kind === 'log') : !a.closedUtc;
      h += '<div class="table-responsive mt-2"><table class="table table-sm table-bordered mb-1 al-ev-table"><thead><tr>' + ev.columns.map(function (c) { return '<th>' + esc(c) + '</th>'; }).join('') + (canFix ? '<th></th>' : '') + '</tr></thead><tbody>' +
        ev.rows.map(function (r, i) {
          var t = (ev.rowTargets || [])[i] || '';
          var btn = canFix && t ? '<td class="text-nowrap"><button class="btn btn-sm btn-outline-primary py-0 no-busy" data-fix="' + a.id + '" data-fix-target="' + a.targetId + '"' + (/^db:/.test(t) ? ' data-fix-db="' + esc(t.slice(3)) + '"' : '') + (/^session:/.test(t) ? ' data-fix-session="' + esc(t.slice(8)) + '"' : '') + '>' + esc(fixLabel(a, t)) + '</button></td>' : (canFix ? '<td></td>' : '');
          return '<tr>' + r.map(function (c) { return '<td class="small">' + esc(c) + '</td>'; }).join('') + btn + '</tr>';
        }).join('') + '</tbody></table></div>';
    }
    if (ev.steps && ev.steps.length) {
      h += '<div class="mt-2"><b class="small">What to do</b><ol class="small mb-1 ps-3">' + ev.steps.map(function (st) {
        return '<li class="mb-1">' + esc(st.text) + (st.sql ? '<pre class="al-sql">' + esc(st.sql) + '</pre><button class="btn btn-sm btn-outline-secondary py-0 no-busy" data-ev-copy="' + esc(st.sql) + '">Copy</button>' : '') + '</li>';
      }).join('') + '</ol></div>';
    }
    if (ev.note) h += '<div class="small text-muted">' + esc(ev.note) + '</div>';
    return h + '</div>';
  }
  document.addEventListener('click', function (e) {
    var c = e.target.closest('[data-ev-copy]'); if (!c) return;
    var text = c.getAttribute('data-ev-copy'), done = function () { var o = c.textContent; c.textContent = 'Copied'; setTimeout(function () { c.textContent = o; }, 1100); };
    if (navigator.clipboard && navigator.clipboard.writeText) navigator.clipboard.writeText(text).then(done);
  });
  document.addEventListener('click', function (e) {
    var d = e.target.closest('[data-detail]'); if (!d) return;
    var row = document.querySelector('[data-detail-for="' + d.getAttribute('data-detail') + '"]'); if (row) row.classList.toggle('d-none');
  });
  window.VAAlertView = { html: evidenceHtml, affected: affected };

  function span(a) {
    var end = a.closedUtc ? Date.parse(a.closedUtc + 'Z') : Date.now(), ms = end - Date.parse(a.openedUtc + 'Z'), min = Math.max(0, Math.round(ms / 60000));
    return min < 90 ? min + ' min' : min < 2880 ? (min / 60).toFixed(1) + ' h' : Math.round(min / 1440) + ' d';
  }
  function table(rows, withServer) {
    if (!rows.length) return '<div class="p-4 text-center text-muted">Nothing here. 🎉</div>';
    return '<div class="table-responsive"><table class="table table-sm mb-0"><thead><tr><th></th>' + (withServer ? '<th>Server</th>' : '') + '<th>Alert</th><th>Opened</th><th>Last seen</th><th>Duration</th><th>Status</th><th></th></tr></thead><tbody>' +
      rows.map(function (a) {
        var resolved = !!a.closedUtc, cleared = !!a.clearedUtc;
        var detailRow = parseEv(a) ? '<tr class="al-detail-row ' + (resolved ? 'd-none' : '') + '" data-detail-for="' + a.id + '"><td colspan="' + (withServer ? 8 : 7) + '" class="bg-body-tertiary">' + evidenceHtml(a) + '</td></tr>' : '';
        return '<tr class="alert-row ' + (resolved ? 'resolved ' : '') + (cleared || (a.ackedUtc && !resolved) ? 'text-muted ' : '') + esc(a.severity) + '"><td><span class="badge ' + (a.severity === 'crit' ? 'bg-danger' : 'bg-warning text-dark') + '">' + (a.severity === 'crit' ? 'CRIT' : 'WARN') + '</span></td>' +
          (withServer ? '<td><a href="/Monitor/Instance?id=' + a.targetId + '">' + esc(a.targetName) + '</a></td>' : '') +
          '<td><b>' + esc(a.title) + '</b><div class="small text-muted">' + (parseEv(a) ? '' : esc(a.detail || '')) + '</div>' + affected(a) + '</td>' +
          '<td class="small text-nowrap">' + esc(fmt(a.openedUtc)) + ' UTC</td><td class="small text-nowrap">' + esc(fmt(a.lastSeenUtc)) + '</td><td class="small">' + esc(span(a)) + (a.occurrences > 1 ? ' · ' + a.occurrences + '×' : '') + '</td>' +
          '<td class="small">' + (resolved ? '<span class="text-success">Resolved</span>' + (cleared ? '<div class="text-muted">cleared by ' + esc(a.clearedBy || '') + '</div>' : '') : cleared ? 'Cleared by ' + esc(a.clearedBy || '') + '<div class="text-muted">still happening</div>' : a.ackedUtc ? 'Acknowledged by ' + esc(a.ackedBy || '') : '<span class="text-danger">Active</span>') + '</td>' +
          '<td class="text-end text-nowrap">' + (parseEv(a) ? '<button class="btn btn-sm btn-outline-secondary py-0 no-busy" data-detail="' + a.id + '">Details</button> ' : '') + (resolved ? '' : '<button class="btn btn-sm btn-outline-primary py-0 no-busy" data-vishai-ask="' + esc('Explain this alert on ' + a.targetName + ' and what I should check or do: ' + a.title + '. ' + (a.detail || '')) + '" title="Ask VishAI about this alert">🤖 Ask</button> ') + (resolved ? '' : '<button class="btn btn-sm btn-success py-0 no-busy" data-fix="' + a.id + '" data-fix-target="' + a.targetId + '" title="Work out the relevant fix on the server and run it after a preview">⚡ Fix</button> ') +
          (resolved || a.ackedUtc ? '' : '<button class="btn btn-sm btn-outline-secondary py-0 no-busy" data-ack="' + a.id + '">Acknowledge</button> ') +
          (resolved ? '' : cleared ? '<button class="btn btn-sm btn-outline-secondary py-0 no-busy" data-restore="' + a.id + '" title="Show it in the lists again">Restore</button>' : '<button class="btn btn-sm btn-outline-danger py-0 no-busy" data-clear="' + a.id + '" title="Dismiss: it leaves the list, the bell and the pop-ups">Clear</button>') + ' <a class="btn btn-sm btn-outline-primary py-0" href="/Monitor/Instance?id=' + a.targetId + '">Open server</a></td></tr>' + detailRow;
      }).join('') + '</tbody></table></div>';
  }

  // ------------------------------------------------------------ alerts page
  function alertsPage(root) {
    var state = (window.VAState && VAState.get('state')) || 'active', timer = null;
    function toUrl(push) { if (window.VAState) VAState.set({ state: state !== 'active' ? state : null, server: $('#al-target', root).value, kind: $('#al-kind', root).value }, push); }
    function fromUrl() {
      if (!window.VAState) return;
      state = VAState.get('state') || 'active';
      var t = $('#al-target', root), k = $('#al-kind', root);
      if (t) t.value = VAState.get('server') || ''; if (k) k.value = VAState.get('kind') || '';
      M.$all('#al-state .btn', root).forEach(function (b) { b.classList.toggle('active', b.getAttribute('data-state') === state); });
    }
    if (window.VAState) VAState.onPop(function () { fromUrl(); load(); });
    async function load() {
      var args = { state: state === 'all' ? '' : state, take: 300 };
      var t = $('#al-target', root).value; if (t !== '') args.targetId = t;
      var k = $('#al-kind', root).value; if (k) args.kind = k;
      try {
        var rows = await api('/alerts?' + M.qs(args));
        $('#al-body', root).innerHTML = table(rows, true);
        $('#al-count', root).textContent = rows.length + ' alert(s)';
      } catch (e) { $('#al-body', root).innerHTML = '<div class="p-3">' + M.alertBox('danger', esc(e.message)) + '</div>'; }
      clearTimeout(timer); timer = setTimeout(load, 15000);
    }
    root.addEventListener('click', async function (e) {
      var s = e.target.closest('[data-state]'); if (s) { state = s.getAttribute('data-state'); M.$all('#al-state .btn', root).forEach(function (b) { b.classList.toggle('active', b === s); }); toUrl(true); load(); return; }
      var a = e.target.closest('[data-ack]'); if (a) { await api('/alerts/ack', { id: Number(a.getAttribute('data-ack')) }); window.dispatchEvent(new Event('va-alerts-changed')); load(); return; }
      var cl = e.target.closest('[data-clear]'); if (cl) { await api('/alerts/dismiss', { id: Number(cl.getAttribute('data-clear')) }); window.dispatchEvent(new Event('va-alerts-changed')); load(); return; }
      var rs = e.target.closest('[data-restore]'); if (rs) { await api('/alerts/dismiss', { id: Number(rs.getAttribute('data-restore')), restore: true }); window.dispatchEvent(new Event('va-alerts-changed')); load(); return; }
      if (e.target.closest('#al-clear-open')) {
        var tsel = $('#al-target', root).value, scope = tsel === '' ? 'every server' : $('#al-target', root).selectedOptions[0].text;
        if (confirm('Clear all open alerts of ' + scope + '?\n\nThey leave the list, the bell and the pop-ups. Nothing is deleted: they close by themselves when the problem ends, a worse state brings one back, and you can find them under Cleared.')) {
          await api('/alerts/dismiss', tsel === '' ? { all: true } : { targetId: Number(tsel) }); window.dispatchEvent(new Event('va-alerts-changed')); load();
        }
        return;
      }
      if (e.target.closest('#al-clear')) { if (confirm('Permanently delete all resolved alerts (the history)? Open and cleared-but-still-happening alerts are kept.')) { var t = $('#al-target', root).value; await api('/alerts/clear', { targetId: t === '' ? null : Number(t) }); load(); } return; }
      if (e.target.closest('#al-ack-all')) { if (confirm('Acknowledge every active alert? They move to Acknowledged and stop popping up.')) { await api('/alerts/ack', { all: true }); window.dispatchEvent(new Event('va-alerts-changed')); load(); } }
    });
    root.addEventListener('change', function (e) { if (e.target.id === 'al-target' || e.target.id === 'al-kind') { toUrl(true); load(); } });
    (async function init() {
      try { var d = await api('/fleet'); $('#al-target', root).innerHTML = '<option value="">All servers</option>' + (d.items || []).map(function (s) { return '<option value="' + s.id + '">' + esc(s.name) + '</option>'; }).join(''); } catch (e) { /* the list still works */ }
      fromUrl(); load();
    })();
  }

  // ------------------------------------------------------------ "Needs attention" on top of a server's page (this is where a tile click lands)
  function attentionBox(root) {
    var box = $('#inst-attention', root); if (!box) return;
    var id = Number(root.getAttribute('data-id')), timer = null;
    async function load() {
      try {
        var rows = (await api('/alerts?state=active&targetId=' + id + '&take=20')).filter(function (a) { return !a.closedUtc; });
        if (!rows.length) { box.innerHTML = ''; return; }
        box.innerHTML = '<div class="card border-' + (rows.some(function (a) { return a.severity === 'crit'; }) ? 'danger' : 'warning') + ' mb-3"><div class="card-header fw-semibold d-flex justify-content-between"><span>Needs attention (' + rows.length + ')</span><a class="small" href="/Monitor/Alerts?server=' + id + '">All alerts for this server</a></div><div class="list-group list-group-flush">' +
          rows.map(function (a) {
            return '<div class="list-group-item"><div class="d-flex flex-wrap align-items-center gap-2"><span class="badge ' + (a.severity === 'crit' ? 'bg-danger' : 'bg-warning text-dark') + '">' + (a.severity === 'crit' ? 'CRITICAL' : 'WARNING') + '</span><b>' + esc(a.title) + '</b><span class="small text-muted ms-auto">since ' + esc(fmt(a.openedUtc)) + ' UTC · ' + esc(span(a)) + '</span></div>' +
              (parseEv(a) ? evidenceHtml(a) : '<div class="small text-muted mt-1">' + esc(a.detail || '') + '</div><div class="mt-1"><button class="btn btn-sm btn-outline-primary py-0 no-busy" data-fix="' + a.id + '" data-fix-target="' + a.targetId + '">⚡ Fix</button></div>') + '</div>';
          }).join('') + '</div></div>';
      } catch (e) { /* the alerts tab shows the error; this box stays quiet */ }
      clearTimeout(timer); timer = setTimeout(load, 15000);
    }
    load();
  }

  // ------------------------------------------------------------ alerts tab on the server page
  var tabTimer = null;
  function alertsTab(box, ctx) {
    box.innerHTML = '<div class="p-3"><div class="d-flex justify-content-between align-items-center mb-2"><div class="fw-semibold">Alerts for ' + esc(ctx.meta.name) + '</div><a class="small" href="/Monitor/Settings">Alert settings</a></div><div class="card" id="at-body"></div></div>';
    async function load() {
      try { var rows = await api('/alerts?targetId=' + ctx.id + '&take=100'); var body = $('#at-body', box); if (body) body.innerHTML = table(rows, false); }
      catch (e) { var b2 = $('#at-body', box); if (b2) b2.innerHTML = '<div class="p-3">' + M.alertBox('danger', esc(e.message)) + '</div>'; }
    }
    box.addEventListener('click', async function (e) { var a = e.target.closest('[data-ack]'); if (a) { await api('/alerts/ack', { id: Number(a.getAttribute('data-ack')) }); window.dispatchEvent(new Event('va-alerts-changed')); load(); } });
    load(); clearInterval(tabTimer); tabTimer = setInterval(load, 15000);
  }

  // ------------------------------------------------------------ alert settings form (Monitoring -> Settings)
  var FIELDS = [
    ['Triggers', [['cpuWarn', 'CPU warning %'], ['cpuCrit', 'CPU critical %'], ['osMemWarn', 'Memory used warning %'], ['osMemCrit', 'Memory used critical %'], ['pleWarn', 'Page life expectancy below (s)'],
      ['diskWarnPct', 'Disk free warning %'], ['diskCritPct', 'Disk free critical %'], ['diskWarnGb', 'Disk free warning (GB)'], ['diskCritGb', 'Disk free critical (GB)'],
      ['logUsedWarn', 'Log used warning %'], ['logUsedCrit', 'Log used critical %'], ['logMinSizeMb', 'Ignore a log smaller than (MB) unless it cannot grow'], ['logMinHeadroomMb', 'Log room that must remain (MB)'], ['backupMaxHours', 'No full or differential backup for (hours) is reported'], ['fullBackupDays', 'A full backup is taken every (days; 7 = weekly)'], ['systemBackupDays', 'System databases (master, model, msdb): warn when the last backup is older than (days)'], ['backupCritDays', 'No backup for (days) is critical'], ['blockedWarn', 'Blocked requests warning'], ['blockedCrit', 'Blocked requests critical'],
      ['longRunningWarnSec', 'Long request warning (s)'], ['longRunningCritSec', 'Long request critical (s)'], ['openTranWarnSec', 'Open transaction warning (s)'],
      ['ioWarn', 'Azure resource warning %'], ['ioCrit', 'Azure resource critical %'], ['deadlocksWarn', 'Deadlocks (last ~5 min) warning']]],
    ['Noise control', [['sustainPolls', 'Polls a condition must last to alert'], ['cpuSustainPolls', '...for CPU'], ['resolvePolls', 'Polls it must stay clear to resolve'], ['offlinePolls', 'Polls offline before alerting']]]
  ];
  function settingsForm(root) {
    var form = $('#al-form', root); if (!form) return;
    var current = null;
    function draw() {
      var h = '';
      FIELDS.forEach(function (g) {
        h += '<div class="fw-semibold mt-3 mb-1">' + esc(g[0]) + '</div><div class="row g-2">' + g[1].map(function (f) {
          return '<div class="col-6 col-md-4 col-xl-3"><label class="form-label small mb-1">' + esc(f[1]) + '</label><input type="number" step="any" class="form-control form-control-sm" data-f="' + f[0] + '" value="' + esc(current[f[0]]) + '"></div>'; }).join('') + '</div>';
      });
      h += '<div class="fw-semibold mt-3 mb-1">Notifications</div><div class="d-flex flex-wrap gap-4 small mb-2">' +
        [['alertsEnabled', 'Alerts enabled'], ['popups', 'Popup in the browser'], ['sound', 'Sound for critical alerts'], ['backupAlerts', 'Backup and failed-job alerts'], ['agentAlerts', 'Alert when SQL Agent is stopped'], ['emailEnabled', 'Send e-mail'], ['emailOnWarning', 'E-mail warnings too (default: critical only)']]
          .map(function (c) { return '<span class="form-check mb-0"><input class="form-check-input" type="checkbox" data-c="' + c[0] + '"' + (current[c[0]] ? ' checked' : '') + ' id="c-' + c[0] + '"><label class="form-check-label" for="c-' + c[0] + '">' + esc(c[1]) + '</label></span>'; }).join('') + '</div>' +
        '<div class="fw-semibold mt-3 mb-1">Databases to ignore</div><label class="form-label small mb-1" for="al-ignore">Left out of backup, state and log alerts (comma separated, * matches any text). They stay on the database lists, marked as ignored.</label>' +
        '<input class="form-control form-control-sm mb-3" id="al-ignore" value="' + esc(current.ignoredDatabases || '') + '" placeholder="ReportServer*, ReportServerTempDB, Test_*">' +
        '<label class="form-label small mb-1">E-mail recipients (; or , separated). Sent through the SMTP settings on the Configure page.</label><input class="form-control form-control-sm mb-2" id="al-emails" value="' + esc(current.emails || '') + '" placeholder="dba-team@company.com; oncall@company.com">' +
        '<div class="d-flex flex-wrap gap-2 align-items-center"><button class="btn btn-primary btn-sm no-busy" id="al-save" type="button">Save alert settings</button><button class="btn btn-outline-secondary btn-sm no-busy" id="al-test" type="button">Send test e-mail</button>' +
        '<button class="btn btn-link btn-sm no-busy" id="al-reset" type="button">Reset to defaults</button><span id="al-out" class="small"></span></div>';
      form.innerHTML = h;
    }
    function read() {
      var o = Object.assign({}, current);
      M.$all('[data-f]', form).forEach(function (i) { o[i.getAttribute('data-f')] = Number(i.value); });
      M.$all('[data-c]', form).forEach(function (i) { o[i.getAttribute('data-c')] = i.checked; });
      o.emails = $('#al-emails', form).value.trim() || null;
      o.ignoredDatabases = $('#al-ignore', form).value.trim();
      return o;
    }
    form.addEventListener('click', async function (e) {
      var out = $('#al-out', form);
      if (e.target.closest('#al-save')) {
        try { var r = await api('/settings/alerts', read()); current = r.current; draw(); $('#al-out', form).innerHTML = '<span class="text-success">Saved. New thresholds apply from the next poll.</span>'; } catch (err) { out.innerHTML = '<span class="text-danger">' + esc(err.message) + '</span>'; }
      } else if (e.target.closest('#al-test')) {
        out.innerHTML = '<span class="spinner-border spinner-border-sm"></span>';
        try { var t = await api('/settings/alerts/test-email', { to: $('#al-emails', form).value.trim() || null }); out.innerHTML = '<span class="' + (t.ok ? 'text-success' : 'text-danger') + '">' + esc(t.message) + '</span>'; } catch (err) { out.innerHTML = '<span class="text-danger">' + esc(err.message) + '</span>'; }
      } else if (e.target.closest('#al-reset')) {
        if (!confirm('Reset every threshold to the defaults from appsettings?')) return;
        var d = await api('/settings/alerts'); current = Object.assign({}, d.defaults, { emails: current.emails, emailEnabled: current.emailEnabled }); draw();
        $('#al-out', form).innerHTML = '<span class="text-muted">Defaults loaded: click Save to keep them.</span>';
      }
    });
    api('/settings/alerts').then(function (d) { current = d.current; draw(); }).catch(function (e) { form.innerHTML = M.alertBox('danger', esc(e.message)); });
  }

  M.extra.alerts = alertsPage;
  M.instanceTabs = M.instanceTabs || [];
  M.instanceTabs.push({ key: 'alerts', label: '🔔 Alerts', render: alertsTab, dispose: function () { clearInterval(tabTimer); } });
  document.addEventListener('DOMContentLoaded', function () {
    var r = $('[data-mon-page=settings]'); if (r) settingsForm(r);
    var inst = $('[data-mon-page=instance]'); if (inst) attentionBox(inst);
  });
})();


