/* First-run Setup: finds a SQL Server, tests it, creates the database, the administrator and loads the scripts, then waits for the restart.
   Every text from the server is escaped. */
(function () {
  var root = document.getElementById('st-root'); if (!root) return;
  var base = root.getAttribute('data-base') || '';
  // while the server restarts a request can hang on the old connection: every poll gives up after 4 seconds
  function modeOnce() {
    var c = window.AbortController ? new AbortController() : null, t = c ? setTimeout(function () { c.abort(); }, 4000) : 0;
    return fetch(base + '/api/host/mode?t=' + Date.now(), { credentials: 'same-origin', cache: 'no-store', signal: c ? c.signal : undefined })
      .then(function (r) { clearTimeout(t); return r; }, function (e) { clearTimeout(t); throw e; });
  }
  function $(id) { return document.getElementById(id); }
  function esc(s) { return String(s == null ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function headers(json) { var h = { 'X-ZnodeUpgrade-Request': '1' }; if (json) h['Content-Type'] = json; var t = $('st-token').value.trim(); if (t) h['X-Setup-Token'] = t; return h; }
  function api(method, path, body, raw) {
    return fetch(base + '/api/setup' + path, { method: method, credentials: 'same-origin', headers: headers(raw ? 'application/zip' : 'application/json'), body: raw ? body : (body === undefined ? undefined : JSON.stringify(body)) })
      .then(function (r) { return r.json().catch(function () { return {}; }).then(function (j) { if (!r.ok) { if (j.tokenRequired) $('st-token-box').classList.remove('d-none'); throw new Error(j.error || ('HTTP ' + r.status)); } return j; }); });
  }
  function msg(kind, text) { $('st-msg').innerHTML = text ? '<div class="alert alert-' + kind + ' py-2 small">' + esc(text) + '</div>' : ''; }
  function db() {
    return { server: $('st-server').value, database: $('st-db').value, auth: $('st-auth').value, user: $('st-user').value, password: $('st-pass').value,
      encrypt: $('st-enc').checked, trustServerCertificate: $('st-trust').checked };
  }
  function authShown() {
    var a = $('st-auth').value;
    document.querySelectorAll('.st-cred').forEach(function (e) { e.style.display = (a === 'sql' || a === 'entra-password' || (a === 'entra-msi' && !e.classList.contains('st-pw'))) ? '' : 'none'; });
  }
  $('st-auth').addEventListener('change', authShown); authShown();

  var uploaded = null;   // folder of an uploaded zip
  function state() {
    api('GET', '/state').then(function (s) {
      if (!s.local) $('st-token-box').classList.remove('d-none');
      var ok = s.probes.filter(function (p) { return p.ok; });
      $('st-probes').innerHTML = ok.length ? '✔ Found on this machine: ' + ok.map(function (p) { return '<a href="#" data-srv="' + esc(p.server) + '">' + esc(p.server) + '</a> (SQL ' + esc(p.version) + ')'; }).join(', ') + '. Click one to use it, or type another server.'
        : 'No SQL Server answered on this machine (LocalDB, localhost, SQLEXPRESS). Type the server to use.';
      if (ok.length && !$('st-server').value) { $('st-server').value = ok[0].server; test(); }
      var html = s.bundles.length ? s.bundles.map(function (b, i) {
        return '<div class="form-check"><input class="form-check-input" type="radio" name="st-src" id="st-src-b' + i + '" value="folder" data-folder="' + esc(b.folder) + '"' + (i === 0 ? ' checked' : '') + ' />' +
          '<label class="form-check-label" for="st-src-b' + i + '">Load the scripts found next to the application: <b>' + b.library + ' upgrade script(s)</b> (' + esc(b.first) + ' … ' + esc(b.last) + '), ' + b.projects + ' project(s), ' + b.menus + ' menu(s) <span class="text-muted">' + esc(b.folder) + '</span></label></div>';
      }).join('') : '<div class="text-muted">No scripts bundle next to the application.</div>';
      $('st-scripts').innerHTML = html;
      if (!s.bundles.length) $('st-src-none').checked = true;
    }).catch(function (e) { msg('danger', e.message); });
  }
  $('st-probes').addEventListener('click', function (e) { var a = e.target.closest('[data-srv]'); if (!a) return; e.preventDefault(); $('st-server').value = a.getAttribute('data-srv'); $('st-auth').value = 'windows'; authShown(); test(); });

  function test() {
    $('st-test-out').textContent = 'Connecting…';
    return api('POST', '/test', db()).then(function (r) {
      if (!r.ok) { $('st-test-out').innerHTML = '<span class="text-danger">✖ ' + esc(r.error) + '</span>'; return r; }
      $('st-test-out').innerHTML = '<span class="text-success">✔ SQL ' + esc(r.version) + (r.login ? ' as ' + esc(r.login) : '') + '</span> · ' +
        (r.databaseExists ? 'database exists' + (r.hasKitTables ? ' (already has the kit tables: they are kept)' : '') : (r.canCreate ? 'the database will be created' : '<span class="text-warning">this login may not create databases: create it first or use another login</span>'));
      $('st-admin-kept').classList.toggle('d-none', !(r.admins > 0));
      document.querySelectorAll('#st-admin-box input').forEach(function (i) { i.disabled = r.admins > 0; });
      return r;
    }).catch(function (e) { $('st-test-out').innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>'; });
  }
  $('st-test').addEventListener('click', test);
  var retest = null;   // any change of the server, database or sign-in tests again (and decides whether an administrator is needed)
  ['st-server', 'st-db', 'st-auth', 'st-user', 'st-pass', 'st-enc', 'st-trust'].forEach(function (id) {
    $(id).addEventListener('change', function () { clearTimeout(retest); retest = setTimeout(test, 300); });
  });

  $('st-zip').addEventListener('change', function () {
    var f = this.files[0]; if (!f) return;
    $('st-src-upload').checked = true; $('st-zip-out').textContent = 'Uploading ' + Math.round(f.size / 1048576) + ' MB…';
    api('POST', '/upload', f, true).then(function (b) { uploaded = b.folder; $('st-zip-out').innerHTML = '<span class="text-success">✔ ' + b.library + ' upgrade script(s), ' + b.projects + ' project(s)</span>'; })
      .catch(function (e) { uploaded = null; $('st-zip-out').innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>'; });
  });

  function scripts() {
    var r = document.querySelector('input[name="st-src"]:checked'); if (!r) return { kind: 'none' };
    if (r.value === 'folder') return { kind: 'folder', folder: r.getAttribute('data-folder') };
    if (r.value === 'upload') return uploaded ? { kind: 'folder', folder: uploaded } : { kind: 'missing' };
    if (r.value === 'vishai') { var s = db(); s.server = $('st-s-server').value.trim() || s.server; s.database = $('st-s-db').value; return { kind: 'vishai', source: s, sourceSchema: $('st-s-schema').value }; }
    return { kind: 'none' };
  }

  function waitReady(started) {
    modeOnce().then(function (r) { return r.json(); }).then(function (m) {
      if (m.mode === 'ready') { $('st-progress').innerHTML = '✔ Ready. Opening the sign-in page…'; location.href = base + '/Account/Login'; return; }
      throw new Error('setup');
    }).catch(function () {
      var s = Math.round((Date.now() - started) / 1000);
      $('st-progress').textContent = 'Starting the application… ' + s + ' s';
      setTimeout(function () { waitReady(started); }, 1500);
    });
  }

  $('st-go').addEventListener('click', function () {
    msg('', '');
    var sc = scripts();
    if (sc.kind === 'missing') { msg('warning', 'Choose the zip file first (or another source).'); return; }
    if (!$('st-apass').disabled && $('st-apass').value !== $('st-apass2').value) { msg('warning', 'The two administrator passwords differ.'); return; }
    var b = this; b.disabled = true;
    $('st-progress').textContent = 'Creating the database and tables… (this can take a minute on Azure SQL)';
    api('POST', '/complete', { db: db(), createDatabase: $('st-create').checked, adminName: $('st-aname').value, adminPassword: $('st-apass').value, adminEmail: $('st-amail').value, scripts: sc })
      .then(function (r) {
        $('st-progress').textContent = (r.created ? 'Database created. ' : '') + (r.scripts ? 'The scripts are loaded in the background after the start (see Configuration). ' : '') + 'Restarting…';
        if (r.underIis) { $('st-progress').textContent += ' Under IIS: reload this page in a few seconds.'; }
        setTimeout(function () { waitReady(Date.now()); }, 2000);
      })
      .catch(function (e) { b.disabled = false; $('st-progress').textContent = ''; msg('danger', e.message); });
  });

  state();
})();
