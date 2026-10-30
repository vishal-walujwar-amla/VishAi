/* Migration connections page: add, test, list and remove connections. The password is sent once, stored encrypted and never returned. */
(function () {
  'use strict';
  var root = document.getElementById('mgc-root'); if (!root) return;
  var MG = window.MG, esc = MG.esc, $ = function (id) { return document.getElementById(id); };
  function spec() { return { host: $('mgc-host').value, port: $('mgc-port').value ? Number($('mgc-port').value) : null, database: $('mgc-db').value, auth: $('mgc-auth').value, user: $('mgc-user').value, password: $('mgc-pw').value, encrypt: $('mgc-enc').checked, trustServerCertificate: $('mgc-trust').checked, note: $('mgc-note').value }; }
  function authUi() { var a = $('mgc-auth').value; $('mgc-user-wrap').classList.toggle('d-none', a === 'windows' || a === 'entra-default'); $('mgc-pw-wrap').classList.toggle('d-none', a !== 'sql' && a !== 'entra-password'); }
  $('mgc-auth').addEventListener('change', authUi); authUi();
  $('mgc-test').addEventListener('click', function () {
    var b = this; b.disabled = true; $('mgc-out').innerHTML = '<div class="text-muted small">Connecting…</div>';
    MG.api('POST', '/connections/test?destination=false', { spec: spec() }).then(function (r) { $('mgc-out').innerHTML = MG.connCard(r, 'Connection'); }).catch(function (e) { $('mgc-out').innerHTML = '<div class="alert alert-danger small">' + esc(e.message) + '</div>'; }).then(function () { b.disabled = false; });
  });
  $('mgc-save').addEventListener('click', function () {
    MG.api('POST', '/connections', { name: $('mgc-name').value, spec: spec() }).then(function () { MG.toast('Connection saved'); $('mgc-pw').value = ''; list(); servers(); }).catch(function (e) { $('mgc-out').innerHTML = '<div class="alert alert-danger small">' + esc(e.message) + '</div>'; });
  });
  function list() {
    MG.api('GET', '/connections').then(function (l) {
      $('mgc-list').innerHTML = l.length ? '<table class="table table-sm small"><tbody>' + l.map(function (c) { return '<tr><td><b>' + esc(c.name) + '</b><div class="text-muted">' + esc(c.summary) + (c.note ? ' · ' + esc(c.note) : '') + '</div></td><td class="text-end"><button class="btn btn-sm btn-outline-danger no-busy" data-del="' + c.id + '" type="button">Remove</button></td></tr>'; }).join('') + '</tbody></table>' : '<div class="text-muted small">No saved connections yet.</div>';
      $('mgc-list').querySelectorAll('[data-del]').forEach(function (b) { b.addEventListener('click', function () { if (confirm('Remove this connection? Plans that use it will no longer run.')) MG.api('DELETE', '/connections/' + b.dataset.del).then(function () { list(); servers(); }).catch(function (e) { MG.toast(e.message); }); }); });
    });
  }
  function servers() {
    MG.api('GET', '/ep/servers').then(function (s) { var g = {}; s.forEach(function (x) { (g[x.group] = g[x.group] || []).push(x); }); $('mgc-t-srv').innerHTML = '<option value="">Choose a server…</option>' + Object.keys(g).map(function (k) { return '<optgroup label="' + esc(k) + '">' + g[k].map(function (x) { return '<option value="' + esc(x.ref) + '">' + esc(x.name) + '</option>'; }).join('') + '</optgroup>'; }).join(''); });
  }
  $('mgc-t-srv').addEventListener('change', function () {
    var ref = this.value, sel = $('mgc-t-db'); if (!ref) return; sel.innerHTML = '<option value="">Loading…</option>';
    MG.api('GET', '/ep/databases?ref=' + encodeURIComponent(ref)).then(function (l) { sel.innerHTML = '<option value="">Database…</option>' + l.map(function (d) { return '<option>' + esc(d) + '</option>'; }).join(''); }).catch(function (e) { sel.innerHTML = '<option value="">' + esc(e.message) + '</option>'; });
  });
  $('mgc-t-go').addEventListener('click', function () {
    var ref = $('mgc-t-srv').value, db = $('mgc-t-db').value; if (!ref || !db) { MG.toast('Choose a server and a database.'); return; }
    $('mgc-t-out').innerHTML = '<div class="text-muted small">Connecting…</div>';
    MG.api('POST', '/ep/test', { ref: ref, database: db, destination: true }).then(function (r) { $('mgc-t-out').innerHTML = MG.connCard(r, 'Connection'); }).catch(function (e) { $('mgc-t-out').innerHTML = '<div class="alert alert-danger small">' + esc(e.message) + '</div>'; });
  });
  list(); servers();
})();
