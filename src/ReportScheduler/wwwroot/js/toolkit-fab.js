/* Query Toolkit quick panel: a small button on every page (for people who have Toolkit access) that opens the server credential sheets and the
 * query library without leaving the page. Passwords are only fetched when 👁 is pressed (audited by the server) and hide again after 15 seconds. */
(function () {
  'use strict';
  if (/^\/m(\/|$)/i.test(location.pathname) || /^\/Tools\/Toolkit/i.test(location.pathname) || !document.getElementById('va-bell')) return;
  var HDR = { 'X-VishAi-Request': '1', 'Content-Type': 'application/json' };
  var fab, panel, access, vault = [], queries = [], tab = 'servers', sheet = null, loaded = false;
  function esc(s) { return String(s === null || s === undefined ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function api(method, path) { return fetch('/api/toolkit' + path, { method: method, credentials: 'same-origin', headers: HDR }).then(function (r) { return r.json().catch(function () { return {}; }).then(function (j) { if (!r.ok) throw new Error(j.error || ('Failed (' + r.status + ')')); return j; }); }); }
  function copy(text, el) { var done = function () { if (el) { var o = el.textContent; el.textContent = '✔'; setTimeout(function () { el.textContent = o; }, 900); } }; if (navigator.clipboard && navigator.clipboard.writeText) navigator.clipboard.writeText(text).then(done); }

  api('GET', '/access').then(function (a) { if (a.allowed) { access = a; build(); } }).catch(function () { /* no access: no button */ });

  function build() {
    fab = document.createElement('button'); fab.type = 'button'; fab.className = 'tkf-fab'; fab.title = 'Query Toolkit: server credentials and ready-made queries · drag to move, right-click to reset'; fab.setAttribute('aria-label', 'Open the Query Toolkit'); fab.innerHTML = '<span class="tkf-fab-ico" aria-hidden="true">🧰</span><span class="tkf-fab-txt">Toolkit<small>Queries &amp; servers</small></span>';
    panel = document.createElement('div'); panel.className = 'tkf-panel d-none'; panel.setAttribute('role', 'dialog'); panel.setAttribute('aria-label', 'Query Toolkit');
    panel.innerHTML = '<div class="tkf-head"><b>🧰 Query Toolkit</b><a href="/Tools/Toolkit" class="ms-auto small">Open full page ↗</a><button type="button" class="btn-close btn-close-white ms-2" data-x aria-label="Close"></button></div>' +
      '<div class="tkf-tabs"><button type="button" data-tab="servers" class="on">Servers</button><button type="button" data-tab="queries">Queries</button></div>' +
      '<div class="tkf-sheets"></div><input type="search" class="form-control form-control-sm m-2 tkf-search" style="width:auto" placeholder="Search…" aria-label="Search"><div class="tkf-body"></div>';
    document.body.appendChild(fab); document.body.appendChild(panel);
    fab.addEventListener('click', function () { panel.classList.contains('d-none') ? show() : hide(); });
    document.addEventListener('keydown', function (e) { if (e.key === 'Escape' && !panel.classList.contains('d-none')) hide(); });
    panel.querySelector('.tkf-search').addEventListener('input', draw);
    panel.addEventListener('click', onClick);
  }
  function show() { panel.classList.remove('d-none'); if (!loaded) { loaded = true; Promise.all([api('GET', '/vault').then(function (v) { vault = v; }), api('GET', '/queries').then(function (q) { queries = q; })]).then(draw).catch(function (e) { panel.querySelector('.tkf-body').textContent = e.message; }); } else draw(); panel.querySelector('.tkf-search').focus(); }
  function hide() { panel.classList.add('d-none'); }

  function sheets() { var s = (access.defaultSheets || []).slice(); vault.forEach(function (v) { if (s.map(function (x) { return x.toLowerCase(); }).indexOf(v.sheet.toLowerCase()) < 0) s.push(v.sheet); }); return s; }
  function draw() {
    var f = (panel.querySelector('.tkf-search').value || '').toLowerCase(), body = panel.querySelector('.tkf-body'), sh = panel.querySelector('.tkf-sheets');
    panel.querySelectorAll('[data-tab]').forEach(function (b) { b.classList.toggle('on', b.getAttribute('data-tab') === tab); });
    if (tab === 'servers') {
      var names = sheets(); if (!sheet || names.indexOf(sheet) < 0) sheet = names[0];
      sh.innerHTML = names.map(function (n) { return '<button type="button" data-sheet="' + esc(n) + '" class="' + (n === sheet ? 'on' : '') + '">' + esc(n) + '</button>'; }).join('');
      sh.classList.remove('d-none');
      body.innerHTML = vault.filter(function (v) { return v.sheet.toLowerCase() === (sheet || '').toLowerCase() && (!f || (v.name + ' ' + v.host + ' ' + (v.environment || '')).toLowerCase().indexOf(f) >= 0); }).map(function (v) {
        return '<div class="tkf-item" data-id="' + v.id + '"><div><b>' + esc(v.name) + '</b> <span class="text-muted small">' + esc(v.environment || '') + '</span></div><div class="small"><code>' + esc(v.host) + '</code> <button type="button" data-copy="' + esc(v.host) + '" title="Copy host">⧉</button></div>' +
          '<div class="small">' + esc(v.userName || '') + ' <button type="button" data-copy="' + esc(v.userName || '') + '" title="Copy login">⧉</button>' + (access.canReveal ? ' <button type="button" data-reveal title="Show password">👁</button><span class="tkf-pw"></span>' : '') + '</div></div>';
      }).join('') || '<div class="text-muted small p-3">Nothing on this sheet.</div>';
    } else {
      sh.classList.add('d-none');
      body.innerHTML = queries.filter(function (q) { return !f || (q.title + ' ' + q.description + ' ' + q.category).toLowerCase().indexOf(f) >= 0; }).slice(0, 300).map(function (q) {
        var act = q.sql ? '<button type="button" data-sql="' + esc(q.id) + '" title="Copy SQL">Copy SQL</button>' + (access.canRun ? ' <a href="/Tools/Toolkit?q=' + encodeURIComponent(q.id) + '">Run…</a>' : '')
                        : (q.url ? '<a href="' + esc(q.url) + '" target="_blank" rel="noopener noreferrer">Open link ↗</a>' : '');
        return '<div class="tkf-item"><div><b>' + esc(q.title) + '</b>' + (q.changes ? ' <span title="Changes data">⚠</span>' : '') + '</div><div class="small text-muted">' + esc(q.description) + '</div><div class="mt-1">' + act + '</div></div>';
      }).join('') || '<div class="text-muted small p-3">Nothing matches.</div>';
    }
  }
  function onClick(e) {
    var t = e.target;
    if (t.closest('[data-x]')) return hide();
    var tb = t.closest('[data-tab]'); if (tb) { tab = tb.getAttribute('data-tab'); return draw(); }
    var sb = t.closest('[data-sheet]'); if (sb) { sheet = sb.getAttribute('data-sheet'); return draw(); }
    var c = t.closest('[data-copy]'); if (c) return copy(c.getAttribute('data-copy'), c);
    var q = t.closest('[data-sql]'); if (q) { var f = queries.filter(function (x) { return x.id === q.getAttribute('data-sql'); })[0]; if (f) copy(f.sql, q); return; }
    var r = t.closest('[data-reveal]'); if (r) {
      var item = r.closest('.tkf-item'), span = item.querySelector('.tkf-pw');
      api('POST', '/vault/' + item.getAttribute('data-id') + '/reveal').then(function (x) {
        span.innerHTML = ' <code>' + esc(x.password === null ? '(none saved)' : x.password) + '</code> <button type="button" data-pwcopy title="Copy password">⧉</button>'; span.setAttribute('data-pw', x.password || '');
        setTimeout(function () { span.innerHTML = ''; span.removeAttribute('data-pw'); }, 15000);
      }).catch(function (x) { span.textContent = ' ' + x.message; });
      return;
    }
    var pc = t.closest('[data-pwcopy]'); if (pc) copy(pc.parentNode.getAttribute('data-pw') || '', pc);
  }
})();
