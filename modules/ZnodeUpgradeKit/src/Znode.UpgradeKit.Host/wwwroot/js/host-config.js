/* Configuration (administrators): database, scripts, e-mail, general. Saving restarts the application; the page waits and reloads.
   Every text from the server is escaped. */
(function () {
  var root = document.getElementById('cf-root'); if (!root) return;
  var base = root.getAttribute('data-base') || '';
  // while the server restarts a request can hang on the old connection: every poll gives up after 4 seconds
  function modeOnce() {
    var c = window.AbortController ? new AbortController() : null, t = c ? setTimeout(function () { c.abort(); }, 4000) : 0;
    return fetch(base + '/api/host/mode?t=' + Date.now(), { credentials: 'same-origin', cache: 'no-store', signal: c ? c.signal : undefined })
      .then(function (r) { clearTimeout(t); return r; }, function (e) { clearTimeout(t); throw e; });
  }
  function $(id) { return document.getElementById(id); }
  function esc(s) { return String(s == null ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function api(method, path, body, raw) {
    return fetch(base + '/api/host' + path, { method: method, credentials: 'same-origin', headers: { 'X-ZnodeUpgrade-Request': '1', 'Content-Type': raw ? 'application/zip' : 'application/json' }, body: raw ? body : (body === undefined ? undefined : JSON.stringify(body)) })
      .then(function (r) { return r.json().catch(function () { return {}; }).then(function (j) { if (!r.ok) throw new Error(j.error || ('HTTP ' + r.status)); return j; }); });
  }
  function msg(kind, text) { $('cf-msg').innerHTML = text ? '<div class="alert alert-' + kind + ' py-2 small">' + esc(text) + '</div>' : ''; }
  function out(id, ok, text) { $(id).innerHTML = '<span class="text-' + (ok ? 'success' : 'danger') + '">' + (ok ? '✔ ' : '✖ ') + esc(text) + '</span>'; }

  function restarted(r) {
    msg('info', 'Saved. The application is restarting…' + (r && r.underIis ? ' (IIS starts it again on the next request)' : ''));
    var t0 = Date.now();
    (function poll() {
      setTimeout(function () {
        modeOnce().then(function (x) { return x.json(); }).then(function (m) {
          if (m.mode === 'ready' && Date.now() - t0 > 2500) location.reload(); else poll();
        }).catch(poll);
      }, 1500);
    })();
  }

  var importTimer = null;
  function showImport(s) {
    if (!s || !s.source) { $('cf-import').innerHTML = ''; return; }
    var h = '<div class="border rounded p-2"><b>' + (s.running ? '⏳ Loading scripts' : s.error ? '✖ Script load failed' : '✔ Scripts loaded') + '</b> <span class="text-muted">' + esc(s.source) + '</span>';
    h += '<ul class="mb-0 mt-1">' + (s.lines || []).map(function (l) { return '<li>' + esc(l) + '</li>'; }).join('') + '</ul>';
    if (s.error) h += '<div class="text-danger">' + esc(s.error) + '</div>';
    if (!s.running && !s.error) h += '<a href="' + base + '/ZnodeUpgrade/Upgrade">Open ZnodeUpgrade</a>';
    $('cf-import').innerHTML = h + '</div>';
    clearTimeout(importTimer);
    if (s.running) importTimer = setTimeout(function () { api('GET', '/import').then(showImport); }, 2000);
  }

  function authShown() {
    var a = $('cf-auth').value;
    document.querySelectorAll('.cf-cred').forEach(function (e) { e.style.display = (a === 'sql' || a === 'entra-password' || (a === 'entra-msi' && !e.classList.contains('cf-pw'))) ? '' : 'none'; });
  }
  $('cf-auth').addEventListener('change', authShown);

  function load() {
    api('GET', '/config').then(function (c) {
      var d = c.database;
      $('cf-db-now').innerHTML = '<b>' + esc(d.server) + '</b> / <b>' + esc(d.database) + '</b> · schema ' + esc(d.schema) + (d.user ? ' · login ' + esc(d.user) : '') + ' · ' + (d.encrypt ? 'encrypted' : 'not encrypted') +
        (d.fromFile ? '' : '<div class="text-muted">Set in appsettings, user-secrets or an environment variable: that setting wins over a change here.</div>') +
        (c.activeRuns ? '<div class="text-warning">' + c.activeRuns + ' run(s) active: saving waits until they finish.</div>' : '');
      $('cf-server').value = d.server || ''; $('cf-db').value = d.database || ''; $('cf-auth').value = d.auth || (d.user ? 'sql' : 'windows'); $('cf-user').value = d.user || '';
      $('cf-enc').checked = !!d.encrypt; $('cf-trust').checked = !!d.trustServerCertificate; authShown();
      $('cf-bundles').innerHTML = c.bundles.length ? c.bundles.map(function (b, i) {
        return '<div class="d-flex flex-wrap gap-2 align-items-center mb-1"><span>Found next to the application: <b>' + b.library + ' upgrade script(s)</b>, ' + b.projects + ' project(s), ' + b.menus + ' menu(s) <span class="text-muted">' + esc(b.folder) + '</span></span>' +
          '<button type="button" class="btn btn-sm btn-outline-primary" data-folder="' + esc(b.folder) + '">Load</button></div>';
      }).join('') : '<span class="text-muted">No scripts bundle next to the application.</span>';
      var m = c.smtp; $('cf-mhost').value = m.host || ''; $('cf-mport').value = m.port || 587; $('cf-msec').value = m.security || 'Auto'; $('cf-muser').value = m.userName || ''; $('cf-mfrom').value = m.from || '';
      $('cf-mpass').placeholder = m.hasPassword ? 'empty = keep' : '';
      var g = c.general; $('cf-name').value = g.productName || ''; $('cf-url').value = g.publicBaseUrl || ''; $('cf-workers').value = g.hangfireWorkers || 5;
      $('cf-file').textContent = 'Saved in ' + c.settingsFile + ' (passwords encrypted).';
      showImport(c.import);
    }).catch(function (e) { msg('danger', e.message); });
  }

  function dbBody() { return { server: $('cf-server').value, database: $('cf-db').value, auth: $('cf-auth').value, user: $('cf-user').value, password: $('cf-pass').value, encrypt: $('cf-enc').checked, trustServerCertificate: $('cf-trust').checked }; }
  $('cf-db-test').addEventListener('click', function () {
    $('cf-db-out').textContent = 'Connecting…';
    api('POST', '/config/database/test', dbBody()).then(function (r) {
      if (!r.ok) return out('cf-db-out', false, r.error);
      out('cf-db-out', true, 'SQL ' + r.version + ' · ' + (r.databaseExists ? 'database exists' + (r.hasKitTables ? ' with the kit tables' : '') : 'the database will be created'));
    }).catch(function (e) { out('cf-db-out', false, e.message); });
  });
  $('cf-db-save').addEventListener('click', function () {
    if (!confirm('Switch the application to ' + $('cf-server').value + ' / ' + $('cf-db').value + ' and restart?')) return;
    $('cf-db-out').textContent = 'Preparing the database…';
    api('PUT', '/config/database', { db: dbBody(), createDatabase: $('cf-create').checked }).then(restarted).catch(function (e) { out('cf-db-out', false, e.message); });
  });

  function smtpBody() { return { host: $('cf-mhost').value, port: +$('cf-mport').value || 587, security: $('cf-msec').value, userName: $('cf-muser').value, password: $('cf-mpass').value, from: $('cf-mfrom').value, testTo: $('cf-mto').value }; }
  $('cf-mtest').addEventListener('click', function () { $('cf-mout').textContent = 'Sending…'; api('POST', '/config/smtp/test', smtpBody()).then(function () { out('cf-mout', true, 'Test e-mail sent.'); }).catch(function (e) { out('cf-mout', false, e.message); }); });
  $('cf-msave').addEventListener('click', function () { api('PUT', '/config/smtp', smtpBody()).then(restarted).catch(function (e) { out('cf-mout', false, e.message); }); });
  $('cf-gsave').addEventListener('click', function () {
    api('PUT', '/config/general', { productName: $('cf-name').value, publicBaseUrl: $('cf-url').value, hangfireWorkers: +$('cf-workers').value || null }).then(restarted).catch(function (e) { out('cf-gout', false, e.message); });
  });
  $('cf-restart').addEventListener('click', function () { if (confirm('Restart the application now?')) api('POST', '/restart').then(restarted).catch(function (e) { msg('danger', e.message); }); });

  $('cf-bundles').addEventListener('click', function (e) {
    var b = e.target.closest('[data-folder]'); if (!b) return;
    api('POST', '/import', { kind: 'folder', folder: b.getAttribute('data-folder') }).then(showImport).catch(function (x) { msg('danger', x.message); });
  });
  $('cf-zip').addEventListener('change', function () {
    var f = this.files[0]; if (!f) return;
    $('cf-import').textContent = 'Uploading ' + Math.round(f.size / 1048576) + ' MB…';
    api('POST', '/import/upload', f, true).then(function (b) { return api('POST', '/import', { kind: 'folder', folder: b.folder }); }).then(showImport)
      .catch(function (x) { $('cf-import').innerHTML = '<span class="text-danger">' + esc(x.message) + '</span>'; });
  });
  $('cf-s-go').addEventListener('click', function () {
    var src = { server: $('cf-s-server').value, database: $('cf-s-db').value, auth: $('cf-s-auth').value, user: $('cf-s-user').value, password: $('cf-s-pass').value, encrypt: true, trustServerCertificate: $('cf-s-trust').checked };
    api('POST', '/import', { kind: 'vishai', source: src, sourceSchema: $('cf-s-schema').value }).then(showImport).catch(function (x) { msg('danger', x.message); });
  });

  load();
})();
