/* DBA Intelligence: policies, notifications, maintenance windows, rule catalog, audit. */
(function () {
  'use strict';
  var D = window.VADba; if (!D) return;
  var esc = D.esc, $ = D.$, api = D.api, chip = D.chip, sevChip = D.sevChip, box = D.box, toast = D.toast, modal = D.modal;

  function opts(list, sel) { return list.map(function (o) { var v = Array.isArray(o) ? o[0] : o, t = Array.isArray(o) ? o[1] : o; return '<option value="' + esc(v) + '" ' + (String(v) === String(sel) ? 'selected' : '') + '>' + esc(t) + '</option>'; }).join(''); }
  async function targetList() { try { return (await api('GET', '/targets?pageSize=200')).items; } catch (e) { return []; } }
  var ENVS = ['Production', 'Staging', 'Test', 'Development', 'DR'];
  function humanize(n) { return n.replace(/([a-z])([A-Z])/g, '$1 $2').replace(/Pct/, '%').replace(/Gb/, 'GB').replace(/Minutes/, '(min)').replace(/Hours/, '(h)').replace(/Days/, '(days)'); }

  // ================================================================= policies
  D.pages.policies = function (root) {
    var st = { key: 'backup', scope: D.param('targetId') ? 'Instance' : 'Global', environment: 'Production', targetId: D.param('targetId') || '', database: '' }, targets = [], dbs = [];
    var ENUMS = { FullDay: ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'], ExpectedRecoveryModel: ['Any', 'Full', 'Inferred'] };
    async function loadDbs() {
      dbs = []; if (!st.targetId) return;
      try { var t = await api('GET', '/targets/' + st.targetId); dbs = (t.backups && t.backups.databases || []).map(function (x) { return x.name; }); } catch (e) { /* free text still works */ }
    }
    async function draw() {
      var ro = !D.isAdmin(), p = null, err = '';
      try {
        if ((st.scope === 'Instance' || st.scope === 'Database') && !st.targetId) err = 'Choose a connection.';
        else if (st.scope === 'Database' && !st.database) err = 'Choose a database.';
        else p = await api('GET', '/policies?' + D.qs({ key: st.key, scope: st.scope, targetId: st.scope === 'Instance' || st.scope === 'Database' ? st.targetId : '', database: st.scope === 'Database' ? st.database : '', environment: st.scope === 'Environment' ? st.environment : '' }));
      } catch (e) { err = e.message; }
      root.innerHTML = '<div class="small"><a href="/Dba">← DBA Intelligence</a></div><h3 class="mb-1">📐 Policies</h3><div class="text-muted small mb-3">Backup schedule, disk thresholds and alert rules. A setting you change here applies from this level down: Global → Environment → Server → Database, and the most specific value wins. Only what you override is stored, so a change to a global default still reaches everything that did not override it. Every change is audited.</div>' +
        (ro ? box('info', 'Only an administrator can change policies. You can read them.') : '') +
        '<div class="card p-3 mb-3"><div class="d-flex flex-wrap gap-2 align-items-end"><div><label class="form-label small mb-1">Policy</label><div class="btn-group btn-group-sm" id="p-key">' + [['backup', 'Backups'], ['disk', 'Disk'], ['performance', 'Performance'], ['alerting', 'Alerting']].map(function (k) { return '<button class="btn btn-outline-primary ' + (st.key === k[0] ? 'active' : '') + '" data-key="' + k[0] + '">' + k[1] + '</button>'; }).join('') + '</div></div>' +
        '<div><label class="form-label small mb-1">Applies to</label><select id="p-scope" class="form-select form-select-sm">' + opts([['Global', 'Everything (global default)'], ['Environment', 'An environment'], ['Instance', 'One server'], ['Database', 'One database']], st.scope) + '</select></div>' +
        (st.scope === 'Environment' ? '<div><label class="form-label small mb-1">Environment</label><select id="p-env" class="form-select form-select-sm">' + opts(ENVS, st.environment) + '</select></div>' : '') +
        (st.scope === 'Instance' || st.scope === 'Database' ? '<div><label class="form-label small mb-1">Server</label><select id="p-target" class="form-select form-select-sm"><option value="">Choose…</option>' + opts(targets.map(function (t) { return [t.id, t.name]; }), st.targetId) + '</select></div>' : '') +
        (st.scope === 'Database' ? '<div><label class="form-label small mb-1">Database</label><input id="p-db" class="form-control form-control-sm" list="p-dbs" value="' + esc(st.database) + '"><datalist id="p-dbs">' + dbs.map(function (n) { return '<option value="' + esc(n) + '">'; }).join('') + '</datalist></div>' : '') + '</div></div>' +
        (err ? box('warning', esc(err)) : renderFields(p, ro));
    }
    function renderFields(p, ro) {
      return '<div class="card p-3"><div class="d-flex justify-content-between align-items-center mb-2"><div class="fw-semibold">' + esc({ backup: 'Backup policy', disk: 'Disk policy', performance: 'Performance policy', alerting: 'Alerting policy' }[p.key]) + ' · ' + esc(p.scope === 'Global' ? 'global default' : p.scope.toLowerCase()) + '</div><div class="small text-muted">Tick <b>Override</b> to set a value at this level; unticked values are inherited.</div></div><div class="row g-3">' +
        p.fields.map(function (f) {
          var inh = f.inherited, val = f.value, ctl;
          var id = 'f-' + f.name, dis = ro || !f.overridden ? 'disabled' : '';
          if (ENUMS[f.name]) ctl = '<select class="form-select form-select-sm" id="' + id + '" ' + dis + '>' + opts(ENUMS[f.name], val) + '</select>';
          else if (f.type === 'bool') ctl = '<div class="form-check form-switch"><input class="form-check-input" type="checkbox" id="' + id + '" ' + (val ? 'checked' : '') + ' ' + dis + '></div>';
          else if (f.type === 'int' || f.type === 'number') ctl = '<input type="number" step="' + (f.type === 'int' ? '1' : 'any') + '" class="form-control form-control-sm" id="' + id + '" value="' + esc(val) + '" ' + dis + '>';
          else ctl = '<input class="form-control form-control-sm" id="' + id + '" value="' + esc(val) + '" ' + dis + '>';
          return '<div class="col-md-6"><div class="dba-field ' + (f.overridden ? 'overridden' : '') + '"><div class="d-flex justify-content-between"><label class="form-label small mb-1 fw-semibold" for="' + id + '">' + esc(humanize(f.name)) + '</label>' +
            (ro ? '' : '<div class="form-check mb-0"><input class="form-check-input" type="checkbox" data-ov="' + esc(f.name) + '" id="ov-' + esc(f.name) + '" ' + (f.overridden ? 'checked' : '') + '><label class="form-check-label small" for="ov-' + esc(f.name) + '">Override</label></div>') + '</div>' + ctl +
            '<div class="dba-help">' + esc(f.help || '') + (p.scope !== 'Global' ? ' <span class="text-muted">Inherited: ' + esc(String(inh)) + '</span>' : '') + '</div></div></div>';
        }).join('') + '</div>' + (ro ? '' : '<div class="mt-3"><button class="btn btn-primary" id="p-save">Save</button> <span class="small text-muted ms-2" id="p-msg"></span></div>') + '</div>';
    }
    root.addEventListener('click', async function (e) {
      var k = e.target.closest('[data-key]'); if (k) { st.key = k.getAttribute('data-key'); draw(); return; }
      if (e.target.id === 'p-save') {
        var over = {}; D.$all('[data-ov]', root).forEach(function (cb) {
          if (!cb.checked) return; var n = cb.getAttribute('data-ov'), el = $('#f-' + n, root);
          over[n] = el.type === 'checkbox' ? el.checked : el.type === 'number' ? Number(el.value) : el.value;
        });
        e.target.disabled = true;
        try { await api('PUT', '/policies', { key: st.key, scope: st.scope, targetId: st.targetId ? Number(st.targetId) : null, database: st.database || null, environment: st.scope === 'Environment' ? st.environment : null, overrides: over }); toast('Saved.'); await draw(); }
        catch (err) { toast(err.message, 'danger'); e.target.disabled = false; }
      }
    });
    root.addEventListener('change', async function (e) {
      if (e.target.matches('[data-ov]')) { var n = e.target.getAttribute('data-ov'), el = $('#f-' + n, root); if (el) el.disabled = !e.target.checked; e.target.closest('.dba-field').classList.toggle('overridden', e.target.checked); return; }
      if (e.target.id === 'p-scope') { st.scope = e.target.value; await draw(); }
      else if (e.target.id === 'p-env') { st.environment = e.target.value; await draw(); }
      else if (e.target.id === 'p-target') { st.targetId = e.target.value; st.database = ''; await loadDbs(); await draw(); }
      else if (e.target.id === 'p-db') { st.database = e.target.value.trim(); await draw(); }
    });
    (async function () { targets = await targetList(); await loadDbs(); draw(); })();
  };

  // ================================================================= notifications
  D.pages.notifications = function (root) {
    var tab = D.param('tab') || 'channels', channels = [], routes = [], targets = [], qf = 'problem', timer = null;
    async function load() {
      try { channels = await api('GET', '/channels'); routes = await api('GET', '/routing'); } catch (e) { root.innerHTML = '<div class="p-3">' + box('danger', esc(e.message)) + '</div>'; return; }
      draw();
    }
    function draw() {
      root.innerHTML = '<div class="small"><a href="/Dba">← DBA Intelligence</a></div><h3 class="mb-1">📨 Notifications</h3><div class="text-muted small mb-3">Incidents are written to a queue first and sent afterwards, so a crash or a mail outage cannot lose an alert. A message that fails is retried with growing delays, and stays visible here until it is delivered or you retry it. Messages never contain passwords, connection strings, query text or file paths.</div>' +
        '<ul class="nav nav-tabs dba-tabs mb-3">' + [['channels', 'Channels'], ['routing', 'Routing rules'], ['digests', 'Digests'], ['queue', 'Delivery queue']].map(function (t) { return '<li class="nav-item"><a class="nav-link ' + (tab === t[0] ? 'active' : '') + '" data-tab="' + t[0] + '">' + t[1] + '</a></li>'; }).join('') + '</ul><div id="n-body"></div>';
      var el = $('#n-body', root); ({ channels: drawChannels, routing: drawRouting, queue: drawQueue, digests: function (e2) { D.digestsTab(e2, { channels: channels, load: load }); } }[tab])(el);
    }
    function drawChannels(el) {
      el.innerHTML = (D.isAdmin() ? '<div class="mb-2 d-flex flex-wrap gap-2"><button class="btn btn-primary btn-sm" id="c-add">+ Email channel</button><button class="btn btn-outline-primary btn-sm" id="c-add-wa">+ WhatsApp channel</button><button class="btn btn-outline-primary btn-sm" id="c-add-sms">+ SMS channel</button></div>' : '') +
        '<div class="card"><div class="table-responsive"><table class="table table-sm align-middle mb-0"><thead><tr><th>Name</th><th>Kind</th><th>Enabled</th><th>Server</th><th>Password</th><th>Last test</th><th></th></tr></thead><tbody>' +
        (channels.length ? channels.map(function (c) {
          var cfg = c.config || {};
          return '<tr><td><b>' + esc(c.name) + '</b></td><td>' + esc(c.kind) + '</td><td>' + (c.enabled ? chip('Ok', 'On') : chip('NotApplicable', 'Off')) + '</td><td class="small">' + (c.kind === 'WhatsApp' ? 'Phone number id ' + esc(cfg.PhoneNumberId || '') + ' · template ' + esc(cfg.TemplateName || '') : c.kind === 'Sms' ? esc(cfg.Provider || '') + (cfg.Provider === 'Webhook' ? ' · ' + esc(cfg.WebhookUrl || '') : ' · ' + esc(cfg.MessagingServiceSid || cfg.From || '')) : cfg.UseAppSmtp !== false ? 'Report scheduler email settings' : esc(cfg.Host + ':' + (cfg.Port || 587)) + ' · ' + esc(cfg.FromAddress || '')) + '</td>' +
            '<td class="small">' + (c.hasSecret ? '<span class="text-muted">' + esc(c.secret) + ' (set)</span>' : '<span class="text-muted">none</span>') + '</td><td class="small">' + (c.lastTestUtc ? chip(c.lastTestResult === 'OK' ? 'Ok' : 'Failed', c.lastTestResult === 'OK' ? 'OK' : 'Failed') + ' ' + esc(D.ago(c.lastTestUtc)) + (c.lastTestResult !== 'OK' ? '<div class="text-danger">' + esc(c.lastTestResult || '') + '</div>' : '') : '—') + '</td>' +
            '<td class="text-end text-nowrap">' + (D.isAdmin() ? '<button class="btn btn-sm btn-outline-secondary py-0" data-ctest="' + c.id + '">Send test</button> <button class="btn btn-sm btn-outline-secondary py-0" data-cedit="' + c.id + '">Edit</button> <button class="btn btn-sm btn-outline-danger py-0" data-cdel="' + c.id + '">Delete</button>' : '') + '</td></tr>';
        }).join('') : '<tr><td colspan="7" class="p-3 text-muted">No channels yet. Add an email channel, then a routing rule, so incidents reach someone.</td></tr>') + '</tbody></table></div></div>';
    }
    function channelModal(c) {
      var cfg = (c && c.config) || { UseAppSmtp: true, Port: 587, Security: 'StartTls', FromName: 'VishAI DBA' };
      modal(c ? 'Edit email channel' : 'New email channel',
        '<div class="mb-2"><label class="form-label small mb-1">Name</label><input id="c-name" class="form-control form-control-sm" value="' + esc(c ? c.name : 'DBA email') + '"></div>' +
        '<div class="form-check form-switch mb-2"><input class="form-check-input" type="checkbox" id="c-en" ' + (!c || c.enabled ? 'checked' : '') + '><label class="form-check-label small" for="c-en">Enabled</label></div>' +
        '<div class="form-check form-switch mb-2"><input class="form-check-input" type="checkbox" id="c-app" ' + (cfg.UseAppSmtp !== false ? 'checked' : '') + '><label class="form-check-label small" for="c-app">Use the report scheduler\'s email settings (Configure page)</label></div>' +
        '<div id="c-smtp" class="row g-2"><div class="col-8"><label class="form-label small mb-1">SMTP host</label><input id="c-host" class="form-control form-control-sm" value="' + esc(cfg.Host || '') + '"></div><div class="col-4"><label class="form-label small mb-1">Port</label><input id="c-port" type="number" class="form-control form-control-sm" value="' + esc(cfg.Port || 587) + '"></div>' +
        '<div class="col-6"><label class="form-label small mb-1">Security</label><select id="c-sec" class="form-select form-select-sm">' + opts(['StartTls', 'SslOnConnect', 'Auto', 'None'], cfg.Security || 'StartTls') + '</select></div><div class="col-6"><label class="form-label small mb-1">User name</label><input id="c-user" class="form-control form-control-sm" value="' + esc(cfg.Username || '') + '" autocomplete="off"></div>' +
        '<div class="col-12"><label class="form-label small mb-1">Password</label><input id="c-pw" type="password" class="form-control form-control-sm" autocomplete="new-password" placeholder="' + (c && c.hasSecret ? '•••••••• (leave empty to keep)' : '') + '"><div class="dba-help">Stored encrypted. It is never shown again and never written to logs or exports.</div></div>' +
        '<div class="col-7"><label class="form-label small mb-1">From address</label><input id="c-from" class="form-control form-control-sm" value="' + esc(cfg.FromAddress || '') + '"></div><div class="col-5"><label class="form-label small mb-1">From name</label><input id="c-fname" class="form-control form-control-sm" value="' + esc(cfg.FromName || 'VishAI DBA') + '"></div></div>',
        [{ text: 'Cancel', cls: 'btn-outline-secondary' }, { text: 'Save', onClick: async function (el) {
          var cfgOut = { UseAppSmtp: $('#c-app', el).checked, Provider: 'Smtp', Host: $('#c-host', el).value.trim(), Port: Number($('#c-port', el).value) || 587, Security: $('#c-sec', el).value, Username: $('#c-user', el).value.trim() || null, FromAddress: $('#c-from', el).value.trim(), FromName: $('#c-fname', el).value.trim() };
          var body = { kind: 'Email', name: $('#c-name', el).value, enabled: $('#c-en', el).checked, config: cfgOut, secret: $('#c-pw', el).value || null };
          await api(c ? 'PUT' : 'POST', '/channels' + (c ? '/' + c.id : ''), body); toast('Saved.'); await load(); return false;
        } }]);
      var sync = function () { var el = document.querySelector('.modal.show'); if (!el) return; var off = $('#c-app', el).checked; D.$all('#c-smtp input, #c-smtp select', el).forEach(function (i) { i.disabled = off; }); };
      setTimeout(function () { var el = document.querySelector('.modal.show'); if (el) { $('#c-app', el).addEventListener('change', sync); sync(); } }, 150);
    }
    function drawRouting(el) {
      el.innerHTML = (D.isAdmin() ? '<div class="mb-2"><button class="btn btn-primary btn-sm" id="r-add" ' + (channels.length ? '' : 'disabled') + '>+ Routing rule</button>' + (channels.length ? '' : ' <span class="small text-muted ms-2">Add a channel first.</span>') + '</div>' : '') +
        '<div class="small text-muted mb-2">The lowest priority number is checked first; every matching rule sends. An incident that matches no rule is recorded with a "no route" note, so a silent gap is visible.</div><div class="card"><div class="table-responsive"><table class="table table-sm align-middle mb-0"><thead><tr><th>Rule</th><th>Matches</th><th>Sends via</th><th>Recipients</th><th>Timing</th><th></th></tr></thead><tbody>' +
        (routes.length ? routes.map(function (r) {
          return '<tr><td><b>' + esc(r.name) + '</b> ' + (r.enabled ? '' : chip('NotApplicable', 'Off')) + '<div class="small text-muted">priority ' + r.priority + '</div></td><td class="small">' + sevChip(r.minSeverity) + ' and above' + (r.environment ? ' · ' + esc(r.environment) : '') + (r.targetId ? ' · server ' + r.targetId : '') + (r.databasePattern ? ' · db ' + esc(r.databasePattern) : '') + (r.ruleIdPattern ? ' · rule ' + esc(r.ruleIdPattern) : '') + '</td>' +
            '<td class="small">' + esc(r.channel) + '</td><td class="small">' + esc(r.recipients) + (r.escalationRecipients ? '<div class="text-muted">escalates to ' + esc(r.escalationRecipients) + '</div>' : '') + '</td><td class="small">' + (r.sendRecovery ? 'recovery message · ' : '') + (r.reminderMinutes ? 'reminder ' + r.reminderMinutes + ' min' : 'default reminders') + (r.escalateAfterMinutes ? ' · escalate ' + r.escalateAfterMinutes + ' min' : '') + '</td>' +
            '<td class="text-end text-nowrap">' + (D.isAdmin() ? '<button class="btn btn-sm btn-outline-secondary py-0" data-redit="' + r.id + '">Edit</button> <button class="btn btn-sm btn-outline-danger py-0" data-rdel="' + r.id + '">Delete</button>' : '') + '</td></tr>';
        }).join('') : '<tr><td colspan="6" class="p-3 text-muted">No routing rules yet.</td></tr>') + '</tbody></table></div></div>';
    }
    async function routeModal(r) {
      if (!targets.length) targets = await targetList();
      r = r || { name: 'All incidents', enabled: true, priority: 100, minSeverity: 'Warning', sendRecovery: true, reminderMinutes: 0, escalateAfterMinutes: 0, recipients: '', channelId: channels[0] && channels[0].id };
      modal(r.id ? 'Edit routing rule' : 'New routing rule',
        '<div class="row g-2"><div class="col-8"><label class="form-label small mb-1">Name</label><input id="r-name" class="form-control form-control-sm" value="' + esc(r.name) + '"></div><div class="col-4"><label class="form-label small mb-1">Priority</label><input id="r-pri" type="number" class="form-control form-control-sm" value="' + esc(r.priority) + '"></div>' +
        '<div class="col-6"><label class="form-label small mb-1">Minimum severity</label><select id="r-sev" class="form-select form-select-sm">' + opts(['Info', 'Warning', 'Critical', 'Emergency'], r.minSeverity) + '</select></div><div class="col-6"><label class="form-label small mb-1">Channel</label><select id="r-ch" class="form-select form-select-sm">' + opts(channels.map(function (c) { return [c.id, c.name + ' (' + c.kind + ')']; }), r.channelId) + '</select></div>' +
        '<div class="col-6"><label class="form-label small mb-1">Environment (optional)</label><select id="r-env" class="form-select form-select-sm"><option value="">Any</option>' + opts(ENVS, r.environment) + '</select></div><div class="col-6"><label class="form-label small mb-1">Server (optional)</label><select id="r-tg" class="form-select form-select-sm"><option value="">Any</option>' + opts(targets.map(function (t) { return [t.id, t.name]; }), r.targetId) + '</select></div>' +
        '<div class="col-6"><label class="form-label small mb-1">Database pattern (optional)</label><input id="r-db" class="form-control form-control-sm" value="' + esc(r.databasePattern || '') + '" placeholder="Sales*"></div><div class="col-6"><label class="form-label small mb-1">Rule pattern (optional)</label><input id="r-rule" class="form-control form-control-sm" value="' + esc(r.ruleIdPattern || '') + '" placeholder="BKP-*, DISK-*"></div>' +
        '<div class="col-12"><label class="form-label small mb-1">Recipients</label><input id="r-to" class="form-control form-control-sm" value="' + esc(r.recipients) + '" placeholder="dba@company.com, oncall@company.com"></div>' +
        '<div class="col-6"><label class="form-label small mb-1">Escalate after (min, 0 = policy default)</label><input id="r-esc" type="number" class="form-control form-control-sm" value="' + esc(r.escalateAfterMinutes) + '"></div><div class="col-6"><label class="form-label small mb-1">Remind every (min, 0 = policy default)</label><input id="r-rem" type="number" class="form-control form-control-sm" value="' + esc(r.reminderMinutes) + '"></div>' +
        '<div class="col-12"><label class="form-label small mb-1">Escalation recipients (optional)</label><input id="r-eto" class="form-control form-control-sm" value="' + esc(r.escalationRecipients || '') + '"></div>' +
        '<div class="col-6"><div class="form-check form-switch"><input class="form-check-input" type="checkbox" id="r-rec" ' + (r.sendRecovery ? 'checked' : '') + '><label class="form-check-label small" for="r-rec">Send a recovery message</label></div></div><div class="col-6"><div class="form-check form-switch"><input class="form-check-input" type="checkbox" id="r-en" ' + (r.enabled ? 'checked' : '') + '><label class="form-check-label small" for="r-en">Enabled</label></div></div></div>',
        [{ text: 'Cancel', cls: 'btn-outline-secondary' }, { text: 'Save', onClick: async function (el) {
          var body = { name: $('#r-name', el).value, enabled: $('#r-en', el).checked, priority: Number($('#r-pri', el).value) || 100, minSeverity: $('#r-sev', el).value, environment: $('#r-env', el).value || null, targetId: $('#r-tg', el).value ? Number($('#r-tg', el).value) : null,
            databasePattern: $('#r-db', el).value || null, ruleIdPattern: $('#r-rule', el).value || null, channelId: Number($('#r-ch', el).value), recipients: $('#r-to', el).value, sendRecovery: $('#r-rec', el).checked, reminderMinutes: Number($('#r-rem', el).value) || 0, escalateAfterMinutes: Number($('#r-esc', el).value) || 0, escalationRecipients: $('#r-eto', el).value || null };
          await api(r.id ? 'PUT' : 'POST', '/routing' + (r.id ? '/' + r.id : ''), body); toast('Saved.'); await load(); return false;
        } }], 'modal-lg');
    }
    async function drawQueue(el) {
      el.innerHTML = '<div class="card p-2 mb-2"><div class="d-flex flex-wrap gap-2 align-items-center"><div class="btn-group btn-group-sm" id="q-f">' + [['problem', 'Failed'], ['Pending', 'Waiting'], ['Sent', 'Sent'], ['', 'All']].map(function (s) { return '<button class="btn btn-outline-secondary ' + (qf === s[0] ? 'active' : '') + '" data-qf="' + s[0] + '">' + s[1] + '</button>'; }).join('') + '</div><button class="btn btn-outline-secondary btn-sm ms-auto" data-exp="notifications">Export</button></div></div><div class="card"><div id="q-body"><div class="p-3 text-muted">Loading…</div></div></div>';
      try {
        var r = await api('GET', '/outbox?' + D.qs({ status: qf, pageSize: 100 }));
        $('#q-body', root).innerHTML = !r.items.length ? '<div class="p-4 text-center text-muted">' + (qf === 'problem' ? 'No failed notifications.' : 'Nothing here.') + '</div>' :
          '<div class="table-responsive"><table class="table table-sm align-middle mb-0"><thead><tr><th>When</th><th>Message</th><th>To</th><th>Status</th><th>Attempts</th><th></th></tr></thead><tbody>' + r.items.map(function (o) {
            return '<tr><td class="small text-nowrap">' + esc(D.utc(o.createdUtc)) + '</td><td class="small"><b>' + esc(o.kind) + '</b> ' + esc(o.subject) + (o.incidentId ? ' <a href="/Dba/Incident?id=' + o.incidentId + '">incident</a>' : '') + (o.lastError ? '<div class="text-danger">' + esc(o.lastError) + '</div>' : '') + '</td><td class="small">' + esc(o.recipients) + '<div class="text-muted">' + esc(o.channel) + '</div></td>' +
              '<td>' + chip(o.status) + (o.status === 'Failed' ? '<div class="small text-muted">next try ' + esc(D.ago(o.nextAttemptUtc).replace('ago', 'from now')) + '</div>' : '') + '</td><td>' + o.attempts + '</td><td class="text-end">' + (o.status === 'Failed' || o.status === 'DeadLetter' ? '<button class="btn btn-sm btn-outline-primary py-0" data-retry="' + o.id + '">Retry now</button>' : '') + '</td></tr>';
          }).join('') + '</tbody></table></div>';
      } catch (e) { $('#q-body', root).innerHTML = '<div class="p-3">' + box('danger', esc(e.message)) + '</div>'; }
    }
    root.addEventListener('click', async function (e) {
      var t = e.target.closest('[data-tab]'); if (t) { tab = t.getAttribute('data-tab'); draw(); return; }
      var f = e.target.closest('[data-qf]'); if (f) { qf = f.getAttribute('data-qf'); draw(); return; }
      if (e.target.closest('#c-add')) { channelModal(null); return; }
      if (e.target.closest('#c-add-wa')) { D.channelEditors.WhatsApp(null, load); return; }
      if (e.target.closest('#c-add-sms')) { D.channelEditors.Sms(null, load); return; }
      var ce = e.target.closest('[data-cedit]'); if (ce) { var chn = channels.find(function (c) { return c.id == ce.getAttribute('data-cedit'); }); if (D.channelEditors[chn.kind]) D.channelEditors[chn.kind](chn, load); else channelModal(chn); return; }
      var cd = e.target.closest('[data-cdel]'); if (cd) { if (confirm('Delete this channel?')) { try { await api('DELETE', '/channels/' + cd.getAttribute('data-cdel')); toast('Deleted.'); load(); } catch (err) { toast(err.message, 'danger'); } } return; }
      var ct = e.target.closest('[data-ctest]'); if (ct) {
        var cid = ct.getAttribute('data-ctest');
        modal('Send a test message', '<label class="form-label small mb-1">Send to</label><input id="t-to" class="form-control" placeholder="you@company.com">', [{ text: 'Cancel', cls: 'btn-outline-secondary' }, { text: 'Send test', onClick: async function (el) {
          var r = await api('POST', '/channels/' + cid + '/test', { recipient: $('#t-to', el).value }); if (!r.success) throw new Error(r.error || 'The test failed.'); toast('Test message sent.'); await load(); return false; } }]);
        return;
      }
      if (e.target.closest('#r-add')) { routeModal(null); return; }
      var re = e.target.closest('[data-redit]'); if (re) { routeModal(routes.find(function (r) { return r.id == re.getAttribute('data-redit'); })); return; }
      var rd = e.target.closest('[data-rdel]'); if (rd) { if (confirm('Delete this routing rule?')) { try { await api('DELETE', '/routing/' + rd.getAttribute('data-rdel')); toast('Deleted.'); load(); } catch (err) { toast(err.message, 'danger'); } } return; }
      var rt = e.target.closest('[data-retry]'); if (rt) { try { await api('POST', '/outbox/' + rt.getAttribute('data-retry') + '/retry'); toast('Queued for another attempt.'); draw(); } catch (err) { toast(err.message, 'danger'); } return; }
      var x = e.target.closest('[data-exp]'); if (x) D.download(x.getAttribute('data-exp'), 'csv');
    });
    load();
  };

  // ================================================================= maintenance
  D.pages.maintenance = function (root) {
    var targets = [];
    async function load() {
      var d; try { d = await api('GET', '/maintenance'); } catch (e) { root.innerHTML = '<div class="p-3">' + box('danger', esc(e.message)) + '</div>'; return; }
      if (!targets.length) targets = await targetList();
      var name = function (id) { var t = targets.find(function (x) { return x.id == id; }); return t ? t.name : 'connection ' + id; };
      function scope(w) { return w.scope === 'All' ? 'Everything' : w.scope === 'Environment' ? 'Environment ' + w.scopeKey : w.scope === 'Instance' ? name(w.scopeKey) : (function (p) { return name(p[0]) + ' / ' + p.slice(1).join('|'); })(String(w.scopeKey).split('|')); }
      root.innerHTML = '<div class="small"><a href="/Dba">← DBA Intelligence</a></div><div class="d-flex justify-content-between align-items-start mb-3"><div><h3 class="mb-1">🛠️ Maintenance windows</h3><div class="text-muted small">While a window is active, new incidents for what it covers are recorded as <b>Suppressed</b> and nobody is messaged. Every window ends by itself, needs a reason and is audited. If the problem is still there afterwards, it is announced then.</div></div>' +
        (D.isOp() ? '<button class="btn btn-primary btn-sm" id="m-add">+ New window</button>' : '') + '</div>' +
        '<div class="card mb-3"><div class="p-3 pb-2 fw-semibold">Windows</div><div class="table-responsive"><table class="table table-sm align-middle mb-0"><thead><tr><th>Name</th><th>Applies to</th><th>When</th><th>Reason</th><th>By</th><th></th></tr></thead><tbody>' +
        (d.windows.length ? d.windows.map(function (w) {
          return '<tr><td><b>' + esc(w.name) + '</b> ' + (w.active ? chip('MaintenanceSuppressed', 'Active now') : '') + '</td><td class="small">' + esc(scope(w)) + '</td><td class="small">' + (w.kind === 'OneOff' ? esc(D.utc(w.startUtc)) + ' → ' + esc(D.utc(w.endUtc)) + '<div class="text-muted">' + esc(D.local(w.startUtc)) + '</div>' : 'Every ' + esc(w.weeklyDays) + ' at ' + esc(w.weeklyStartLocal) + ' for ' + w.durationMinutes + ' min (' + esc(w.timeZoneId || 'UTC') + ')') + '</td><td class="small">' + esc(w.reason) + '</td><td class="small">' + esc(w.createdBy || '') + '</td><td class="text-end">' + (D.isOp() ? '<button class="btn btn-sm btn-outline-danger py-0" data-del="' + w.id + '">Delete</button>' : '') + '</td></tr>';
        }).join('') : '<tr><td colspan="6" class="p-3 text-muted">No maintenance windows.</td></tr>') + '</tbody></table></div></div>' +
        '<div class="card"><div class="p-3 pb-2 fw-semibold">Agreed exceptions <span class="small text-muted fw-normal">(set from an incident with "Accept for a while")</span></div><div class="table-responsive"><table class="table table-sm align-middle mb-0"><thead><tr><th>Applies to</th><th>Until</th><th>Reason</th><th>By</th></tr></thead><tbody>' +
        (d.suppressions.length ? d.suppressions.map(function (s) { return '<tr><td class="small">' + esc((s.targetId ? name(s.targetId) : 'All servers') + (s.databaseName ? ' / ' + s.databaseName : '') + (s.ruleId ? ' · ' + s.ruleId : '')) + '</td><td class="small">' + esc(D.utc(s.untilUtc)) + ' ' + (s.active ? '' : chip('NotApplicable', 'Ended')) + '</td><td class="small">' + esc(s.reason) + '</td><td class="small">' + esc(s.createdBy || '') + '</td></tr>'; }).join('') : '<tr><td colspan="4" class="p-3 text-muted">None.</td></tr>') + '</tbody></table></div></div>';
    }
    function addModal() {
      var now = new Date(), later = new Date(now.getTime() + 3600000), loc = function (d) { return new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 16); };
      var tz = Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC';
      modal('New maintenance window',
        '<div class="row g-2"><div class="col-12"><label class="form-label small mb-1">Name</label><input id="w-name" class="form-control form-control-sm" placeholder="Monthly patching"></div>' +
        '<div class="col-6"><label class="form-label small mb-1">Applies to</label><select id="w-scope" class="form-select form-select-sm">' + opts([['Instance', 'One server'], ['Database', 'One database'], ['Environment', 'An environment'], ['All', 'Everything']], 'Instance') + '</select></div>' +
        '<div class="col-6" id="w-sk"></div>' +
        '<div class="col-6"><label class="form-label small mb-1">Type</label><select id="w-kind" class="form-select form-select-sm">' + opts([['OneOff', 'One time'], ['Weekly', 'Every week']], 'OneOff') + '</select></div><div class="col-6"></div>' +
        '<div id="w-one" class="row g-2 m-0 p-0"><div class="col-6"><label class="form-label small mb-1">Starts (your time)</label><input id="w-start" type="datetime-local" class="form-control form-control-sm" value="' + loc(now) + '"></div><div class="col-6"><label class="form-label small mb-1">Ends (your time)</label><input id="w-end" type="datetime-local" class="form-control form-control-sm" value="' + loc(later) + '"></div></div>' +
        '<div id="w-wk" class="row g-2 m-0 p-0" style="display:none"><div class="col-12"><label class="form-label small mb-1">Days</label><div>' + ['Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat', 'Sun'].map(function (d) { return '<label class="me-2 small"><input type="checkbox" class="w-day" value="' + d + '"> ' + d + '</label>'; }).join('') + '</div></div>' +
        '<div class="col-4"><label class="form-label small mb-1">Start (HH:mm)</label><input id="w-wstart" class="form-control form-control-sm" value="01:00"></div><div class="col-3"><label class="form-label small mb-1">Minutes</label><input id="w-dur" type="number" class="form-control form-control-sm" value="120"></div><div class="col-5"><label class="form-label small mb-1">Time zone</label><input id="w-tz" class="form-control form-control-sm" value="' + esc(tz) + '"></div></div>' +
        '<div class="col-12"><label class="form-label small mb-1">Reason</label><input id="w-reason" class="form-control form-control-sm" placeholder="Required"></div></div>',
        [{ text: 'Cancel', cls: 'btn-outline-secondary' }, { text: 'Create', onClick: async function (el) {
          var scope = $('#w-scope', el).value, kind = $('#w-kind', el).value, key = null;
          if (scope === 'Instance') key = $('#w-t', el).value; else if (scope === 'Database') key = $('#w-t', el).value + '|' + $('#w-db', el).value.trim(); else if (scope === 'Environment') key = $('#w-e', el).value;
          var body = { name: $('#w-name', el).value, scope: scope, scopeKey: key, kind: kind, reason: $('#w-reason', el).value };
          if (kind === 'OneOff') { var s = new Date($('#w-start', el).value), en = new Date($('#w-end', el).value); if (isNaN(s) || isNaN(en)) throw new Error('Choose a start and an end.'); body.startUtc = s.toISOString(); body.endUtc = en.toISOString(); }
          else { body.weeklyDays = D.$all('.w-day', el).filter(function (c) { return c.checked; }).map(function (c) { return c.value; }).join(','); body.weeklyStartLocal = $('#w-wstart', el).value; body.durationMinutes = Number($('#w-dur', el).value); body.timeZoneId = $('#w-tz', el).value; }
          await api('POST', '/maintenance', body); toast('Created.'); await load(); return false;
        } }], 'modal-lg');
      setTimeout(function () {
        var el = document.querySelector('.modal.show'); if (!el) return;
        function sync() {
          var s = $('#w-scope', el).value;
          $('#w-sk', el).innerHTML = s === 'All' ? '' : s === 'Environment' ? '<label class="form-label small mb-1">Environment</label><select id="w-e" class="form-select form-select-sm">' + opts(ENVS, 'Production') + '</select>' :
            '<label class="form-label small mb-1">Server</label><select id="w-t" class="form-select form-select-sm">' + opts(targets.map(function (t) { return [t.id, t.name]; })) + '</select>' + (s === 'Database' ? '<input id="w-db" class="form-control form-control-sm mt-1" placeholder="Database name">' : '');
          var wk = $('#w-kind', el).value === 'Weekly'; $('#w-one', el).style.display = wk ? 'none' : ''; $('#w-wk', el).style.display = wk ? '' : 'none';
        }
        $('#w-scope', el).addEventListener('change', sync); $('#w-kind', el).addEventListener('change', sync); sync();
      }, 150);
    }
    root.addEventListener('click', async function (e) {
      if (e.target.closest('#m-add')) { addModal(); return; }
      var d = e.target.closest('[data-del]'); if (d && confirm('Delete this window? Alerts it was holding back will be announced if the problems are still there.')) { try { await api('DELETE', '/maintenance/' + d.getAttribute('data-del')); toast('Deleted.'); load(); } catch (err) { toast(err.message, 'danger'); } }
    });
    load();
  };

  // ================================================================= rule catalog
  D.pages.rules = function (root) {
    api('GET', '/rules').then(function (rules) {
      var groups = {}; rules.forEach(function (r) { (groups[r.category] = groups[r.category] || []).push(r); });
      root.innerHTML = '<div class="small"><a href="/Dba">← DBA Intelligence</a></div><h3 class="mb-1">Rule catalog</h3><div class="text-muted small mb-3">Every check the module runs, with its stable id and version, what it means, what it needs and how to confirm a fix. Findings quote these ids. Rules are deterministic: no model or network call decides whether something is wrong.</div>' +
        Object.keys(groups).map(function (g) {
          return '<h5 class="mt-3">' + esc(g) + '</h5>' + groups[g].map(function (r) {
            function li(a) { return '<ul class="mb-0 ps-3">' + a.map(function (x) { return '<li>' + esc(x) + '</li>'; }).join('') + '</ul>'; }
            return '<details class="card mb-2"><summary class="p-3" style="cursor:pointer"><span class="dba-mono">' + esc(r.id) + '</span> · v' + r.version + ' <b class="ms-1">' + esc(r.name) + '</b> ' + sevChip(r.defaultSeverity) + '</summary><div class="px-3 pb-3"><dl class="dba-contract mb-0"><dt>What it checks</dt><dd>' + esc(r.description) + '</dd><dt>Applies to</dt><dd>' + esc(r.applicability) + '</dd><dt>Impact</dt><dd>' + esc(r.impact) + '</dd><dt>Suggested action</dt><dd>' + esc(r.action) + '</dd><dt>Alternatives</dt><dd>' + li(r.alternatives) + '</dd>' +
              '<dt>Expected benefit</dt><dd>' + esc(r.expectedBenefit) + '</dd><dt>Risks</dt><dd>' + li(r.risks) + '</dd><dt>Prerequisites</dt><dd>' + li(r.prerequisites) + '</dd><dt>Permissions</dt><dd>' + esc(r.permissions) + '</dd><dt>Confirm the fix</dt><dd>' + esc(r.validation) + '</dd><dt>Rollback</dt><dd>' + esc(r.rollback) + '</dd><dt>Documentation</dt><dd><a href="' + esc(r.docUrl) + '" target="_blank" rel="noopener noreferrer">' + esc(r.docUrl) + '</a></dd></dl></div></details>';
          }).join('');
        }).join('');
    }).catch(function (e) { root.innerHTML = '<div class="p-3">' + box('danger', esc(e.message)) + '</div>'; });
  };

  // ================================================================= audit
  D.pages.audit = function (root) {
    var f = { action: '', user: '', page: 1 };
    root.innerHTML = '<div class="small"><a href="/Dba">← DBA Intelligence</a></div><h3 class="mb-1">DBA audit</h3><div class="text-muted small mb-3">Who changed a policy, a channel, a routing rule, a maintenance window or a connection profile, who acknowledged or accepted an incident, and who retried a notification. Secrets are never recorded here.</div>' +
      '<div class="card p-2 mb-3"><div class="d-flex flex-wrap gap-2"><input id="a-act" class="form-control form-control-sm w-auto" placeholder="Action (e.g. PolicyChanged)"><input id="a-usr" class="form-control form-control-sm w-auto" placeholder="User"><span class="small text-muted ms-auto" id="a-count"></span></div></div><div class="card"><div id="a-body"></div></div><div id="a-pager" class="small mt-2"></div>';
    async function load() {
      try {
        var d = await api('GET', '/audit?' + D.qs({ action: f.action, user: f.user, page: f.page, pageSize: 50 }));
        $('#a-count', root).textContent = d.total + ' event(s)';
        $('#a-body', root).innerHTML = '<div class="table-responsive"><table class="table table-sm mb-0"><thead><tr><th>When (UTC)</th><th>User</th><th>Action</th><th>Object</th><th>Detail</th></tr></thead><tbody>' + d.items.map(function (a) { return '<tr><td class="small text-nowrap">' + esc(D.utc(a.atUtc)) + '</td><td class="small">' + esc(a.userName || '') + '</td><td class="small"><b>' + esc(a.action) + '</b></td><td class="small">' + esc((a.entity || '') + (a.entityId ? ' #' + a.entityId : '')) + '</td><td class="small">' + esc(a.detail || '') + '</td></tr>'; }).join('') + '</tbody></table></div>';
        var pg = Math.max(1, Math.ceil(d.total / d.pageSize));
        $('#a-pager', root).innerHTML = pg > 1 ? 'Page ' + d.page + ' of ' + pg + ' <button class="btn btn-sm btn-outline-secondary py-0 ms-2" data-pg="-1" ' + (d.page <= 1 ? 'disabled' : '') + '>Prev</button> <button class="btn btn-sm btn-outline-secondary py-0" data-pg="1" ' + (d.page >= pg ? 'disabled' : '') + '>Next</button>' : '';
      } catch (e) { $('#a-body', root).innerHTML = '<div class="p-3">' + box('danger', esc(e.message)) + '</div>'; }
    }
    root.addEventListener('click', function (e) { var p = e.target.closest('[data-pg]'); if (p) { f.page += Number(p.getAttribute('data-pg')); load(); } });
    var t = null; root.addEventListener('input', function (e) { if (e.target.id === 'a-act' || e.target.id === 'a-usr') { clearTimeout(t); t = setTimeout(function () { f.action = $('#a-act', root).value.trim(); f.user = $('#a-usr', root).value.trim(); f.page = 1; load(); }, 300); } });
    load();
  };
})();
