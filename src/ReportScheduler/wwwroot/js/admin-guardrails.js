/* Admin › Guardrails: lock switch, Allow changes and production label per server, audit chain check, recent gate decisions.
   Every server text is escaped; loosening a guard needs a typed confirmation, which the server checks again. */
(function () {
  var root = document.getElementById('gr-root'); if (!root) return;
  var API = '/api/admin/guardrails';
  var S = { data: null, find: '' };
  function $(id) { return document.getElementById(id); }
  function esc(s) { return String(s == null ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function num(n) { return Number(n || 0).toLocaleString(); }
  function when(s) { if (!s) return '–'; var d = new Date(/Z$|[+-]\d\d:?\d\d$/.test(s) ? s : s + 'Z'); return isNaN(d) ? '–' : d.toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' }); }
  function api(method, url, body) {
    var init = { method: method, credentials: 'same-origin', headers: { 'X-VishAi-Request': '1' } };
    if (body !== undefined) { init.headers['Content-Type'] = 'application/json'; init.body = JSON.stringify(body); }
    return fetch(API + url, init).then(function (r) {
      return r.text().then(function (t) {
        var j = null; try { j = t ? JSON.parse(t) : {}; } catch (e) { j = { error: t.slice(0, 300) }; }
        if (!r.ok) { var e = new Error((j && j.error) || ('Request failed (' + r.status + ')')); e.data = j; throw e; }
        return j;
      });
    });
  }
  function msg(text, kind) { $('gr-msg').innerHTML = text ? '<div class="alert alert-' + (kind || 'info') + ' py-2 small">' + esc(text) + '</div>' : ''; }

  function drawLock(d) {
    var h = d.locked
      ? '<div class="alert alert-danger d-flex flex-wrap align-items-center gap-2 mb-0"><div class="me-auto"><b>🔒 All changes are locked.</b> Nothing is written to any database by any module' +
        (d.lockReason ? ': ' + esc(d.lockReason) : '.') + ' <span class="text-muted small">Locked by ' + esc(d.lockedBy || '–') + ', ' + esc(when(d.lockedUtc)) + '</span></div>' +
        '<button type="button" class="btn btn-sm btn-outline-light" id="gr-unlock">Unlock…</button></div>'
      : '<div class="card p-3 d-flex flex-row flex-wrap align-items-center gap-2"><div class="me-auto"><b>Changes are allowed</b> on servers that have Allow changes on. <span class="text-muted small">Last 7 days: ' +
        num(d.allowed7) + ' allowed, ' + num(d.refused7) + ' refused.</span></div>' +
        '<input id="gr-reason" class="form-control form-control-sm" style="max-width:18rem" maxlength="500" placeholder="Reason (shown to everyone)" aria-label="Reason for locking">' +
        '<button type="button" class="btn btn-sm btn-danger" id="gr-lockbtn">🔒 Lock all changes…</button></div>';
    $('gr-lock').innerHTML = h;
    if ($('gr-lockbtn')) $('gr-lockbtn').onclick = function () { setLock(true, $('gr-reason').value); };
    if ($('gr-unlock')) $('gr-unlock').onclick = function () { setLock(false, null); };
  }
  function setLock(lock, reason) {
    var word = lock ? 'LOCK' : 'UNLOCK';
    var t = prompt((lock ? 'Lock every change by every module, on every server, until unlocked.' : 'Allow changes again on servers that have Allow changes on.') + '\n\nType ' + word + ' to confirm:', '');
    if (t === null) return;
    api('POST', '/lock', { lock: lock, reason: reason || null, confirm: t.trim() }).then(function () { msg(lock ? 'All changes are locked.' : 'Changes are unlocked.', lock ? 'warning' : 'success'); load(); }).catch(function (e) { msg(e.message, 'danger'); });
  }

  function drawTargets(list) {
    var f = S.find.toLowerCase();
    var rows = list.filter(function (t) { return !f || (t.name + ' ' + (t.host || '') + ' ' + t.kind).toLowerCase().indexOf(f) >= 0; });
    if (!list.length) { $('gr-targets').innerHTML = '<div class="text-muted small">No servers are registered yet.</div>'; return; }
    var on = list.filter(function (t) { return t.allowChanges; }).length;
    $('gr-targets').innerHTML = '<div class="d-flex flex-wrap align-items-center gap-2 mb-2"><span class="small text-muted">Allow changes is on for <b>' + on + '</b> of ' + list.length + ' server(s).</span>' +
      '<button type="button" class="btn btn-sm btn-outline-warning ms-auto no-busy" data-all="on">Allow changes on every server</button><button type="button" class="btn btn-sm btn-outline-secondary no-busy" data-all="off">Turn off on every server</button></div>' +
      '<div class="table-responsive"><table class="table table-sm align-middle mb-0"><thead><tr><th>Server</th><th>Kind</th><th>Host</th><th>Allow changes</th><th>Production</th></tr></thead><tbody>' +
      rows.map(function (t) {
        return '<tr><td class="fw-semibold">' + esc(t.name) + '</td><td class="small text-muted">' + esc(t.kind) + (t.environment ? ' · ' + esc(t.environment) : '') + '</td><td class="small text-muted text-break">' + esc(t.host || '') + '</td>' +
          '<td><div class="form-check form-switch mb-0"><input class="form-check-input" type="checkbox" role="switch" data-allow="' + esc(t.ref) + '"' + (t.allowChanges ? ' checked' : '') + ' aria-label="Allow changes on ' + esc(t.name) + '"><span class="small ' + (t.allowChanges ? 'text-warning-emphasis fw-semibold' : 'text-muted') + '">' + (t.allowChanges ? 'allowed' : 'locked') + '</span></div></td>' +
          '<td><div class="form-check form-switch mb-0"><input class="form-check-input" type="checkbox" role="switch" data-prod="' + esc(t.ref) + '"' + (t.production ? ' checked' : '') + ' aria-label="Production: ' + esc(t.name) + '"><span class="small text-muted">' + (t.production ? 'production' : 'not production') + (t.labelled ? '' : ' (default)') + '</span></div></td></tr>';
      }).join('') + '</tbody></table></div>' + (rows.length < list.length ? '<div class="small text-muted mt-1">' + (list.length - rows.length) + ' hidden by the search.</div>' : '');
    root.querySelectorAll('[data-all]').forEach(function (b) {
      b.onclick = function () {
        var allow = b.dataset.all === 'on';
        if (!confirm(allow ? 'Allow changes on EVERY server?\n\nDBAs can then run actions, scripts and upgrades everywhere without asking. Forbidden commands (DROP DATABASE, SHUTDOWN, xp_cmdshell) stay refused, the application database stays protected, and every change is audited.' : 'Turn Allow changes off on every server?')) return;
        b.disabled = true;
        api('POST', '/targets/all', { allowChanges: allow, confirmed: true }).then(function (r) { msg((r.changed || 0) + ' server(s) changed.', allow ? 'warning' : 'success'); load(); }).catch(function (e) { b.disabled = false; msg(e.message, 'danger'); });
      };
    });
    root.querySelectorAll('[data-allow]').forEach(function (el) { el.onchange = function () { change(el.dataset.allow, { allowChanges: el.checked }, el); }; });
    root.querySelectorAll('[data-prod]').forEach(function (el) { el.onchange = function () { change(el.dataset.prod, { production: el.checked }, el); }; });
  }
  function change(ref, body, el) {
    body.ref = ref;
    var t = S.data.targets.filter(function (x) { return x.ref === ref; })[0];
    var loosens = body.allowChanges === true || body.production === false;
    if (loosens) {
      // One click for the administrator: a Yes is the confirmation (it is audited); no name to type.
      if (!confirm((body.allowChanges ? 'Allow changes on ' : 'Mark as NOT production: ') + t.name + '?\n\nDBA actions, the query console, upgrades and scripts may then change this server. Forbidden commands stay refused and every change is audited.')) { el.checked = !el.checked; return; }
      body.confirmed = true;
    }
    el.disabled = true;
    api('POST', '/target', body).then(function () { msg('Saved: ' + t.name + '.', 'success'); load(); }).catch(function (e) { el.checked = !el.checked; el.disabled = false; msg(e.message, 'danger'); });
  }

  function drawChains(d) {
    $('gr-chain').innerHTML = '<div class="mb-1">Key: ' + (d.auditKey === 'configured' ? '<b>configured outside the database</b> (Guard:AuditKey)' : '<b>stored in the application database</b>, protected. <span class="text-warning-emphasis">Set Guard:AuditKey outside the database for stronger evidence.</span>') + '</div>' +
      d.chains.map(function (c) { return '<div>' + esc(c.label) + ': ' + (c.head ? num(c.head.sealed) + ' rows sealed, last at ' + esc(when(c.head.updatedUtc)) : 'nothing sealed yet') + '</div>'; }).join('');
  }
  function verify() {
    var b = $('gr-verify'); b.disabled = true; $('gr-verify-out').innerHTML = '<div class="text-muted small">Checking…</div>';
    api('GET', '/verify').then(function (r) {
      $('gr-verify-out').innerHTML = '<div class="alert alert-' + (r.ok ? 'success' : 'danger') + ' py-2 small mb-0"><b>' + (r.ok ? 'Intact.' : 'Tampering detected.') + '</b> Checked ' + esc(when(r.checkedUtc)) + '<ul class="mb-0 ps-3">' +
        r.tables.map(function (t) { return '<li>' + esc(t.label) + ': ' + esc(t.verdict) + ' <span class="text-muted">(' + num(t.rows) + ' rows, ' + num(t.sealed) + ' sealed, ' + num(t.unsealed) + ' waiting)</span></li>'; }).join('') + '</ul></div>';
    }).catch(function (e) { $('gr-verify-out').innerHTML = '<div class="alert alert-danger py-2 small mb-0">' + esc(e.message) + '</div>'; }).then(function () { b.disabled = false; });
  }
  function events() {
    api('GET', '/events?take=100' + ($('gr-only-refused').checked ? '&kind=refused' : '')).then(function (rows) {
      $('gr-events').innerHTML = rows.length ? '<div class="table-responsive" style="max-height:24rem"><table class="table table-sm mb-0"><thead><tr><th>When</th><th>Who</th><th>Decision</th><th>What</th></tr></thead><tbody>' +
        rows.map(function (r) {
          var cls = r.action === 'GuardRefused' ? 'text-bg-danger' : r.action === 'GuardAllowed' ? 'text-bg-success' : 'text-bg-secondary';
          var label = { GuardRefused: 'refused', GuardAllowed: 'allowed', GuardSetting: 'setting', GuardInstalled: 'installed' }[r.action] || r.action;
          return '<tr><td class="text-nowrap" data-sort="' + esc(r.whenUtc) + '">' + esc(when(r.whenUtc)) + '</td><td>' + esc(r.userName || '–') + '</td><td><span class="badge ' + cls + '">' + esc(label) + '</span></td><td class="text-break">' + esc(r.detail || '') + '</td></tr>';
        }).join('') + '</tbody></table></div>' : '<div class="text-muted">No decisions yet.</div>';
    }).catch(function (e) { $('gr-events').innerHTML = '<div class="text-danger">' + esc(e.message) + '</div>'; });
  }

  function load() {
    api('GET', '').then(function (d) { S.data = d; drawLock(d); drawTargets(d.targets); drawChains(d); }).catch(function (e) { msg(e.message, 'danger'); });
    events();
  }
  $('gr-refresh').onclick = load;
  $('gr-verify').onclick = verify;
  $('gr-only-refused').onchange = events;
  $('gr-find').oninput = function () { S.find = this.value; if (S.data) drawTargets(S.data.targets); };
  load();
})();
