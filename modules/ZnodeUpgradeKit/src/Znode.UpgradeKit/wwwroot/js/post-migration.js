/* Post 10x Migration: menus (overview), one menu's databases, scripts and runs, and the run history. The server checks every rule again; text from the server is escaped. */
(function () {
  var ZUK = window.ZUK;
  var root = document.getElementById('pm-root'); if (!root) return;
  var HDR = { 'X-ZnodeUpgrade-Request': '1', 'Content-Type': 'application/json' };
  function esc(s) { return String(s == null ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function api(method, path, body) {
    return fetch(ZUK.base + '/api/post-migration' + path, { method: method, credentials: 'same-origin', headers: HDR, body: body === undefined ? undefined : JSON.stringify(body) }).then(function (r) {
      return r.json().catch(function () { return {}; }).then(function (j) { if (!r.ok) { var e = new Error(j.error || (r.status === 413 ? 'The file is larger than the server accepts.' : 'Request failed (' + r.status + ')')); e.data = j; throw e; } return j; });
    });
  }
  function $(id) { return document.getElementById(id); }
  function q(s) { return encodeURIComponent(s == null ? '' : s); }
  function box(kind, html) { return '<div class="alert alert-' + kind + ' small py-2 mb-2" role="' + (kind === 'danger' ? 'alert' : 'status') + '">' + html + '</div>'; }
  function fail(el, e) { if (el) el.innerHTML = box('danger', esc(e.message || e)); }
  function badge(kind, text) { return '<span class="badge text-bg-' + kind + '">' + esc(text) + '</span>'; }
  function when(u) { if (!u) return ''; var d = new Date(u + (/Z$/.test(u) ? '' : 'Z')); return d.toLocaleString(); }
  function exact(ms) {
    if (ms == null) return ''; if (ms < 1000) return 'under a second';
    var s = Math.floor(ms / 1000), h = Math.floor(s / 3600), m = Math.floor(s % 3600 / 60); s = s % 60;
    return h ? h + ' h ' + (m < 10 ? '0' : '') + m + ' min' : m ? m + ' min ' + (s < 10 ? '0' : '') + s + ' s' : s + ' s';
  }
  var RUN = { Queued: 'secondary', Running: 'primary', Failed: 'danger', Stopped: 'dark', Completed: 'success' };
  var RUN_TEXT = { Failed: 'Stopped on error' };
  var STEP = { Pending: 'light border', Running: 'primary', Completed: 'success', Failed: 'danger', Skipped: 'warning' };
  function runBadge(s) { return badge(RUN[s] || 'secondary', RUN_TEXT[s] || s); }
  function stepBadge(s, kind) { return s === 'Failed' && kind === 'stopped' ? badge('dark', 'Stopped by user') : badge(STEP[s] || 'secondary', s); }
  var mode = root.getAttribute('data-mode');
  var CAN_MANAGE = root.getAttribute('data-can-manage') === '1', CAN_RUN = root.getAttribute('data-can-run') === '1';

  // drag rows by their ⠿ handle (and ▲▼ buttons for keyboards); calls save(ids) with the new order
  function sortable(tbody, save) {
    var dragging = null;
    tbody.addEventListener('dragstart', function (e) { var tr = e.target.closest('tr[data-id]'); if (!tr) return; dragging = tr; tr.classList.add('pm-dragging'); e.dataTransfer.effectAllowed = 'move'; try { e.dataTransfer.setData('text/plain', tr.getAttribute('data-id')); } catch (x) { } });
    tbody.addEventListener('dragover', function (e) {
      if (!dragging) return; e.preventDefault();
      var tr = e.target.closest('tr[data-id]'); if (!tr || tr === dragging) return;
      var r = tr.getBoundingClientRect(); tbody.insertBefore(dragging, e.clientY > r.top + r.height / 2 ? tr.nextSibling : tr);
    });
    tbody.addEventListener('dragend', function () { if (!dragging) return; dragging.classList.remove('pm-dragging'); dragging = null; save(ids()); });
    tbody.addEventListener('click', function (e) {
      var b = e.target.closest('[data-move]'); if (!b) return;
      var tr = b.closest('tr[data-id]'), up = b.getAttribute('data-move') === 'up';
      var sib = up ? tr.previousElementSibling : tr.nextElementSibling; if (!sib) return;
      tbody.insertBefore(tr, up ? sib : sib.nextSibling); save(ids());
    });
    function ids() { return Array.prototype.map.call(tbody.querySelectorAll('tr[data-id]'), function (r) { return +r.getAttribute('data-id'); }); }
  }
  function moveCell() { return '<td class="text-nowrap pm-handle" title="Drag to change the order"><span aria-hidden="true">⠿</span> <button type="button" class="btn btn-link btn-sm p-0" data-move="up" aria-label="Move up">▲</button><button type="button" class="btn btn-link btn-sm p-0" data-move="down" aria-label="Move down">▼</button></td>'; }

  // ================================================================ overview: the menus
  if (mode === 'overview') {
    var loadMenus = function () {
      api('GET', '/menus').then(function (menus) {
        if (!menus.length) { $('pm-menus').innerHTML = '<div class="text-muted small">No menu yet.' + (CAN_MANAGE ? ' Add the first one above, for example <i>User migration</i>.' : ' An administrator adds them.') + '</div>'; return; }
        $('pm-menus').innerHTML = '<div class="table-responsive"><table class="table table-sm align-middle mb-0" data-no-sort><thead><tr>' + (CAN_MANAGE ? '<th style="width:5rem">Order</th>' : '') +
          '<th>Menu</th><th>Scripts</th><th>Last run</th>' + (CAN_MANAGE ? '<th></th>' : '') + '</tr></thead><tbody id="pm-menu-rows">' + menus.map(function (m) {
            var lr = m.lastRun;
            return '<tr data-id="' + m.id + '"' + (CAN_MANAGE ? ' draggable="true"' : '') + '>' + (CAN_MANAGE ? moveCell() : '') +
              '<td><a class="fw-semibold" href="' + ZUK.ui + ZUK.ui + '/PostMigration/' + m.id + '">' + esc(m.icon) + ' ' + esc(m.name) + '</a>' + (m.description ? '<div class="text-muted small">' + esc(m.description) + '</div>' : '') + '</td>' +
              '<td>' + m.scripts + '</td><td class="small">' + (lr ? runBadge(lr.status) + ' ' + esc(lr.targetDb) + ' <span class="text-muted">' + esc(when(lr.finishedUtc || lr.createdUtc)) + ' · ' + esc(lr.createdBy || '') + '</span>' : '<span class="text-muted">never</span>') + '</td>' +
              (CAN_MANAGE ? '<td class="text-end text-nowrap"><button type="button" class="btn btn-sm btn-outline-secondary" data-ren="' + m.id + '">✏️</button> <button type="button" class="btn btn-sm btn-outline-danger" data-del="' + m.id + '">Remove</button></td>' : '') + '</tr>';
          }).join('') + '</tbody></table></div>';
        if (CAN_MANAGE) {
          var tb = $('pm-menu-rows');
          sortable(tb, function (ids) { api('POST', '/menus/order', { ids: ids }).then(function () { location.reload(); }).catch(function (e) { fail($('pm-add-msg'), e); }); });
          tb.addEventListener('click', function (e) {
            var r = e.target.closest('[data-ren]'), d = e.target.closest('[data-del]');
            var m = menus.filter(function (x) { return x.id === +((r || d) && (r || d).getAttribute(r ? 'data-ren' : 'data-del')); })[0]; if (!m) return;
            if (r) {
              var name = prompt('Menu name', m.name); if (name == null) return;
              var icon = prompt('Icon (an emoji)', m.icon); if (icon == null) return;
              api('PUT', '/menus/' + m.id, { name: name, icon: icon, description: m.description || '' }).then(function () { location.reload(); }).catch(function (e2) { fail($('pm-add-msg'), e2); });
            } else if (confirm('Remove the menu "' + m.name + '"? Its scripts leave the left menu; the history of its runs is kept.')) {
              api('DELETE', '/menus/' + m.id).then(function () { location.reload(); }).catch(function (e2) { fail($('pm-add-msg'), e2); });
            }
          });
        }
      }).catch(function (e) { fail($('pm-menus'), e); });
    };
    if ($('pm-add')) $('pm-add').addEventListener('click', function () {
      var b = this; b.disabled = true;
      api('POST', '/menus', { name: $('pm-new-name').value, icon: $('pm-new-icon').value, description: $('pm-new-desc').value })
        .then(function (r) { location.href = ZUK.ui + '/PostMigration/' + r.id; })
        .catch(function (e) { fail($('pm-add-msg'), e); b.disabled = false; });
    });
    loadMenus();
    return;
  }

  // ================================================================ run view (menu page and history)
  var R = { id: null, lastLog: 0, timer: null, run: null };
  function historyTable(runs, showMenu) {
    if (!runs.length) return '<div class="text-muted small">No run yet.</div>';
    return '<div class="table-responsive"><table class="table table-sm align-middle mb-0"><thead><tr><th>#</th>' + (showMenu ? '<th>Menu</th>' : '') + '<th>Status</th><th>Target</th><th>Source</th><th>Scripts</th><th>Execution time</th><th>By</th><th>Started</th><th></th></tr></thead><tbody>' +
      runs.map(function (r) {
        var open = showMenu ? ZUK.ui + '/PostMigration/' + r.menuId + '?run=' + r.id : null;
        return '<tr><td>' + r.id + '</td>' + (showMenu ? '<td>' + esc(r.menuName) + '</td>' : '') + '<td>' + runBadge(r.status) + '</td><td>' + esc(r.targetDb) + ' <span class="text-muted small">' + esc(r.targetInstance) + '</span></td><td>' + esc(r.sourceDb || '—') + '</td>' +
          '<td>' + r.done + ' of ' + r.total + (r.skipped ? ' <span class="text-muted">(' + r.skipped + ' skipped)</span>' : '') + (r.failed ? ' <span class="text-danger">· ' + r.failed + ' failed</span>' : '') + '</td><td>' + esc(exact(r.execMs)) + '</td><td>' + esc(r.createdBy || '') + '</td><td class="small" data-sort="' + esc(r.createdUtc) + '">' + esc(when(r.createdUtc)) + '</td>' +
          '<td>' + (open ? '<a class="btn btn-sm btn-outline-secondary" href="' + open + '">Open</a>' : '<button type="button" class="btn btn-sm btn-outline-secondary" data-open-run="' + r.id + '">Open</button>') + '</td></tr>';
      }).join('') + '</tbody></table></div>';
  }

  if (mode === 'history') {
    api('GET', '/runs').then(function (runs) { $('pm-history').innerHTML = historyTable(runs, true); }).catch(function (e) { fail($('pm-history'), e); });
    return;
  }

  // ================================================================ one menu
  var MENU = +root.getAttribute('data-menu');
  var S = { menu: null, scripts: [], sel: null, instances: [], validated: false };
  var SEL_KEY = 'pm-sel-' + MENU;
  function readSel() { try { var v = JSON.parse(localStorage.getItem(SEL_KEY) || 'null'); return v && typeof v === 'object' ? v : null; } catch (e) { return null; } }
  function saveSel() { try { localStorage.setItem(SEL_KEY, JSON.stringify(S.sel)); } catch (e) { } }
  function conn() {
    var src = $('pm-use-src').checked;
    return { targetRef: $('pm-t-inst').value, targetDb: $('pm-t-db').value, sourceRef: src ? $('pm-s-inst').value : '', sourceDb: src ? $('pm-s-db').value : '' };
  }
  function connReady() { var c = conn(); return !!(c.targetRef && c.targetDb && (!$('pm-use-src').checked || (c.sourceRef && c.sourceDb))); }
  function invalidate() {
    S.validated = false;
    if ($('pm-confirm')) { $('pm-confirm').disabled = true; $('pm-start').disabled = true; $('pm-check-out').innerHTML = ''; }
    refreshButtons();
  }
  function refreshButtons() {
    var ready = connReady(), any = chosen().length > 0;
    $('pm-test').disabled = !ready;
    if ($('pm-validate')) $('pm-validate').disabled = !(ready && any);
    if ($('pm-start')) $('pm-start').disabled = !(S.validated && $('pm-confirm').value.trim().toLowerCase() === conn().targetDb.toLowerCase());
  }
  function chosen() { return S.scripts.filter(function (s) { return S.sel[s.id] && s.enabled; }).map(function (s) { return s.id; }); }

  function fillInstances(sel, value) {
    var groups = {};
    S.instances.forEach(function (i) { (groups[i.group] = groups[i.group] || []).push(i); });
    sel.innerHTML = '<option value="">Choose an instance…</option>' + Object.keys(groups).map(function (g) {
      return '<optgroup label="' + esc(g) + '">' + groups[g].map(function (i) { return '<option value="' + esc(i.ref) + '"' + (i.ref === value ? ' selected' : '') + '>' + esc(i.name) + (i.host ? ' (' + esc(i.host) + ')' : '') + '</option>'; }).join('') + '</optgroup>';
    }).join('');
  }
  function loadDbs(instSel, dbSel, value) {
    var ref = instSel.value;
    dbSel.disabled = true;
    if (!ref) { dbSel.innerHTML = '<option value="">Choose an instance first</option>'; return Promise.resolve(); }
    dbSel.innerHTML = '<option value="">Loading…</option>';
    return api('GET', '/databases?ref=' + q(ref)).then(function (list) {
      dbSel.innerHTML = '<option value="">Choose a database…</option>' + list.map(function (d) { return '<option' + (d === value ? ' selected' : '') + '>' + esc(d) + '</option>'; }).join('');
      dbSel.disabled = false;
    }).catch(function (e) { dbSel.innerHTML = '<option value="">' + esc(e.message) + '</option>'; });
  }
  function saveConn() { if (CAN_RUN) api('PUT', '/menus/' + MENU + '/connections', conn()).catch(function () { }); }

  function renderScripts() {
    var el = $('pm-scripts');
    if (!S.scripts.length) { el.innerHTML = '<div class="text-muted small">No script yet.' + (CAN_MANAGE ? ' Upload the .sql files of this menu.' : ' An administrator uploads them.') + '</div>'; refreshButtons(); return; }
    var allOn = S.scripts.filter(function (s) { return s.enabled; }).every(function (s) { return S.sel[s.id]; });
    el.innerHTML = '<div class="table-responsive"><table class="table table-sm align-middle mb-0" data-no-sort><thead><tr>' +
      '<th style="width:2rem"><input class="form-check-input" type="checkbox" id="pm-all" aria-label="Select all"' + (allOn ? ' checked' : '') + ' /></th>' + (CAN_MANAGE ? '<th style="width:5rem">Order</th>' : '') +
      '<th>#</th><th>Script</th><th>Runs on</th><th>Batches</th><th>Check</th><th>Uploaded</th><th></th></tr></thead><tbody id="pm-script-rows">' + S.scripts.map(function (s, i) {
        var probs = s.problems || [];
        var check = s.validation === 'Ok' ? badge('success', 'OK') : s.validation === 'Warning' ? badge('warning', 'Warning') : badge('danger', 'Blocked');
        var runsOn = CAN_MANAGE ? '<select class="form-select form-select-sm" data-runs-on="' + s.id + '" aria-label="Runs on"><option' + (s.runsOn === 'Target' ? ' selected' : '') + '>Target</option><option' + (s.runsOn === 'Source' ? ' selected' : '') + '>Source</option></select>'
          : badge(s.runsOn === 'Source' ? 'info' : 'secondary', s.runsOn);
        return '<tr data-id="' + s.id + '"' + (CAN_MANAGE ? ' draggable="true"' : '') + (s.enabled ? '' : ' class="text-muted"') + '>' +
          '<td><input class="form-check-input" type="checkbox" data-sel="' + s.id + '" aria-label="Run ' + esc(s.fileName) + '"' + (S.sel[s.id] && s.enabled ? ' checked' : '') + (s.enabled ? '' : ' disabled') + ' /></td>' +
          (CAN_MANAGE ? moveCell() : '') + '<td>' + (i + 1) + '</td>' +
          '<td><span class="fw-semibold">' + esc(s.fileName) + '</span>' + (s.revision > 1 ? ' <span class="text-muted small">rev ' + s.revision + '</span>' : '') + (s.enabled ? '' : ' ' + badge('secondary', 'disabled')) +
          (probs.length ? '<ul class="small mb-0 ps-3 ' + (s.validation === 'Blocked' ? 'text-danger' : 'text-warning-emphasis') + '">' + probs.slice(0, 4).map(function (p) { return '<li>' + esc(p.text) + '</li>'; }).join('') + (probs.length > 4 ? '<li>…</li>' : '') + '</ul>' : '') + '</td>' +
          '<td style="min-width:7rem">' + runsOn + '</td><td>' + s.batches + '</td><td>' + check + '</td><td class="small">' + esc(when(s.uploadedUtc)) + '<div class="text-muted">' + esc(s.uploadedBy || '') + '</div></td>' +
          '<td class="text-end text-nowrap"><button type="button" class="btn btn-sm btn-outline-secondary" data-view="' + s.id + '" title="View">👁</button> <a class="btn btn-sm btn-outline-secondary" href="' + ZUK.base + ZUK.base + '/api/post-migration/scripts/' + s.id + '/download" title="Download">⬇</a>' +
          (CAN_MANAGE ? ' <button type="button" class="btn btn-sm btn-outline-secondary" data-toggle="' + s.id + '">' + (s.enabled ? 'Disable' : 'Enable') + '</button> <button type="button" class="btn btn-sm btn-outline-danger" data-delete="' + s.id + '" title="Remove">🗑</button>' : '') + '</td></tr>';
      }).join('') + '</tbody></table></div><div class="small text-muted mt-1" id="pm-sel-sum"></div>';
    selSummary();
    var tb = $('pm-script-rows');
    if (CAN_MANAGE) sortable(tb, function (ids) {
      api('POST', '/menus/' + MENU + '/scripts/order', { ids: ids }).then(loadMenu).catch(function (e) { fail($('pm-upload-msg'), e); });
    });
    $('pm-all').addEventListener('change', function () { var on = this.checked; S.scripts.forEach(function (s) { if (s.enabled) S.sel[s.id] = on; }); saveSel(); invalidate(); renderScripts(); });
    tb.addEventListener('change', function (e) {
      var c = e.target.closest('[data-sel]'), r = e.target.closest('[data-runs-on]');
      if (c) { S.sel[c.getAttribute('data-sel')] = c.checked; saveSel(); invalidate(); selSummary(); }
      if (r) api('PUT', '/scripts/' + r.getAttribute('data-runs-on'), { runsOn: r.value }).then(function () { invalidate(); loadMenu(); }).catch(function (e2) { fail($('pm-upload-msg'), e2); });
    });
    tb.addEventListener('click', function (e) {
      var v = e.target.closest('[data-view]'), t = e.target.closest('[data-toggle]'), d = e.target.closest('[data-delete]');
      if (v) viewScript(+v.getAttribute('data-view'));
      if (t) { var s = byId(+t.getAttribute('data-toggle')); api('PUT', '/scripts/' + s.id, { enabled: !s.enabled }).then(function () { invalidate(); loadMenu(); }).catch(function (e2) { fail($('pm-upload-msg'), e2); }); }
      if (d) { var s2 = byId(+d.getAttribute('data-delete')); if (confirm('Remove ' + s2.fileName + ' from this menu? Runs that used it keep their own copy.')) api('DELETE', '/scripts/' + s2.id).then(function () { invalidate(); loadMenu(); }).catch(function (e2) { fail($('pm-upload-msg'), e2); }); }
    });
    refreshButtons();
  }
  function byId(id) { return S.scripts.filter(function (s) { return s.id === id; })[0]; }
  function selSummary() { var n = chosen().length; if ($('pm-sel-sum')) $('pm-sel-sum').textContent = n + ' of ' + S.scripts.length + ' script(s) selected to run.'; refreshButtons(); }

  function viewScript(id) {
    var dlg = $('pm-view');
    if (!dlg) {
      dlg = document.createElement('div'); dlg.id = 'pm-view'; dlg.className = 'modal fade'; dlg.tabIndex = -1;
      dlg.innerHTML = '<div class="modal-dialog modal-xl modal-dialog-scrollable"><div class="modal-content"><div class="modal-header"><h5 class="modal-title" id="pm-view-title"></h5><button type="button" class="btn-close" data-bs-dismiss="modal" aria-label="Close"></button></div><div class="modal-body"><pre class="pm-code" id="pm-view-code"></pre></div></div></div>';
      document.body.appendChild(dlg);
    }
    $('pm-view-title').textContent = 'Loading…'; $('pm-view-code').textContent = '';
    bootstrap.Modal.getOrCreateInstance(dlg).show();
    api('GET', '/scripts/' + id).then(function (s) { $('pm-view-title').textContent = s.fileName + ' (runs on ' + s.runsOn + ')'; $('pm-view-code').textContent = s.content; })
      .catch(function (e) { $('pm-view-title').textContent = e.message; });
  }

  function readBase64(f) { return new Promise(function (res, rej) { var r = new FileReader(); r.onload = function () { res(String(r.result).split(',')[1] || ''); }; r.onerror = function () { rej(new Error('The file could not be read.')); }; r.readAsDataURL(f); }); }
  function upload(files) {
    var out = $('pm-upload-msg'), done = [], skipped = [], i = 0;
    out.innerHTML = box('info', 'Uploading…');
    function next() {
      if (i >= files.length) {
        out.innerHTML = (done.length ? box('success', 'Uploaded: ' + done.map(esc).join(', ')) : '') + (skipped.length ? box('warning', skipped.map(function (s) { return '<b>' + esc(s.name) + '</b>: ' + esc(s.reason); }).join('<br>')) : '');
        invalidate(); loadMenu(); return;
      }
      var f = files[i++];
      out.innerHTML = box('info', 'Uploading ' + esc(f.name) + ' (' + i + ' of ' + files.length + ')…');
      readBase64(f).then(function (b64) {
        var send = function (replace) {
          return api('POST', '/menus/' + MENU + '/scripts/upload', [{ name: f.name, base64: b64, replace: replace }]).then(function (r) {
            (r.added || []).forEach(function (a) { done.push(a.name + (a.replaced ? ' (replaced, rev ' + a.revision + ')' : '')); });
            var sk = (r.skipped || [])[0];
            if (sk && sk.exists && !replace) { if (confirm(f.name + ' is already in this menu. Replace it with this file?')) return send(true); }
            if (sk) skipped.push(sk);
          });
        };
        return send(false);
      }).catch(function (e) { skipped.push({ name: f.name, reason: e.message }); }).then(next);
    }
    next();
  }

  function loadMenu() {
    return api('GET', '/menus/' + MENU).then(function (d) {
      S.menu = d.menu; S.scripts = d.scripts;
      $('pm-title').textContent = d.menu.icon + ' ' + d.menu.name + (d.menu.isArchived ? ' (removed)' : '');
      $('pm-desc').textContent = d.menu.description || '';
      document.title = d.menu.name + ' - Post 10x Migration';
      if (!S.sel) { S.sel = readSel() || {}; if (!readSel()) S.scripts.forEach(function (s) { if (s.enabled) S.sel[s.id] = true; }); }
      S.scripts.forEach(function (s) { if (!(s.id in S.sel) && s.enabled) S.sel[s.id] = true; });
      renderScripts();
      return d;
    }).catch(function (e) { fail($('pm-scripts'), e); $('pm-title').textContent = 'Post 10x Migration'; });
  }

  function testConn() {
    var out = $('pm-test-out'); out.innerHTML = box('info', 'Connecting…');
    api('POST', '/connections/test', conn()).then(function (r) {
      function side(s) { return '<b>' + esc(s.role) + '</b>: ' + esc(s.database) + ' on ' + esc(s.server) + ' <span class="text-muted">(' + esc(s.instance) + ' · ' + esc(s.version) + (s.azureSqlDatabase ? ' · Azure SQL Database' : '') + ')</span>'; }
      var html = '✅ ' + side(r.target) + (r.source ? '<br>✅ ' + side(r.source) : '');
      var kind = 'success';
      if (r.source) {
        if (r.sameDatabase) { html += '<br>⚠️ The source and the target are the same database.'; kind = 'warning'; }
        else if (r.crossDatabase) { html += '<br>ℹ️ Scripts can run on either database, but cannot read one from the other with <code>$(SourceDb)</code>: ' + esc(r.crossDatabase); kind = 'warning'; }
        else html += '<br>✅ Both are on the same server: target scripts can read the source with <code>[$(SourceDb)].dbo.Table</code>.';
      }
      out.innerHTML = box(kind, html);
    }).catch(function (e) { fail(out, e); });
  }

  function validate() {
    var out = $('pm-check-out'); out.innerHTML = box('info', 'Checking…');
    var c = conn();
    api('POST', '/runs/validate', { menuId: MENU, scriptIds: chosen(), targetRef: c.targetRef, targetDb: c.targetDb, sourceRef: c.sourceRef, sourceDb: c.sourceDb }).then(function (r) {
      var issues = r.issues || [];
      var list = issues.length ? '<ul class="mb-0 ps-3">' + issues.map(function (i) { return '<li class="' + (i.blocking ? 'text-danger' : '') + '">' + (i.file ? '<b>' + esc(i.file) + '</b>: ' : '') + esc(i.text) + '</li>'; }).join('') + '</ul>' : '';
      if (r.ok) {
        S.validated = true;
        out.innerHTML = box(issues.length ? 'warning' : 'success', '✅ Ready: ' + r.scripts + ' script(s), ' + r.batches + ' batch(es) on <b>' + esc(r.target.database) + '</b> (' + esc(r.target.server) + ')' + (r.source ? ', source <b>' + esc(r.source.database) + '</b>' : '') + '. Type the target database name and press Run.' + (list ? '<div class="mt-1">Read first:</div>' + list : ''));
        $('pm-confirm').disabled = false; $('pm-confirm').placeholder = r.target.database; $('pm-confirm').focus();
      } else { S.validated = false; out.innerHTML = box('danger', 'Cannot run yet:' + list); }
      refreshButtons();
    }).catch(function (e) { S.validated = false; fail(out, e); refreshButtons(); });
  }

  function start() {
    var c = conn(), b = $('pm-start'); b.disabled = true;
    api('POST', '/runs', { menuId: MENU, scriptIds: chosen(), targetRef: c.targetRef, targetDb: c.targetDb, sourceRef: c.sourceRef, sourceDb: c.sourceDb, confirm: $('pm-confirm').value })
      .then(function (r) { $('pm-confirm').value = ''; invalidate(); openRun(r.id); loadHistory(); })
      .catch(function (e) { fail($('pm-check-out'), e); refreshButtons(); });
  }

  // ---------------------------------------------------------------- the run card
  function setRunParam(id) { try { var u = new URL(location.href); if (id) u.searchParams.set('run', id); else u.searchParams.delete('run'); history.replaceState(null, '', u.pathname + u.search); } catch (e) { } }
  function openRun(id) {
    if (R.timer) { clearTimeout(R.timer); R.timer = null; }
    if (R.id !== id) { R.lastLog = 0; $('pm-log').innerHTML = ''; }
    R.id = id; setRunParam(id);
    $('pm-run-card').classList.remove('d-none');
    return pollRun(true);
  }
  function pollRun(scroll) {
    var id = R.id;
    return api('GET', '/runs/' + id + '?afterLog=' + R.lastLog).then(function (d) {
      if (R.id !== id) return;
      R.run = d.run; renderRun(d);
      if (scroll) $('pm-run-card').scrollIntoView({ behavior: 'smooth', block: 'start' });
      if (d.run.status === 'Queued' || d.run.status === 'Running') R.timer = setTimeout(function () { pollRun(false); }, 2000);
      else loadHistory();
    }).catch(function (e) { fail($('pm-run-sum'), e); R.timer = setTimeout(function () { pollRun(false); }, 5000); });
  }
  function renderRun(d) {
    var r = d.run;
    $('pm-run-no').textContent = '#' + r.id;
    var cur = d.steps.filter(function (s) { return s.status === 'Running'; })[0];
    var line = runBadge(r.status) + (r.stopRequested && r.status === 'Running' ? ' ' + badge('warning', 'stopping…') : '') +
      ' <b>' + r.completed + '</b> of ' + r.total + ' script(s) completed' + (r.skipped ? ', ' + r.skipped + ' skipped' : '') +
      ' · target <b>' + esc(r.targetDb) + '</b> <span class="text-muted">(' + esc(r.targetInstance) + ')</span>' + (r.sourceDb ? ' · source <b>' + esc(r.sourceDb) + '</b> <span class="text-muted">(' + esc(r.sourceInstance) + ')</span>' : '') +
      ' · execution time ' + esc(exact(r.execMs)) + ' · by ' + esc(r.createdBy || '');
    if (r.status === 'Queued') line += '<div class="text-muted">Waiting for a background worker' + (r.queuedMs != null ? ' (' + esc(exact(r.queuedMs)) + ')' : '') + '…</div>';
    if (cur) line += '<div>Running step ' + cur.seq + ': <b>' + esc(cur.fileName) + '</b> · batch ' + Math.min(cur.batchesDone + 1, cur.batchesTotal) + ' of ' + cur.batchesTotal + '</div>';
    if (r.status === 'Completed') line += box('success', '✅ Completed: every chosen script ran' + (r.skipped ? ' or was skipped' : '') + '.');
    if (r.status === 'Failed') line += box('danger', 'A script failed and the run is waiting. <b>Continue</b> runs the failed script again (fix the data or replace the script first), <b>Skip</b> leaves it out with a reason, <b>Close</b> ends the run.');
    if (r.status === 'Stopped' && d.next.seq) line += box('secondary', 'Stopped. <b>Continue</b> carries on with step ' + d.next.seq + '; completed scripts are not run again.');
    if (d.next.why && (r.status === 'Failed' || r.status === 'Stopped') && d.next.seq) line += '<div class="text-muted">Cannot continue: ' + esc(d.next.why) + '</div>';
    $('pm-run-sum').innerHTML = line;

    var acts = '';
    if (CAN_RUN && (r.status === 'Queued' || r.status === 'Running') && !r.stopRequested) acts += '<button type="button" class="btn btn-sm btn-outline-danger" id="pm-stop">■ Stop</button>';
    if (CAN_RUN && d.next.can) {
      acts += '<button type="button" class="btn btn-sm btn-success" id="pm-continue">▶ Continue from step ' + d.next.seq + '</button>';
      acts += '<button type="button" class="btn btn-sm btn-outline-warning" id="pm-skip">Skip step ' + d.next.seq + '</button>';
    }
    if (CAN_RUN && r.status === 'Failed') acts += '<button type="button" class="btn btn-sm btn-outline-secondary" id="pm-close">Close run</button>';
    if (mode === 'menu' && r.menuId !== MENU) acts += '<a class="btn btn-sm btn-outline-secondary" href="' + ZUK.ui + ZUK.ui + '/PostMigration/' + r.menuId + '?run=' + r.id + '">Open its menu</a>';
    $('pm-run-actions').innerHTML = acts;
    if ($('pm-stop')) $('pm-stop').onclick = function () { if (confirm('Stop this run? A script that is running is cancelled and rolled back when it runs in a transaction.')) act('/stop'); };
    if ($('pm-continue')) $('pm-continue').onclick = function () { if (confirm('Continue run #' + r.id + ' from step ' + d.next.seq + '?')) act('/continue'); };
    if ($('pm-skip')) $('pm-skip').onclick = function () { var why = prompt('Why is step ' + d.next.seq + ' skipped?'); if (why) act('/skip', { reason: why }); };
    if ($('pm-close')) $('pm-close').onclick = function () { if (confirm('Close this run? It can still be continued later.')) act('/stop'); };

    if (window.VAFlow && $('pm-flow')) {
      VAFlow.flow($('pm-flow'), d.steps.map(function (s) {
        var stopped = s.status === 'Failed' && s.failureKind === 'stopped';
        return { seq: s.seq, name: String(s.fileName || '').replace(/\.sql$/i, ''), sub: (s.runsOn === 'Source' ? '📤 on the source: ' + (r.sourceDb || '?') : '📥 on the target: ' + r.targetDb),
          detail: s.batchesTotal ? s.batchesDone + '/' + s.batchesTotal + ' batches · ' + (s.rowsAffected || 0) + ' rows' : '', status: stopped ? 'Stopped' : s.status,
          statusText: stopped ? 'Stopped by user' : s.status, durationMs: s.totalMs, tail: s.atomic || s.status === 'Pending' ? '' : 'batch by batch', tailTone: 'warn',
          tip: s.seq + '. ' + s.fileName + '\nRuns on the ' + s.runsOn.toLowerCase() + '\nStatus: ' + s.status + (s.error ? '\n' + s.error : '') + (s.skipReason ? '\nSkipped: ' + s.skipReason : '') };
      }), { start: r.menuName, endStatus: r.status, endText: r.status, label: 'Run #' + r.id + ' of ' + r.menuName });
      if ($('pm-gantt')) VAFlow.gantt($('pm-gantt'), d.steps.map(function (s) { return { seq: s.seq, name: s.fileName, status: s.status, startedUtc: s.startedUtc, finishedUtc: s.finishedUtc }; }), { empty: 'No script has started yet.' });
      R.lastData = d;
    }
    $('pm-run-steps').innerHTML = '<div class="table-responsive"><table class="table table-sm align-middle mb-0" data-no-sort><thead><tr><th>#</th><th>Script</th><th>On</th><th>Status</th><th>Batches</th><th>Rows</th><th>Time</th><th></th></tr></thead><tbody>' + d.steps.map(function (s) {
      return '<tr' + (s.status === 'Running' ? ' class="table-primary"' : '') + '><td>' + s.seq + '</td><td><span class="fw-semibold">' + esc(s.fileName) + '</span>' + (s.revision > 1 ? ' <span class="text-muted small">rev ' + s.revision + '</span>' : '') +
        (s.error ? '<div class="small ' + (s.failureKind === 'stopped' ? 'text-muted' : 'text-danger') + '">' + esc(s.error) + '</div>' : '') +
        (s.skipReason ? '<div class="small text-warning-emphasis">Skipped by ' + esc(s.skippedBy || '') + ': ' + esc(s.skipReason) + '</div>' : '') + '</td>' +
        '<td>' + esc(s.runsOn) + '</td><td>' + stepBadge(s.status, s.failureKind) + (s.attempts > 1 ? ' <span class="text-muted small">' + s.attempts + ' attempts</span>' : '') + (!s.atomic && s.status !== 'Pending' ? '<div class="small text-muted">batch by batch</div>' : '') + '</td>' +
        '<td>' + s.batchesDone + ' / ' + s.batchesTotal + '</td><td>' + (s.rowsAffected || 0) + '</td><td class="small">' + esc(s.totalMs ? exact(s.totalMs) : '') + '</td>' +
        '<td><a class="btn btn-sm btn-outline-secondary" href="' + ZUK.base + ZUK.base + '/api/post-migration/runs/steps/' + s.id + '/script" title="The exact text this run used">⬇</a></td></tr>';
    }).join('') + '</tbody></table></div>';

    var log = $('pm-log');
    (d.logs || []).forEach(function (l) {
      R.lastLog = Math.max(R.lastLog, l.id);
      var div = document.createElement('div'); div.className = 'pm-log-' + l.level;
      div.textContent = new Date(l.utc + (/Z$/.test(l.utc) ? '' : 'Z')).toLocaleTimeString() + '  ' + l.message;
      log.appendChild(div);
    });
    if (r.status === 'Failed') $('pm-log-box').open = true;
  }
  function act(path, body) {
    api('POST', '/runs/' + R.id + path, body || {}).then(function () { return openRun(R.id); }).catch(function (e) { alert(e.message); });
  }

  function loadHistory() {
    return api('GET', '/runs?menuId=' + MENU).then(function (runs) {
      $('pm-history').innerHTML = historyTable(runs, false);
      return runs;
    }).catch(function (e) { fail($('pm-history'), e); return []; });
  }
  $('pm-history').addEventListener('click', function (e) { var b = e.target.closest('[data-open-run]'); if (b) openRun(+b.getAttribute('data-open-run')); });

  // ---------------------------------------------------------------- wiring
  ['pm-t-inst', 'pm-s-inst'].forEach(function (id) {
    $(id).addEventListener('change', function () { var db = $(id === 'pm-t-inst' ? 'pm-t-db' : 'pm-s-db'); loadDbs(this, db, null).then(function () { invalidate(); }); saveConn(); invalidate(); });
  });
  ['pm-t-db', 'pm-s-db'].forEach(function (id) { $(id).addEventListener('change', function () { saveConn(); invalidate(); $('pm-test-out').innerHTML = ''; }); });
  $('pm-use-src').addEventListener('change', function () { $('pm-src-row').classList.toggle('d-none', !this.checked); saveConn(); invalidate(); });
  $('pm-test').addEventListener('click', testConn);
  if ($('pm-validate')) { $('pm-validate').addEventListener('click', validate); $('pm-start').addEventListener('click', start); $('pm-confirm').addEventListener('input', refreshButtons); }
  if ($('pm-file')) $('pm-file').addEventListener('change', function () { var files = Array.prototype.slice.call(this.files || []); this.value = ''; if (files.length) upload(files); });
  if ($('pm-edit-menu')) $('pm-edit-menu').addEventListener('click', function () {
    var m = S.menu; if (!m) return;
    var name = prompt('Menu name', m.name); if (name == null) return;
    var icon = prompt('Icon (an emoji)', m.icon); if (icon == null) return;
    var desc = prompt('What it does (optional)', m.description || ''); if (desc == null) return;
    api('PUT', '/menus/' + MENU, { name: name, icon: icon, description: desc }).then(function () { location.reload(); }).catch(function (e) { fail($('pm-open'), e); });
  });
  if ($('pm-del-menu')) $('pm-del-menu').addEventListener('click', function () {
    if (S.menu && confirm('Remove the menu "' + S.menu.name + '"? It leaves the left menu; the history of its runs is kept.'))
      api('DELETE', '/menus/' + MENU).then(function () { location.href = ZUK.ui + '/PostMigration'; }).catch(function (e) { fail($('pm-open'), e); });
  });

  Promise.all([loadMenu(), api('GET', '/instances').catch(function (e) { fail($('pm-test-out'), e); return []; })]).then(function (res) {
    var d = res[0]; S.instances = res[1] || [];
    var m = d && d.menu || {};
    fillInstances($('pm-t-inst'), m.targetRef); fillInstances($('pm-s-inst'), m.sourceRef);
    if (m.sourceRef) { $('pm-use-src').checked = true; $('pm-src-row').classList.remove('d-none'); }
    return Promise.all([loadDbs($('pm-t-inst'), $('pm-t-db'), m.targetDb), loadDbs($('pm-s-inst'), $('pm-s-db'), m.sourceDb)]);
  }).then(function () { refreshButtons(); });

  loadHistory().then(function (runs) {
    var want = +(new URLSearchParams(location.search).get('run') || 0);
    var active = runs.filter(function (r) { return r.status === 'Queued' || r.status === 'Running' || r.status === 'Failed'; })[0];
    if (want) openRun(want); else if (active) openRun(active.id);
  });
})();
