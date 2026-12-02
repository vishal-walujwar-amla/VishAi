/* Znode UpgradeKit: Connections page (list, add, edit, test, remove) and Audit page. The server checks every right again; text from the server is escaped. */
(function () {
  var ZUK = window.ZUK, esc = ZUK.esc;
  function $(id) { return document.getElementById(id); }
  function api(method, path, body) {
    return fetch(ZUK.base + '/api/zuk' + path, { method: method, credentials: 'same-origin', headers: { 'X-ZnodeUpgrade-Request': '1', 'Content-Type': 'application/json' }, body: body === undefined ? undefined : JSON.stringify(body) })
      .then(function (r) { return r.json().catch(function () { return {}; }).then(function (j) { if (!r.ok) throw new Error(j.error || ('HTTP ' + r.status)); return j; }); });
  }
  function msg(el, kind, text) { el.innerHTML = text ? '<div class="alert alert-' + kind + ' py-2 small">' + esc(text) + '</div>' : ''; }

  // ------------------------------------------------------------------ audit
  var audit = $('za-root');
  if (audit) {
    var t = null;
    var load = function () {
      api('GET', '/audit?take=300&q=' + encodeURIComponent($('za-q').value || '')).then(function (rows) {
        $('za-list').innerHTML = rows.length ? '<table class="table table-sm mb-0 align-middle"><thead><tr><th>When</th><th>User</th><th>Action</th><th>Database</th><th>Result</th><th>Detail</th></tr></thead><tbody>' +
          rows.map(function (a) {
            return '<tr><td class="text-nowrap small">' + esc(ZUK.time(a.whenUtc)) + '</td><td class="small">' + esc(a.userName) + '</td><td class="small"><code>' + esc(a.action) + '</code></td><td class="small">' + esc(a.databaseName) +
              '</td><td>' + (a.success ? '<span class="badge text-bg-success">ok</span>' : '<span class="badge text-bg-danger">failed</span>') + '</td><td class="small">' + esc(a.detail) + '</td></tr>';
          }).join('') + '</tbody></table>' : '<div class="p-3 text-muted small">Nothing recorded yet.</div>';
      }).catch(function (e) { msg($('za-list'), 'danger', e.message); });
    };
    $('za-q').addEventListener('input', function () { clearTimeout(t); t = setTimeout(load, 300); });
    load();
    return;
  }

  // ------------------------------------------------------------------ connections
  var root = $('zc-root'); if (!root) return;
  var ADMIN = root.getAttribute('data-admin') === '1', editing = null, dlg = null;

  function list() {
    api('GET', '/connections').then(function (d) {
      var rows = d.saved.map(function (c) {
        return '<tr><td class="fw-semibold">' + esc(c.name) + (c.note ? '<div class="small text-muted">' + esc(c.note) + '</div>' : '') + '</td><td class="small">' + esc(c.group || '') + '</td><td class="small">' + esc(c.summary) +
          '</td><td>' + (c.allowChanges ? '<span class="badge text-bg-warning">changes allowed</span>' : '<span class="badge text-bg-light border">read for jobs</span>') + '</td><td class="small text-muted"><code>' + esc(c.ref) + '</code></td>' +
          '<td class="text-end text-nowrap"><button type="button" class="btn btn-sm btn-outline-secondary" data-test="' + esc(c.ref) + '">Test</button>' +
          (ADMIN ? ' <button type="button" class="btn btn-sm btn-outline-primary" data-edit="' + c.id + '">Edit</button> <button type="button" class="btn btn-sm btn-outline-danger" data-del="' + c.id + '" data-name="' + esc(c.name) + '">Remove</button>' : '') + '</td></tr>';
      }).concat(d.configured.map(function (c) {
        return '<tr><td class="fw-semibold">' + esc(c.name) + '<div class="small text-muted">from configuration (read-only here)</div></td><td class="small">' + esc(c.group || '') + '</td><td class="small">' + esc(c.host) +
          '</td><td>' + (c.allowChanges ? '<span class="badge text-bg-warning">changes allowed</span>' : '<span class="badge text-bg-light border">read for jobs</span>') + '</td><td class="small text-muted"><code>' + esc(c.ref) + '</code></td>' +
          '<td class="text-end"><button type="button" class="btn btn-sm btn-outline-secondary" data-test="' + esc(c.ref) + '">Test</button></td></tr>';
      }));
      $('zc-list').innerHTML = rows.length ? '<table class="table table-sm mb-0 align-middle"><thead><tr><th>Name</th><th>Group</th><th>Server and sign-in</th><th>Script jobs</th><th>Reference</th><th></th></tr></thead><tbody>' + rows.join('') + '</tbody></table>'
        : '<div class="p-3 text-muted small">No connection yet.' + (ADMIN ? ' Press <b>Add connection</b> to add the first instance.' : ' Ask an administrator to add one.') + '</div>';
    }).catch(function (e) { msg($('zc-msg'), 'danger', e.message); });
  }

  function form() {
    return { name: $('zc-name').value, group: $('zc-group').value, server: $('zc-server').value, auth: $('zc-auth').value, user: $('zc-user').value, password: $('zc-pass').value,
      encrypt: $('zc-enc').checked, trustServerCertificate: $('zc-trust').checked, allowChanges: $('zc-allow').checked, note: $('zc-note').value };
  }
  function authShown() {
    var a = $('zc-auth').value;
    document.querySelectorAll('.zc-cred').forEach(function (e) { e.style.display = (a === 'sql' || a === 'entra-password' || (a === 'entra-msi' && !e.classList.contains('zc-pw'))) ? '' : 'none'; });
  }
  function open(c) {
    editing = c ? c.id : null;
    $('zc-dlg-h').textContent = c ? 'Edit connection' : 'Add connection';
    $('zc-name').value = c ? c.name : ''; $('zc-group').value = c ? (c.group || '') : ''; $('zc-server').value = c ? c.server : '';
    $('zc-auth').value = c ? c.auth : 'sql'; $('zc-user').value = c ? (c.user || '') : ''; $('zc-pass').value = '';
    $('zc-pass-hint').textContent = c && c.hasPassword ? 'Leave empty to keep the saved password.' : '';
    $('zc-enc').checked = c ? c.encrypt : true; $('zc-trust').checked = c ? c.trustServerCertificate : false; $('zc-allow').checked = c ? c.allowChanges : false; $('zc-note').value = c ? (c.note || '') : '';
    $('zc-test-out').innerHTML = ''; authShown();
    dlg = dlg || new bootstrap.Modal($('zc-dlg')); dlg.show();
  }
  function showTest(el, r) {
    el.innerHTML = r.ok ? '<span class="text-success">✔ Connected in ' + r.ms + ' ms</span> · SQL ' + esc(r.version) + ' · ' + esc(r.edition) + (r.login ? ' · as ' + esc(r.login) : '')
      : '<span class="text-danger">✖ ' + esc(r.error) + '</span>';
  }

  $('zc-auth').addEventListener('change', authShown);
  if ($('zc-new')) $('zc-new').addEventListener('click', function () { open(null); });
  $('zc-test').addEventListener('click', function () {
    var b = this; b.disabled = true; $('zc-test-out').textContent = 'Connecting…';
    api('POST', '/connections/test' + (editing ? '?id=' + editing : ''), form()).then(function (r) { showTest($('zc-test-out'), r); })
      .catch(function (e) { $('zc-test-out').innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>'; }).then(function () { b.disabled = false; });
  });
  $('zc-save').addEventListener('click', function () {
    var b = this; b.disabled = true;
    (editing ? api('PUT', '/connections/' + editing, form()) : api('POST', '/connections', form()))
      .then(function () { dlg.hide(); msg($('zc-msg'), 'success', 'Saved.'); list(); })
      .catch(function (e) { $('zc-test-out').innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>'; }).then(function () { b.disabled = false; });
  });
  $('zc-list').addEventListener('click', function (ev) {
    var t = ev.target.closest('button'); if (!t) return;
    if (t.hasAttribute('data-test')) {
      var cell = t.closest('tr').children[2], keep = cell.innerHTML; t.disabled = true;
      api('POST', '/connections/test?ref=' + encodeURIComponent(t.getAttribute('data-test')), {}).then(function (r) { cell.innerHTML = keep + '<div class="small">' + (r.ok ? '<span class="text-success">✔ ' + r.ms + ' ms, SQL ' + esc(r.version) + '</span>' : '<span class="text-danger">✖ ' + esc(r.error) + '</span>') + '</div>'; })
        .catch(function (e) { msg($('zc-msg'), 'danger', e.message); }).then(function () { t.disabled = false; });
    } else if (t.hasAttribute('data-edit')) {
      api('GET', '/connections/' + t.getAttribute('data-edit')).then(open).catch(function (e) { msg($('zc-msg'), 'danger', e.message); });
    } else if (t.hasAttribute('data-del')) {
      if (!confirm('Remove the connection "' + t.getAttribute('data-name') + '"? Runs already made keep their history.')) return;
      api('DELETE', '/connections/' + t.getAttribute('data-del')).then(function () { msg($('zc-msg'), 'success', 'Removed.'); list(); }).catch(function (e) { msg($('zc-msg'), 'danger', e.message); });
    }
  });
  list();
})();
