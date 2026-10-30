/* DBA Intelligence Phase 3: Azure resources, collector workers, digests, WhatsApp and SMS channel editors. */
(function () {
  'use strict';
  var D = window.VADba; if (!D) return;
  var esc = D.esc, $ = D.$, api = D.api, chip = D.chip, sevChip = D.sevChip, box = D.box, toast = D.toast, modal = D.modal;
  function opts(list, sel) { return list.map(function (o) { var v = Array.isArray(o) ? o[0] : o, t = Array.isArray(o) ? o[1] : o; return '<option value="' + esc(v) + '" ' + (String(v) === String(sel) ? 'selected' : '') + '>' + esc(t) + '</option>'; }).join(''); }
  var ENVS = ['Production', 'Staging', 'Test', 'Development', 'DR'];

  // ================================================================== Azure resources tab
  D.instanceTabs.azure = {
    label: 'Azure resources',
    visible: function (d) { var p = d.info && d.info.platformClass; return p === 'AzureSqlDatabase' || p === 'ElasticPool' || p === 'Hyperscale' || p === 'ManagedInstance'; },
    render: function (el, ctx) {
      var hours = 24;
      async function load() {
        el.innerHTML = '<div class="text-muted p-3">Loading…</div>';
        var r; try { r = await api('GET', '/targets/' + ctx.id + '/azure?hours=' + hours); } catch (e) { el.innerHTML = box('danger', esc(e.message)); return; }
        if (!r.applicable) { el.innerHTML = box('info', esc(r.reason || 'Not applicable.')); return; }
        var th = r.thresholds;
        function bar(label, v, warn, crit) { if (v == null) return ''; var c = v >= crit ? '#dc2626' : v >= warn ? '#ea8a0c' : '#16a34a'; return '<div class="small d-flex justify-content-between"><span>' + label + '</span><b>' + v.toFixed(0) + '%</b></div><div class="dba-bar mb-1"><span style="width:' + Math.min(100, v) + '%;background:' + c + '"></span></div>'; }
        el.innerHTML = '<div class="d-flex flex-wrap justify-content-between align-items-center gap-2 mb-2"><div class="small text-muted" style="max-width:780px">Percentages are of the limit the service tier gives each database, pool or instance. ' + esc(r.note) + (r.connectedDatabase && r.connectedDatabase.toLowerCase() !== 'master' ? ' This connection is to one database, so only that database is shown (from its own 15-second statistics).' : ' This connection is to the logical server, so every database and pool is shown.') + '</div>' +
          '<select id="az-h" class="form-select form-select-sm w-auto">' + [6, 24, 72].map(function (x) { return '<option value="' + x + '" ' + (x === hours ? 'selected' : '') + '>Last ' + x + ' h</option>'; }).join('') + '</select></div>' +
          (!r.items.length ? box('info', 'No resource readings collected yet. They are gathered every five minutes.') : '<div class="row g-3">' + r.items.map(function (x) {
            var l = x.latest;
            return '<div class="col-xl-6"><div class="dba-vol"><div class="d-flex justify-content-between align-items-start mb-2"><div><div class="fw-semibold">' + esc(x.kind) + ' ' + esc(x.scope) + '</div><div class="small text-muted">' + esc(x.sku || '') + ' · reading from ' + esc(D.ago(x.latestUtc)) + '</div></div>' +
              '<div>' + (((l.cpu || 0) >= th.cpuCritPct || (l.dataIo || 0) >= th.ioCritPct || (l.storagePct || 0) >= th.storageCritPct) ? chip('Critical') : ((l.cpu || 0) >= th.cpuWarnPct || (l.dataIo || 0) >= th.ioWarnPct || (l.storagePct || 0) >= th.storageWarnPct) ? chip('Warning') : chip('Healthy')) + '</div></div>' +
              bar('CPU', l.cpu, th.cpuWarnPct, th.cpuCritPct) + bar('Data I/O', l.dataIo, th.ioWarnPct, th.ioCritPct) + bar('Log write', l.logWrite, th.ioWarnPct, th.ioCritPct) + bar('Workers', l.workers, th.workersWarnPct, th.workersCritPct) + bar('Sessions', l.sessions, th.sessionsWarnPct, th.sessionsCritPct) + bar('Storage' + (l.storageUsedGb != null && l.storageLimitGb ? ' (' + l.storageUsedGb.toFixed(1) + ' of ' + l.storageLimitGb.toFixed(0) + ' GB)' : ''), l.storagePct, th.storageWarnPct, th.storageCritPct) +
              '<div class="mt-2">' + D.chart('CPU', x.series.cpu, { max: 100, warn: th.cpuWarnPct, crit: th.cpuCritPct, unit: '%', fmt: function (v) { return v.toFixed(0); } }) + '</div></div></div>';
          }).join('') + '</div>') +
          '<div class="card mt-3"><div class="p-3 pb-2 fw-semibold">Scale and state changes <span class="small text-muted fw-normal">(service objective, edition, pool, state)</span></div>' +
          (r.history.length ? '<div class="table-responsive"><table class="table table-sm mb-0 small"><thead><tr><th>When</th><th>Database</th><th>From</th><th>To</th></tr></thead><tbody>' + r.history.map(function (h) { function f(j) { try { var o = JSON.parse(j); return esc([o.State, o.Edition, o.Objective, o.Pool && 'pool ' + o.Pool].filter(Boolean).join(' · ')); } catch (e) { return esc(j); } } return '<tr><td class="text-nowrap">' + esc(D.local(h.atUtc)) + '</td><td>' + esc(h.database) + '</td><td>' + f(h.from) + '</td><td><b>' + f(h.to) + '</b></td></tr>'; }).join('') + '</tbody></table></div>' : '<div class="p-3 text-muted small">No changes recorded since monitoring started.</div>') + '</div>' +
          '<div class="small text-muted mt-3">Automated backup status (point-in-time and long-term retention) needs the Azure management API, which is not configured: see the capability matrix. Azure SQL backups are managed by the service.</div>';
      }
      el.onchange = function (e) { if (e.target.id === 'az-h') { hours = Number(e.target.value); load(); } };
      load();
    }
  };

  // ================================================================== collector workers page
  D.pages.collectors = function (root) {
    async function load() {
      var r; try { r = await api('GET', '/workers'); } catch (e) { root.innerHTML = '<div class="p-3">' + box('danger', esc(e.message)) + '</div>'; return; }
      root.innerHTML = '<div class="small"><a href="/Dba">← DBA Intelligence</a></div><h3 class="mb-1">🛰️ Collectors</h3><div class="text-muted small mb-3">Collector workers run the checks. This app can do it itself; a separate <code>VishAi.Collector</code> process can run next to servers this app cannot reach (another network, behind a firewall). A connection belongs to a <b>pool</b>; a worker only serves the pools it was started with. A worker that has not reported for ' + r.deadAfterSeconds + ' seconds is considered gone.</div>' +
        r.pools.filter(function (p) { return !p.served; }).map(function (p) { return box('danger', '<b>Nobody is collecting for pool "' + esc(p.pool) + '"</b> (' + p.connections + ' connection(s)). Start a worker with <code>Dba__Pools=' + esc(p.pool) + '</code>, or move those connections to a pool that has one. An incident is raised for each.'); }).join('') +
        '<div class="row g-3"><div class="col-lg-4"><div class="card"><div class="p-3 pb-2 fw-semibold">Pools</div><table class="table table-sm mb-0"><thead><tr><th>Pool</th><th>Connections</th><th>Workers</th></tr></thead><tbody>' +
        (r.pools.length ? r.pools.map(function (p) { return '<tr><td><b>' + esc(p.pool) + '</b></td><td>' + p.connections + '</td><td>' + (p.served ? chip('Ok', p.liveWorkers + ' live') : chip('Critical', 'none')) + '</td></tr>'; }).join('') : '<tr><td colspan="3" class="p-3 text-muted">No connection is monitored yet.</td></tr>') + '</tbody></table></div>' +
        '<div class="card p-3 mt-3 small"><div class="fw-semibold mb-1">This process</div>Serves pools: <b>' + r.thisProcess.pools.map(esc).join(', ') + '</b><br>Runs collectors: ' + (r.thisProcess.runsCollectors ? 'yes' : 'no') + '<br>Sends notifications: ' + (r.thisProcess.runsDispatcher ? 'yes' : 'no') + '</div></div>' +
        '<div class="col-lg-8"><div class="card"><div class="p-3 pb-2 fw-semibold">Workers</div><div class="table-responsive"><table class="table table-sm align-middle mb-0"><thead><tr><th>Worker</th><th>State</th><th>Pools</th><th>Role</th><th>Last report</th><th>Runs</th><th>Host</th></tr></thead><tbody>' +
        (r.workers.length ? r.workers.map(function (w) { return '<tr><td class="dba-mono small">' + esc(w.workerId) + '</td><td>' + (w.alive ? chip('Ok', 'Alive') : chip('Stale', 'Gone')) + '</td><td>' + w.pools.map(esc).join(', ') + '</td><td>' + esc(w.role) + '</td><td class="small">' + esc(D.ago(w.lastSeenUtc)) + (w.lastError ? '<div class="text-danger">' + esc(w.lastError) + '</div>' : '') + '</td><td>' + w.runsCompleted.toLocaleString() + '</td><td class="small">' + esc(w.host || '') + (w.pid ? ' (' + w.pid + ')' : '') + '<div class="text-muted">' + esc(w.version || '') + '</div></td></tr>'; }).join('') : '<tr><td colspan="7" class="p-3 text-muted">No worker has reported yet.</td></tr>') + '</tbody></table></div></div></div></div>' +
        '<div class="card p-3 mt-3 small"><div class="fw-semibold mb-1">Starting a worker next to your servers</div><div class="dba-script">cd src/VishAi.Collector\nset ConnectionStrings__SchedulerDb=&lt;the same application database as this app&gt;\nset Dba__Pools=dc2\ndotnet run</div>It needs only that connection string and a network path to the servers it monitors. Connection strings are decrypted with the Data Protection keys this app keeps in the same database: nothing secret is copied. It refuses to start against a database that has not been migrated by this version of the app. Several workers can serve one pool: every run is claimed with a lease, so none repeats work.</div>';
    }
    load(); setInterval(function () { if (!document.hidden) load(); }, 15000);
  };

  // ================================================================== channel editors for WhatsApp and SMS
  D.channelEditors = {
    WhatsApp: function (c, reload) {
      var cfg = (c && c.config) || { TemplateName: 'dba_alert', LanguageCode: 'en', ApiVersion: 'v20.0', ParameterCount: 2 };
      modal(c ? 'Edit WhatsApp channel' : 'New WhatsApp channel',
        '<div class="small text-muted mb-2">Uses the official WhatsApp Business Platform (Cloud API). A business-initiated message must use a <b>template approved by Meta</b>. Create one in WhatsApp Manager with body text such as <code>VishAI DBA alert: {{1}}. {{2}}</code>; {{1}} is a one-line headline, {{2}} the detail and a link. No query text, credentials or file paths are ever sent.</div>' +
        '<div class="row g-2"><div class="col-8"><label class="form-label small mb-1">Name</label><input id="w-name" class="form-control form-control-sm" value="' + esc(c ? c.name : 'WhatsApp') + '"></div><div class="col-4 d-flex align-items-end"><div class="form-check form-switch"><input class="form-check-input" type="checkbox" id="w-en" ' + (!c || c.enabled ? 'checked' : '') + '><label class="form-check-label small" for="w-en">Enabled</label></div></div>' +
        '<div class="col-6"><label class="form-label small mb-1">Phone number id</label><input id="w-pid" class="form-control form-control-sm" value="' + esc(cfg.PhoneNumberId || '') + '" placeholder="digits from WhatsApp Manager"></div>' +
        '<div class="col-6"><label class="form-label small mb-1">Template name</label><input id="w-tpl" class="form-control form-control-sm" value="' + esc(cfg.TemplateName || '') + '"></div>' +
        '<div class="col-4"><label class="form-label small mb-1">Language</label><input id="w-lang" class="form-control form-control-sm" value="' + esc(cfg.LanguageCode || 'en') + '"></div><div class="col-4"><label class="form-label small mb-1">API version</label><input id="w-ver" class="form-control form-control-sm" value="' + esc(cfg.ApiVersion || 'v20.0') + '"></div>' +
        '<div class="col-4"><label class="form-label small mb-1">Template parameters</label><select id="w-np" class="form-select form-select-sm">' + opts([[1, '1 (headline)'], [2, '2 (headline, detail)']], cfg.ParameterCount || 2) + '</select></div>' +
        '<div class="col-12"><label class="form-label small mb-1">Access token</label><input id="w-tok" type="password" class="form-control form-control-sm" autocomplete="new-password" placeholder="' + (c && c.hasSecret ? '•••••••• (leave empty to keep)' : 'permanent token of a system user') + '"><div class="dba-help">Stored encrypted. Never shown again, never logged, never in an export. It is only ever sent to graph.facebook.com.</div></div></div>',
        [{ text: 'Cancel', cls: 'btn-outline-secondary' }, { text: 'Save', onClick: async function (el) {
          var body = { kind: 'WhatsApp', name: $('#w-name', el).value, enabled: $('#w-en', el).checked, config: { PhoneNumberId: $('#w-pid', el).value.trim(), TemplateName: $('#w-tpl', el).value.trim(), LanguageCode: $('#w-lang', el).value.trim(), ApiVersion: $('#w-ver', el).value.trim(), ParameterCount: Number($('#w-np', el).value) }, secret: $('#w-tok', el).value || null };
          await api(c ? 'PUT' : 'POST', '/channels' + (c ? '/' + c.id : ''), body); toast('Saved.'); reload(); return false;
        } }], 'modal-lg');
    },
    Sms: function (c, reload) {
      var cfg = (c && c.config) || { Provider: 'Twilio' };
      modal(c ? 'Edit SMS channel' : 'New SMS channel',
        '<div class="small text-muted mb-2">Choose a provider. <b>Twilio</b> is built in; <b>Webhook</b> posts a small JSON message to your own gateway (any SMS provider can sit behind it). Messages are one short plain-text line.</div>' +
        '<div class="row g-2"><div class="col-8"><label class="form-label small mb-1">Name</label><input id="s-name" class="form-control form-control-sm" value="' + esc(c ? c.name : 'SMS') + '"></div><div class="col-4 d-flex align-items-end"><div class="form-check form-switch"><input class="form-check-input" type="checkbox" id="s-en" ' + (!c || c.enabled ? 'checked' : '') + '><label class="form-check-label small" for="s-en">Enabled</label></div></div>' +
        '<div class="col-12"><label class="form-label small mb-1">Provider</label><select id="s-prov" class="form-select form-select-sm">' + opts(['Twilio', 'Webhook'], cfg.Provider) + '</select></div>' +
        '<div id="s-tw" class="row g-2 m-0 p-0"><div class="col-12"><label class="form-label small mb-1">Account SID</label><input id="s-sid" class="form-control form-control-sm" value="' + esc(cfg.AccountSid || '') + '" placeholder="AC…"></div>' +
        '<div class="col-6"><label class="form-label small mb-1">From number or sender id</label><input id="s-from" class="form-control form-control-sm" value="' + esc(cfg.From || '') + '" placeholder="+14155550123"></div><div class="col-6"><label class="form-label small mb-1">…or messaging service SID</label><input id="s-ms" class="form-control form-control-sm" value="' + esc(cfg.MessagingServiceSid || '') + '" placeholder="MG…"></div></div>' +
        '<div id="s-wh" class="row g-2 m-0 p-0"><div class="col-12"><label class="form-label small mb-1">Gateway address (https)</label><input id="s-url" class="form-control form-control-sm" value="' + esc(cfg.WebhookUrl || '') + '" placeholder="https://sms-gateway.example.com/send"><div class="dba-help">Receives {"to":"+…","message":"…","kind":"Opened"} with the token below as a Bearer token. Must be a public https address.</div></div></div>' +
        '<div class="col-12"><label class="form-label small mb-1">Auth token / bearer token</label><input id="s-tok" type="password" class="form-control form-control-sm" autocomplete="new-password" placeholder="' + (c && c.hasSecret ? '•••••••• (leave empty to keep)' : '') + '"><div class="dba-help">Stored encrypted. Never shown again, never logged, never in an export.</div></div></div>',
        [{ text: 'Cancel', cls: 'btn-outline-secondary' }, { text: 'Save', onClick: async function (el) {
          var prov = $('#s-prov', el).value;
          var body = { kind: 'Sms', name: $('#s-name', el).value, enabled: $('#s-en', el).checked, config: { Provider: prov, AccountSid: $('#s-sid', el).value.trim(), From: $('#s-from', el).value.trim(), MessagingServiceSid: $('#s-ms', el).value.trim(), WebhookUrl: $('#s-url', el).value.trim() }, secret: $('#s-tok', el).value || null };
          await api(c ? 'PUT' : 'POST', '/channels' + (c ? '/' + c.id : ''), body); toast('Saved.'); reload(); return false;
        } }], 'modal-lg');
      setTimeout(function () { var el = document.querySelector('.modal.show'); if (!el) return; function sync() { var t = $('#s-prov', el).value === 'Twilio'; $('#s-tw', el).style.display = t ? '' : 'none'; $('#s-wh', el).style.display = t ? 'none' : ''; } $('#s-prov', el).addEventListener('change', sync); sync(); }, 150);
    }
  };

  // ================================================================== digests tab (inside the notifications page)
  D.digestsTab = async function (el, ctx) {
    var digests = [], tz = Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC';
    try { digests = await api('GET', '/digests'); } catch (e) { el.innerHTML = box('danger', esc(e.message)); return; }
    el.innerHTML = '<div class="small text-muted mb-2">A digest is a scheduled summary: status of every server, open incidents, what was opened and resolved, missed backups, volumes filling up, failed notifications. It goes through a channel like any notification. A digest that was missed for a long time (the service was down) is skipped, not sent late.</div>' +
      (D.isAdmin() ? '<div class="mb-2"><button class="btn btn-primary btn-sm" id="g-add" ' + (ctx.channels.length ? '' : 'disabled') + '>+ Digest</button>' + (ctx.channels.length ? '' : ' <span class="small text-muted ms-2">Add a channel first.</span>') + '</div>' : '') +
      '<div class="card"><div class="table-responsive"><table class="table table-sm align-middle mb-0"><thead><tr><th>Name</th><th>When</th><th>Channel</th><th>To</th><th>Last sent</th><th></th></tr></thead><tbody>' +
      (digests.length ? digests.map(function (d) { return '<tr><td><b>' + esc(d.name) + '</b> ' + (d.enabled ? '' : chip('NotApplicable', 'Off')) + (d.environment ? '<div class="small text-muted">' + esc(d.environment) + ' only</div>' : '') + '</td><td class="small">' + esc(d.frequency === 'Weekly' ? 'Every ' + d.dayOfWeek : 'Every day') + ' at ' + esc(d.localTime) + ' (' + esc(d.timeZoneId || 'UTC') + ')<div class="text-muted">next: ' + esc(d.nextDueUtc ? D.local(d.nextDueUtc) : '') + '</div></td><td class="small">' + esc(d.channel) + '</td><td class="small">' + esc(d.recipients) + '</td><td class="small">' + (d.lastSentUtc ? esc(D.ago(d.lastSentUtc)) : '—') + '</td>' +
        '<td class="text-end text-nowrap"><button class="btn btn-sm btn-outline-secondary py-0" data-gprev="' + d.id + '">Preview</button> ' + (D.isOp() ? '<button class="btn btn-sm btn-outline-primary py-0" data-gsend="' + d.id + '">Send now</button> ' : '') + (D.isAdmin() ? '<button class="btn btn-sm btn-outline-secondary py-0" data-gedit="' + d.id + '">Edit</button> <button class="btn btn-sm btn-outline-danger py-0" data-gdel="' + d.id + '">Delete</button>' : '') + '</td></tr>'; }).join('') : '<tr><td colspan="6" class="p-3 text-muted">No digests yet.</td></tr>') + '</tbody></table></div></div>';

    function form(d) {
      d = d || { name: 'Daily summary', enabled: true, frequency: 'Daily', localTime: '08:00', dayOfWeek: 'Monday', timeZoneId: tz, channelId: ctx.channels[0] && ctx.channels[0].id, recipients: '', environment: '' };
      modal(d.id ? 'Edit digest' : 'New digest',
        '<div class="row g-2"><div class="col-8"><label class="form-label small mb-1">Name</label><input id="g-name" class="form-control form-control-sm" value="' + esc(d.name) + '"></div><div class="col-4 d-flex align-items-end"><div class="form-check form-switch"><input class="form-check-input" type="checkbox" id="g-en" ' + (d.enabled ? 'checked' : '') + '><label class="form-check-label small" for="g-en">Enabled</label></div></div>' +
        '<div class="col-4"><label class="form-label small mb-1">How often</label><select id="g-freq" class="form-select form-select-sm">' + opts(['Daily', 'Weekly'], d.frequency) + '</select></div><div class="col-4" id="g-dowc"><label class="form-label small mb-1">Day</label><select id="g-dow" class="form-select form-select-sm">' + opts(['Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday', 'Sunday'], d.dayOfWeek || 'Monday') + '</select></div><div class="col-4"><label class="form-label small mb-1">Time (HH:mm)</label><input id="g-time" class="form-control form-control-sm" value="' + esc(d.localTime) + '"></div>' +
        '<div class="col-6"><label class="form-label small mb-1">Time zone</label><input id="g-tz" class="form-control form-control-sm" value="' + esc(d.timeZoneId || tz) + '"></div><div class="col-6"><label class="form-label small mb-1">Only this environment (optional)</label><select id="g-env" class="form-select form-select-sm"><option value="">All</option>' + opts(ENVS, d.environment) + '</select></div>' +
        '<div class="col-12"><label class="form-label small mb-1">Channel</label><select id="g-ch" class="form-select form-select-sm">' + opts(ctx.channels.map(function (c) { return [c.id, c.name + ' (' + c.kind + ')']; }), d.channelId) + '</select></div>' +
        '<div class="col-12"><label class="form-label small mb-1">Recipients</label><input id="g-to" class="form-control form-control-sm" value="' + esc(d.recipients) + '" placeholder="team@company.com, or +14155550123 for WhatsApp / SMS"></div></div>',
        [{ text: 'Cancel', cls: 'btn-outline-secondary' }, { text: 'Save', onClick: async function (m) {
          var body = { name: $('#g-name', m).value, enabled: $('#g-en', m).checked, frequency: $('#g-freq', m).value, localTime: $('#g-time', m).value, dayOfWeek: $('#g-dow', m).value, timeZoneId: $('#g-tz', m).value, channelId: Number($('#g-ch', m).value), recipients: $('#g-to', m).value, environment: $('#g-env', m).value || null };
          await api(d.id ? 'PUT' : 'POST', '/digests' + (d.id ? '/' + d.id : ''), body); toast('Saved.'); ctx.load(); return false;
        } }], 'modal-lg');
      setTimeout(function () { var m = document.querySelector('.modal.show'); if (!m) return; function sync() { $('#g-dowc', m).style.display = $('#g-freq', m).value === 'Weekly' ? '' : 'none'; } $('#g-freq', m).addEventListener('change', sync); sync(); }, 150);
    }
    el.onclick = async function (e) {
      if (e.target.closest('#g-add')) { form(null); return; }
      var ed = e.target.closest('[data-gedit]'); if (ed) { form(digests.find(function (d) { return d.id == ed.getAttribute('data-gedit'); })); return; }
      var del = e.target.closest('[data-gdel]'); if (del) { if (confirm('Delete this digest?')) { try { await api('DELETE', '/digests/' + del.getAttribute('data-gdel')); toast('Deleted.'); ctx.load(); } catch (err) { toast(err.message, 'danger'); } } return; }
      var snd = e.target.closest('[data-gsend]'); if (snd) { try { var r = await api('POST', '/digests/' + snd.getAttribute('data-gsend') + '/send'); toast(r.note); } catch (err) { toast(err.message, 'danger'); } return; }
      var pv = e.target.closest('[data-gprev]'); if (pv) {
        var d = digests.find(function (x) { return x.id == pv.getAttribute('data-gprev'); });
        try { var p = await api('POST', '/digests/preview', { name: d.name, enabled: true, frequency: d.frequency, localTime: d.localTime, channelId: d.channelId, recipients: d.recipients, environment: d.environment }); modal('Preview: ' + p.subject, '<div class="border rounded p-3">' + p.html + '</div><div class="small text-muted mt-2">Phone text: ' + esc(p.text) + '</div>', null, 'modal-lg'); } catch (err) { toast(err.message, 'danger'); }
      }
    };
  };
})();
