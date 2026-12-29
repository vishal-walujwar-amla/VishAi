// Claude Desktop connector page: personal tokens (create, list, revoke) and the Claude Desktop settings block.
(function () {
  'use strict';
  var root = document.getElementById('cd-root'); if (!root) return;
  var $ = function (id) { return document.getElementById(id); };
  var HDR = { 'X-VishAi-Request': '1' };
  var state = { token: '', all: false };

  function esc(s) { return String(s == null ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function when(t) { return t ? new Date(t).toLocaleString() : '–'; }

  async function call(method, path, body) {
    var r = await fetch(path, { method: method, credentials: 'same-origin', headers: Object.assign(body ? { 'Content-Type': 'application/json' } : {}, HDR), body: body ? JSON.stringify(body) : undefined });
    var data = null; try { data = await r.json(); } catch (e) { }
    if (!r.ok) throw new Error((data && data.error) || ('HTTP ' + r.status));
    return data;
  }

  // ---------------------------------------------------------------- settings block for Claude Desktop
  function config() {
    var path = $('cd-path').value.trim() || 'C:\\Users\\YOU\\.vishai\\vishai-claude-bridge.cjs';
    var url = $('cd-url').value.trim() || location.origin;
    var cfg = { mcpServers: { vishai: { command: 'node', args: ['--use-system-ca', path], env: { VISHAI_URL: url, VISHAI_TOKEN: state.token || 'paste-your-vsh_-token-here' } } } };
    $('cd-config').textContent = JSON.stringify(cfg, null, 2);
  }
  $('cd-url').value = location.origin;
  try { var saved = localStorage.getItem('cd-path'); if (saved) $('cd-path').value = saved; } catch (e) { }
  $('cd-path').addEventListener('input', function () { try { localStorage.setItem('cd-path', $('cd-path').value); } catch (e) { } config(); });
  $('cd-url').addEventListener('input', config);
  config();

  root.addEventListener('click', function (e) {
    var b = e.target.closest('[data-copy]'); if (!b) return;
    var el = document.querySelector(b.getAttribute('data-copy'));
    var text = el.value !== undefined && el.tagName === 'INPUT' ? el.value : el.textContent;
    navigator.clipboard.writeText(text).then(function () { var t = b.textContent; b.textContent = 'Copied ✓'; setTimeout(function () { b.textContent = t; }, 1500); },
      function () { if (el.select) el.select(); });
  });

  // ---------------------------------------------------------------- tokens
  async function load() {
    try {
      var d = await call('GET', '/api/mcp/tokens' + (state.all ? '?all=true' : ''));
      $('cd-all-box').hidden = !d.isAdmin;
      $('cd-ntools').textContent = d.tools.length;
      $('cd-tools').innerHTML = d.tools.map(function (t) { return '<li><b>' + esc(t.title) + '</b> <code>' + esc(t.name) + '</code><br><span class="text-muted">' + esc(t.description) + '</span></li>'; }).join('');
      if (!d.tokens.length) { $('cd-list').innerHTML = '<div class="text-muted small">No token yet. Create one above.</div>'; return; }
      $('cd-list').innerHTML = '<div class="table-responsive"><table class="table table-sm align-middle mb-0" data-no-sort><thead><tr><th>Name</th>' + (state.all ? '<th>Account</th>' : '') +
        '<th>Token</th><th>Status</th><th>Created</th><th>Expires</th><th>Last used</th><th class="text-end">Calls</th><th></th></tr></thead><tbody>' +
        d.tokens.map(function (t) {
          var cls = t.status === 'active' ? 'text-success' : 'text-muted';
          return '<tr><td>' + esc(t.name) + '</td>' + (state.all ? '<td>' + esc(t.userName) + '</td>' : '') + '<td class="font-monospace small">vsh_' + esc(t.hint) + '</td>' +
            '<td class="' + cls + '">' + esc(t.status) + (t.revokedBy ? ' <span class="small text-muted">by ' + esc(t.revokedBy) + '</span>' : '') + '</td>' +
            '<td class="small">' + esc(when(t.createdUtc)) + '</td><td class="small">' + esc(when(t.expiresUtc)) + '</td><td class="small">' + esc(when(t.lastUsedUtc)) + '</td>' +
            '<td class="text-end">' + esc(t.calls) + '</td><td class="text-end">' +
            (t.status === 'active' ? '<button type="button" class="btn btn-outline-danger btn-sm no-busy" data-revoke="' + t.id + '" data-name="' + esc(t.name) + '">Revoke</button>' : '') + '</td></tr>';
        }).join('') + '</tbody></table></div>';
    } catch (e) { $('cd-list').innerHTML = '<div class="text-danger small">' + esc(e.message) + '</div>'; }
  }

  $('cd-all').addEventListener('change', function () { state.all = this.checked; load(); });

  $('cd-list').addEventListener('click', async function (e) {
    var b = e.target.closest('[data-revoke]'); if (!b) return;
    if (!confirm('Revoke "' + b.getAttribute('data-name') + '"? Claude Desktop using it stops working at once.')) return;
    b.disabled = true;
    try { await call('POST', '/api/mcp/tokens/revoke', { id: +b.getAttribute('data-revoke') }); } catch (err) { alert(err.message); }
    load();
  });

  $('cd-new').addEventListener('submit', async function (e) {
    e.preventDefault();
    var btn = this.querySelector('button[type=submit]'); btn.disabled = true;
    $('cd-msg').textContent = '';
    try {
      var r = await call('POST', '/api/mcp/tokens', { name: $('cd-name').value, days: +$('cd-days').value });
      state.token = r.token;
      $('cd-token').value = r.token;
      $('cd-once').hidden = false;
      $('cd-msg').innerHTML = '<span class="text-success">Token "' + esc(r.name) + '" created, valid until ' + esc(when(r.expiresUtc)) + '.</span>';
      $('cd-name').value = '';
      config();
      load();
    } catch (err) { $('cd-msg').innerHTML = '<span class="text-danger">' + esc(err.message) + '</span>'; }
    btn.disabled = false;
  });

  load();
})();
