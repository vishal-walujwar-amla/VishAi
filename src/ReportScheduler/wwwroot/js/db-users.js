/* Users & roles: logins, database users, roles and permissions of one instance. Reads /api/monitor/security/*; every change opens the DBA action
   dialog (dba.js: T-SQL preview, Allow changes gate, confirmation, audit) pre-filled, and the lists reload when the action finishes. Needs monitor.js. */
(function () {
  'use strict';
  var M = window.VAMon; if (!M) return;
  var esc = M.esc, api = M.api, $ = M.$;
  var S = { root: null, servers: [], server: null, db: null, tab: 'logins', platform: '', allow: false, filter: '' };
  var KEY = 'va-dbusers';

  function remember() { try { localStorage.setItem(KEY, JSON.stringify({ server: S.server, db: S.db, tab: S.tab })); } catch (e) { /* private mode */ } }
  function recall() { try { return JSON.parse(localStorage.getItem(KEY) || '{}'); } catch (e) { return {}; } }
  function url() { var q = new URLSearchParams(); if (S.server !== null) q.set('server', S.server); if (S.db) q.set('db', S.db); q.set('tab', S.tab); history.replaceState(null, '', '?' + q.toString()); }
  function objs(r) { return (r.rows || []).map(function (row) { var o = {}; r.columns.forEach(function (c, i) { o[c] = row[i]; }); return o; }); }
  function when(v) { return v ? '<span data-sort="' + esc(v) + '">' + esc(String(v).replace('T', ' ').slice(0, 16)) + '</span>' : '<span class="text-muted">–</span>'; }
  function act(key, prefill, label, cls, title) {
    return '<button type="button" class="btn btn-sm ' + (cls || 'btn-outline-secondary') + ' py-0 no-busy" data-du-act="' + esc(key) + '" data-du-pre=\'' + esc(JSON.stringify(prefill || {})) + '\'' + (title ? ' title="' + esc(title) + '"' : '') + '>' + label + '</button>';
  }
  function body(html) { $('#du-body', S.root).innerHTML = html; }
  function loading(what) { body('<div class="text-muted small"><span class="spinner-border spinner-border-sm me-1" aria-hidden="true"></span>Reading ' + esc(what) + '…</div>'); }
  function toolbar(buttons) {
    return '<div class="d-flex flex-wrap align-items-center gap-2 mb-2">' + buttons + '<input type="search" class="form-control form-control-sm ms-auto" style="max-width:240px" id="du-q" placeholder="Filter…" aria-label="Filter the list" value="' + esc(S.filter) + '"></div>';
  }
  function gate() {
    $('#du-gate', S.root).innerHTML = S.allow ? '' : M.alertBox('info', '<b>Changes are off for this instance.</b> You can look and preview the T-SQL of every change. To run them from here, an administrator ticks <b>Allow changes from the DBA tools</b> for this connection on the <a href="/Databases">Databases</a> page.');
  }
  function match() { return true; }   // filtering happens in the page (applyFilter), without asking the server again
  function applyFilter() {
    var q = S.filter.toLowerCase();
    S.root.querySelectorAll('#du-body tbody tr').forEach(function (tr) { tr.style.display = !q || tr.textContent.toLowerCase().indexOf(q) >= 0 ? '' : 'none'; });
  }

  // ---------------------------------------------------------------- logins
  async function logins() {
    loading('the logins');
    var r = await api('/security/logins?targetId=' + S.server);
    if (r.error) { body(M.alertBox('danger', esc(r.error))); return; }
    S.platform = r.platform; S.allow = r.allowChanges; gate();
    var azure = /Azure SQL Database/i.test(S.platform), list = objs(r).filter(match);
    var rows = list.map(function (l) {
      var sql = l.kind === 'SQL_LOGIN', status = l.disabled ? '<span class="badge text-bg-secondary">Disabled</span>' : l.locked ? '<span class="badge text-bg-danger">Locked</span>' : '<span class="badge text-bg-success">Enabled</span>';
      var actions = (sql ? act('sec_login_password', { login: l.name, unlock: l.locked ? 'true' : 'false' }, '🔑 Password') + ' ' : '') +
        (azure ? '' : act('login_state', { login: l.name, state: l.disabled ? 'ENABLE' : 'DISABLE' }, l.disabled ? 'Enable' : 'Disable') + ' ' + act('sec_server_role', { login: l.name, role: 'dbcreator', operation: 'ADD' }, 'Server role') + ' ') +
        (azure ? '' : act('sec_onboard', { login: l.name, login_kind: 'Existing login', databases: S.db || '' }, 'Database access') + ' ') +
        (l.is_me ? '<span class="badge text-bg-light border" title="VishAi connects as this login">used by VishAi</span>' : act('sec_login_drop', { login: l.name }, '🗑', 'btn-outline-danger', 'Drop the login'));
      return '<tr><td class="fw-semibold text-break">' + esc(l.name) + '</td><td class="small">' + esc(String(l.kind).replace(/_/g, ' ').toLowerCase()) + '</td><td>' + status + '</td><td class="small">' + esc(l.default_database || '') + '</td>' +
        '<td class="small">' + esc(l.server_roles || '') + '</td><td class="small text-nowrap">' + when(l.password_set) + '</td><td class="small text-nowrap">' + when(l.created) + '</td><td class="text-nowrap text-end">' + actions + '</td></tr>';
    }).join('');
    body(toolbar(act('sec_login_create', { kind: 'SQL login', default_database: S.db || '' }, '➕ New login', 'btn-primary') + (azure ? '' : ' ' + act('sec_onboard', { login_kind: 'New SQL login', databases: S.db || '' }, '👥 Login with access to databases', 'btn-outline-primary'))) +
      '<div class="small text-muted mb-2">' + list.length + ' login(s) on <b>' + esc(r.serverName) + '</b> (' + esc(S.platform) + ').' + (azure ? ' Azure SQL Database keeps logins in master; give them access by creating a user in each database (Database users).' : '') + '</div>' +
      (rows ? '<div class="table-responsive"><table class="table table-sm align-middle"><thead><tr><th>Login</th><th>Kind</th><th>Status</th><th>Default database</th><th>Server roles</th><th>Password set</th><th>Created</th><th data-no-sort></th></tr></thead><tbody>' + rows + '</tbody></table></div>' : '<div class="text-muted small">No login matches.</div>'));
  }

  // ---------------------------------------------------------------- database users
  async function users() {
    if (!S.db) { body('<div class="text-muted small">Choose a database above.</div>'); return; }
    loading('the users of ' + S.db);
    var r = await api('/security/users?targetId=' + S.server + '&database=' + encodeURIComponent(S.db));
    if (r.error) { body(M.alertBox('danger', esc(r.error))); return; }
    S.platform = r.platform; S.allow = r.allowChanges; gate();
    var list = objs(r).filter(match);
    var rows = list.map(function (u) {
      var builtin = u.name === 'dbo';
      var actions = act('sec_role_member', { database: S.db, user: u.name, role: 'db_datareader', operation: 'ADD' }, '➕ Role') + ' ' +
        (u.roles ? act('sec_role_member', { database: S.db, user: u.name, role: String(u.roles).split(', ')[0], operation: 'DROP' }, '➖ Role') + ' ' : '') +
        act('sec_permission', { database: S.db, principal: u.name, operation: 'GRANT', scope: 'Schema', schema: u.default_schema || 'dbo' }, '🔐 Permission') + ' ' +
        (u.orphaned ? act('fix_orphan', { database: S.db, user: u.name }, '🔗 Fix orphan', 'btn-outline-warning') + ' ' : '') +
        (builtin || u.is_me ? '' : act('sec_user_drop', { database: S.db, user: u.name }, '🗑', 'btn-outline-danger', 'Drop the user'));
      return '<tr><td class="fw-semibold text-break">' + esc(u.name) + (u.is_me ? ' <span class="badge text-bg-light border">VishAi</span>' : '') + '</td><td class="small">' + esc(String(u.kind).replace(/_/g, ' ').toLowerCase()) + '</td>' +
        '<td class="small">' + (u.orphaned ? '<span class="badge text-bg-warning" title="No server login has this user\'s SID">orphaned</span>' : esc(u.login_name || (u.authentication === 'DATABASE' ? '(contained)' : u.authentication === 'NONE' ? '(no login)' : ''))) + '</td>' +
        '<td class="small">' + esc(u.roles || '') + '</td><td class="small">' + esc(u.default_schema || '') + '</td><td class="small text-nowrap">' + when(u.created) + '</td><td class="text-nowrap text-end">' + actions + '</td></tr>';
    }).join('');
    body(toolbar(act('sec_user_create', { database: S.db, kind: 'For a login', default_schema: 'dbo', access: 'db_datareader' }, '➕ New user', 'btn-primary')) +
      '<div class="small text-muted mb-2">' + list.length + ' user(s) in <b>' + esc(S.db) + '</b>.</div>' +
      (rows ? '<div class="table-responsive"><table class="table table-sm align-middle"><thead><tr><th>User</th><th>Kind</th><th>Login</th><th>Roles</th><th>Default schema</th><th>Created</th><th data-no-sort></th></tr></thead><tbody>' + rows + '</tbody></table></div>' : '<div class="text-muted small">No user matches.</div>'));
  }

  // ---------------------------------------------------------------- roles and permissions
  async function roles() {
    if (!S.db) { body('<div class="text-muted small">Choose a database above.</div>'); return; }
    loading('the roles and permissions of ' + S.db);
    var q = '?targetId=' + S.server + '&database=' + encodeURIComponent(S.db);
    var x = await Promise.all([api('/security/roles' + q), api('/security/permissions' + q)]);
    var r = x[0], p = x[1];
    if (r.error || p.error) { body(M.alertBox('danger', esc(r.error || p.error))); return; }
    S.platform = r.platform; S.allow = r.allowChanges; gate();
    var rl = objs(r).filter(match), pl = objs(p).filter(match);
    var rrows = rl.map(function (o) {
      return '<tr><td class="fw-semibold">' + esc(o.name) + '</td><td>' + (o.fixed ? '<span class="badge text-bg-light border">fixed</span>' : '<span class="badge text-bg-primary">custom</span>') + '</td><td class="text-end" data-sort="' + o.member_count + '">' + o.member_count + '</td>' +
        '<td class="small text-break">' + esc(o.members || '') + '</td><td class="text-end">' + o.permission_count + '</td><td class="text-nowrap text-end">' +
        act('sec_role_member', { database: S.db, role: o.name, operation: 'ADD' }, '➕ Member') + ' ' +
        (o.fixed ? '' : act('sec_permission', { database: S.db, principal: o.name, operation: 'GRANT', scope: 'Schema', schema: 'dbo' }, '🔐 Grant') + ' ' + act('sec_role_drop', { database: S.db, role: o.name }, '🗑', 'btn-outline-danger', 'Drop the role')) + '</td></tr>';
    }).join('');
    var prows = pl.map(function (o) {
      var pre = { database: S.db, principal: o.principal, permission: o.permission, operation: 'REVOKE' }, column = / \(/.test(o.target || '');
      if (o.scope === 'DATABASE') pre.scope = 'Database';
      else if (o.scope === 'SCHEMA') { pre.scope = 'Schema'; pre.schema = o.target; }
      else if (o.scope === 'OBJECT_OR_COLUMN' && !column) { var dot = String(o.target).indexOf('.'); pre.scope = 'Object'; pre.schema = o.target.slice(0, dot); pre.object = o.target.slice(dot + 1); }
      var can = pre.scope && /^(SELECT|INSERT|UPDATE|DELETE|EXECUTE|VIEW DEFINITION|ALTER|REFERENCES|CONTROL|CREATE TABLE|CREATE VIEW|CREATE PROCEDURE|CREATE FUNCTION|SHOWPLAN|VIEW DATABASE STATE|CONNECT)$/.test(o.permission);
      return '<tr><td class="fw-semibold">' + esc(o.principal) + '</td><td><span class="badge ' + (o.state === 'DENY' ? 'text-bg-danger' : 'text-bg-success') + '">' + esc(o.state.replace('_WITH_GRANT_OPTION', ' (with grant)')) + '</span></td><td class="small">' + esc(o.permission) + '</td>' +
        '<td class="small">' + esc(String(o.scope).replace(/_/g, ' ').toLowerCase()) + '</td><td class="small text-break">' + esc(o.target) + '</td><td class="small">' + esc(o.grantor || '') + '</td><td class="text-end">' + (can ? act('sec_permission', pre, 'Revoke') : '') + '</td></tr>';
    }).join('');
    body(toolbar(act('sec_role_create', { database: S.db, owner: 'dbo' }, '➕ New role', 'btn-primary') + ' ' + act('sec_permission', { database: S.db, operation: 'GRANT', scope: 'Schema', schema: 'dbo' }, '🔐 Grant a permission', 'btn-outline-primary')) +
      '<h6 class="mt-1">Roles in ' + esc(S.db) + '</h6>' +
      (rrows ? '<div class="table-responsive"><table class="table table-sm align-middle"><thead><tr><th>Role</th><th>Type</th><th class="text-end">Members</th><th>Who</th><th class="text-end">Permissions</th><th data-no-sort></th></tr></thead><tbody>' + rrows + '</tbody></table></div>' : '<div class="text-muted small mb-3">No role matches.</div>') +
      '<h6 class="mt-3">Permissions granted or denied explicitly</h6><div class="small text-muted mb-1">Permissions that come only from fixed roles (for example db_datareader) are not listed here; see the role memberships above.</div>' +
      (prows ? '<div class="table-responsive"><table class="table table-sm align-middle"><thead><tr><th>To</th><th>State</th><th>Permission</th><th>Scope</th><th>On</th><th>Granted by</th><th data-no-sort></th></tr></thead><tbody>' + prows + '</tbody></table></div>' : '<div class="text-muted small">No explicit permission' + (S.filter ? ' matches.' : ' in this database.') + '</div>') +
      (p.truncated ? '<div class="small text-warning-emphasis">The first 3000 permissions are shown.</div>' : ''));
  }

  // ---------------------------------------------------------------- wiring
  function draw() {
    S.root.querySelectorAll('[data-du-tab]').forEach(function (b) { var on = b.getAttribute('data-du-tab') === S.tab; b.classList.toggle('active', on); b.setAttribute('aria-selected', on); });
    remember(); url();
    if (S.server === null) { body('<div class="text-muted small">No registered instance. Add one on the <a href="/Databases">Databases</a> page.</div>'); return; }
    (S.tab === 'users' ? users : S.tab === 'roles' ? roles : logins)().then(applyFilter).catch(function (e) { body(M.alertBox('danger', esc(e.message))); });
  }
  async function loadDbs() {
    var sel = $('#du-db', S.root); sel.innerHTML = '<option>Loading…</option>';
    try {
      var d = await api('/databases?targetId=' + S.server), list = (d.databases || []).filter(function (n) { return ['master', 'model', 'msdb', 'tempdb'].indexOf(n) < 0; });
      if (list.indexOf(S.db) < 0) S.db = list[0] || null;
      sel.innerHTML = list.map(function (n) { return '<option' + (n === S.db ? ' selected' : '') + '>' + esc(n) + '</option>'; }).join('') || '<option value="">(no user databases)</option>';
    } catch (e) { sel.innerHTML = '<option value="">(could not list)</option>'; S.db = null; }
  }

  async function page(root) {
    S.root = root;
    var q = new URLSearchParams(location.search), saved = recall();
    S.tab = q.get('tab') || saved.tab || 'logins'; S.db = q.get('db') || saved.db || null;
    var want = q.get('server') || saved.server;
    try {
      var f = await api('/fleet');
      S.servers = (f.items || []).filter(function (s) { return s.id !== 0; });   // never the VishAi application database
    } catch (e) { body(M.alertBox('danger', esc(e.message))); return; }
    var hit = S.servers.filter(function (s) { return String(s.id) === String(want); })[0] || S.servers[0];
    S.server = hit ? hit.id : null;
    $('#du-server', root).innerHTML = S.servers.map(function (s) { return '<option value="' + s.id + '"' + (s.id === S.server ? ' selected' : '') + '>' + esc(s.name) + (s.group ? ' (' + esc(s.group) + ')' : '') + '</option>'; }).join('') || '<option value="">(none)</option>';
    if (S.server !== null) await loadDbs();
    draw();
    $('#du-server', root).onchange = async function (e) { S.server = Number(e.target.value); S.filter = ''; await loadDbs(); draw(); };
    $('#du-db', root).onchange = function (e) { S.db = e.target.value || null; draw(); };
    root.addEventListener('click', function (e) {
      var t = e.target.closest('[data-du-tab]'); if (t) { S.tab = t.getAttribute('data-du-tab'); S.filter = ''; draw(); return; }
      var a = e.target.closest('[data-du-act]'); if (!a) return;
      var pre = {}; try { pre = JSON.parse(a.getAttribute('data-du-pre')); } catch (x) { /* none */ }
      if (M.openAction) M.openAction(a.getAttribute('data-du-act'), pre, S.server);
    });
    root.addEventListener('input', function (e) {
      if (e.target.id !== 'du-q') return;
      S.filter = e.target.value.trim(); applyFilter();
    });
    window.addEventListener('va-actions-changed', function () { draw(); });   // an action finished: show the new state
  }

  M.extra.dbusers = page;
})();
