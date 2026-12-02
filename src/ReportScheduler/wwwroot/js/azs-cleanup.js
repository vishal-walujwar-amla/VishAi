/* Azure Storage › Bulk cleanup: tick containers in every account (or all), one dry run for all of them with the same rules, check what it found,
   then one confirmation (type the number of files) deletes exactly what the dry runs listed. Each container still gets its own ETag-checked,
   audited delete run on the server. Server text is always escaped. */
(function () {
  var A = window.AZS; if (!A || A.root.dataset.mode !== 'cleanup') return;
  var esc = A.esc, size = A.size, CAN = A.CAN, root = A.root, MAX = 200;
  var params = new URLSearchParams(location.search);
  var S = { accounts: [], conts: [], sel: {}, folders: {}, q: '', batch: params.get('batch'), timer: null, token: 0,
    // the results table keeps its page, order and filter while the dry runs and deletes refresh every 2 seconds
    view: { page: 0, size: 25, order: 'activity', filter: '' }, last: null };
  function key(a, c) { return a + '/' + c; }

  root.innerHTML =
    '<section class="azs-card mb-3" aria-labelledby="bc-h1"><div class="d-flex flex-wrap align-items-center gap-2 mb-2"><h6 class="mb-0 me-auto" id="bc-h1">1 · Choose the containers</h6>' +
      '<input id="bc-q" class="form-control form-control-sm" style="max-width:16rem" placeholder="Filter containers…" aria-label="Filter containers">' +
      '<button type="button" class="btn btn-sm btn-outline-primary" id="bc-all">☑ Select all</button><button type="button" class="btn btn-sm btn-outline-secondary" id="bc-none">Clear</button></div>' +
      '<div id="bc-count" class="small mb-2" role="status" aria-live="polite"></div><div id="bc-scope" class="mb-2"></div><div id="bc-list"><div class="text-muted small">Loading the containers of every storage account…</div></div></section>' +
    '<section class="azs-card mb-3" aria-labelledby="bc-h2"><h6 id="bc-h2">2 · What may be deleted</h6><div id="bc-crit"></div>' +
      '<div class="mt-3 d-flex flex-wrap align-items-center gap-2" id="bc-go"></div></section>' +
    '<section class="azs-card mb-3" aria-labelledby="bc-h3"><h6 id="bc-h3">3 · Check the dry run, then delete</h6><div id="bc-res"><div class="text-muted small">Run a dry run (step 2): nothing is deleted until you confirm here.</div></div></section>' +
    '<section class="azs-card" aria-labelledby="bc-h4"><h6 id="bc-h4">Recent bulk cleanups</h6><div id="bc-recent" class="small text-muted">Loading…</div></section>';

  // ---------------------------------------------------------------- step 1: containers of every account
  function loadContainers() {
    return A.api('GET', '/accounts').then(function (list) {
      S.accounts = list;
      if (!list.length) { document.getElementById('bc-list').innerHTML = '<div class="text-muted small">No storage account is connected.' + (CAN.admin ? ' <a href="/Storage/Accounts?new=1">Connect one</a>.' : '') + '</div>'; return; }
      return Promise.all(list.map(function (a) {
        if (!a.enabled) { a.err = 'switched off'; return null; }
        a.items = [];
        function page(next, n) {
          return A.api('GET', '/containers' + A.qs({ account: a.id, next: next })).then(function (r) {
            (r.items || []).forEach(function (c) { a.items.push(c.name); });
            if (r.next && n < 25) return page(r.next, n + 1);
            if (r.next) a.more = true;
          });
        }
        return page(null, 0).catch(function (e) { a.err = e.message; });
      })).then(drawContainers);
    }).catch(function (e) { document.getElementById('bc-list').innerHTML = '<div class="text-danger small">' + esc(e.message) + '</div>'; });
  }

  function visible(a) { var q = S.q.toLowerCase(); return (a.items || []).filter(function (c) { return !q || c.toLowerCase().indexOf(q) >= 0 || a.name.toLowerCase().indexOf(q) >= 0; }); }

  function drawContainers() {
    var el = document.getElementById('bc-list');
    el.innerHTML = S.accounts.map(function (a) {
      if (a.err) return '<div class="bc-acc mb-2"><b>' + esc(a.name) + '</b> <span class="text-muted small">(' + esc(a.err) + ')</span></div>';
      var v = visible(a); if (!v.length) return S.q ? '' : '<div class="bc-acc mb-2"><b>' + esc(a.name) + '</b> <span class="text-muted small">(no containers)</span></div>';
      var on = v.filter(function (c) { return S.sel[key(a.id, c)]; }).length;
      return '<details class="bc-acc mb-2" open><summary><label class="form-check-label" onclick="event.stopPropagation()"><input type="checkbox" class="form-check-input me-1" data-acc="' + a.id + '"' + (on === v.length ? ' checked' : '') + ' aria-label="Select every container of ' + esc(a.name) + '">' +
        '<b>' + esc(a.name) + '</b></label> <span class="text-muted small">' + on + ' of ' + v.length + ' selected' + (a.more ? ' (first 5,000 containers)' : '') + '</span></summary>' +
        '<div class="bc-grid">' + v.map(function (c) {
          var k = key(a.id, c);
          return '<label class="bc-c" title="' + esc(a.name + ' / ' + c) + '"><input type="checkbox" class="form-check-input" data-c="' + esc(k) + '"' + (S.sel[k] ? ' checked' : '') + '> <span class="text-truncate">' + esc(c) + '</span></label>';
        }).join('') + '</div></details>';
    }).join('') || '<div class="text-muted small">No container matches the filter.</div>';
    el.querySelectorAll('[data-c]').forEach(function (c) { c.onchange = function () { if (c.checked) S.sel[c.dataset.c] = true; else delete S.sel[c.dataset.c]; drawContainers(); }; });
    el.querySelectorAll('[data-acc]').forEach(function (c) { c.onchange = function () {
      var a = S.accounts.filter(function (x) { return String(x.id) === c.dataset.acc; })[0];
      visible(a).forEach(function (n) { if (c.checked) S.sel[key(a.id, n)] = true; else delete S.sel[key(a.id, n)]; }); drawContainers();
    }; });
    count();
  }

  function selected() {
    var out = [];
    S.accounts.forEach(function (a) { (a.items || []).forEach(function (c) { var k = key(a.id, c); if (S.sel[k]) out.push({ accountId: a.id, container: c, folders: S.folders[k] || [] }); }); });
    return out;
  }
  function accountName(id) { var a = S.accounts.filter(function (x) { return x.id === id; })[0]; return a ? a.name : String(id); }

  // ---------------------------------------------------------------- folder scope: Azure filters a listing by folder prefix on the server,
  // so a dry run that names its folders lists only those blobs instead of the whole container.
  function drawScope() {
    var el = document.getElementById('bc-scope'), t = selected();
    if (!t.length) { el.innerHTML = ''; return; }
    var whole = t.filter(function (x) { return !x.folders.length; }).length;
    el.innerHTML = '<details' + (t.length <= 12 || S.scopeOpen ? ' open' : '') + '><summary class="small"><b>Folder scope</b> · ' + (t.length - whole) + ' container(s) limited to folders, ' + whole + ' whole container(s)' +
      (whole ? ' <span class="text-warning">(a whole container lists every file in it)</span>' : '') + '</summary><ul class="list-unstyled small mb-0 mt-1">' +
      t.map(function (x) {
        var k = key(x.accountId, x.container);
        return '<li class="d-flex flex-wrap align-items-center gap-1 mb-1"><span class="text-break"><b>' + esc(accountName(x.accountId)) + '</b> / ' + esc(x.container) + '</span>' +
          (x.folders.length ? x.folders.map(function (f) { return '<span class="badge text-bg-light border">📁 ' + esc(f) + '</span>'; }).join('') : '<span class="badge text-bg-secondary">whole container</span>') +
          '<button type="button" class="btn btn-sm btn-link py-0" data-scope="' + esc(k) + '">Choose folders…</button>' +
          (x.folders.length ? '<button type="button" class="btn btn-sm btn-link py-0 text-danger" data-unscope="' + esc(k) + '">whole container</button>' : '') + '</li>';
      }).join('') + '</ul></details>';
    el.querySelector('details').addEventListener('toggle', function () { S.scopeOpen = this.open; });   // stays as the person left it
    el.querySelectorAll('[data-scope]').forEach(function (b) { b.onclick = function () { var x = t.filter(function (y) { return key(y.accountId, y.container) === b.dataset.scope; })[0]; pickFolders(x.accountId, x.container); }; });
    el.querySelectorAll('[data-unscope]').forEach(function (b) { b.onclick = function () { delete S.folders[b.dataset.unscope]; drawScope(); }; });
  }

  function pickFolders(accountId, container) {
    var k = key(accountId, container), chosen = (S.folders[k] || []).slice(), cur = '';
    var d = A.dialog('Folders of ' + container, '<div class="small text-muted">Loading…</div>', [
      { label: 'Use the ticked folders', cls: 'btn-primary', onClick: function (close, err) { if (!chosen.length) { err('Tick at least one folder, or close to keep the whole container.'); return; } S.folders[k] = chosen.slice(); drawScope(); close(); } },
      { label: 'Cancel', cls: 'btn-secondary' }], true);
    function show(prefix) {
      cur = prefix || '';
      d.body.innerHTML = '<div class="small text-muted">Loading…</div>';
      A.api('GET', '/list' + A.qs({ account: accountId, container: container, prefix: cur, size: 500 })).then(function (r) {
        var parts = cur.split('/').filter(Boolean), crumbs = '<a href="#" data-go="">' + esc(container) + '</a>';
        parts.forEach(function (p, i) { crumbs += ' / <a href="#" data-go="' + esc(parts.slice(0, i + 1).join('/') + '/') + '">' + esc(p) + '</a>'; });
        var rows = (r.folders || []).map(function (f) {
          var on = chosen.indexOf(f) >= 0, inside = chosen.some(function (c) { return f.indexOf(c) === 0 && c !== f; });
          return '<li class="d-flex align-items-center gap-2 py-1 border-bottom"><label class="form-check-label me-auto text-break"><input type="checkbox" class="form-check-input me-1" data-f="' + esc(f) + '"' + (on || inside ? ' checked' : '') + (inside ? ' disabled title="Its parent folder is ticked"' : '') + '> 📁 ' + esc(f.slice(cur.length)) + '</label>' +
            '<button type="button" class="btn btn-sm btn-outline-secondary py-0" data-go="' + esc(f) + '">Open ›</button></li>';
        }).join('');
        d.body.innerHTML = '<div class="small mb-2">' + crumbs + '</div>' +
          (rows ? '<ul class="list-unstyled mb-2" style="max-height:50vh;overflow:auto">' + rows + '</ul>' : '<div class="text-muted small mb-2">No sub-folders here' + ((r.items || []).length ? ' (' + r.items.length + (r.next ? '+' : '') + ' files directly in it)' : '') + '.</div>') +
          (r.next ? '<div class="azs-note mb-2">More than 500 entries here: open a folder to narrow down.</div>' : '') +
          (cur ? '<button type="button" class="btn btn-sm btn-outline-primary mb-2" id="bc-this">Tick this whole folder (' + esc(cur) + ')</button>' : '') +
          '<div class="azs-note">Ticked: ' + (chosen.length ? chosen.map(esc).join(', ') : 'none (the whole container is scanned)') + '</div>';
        d.body.querySelectorAll('[data-go]').forEach(function (a) { a.onclick = function (e) { e.preventDefault(); show(a.dataset.go); }; });
        d.body.querySelectorAll('[data-f]').forEach(function (c) { c.onchange = function () {
          var f = c.dataset.f; chosen = chosen.filter(function (x) { return x !== f && x.indexOf(f) !== 0; });
          if (c.checked) chosen.push(f); show(cur);
        }; });
        var me = document.getElementById('bc-this');
        if (me) me.onclick = function () { chosen = chosen.filter(function (x) { return x.indexOf(cur) !== 0; }); chosen.push(cur); show(cur); };
      }).catch(function (e) { d.body.innerHTML = '<div class="text-danger small">' + esc(e.message) + '</div>'; });
    }
    show('');
  }
  function count() {
    var n = selected().length, accs = {};
    selected().forEach(function (t) { accs[t.accountId] = 1; });
    document.getElementById('bc-count').innerHTML = n ? '<b>' + n + ' container(s)</b> selected in ' + Object.keys(accs).length + ' account(s)' + (n > MAX ? ' <span class="text-danger">: at most ' + MAX + ' in one bulk cleanup</span>' : '')
      : '<span class="text-muted">Nothing selected yet. Tick containers, a whole account, or Select all.</span>';
    var run = document.getElementById('bc-run');
    if (run) { run.disabled = !n || n > MAX; run.textContent = '🔍 Dry run for ' + n + ' container(s)'; }
    drawScope();
  }
  document.getElementById('bc-q').oninput = function () { S.q = this.value.trim(); drawContainers(); };
  document.getElementById('bc-all').onclick = function () { S.accounts.forEach(function (a) { visible(a).forEach(function (c) { S.sel[key(a.id, c)] = true; }); }); drawContainers(); };
  document.getElementById('bc-none').onclick = function () { S.sel = {}; drawContainers(); };

  // ---------------------------------------------------------------- step 2: the rules and the dry run
  document.getElementById('bc-crit').innerHTML = A.criteriaForm({ usePolicies: false, olderThanDays: 30, backupsOnly: true }, '') +
    '<p class="azs-note mt-2 mb-0">The same rules apply to every selected container. <b>Age only</b> works everywhere (the newest full backup of each database is still kept). ' +
    '<b>Retention policies</b> only delete in containers that have a policy (Backup center, step 1); others show 0. Leased, immutable and legal-hold files are never deleted. Untick "Backup files only" to include every kind of file.</p>' +
    '<p class="azs-note mt-1 mb-0"><b>Speed:</b> Azure can only narrow a listing by folder, not by age or name, so every file under the scanned folders is read once. Use <b>Choose folders…</b> (step 1) to scan only the folders that hold backups; the folder prefix below applies to containers without chosen folders.</p>';
  A.criteriaWire();
  // The age box starts at 30 for "Age only". Choosing the policies empties it, so an age limit is never added silently (with it, new files would all be kept).
  document.querySelectorAll('input[name=cr-mode]').forEach(function (r) { r.addEventListener('change', function () {
    var age = document.getElementById('cr-age'); if (!r.checked || !age) return;
    if (r.value === 'pol') { age.value = ''; age.placeholder = 'optional'; } else if (!age.value) age.value = '30';
  }); });
  document.getElementById('bc-go').innerHTML = CAN.preview ? '<button type="button" class="btn btn-primary" id="bc-run" disabled>🔍 Dry run</button><span class="azs-note">Nothing is deleted in this step.</span>'
    : '<div class="azs-note">You can look at bulk cleanups, but starting a dry run needs "Azure Storage: manage" or "delete backups and files".</div>';
  var runBtn = document.getElementById('bc-run');
  if (runBtn) runBtn.onclick = function () {
    var t = selected(); if (!t.length) return;
    runBtn.disabled = true;
    A.api('POST', '/preview/bulk', { targets: t, prefix: A.val('cr-prefix'), criteria: A.readCriteria() }).then(function (r) {
      A.msg('Dry run started for ' + t.length + ' container(s). Nothing is deleted yet.', 'success');
      open(r.batch); recent();
      document.getElementById('bc-h3').scrollIntoView({ behavior: 'smooth', block: 'start' });
    }).catch(A.fail).then(count);
  };

  // ---------------------------------------------------------------- step 3: results, one confirmation, progress
  function describe(c, prefix) {
    if (!c) return '';
    var p = [c.usePolicies ? 'retention policies decide' : 'older than ' + c.olderThanDays + ' days'];
    p.push(c.backupsOnly ? 'backup files only' : 'all kinds of files');
    if (c.extensions) p.push('extensions ' + c.extensions); if (c.namePattern) p.push('name ' + c.namePattern); if (c.pathPattern) p.push('path ' + c.pathPattern);
    if (prefix) p.push('folder ' + prefix);
    return p.join(' · ');
  }

  function open(batch) {
    if (S.batch !== batch) S.view.page = 0;
    S.batch = batch; clearTimeout(S.timer); var token = ++S.token;
    try { history.replaceState(null, '', '?batch=' + encodeURIComponent(batch)); } catch (e) { /* ignore */ }
    load(token);
  }

  function load(token) {
    A.api('GET', '/batches/' + encodeURIComponent(S.batch)).then(function (d) {
      if (token !== S.token) return;
      draw(d);
      if (d.totals.running || d.totals.deleting) S.timer = setTimeout(function () { load(token); }, 2000);
      else recent();
    }).catch(function (e) { if (token === S.token) document.getElementById('bc-res').innerHTML = '<div class="text-danger small">' + esc(e.message) + '</div>'; });
  }

  function draw(d) {
    var t = d.totals, el = document.getElementById('bc-res'), done = t.containers - t.running;
    var pct = Math.round(done / Math.max(1, t.containers) * 100);
    var head = '<div class="d-flex flex-wrap align-items-center gap-2 mb-2"><div class="me-auto small">Started ' + esc(A.ago(d.createdUtc)) + ' by ' + esc(d.createdBy || '–') + ' · ' + esc(describe(d.criteria, d.prefix)) + '</div>' +
      ((t.running || t.deleting) && CAN.preview ? '<button type="button" class="btn btn-sm btn-outline-danger" id="bc-stop">■ Stop</button>' : '') +
      '<button type="button" class="btn btn-sm btn-outline-secondary" id="bc-refresh" title="Refresh">⟳</button></div>';
    var prog = '<div class="small mb-1">Dry runs finished: <b>' + done + ' of ' + t.containers + '</b>' + (t.failed ? ' · <span class="text-danger">' + t.failed + ' failed</span>' : '') + '</div>' +
      '<div class="progress mb-3" role="progressbar" aria-label="Dry runs finished" aria-valuenow="' + pct + '" aria-valuemin="0" aria-valuemax="100" style="height:.5rem"><div class="progress-bar' + (t.running ? ' progress-bar-striped progress-bar-animated' : '') + '" style="width:' + pct + '%"></div></div>';
    var kpi = '<div class="bc-kpis mb-3">' +
      k('Scanned', A.num(t.scanned) + ' files', size(t.bytesScanned)) +
      k('Found to delete', A.num(t.eligible) + ' files', size(t.bytesEligible) + ' in ' + d.rows.filter(function (r) { return r.preview.eligible > 0; }).length + ' container(s)') +
      k('Protected', A.num(t['protected']) + ' files', 'leased, held or immutable: never deleted') +
      (t.deleted || t.deleting || t.deleteFailed ? k('Deleted', A.num(t.deleted) + ' files', size(t.reclaimed) + ' freed' + (t.deleteFailed ? ', ' + A.num(t.deleteFailed) + ' failed' : '')) : '') + '</div>';
    function k(l, v, s) { return '<div class="bc-kpi"><div class="text-muted small">' + esc(l) + '</div><div class="fw-semibold">' + esc(v) + '</div><div class="azs-note">' + esc(s) + '</div></div>'; }

    var act = '';
    var execs = d.rows.filter(function (r) { return r.exec; });
    if (t.running) act = '<div class="alert alert-info small py-2">The dry runs are still scanning. The delete button appears when every container is done.</div>';
    else if (t.deleting) act = '<div class="alert alert-warning small py-2">Deleting… ' + A.num(t.deleted) + ' file(s) deleted so far (' + size(t.reclaimed) + '). You can leave this page: it keeps going on the server.</div>';
    else if (t.ready && CAN.del) act = '<div class="bc-del alert alert-danger py-2"><div class="mb-2"><b>Delete ' + A.num(t.readyFiles) + ' file(s) (' + size(t.readyBytes) + ') from ' + t.ready + ' container(s)</b>, exactly the files listed below.' +
      ' A file that changed since the dry run, or became protected, is skipped. Whether Azure can recover them depends on each account\'s soft-delete setting (Storage accounts).</div>' +
      '<div class="d-flex flex-wrap align-items-end gap-2"><div><label class="form-label small mb-0" for="bc-confirm">Type <b>' + esc(d.confirm) + '</b> (the number of files) to confirm</label>' +
      '<input id="bc-confirm" class="form-control form-control-sm" inputmode="numeric" autocomplete="off" style="max-width:12rem"></div>' +
      '<button type="button" class="btn btn-danger" id="bc-del" disabled>🗑 Delete ' + A.num(t.readyFiles) + ' file(s)</button></div></div>';
    else if (t.ready) act = '<div class="alert alert-secondary small py-2">Deleting needs the permission "Azure Storage: delete backups and files". Ask an administrator, or share this page: <code>' + esc(location.pathname + '?batch=' + d.batch) + '</code></div>';
    else if (execs.length) act = '<div class="alert alert-success small py-2">Done: ' + A.num(t.deleted) + ' file(s) deleted, ' + size(t.reclaimed) + ' freed' + (t.skipped ? ', ' + A.num(t.skipped) + ' skipped (changed or protected)' : '') + (t.deleteFailed ? ', ' + A.num(t.deleteFailed) + ' failed' : '') + '.</div>';
    else act = '<div class="alert alert-secondary small py-2">Nothing to delete with these rules.' + (d.criteria && d.criteria.usePolicies ? ' With "Retention policies", only containers that have a policy can delete anything: try "Age only".' : '') + '</div>';

    S.last = d;
    var tbl = '<div id="bc-table">' + table(d) + '</div>';
    var focused = document.activeElement && document.activeElement.id === 'bc-confirm', typed = focused ? document.activeElement.value : (document.getElementById('bc-confirm') || {}).value;
    var filterFocused = document.activeElement && document.activeElement.id === 'bc-filter';
    var prot = t['protected'] && !t.running ? '<details class="azs-card mb-3" id="bc-prot"' + (S.protOpen ? ' open' : '') + '><summary><b>🔒 ' + A.num(t['protected']) + ' protected file(s)</b>: leased, under legal hold or immutable. The app never deletes or releases them; here is why each one is protected and how an Azure administrator can release it.</summary><div id="bc-prot-body" class="mt-2 small text-muted">Loading…</div></details>' : '';
    el.innerHTML = head + prog + kpi + act + prot + tbl;
    var pd = document.getElementById('bc-prot');
    if (pd) {
      pd.addEventListener('toggle', function () { S.protOpen = pd.open; if (pd.open && !pd.dataset.loaded) { pd.dataset.loaded = '1'; protectedList(d.batch); } });
      if (pd.open) { pd.dataset.loaded = '1'; protectedList(d.batch); }   // stays open across the live refresh
    }
    wireTable();
    if (filterFocused) { var fl = document.getElementById('bc-filter'); fl.focus(); fl.setSelectionRange(fl.value.length, fl.value.length); }
    var c = document.getElementById('bc-confirm'), del = document.getElementById('bc-del');
    if (c) {
      c.value = typed || '';
      c.oninput = function () { del.disabled = c.value.trim() !== d.confirm; };
      c.oninput();
      if (focused) c.focus();
      del.onclick = function () {
        del.disabled = true;
        A.api('POST', '/batches/' + encodeURIComponent(d.batch) + '/execute', { confirm: c.value.trim() }).then(function (r) {
          A.msg('Deleting in ' + r.started + ' container(s).' + (r.refused.length ? ' Not started: ' + r.refused.map(function (x) { return x.accountName + '/' + x.container + ' (' + x.why + ')'; }).join('; ') : ''), r.refused.length ? 'warning' : 'success');
          open(d.batch);
        }).catch(function (e) { A.fail(e); del.disabled = false; });
      };
    }
    var stop = document.getElementById('bc-stop');
    if (stop) stop.onclick = function () { stop.disabled = true; A.api('POST', '/batches/' + encodeURIComponent(d.batch) + '/stop').then(function (r) { A.msg(r.stopped + ' run(s) stopped.', 'info'); open(d.batch); }).catch(A.fail); };
    document.getElementById('bc-refresh').onclick = function () { open(d.batch); };
  }

  // ---------------------------------------------------------------- results table: own order and pages (kept across the live refresh)
  // activity: deleting now, then dry runs still scanning, then ready to delete (most files first), then deleted, then failed, then nothing to do
  function rank(r) {
    var p = r.preview, x = r.exec;
    if (x && x.active) return 0;
    if (p.active) return 1;
    if (r.ready) return 2;
    if (x && x.status === 'Succeeded') return 3;
    if (x || (!p.active && p.status !== 'Succeeded')) return 4;
    return 5;
  }
  var ORDERS = {
    activity: function (a, b) { return rank(a) - rank(b) || b.preview.eligible - a.preview.eligible || a.preview.container.localeCompare(b.preview.container); },
    eligible: function (a, b) { return b.preview.eligible - a.preview.eligible; },
    size: function (a, b) { return b.preview.bytesEligible - a.preview.bytesEligible; },
    container: function (a, b) { return (a.preview.accountName + a.preview.container).localeCompare(b.preview.accountName + b.preview.container); },
    status: function (a, b) { return String(a.exec ? a.exec.status : a.preview.status).localeCompare(String(b.exec ? b.exec.status : b.preview.status)); }
  };
  function row(r) {
    var p = r.preview, x = r.exec;
    var why = !p.active && r.why && p.eligible > 0 && !x ? '<div class="azs-note text-danger">' + esc(r.why) + '</div>' : (p.error ? '<div class="azs-note text-danger">' + esc(p.error) + '</div>' : '');
    var live = x && x.active && x.eligible ? ' <span class="small">(' + Math.floor(x.deleted / Math.max(1, x.eligible) * 100) + '%)</span>' : '';
    var res = x ? A.status(x.status) + live + ' <span class="small">' + A.num(x.deleted) + ' deleted' + (x.failed ? ', ' + A.num(x.failed) + ' failed' : '') + (x.skipped ? ', ' + A.num(x.skipped) + ' skipped' : '') + '</span>'
      : r.ready ? '<span class="badge text-bg-warning">ready</span>' : '<span class="text-muted">–</span>';
    var folders = (p.prefix || '').split('\n').filter(Boolean);
    return '<tr' + (x && x.active ? ' class="table-warning"' : p.active ? ' class="table-info"' : '') + '><td>' + esc(p.accountName) + '</td><td class="text-break">' + esc(p.container) +
      (folders.length ? '<div class="azs-note">📁 ' + folders.map(esc).join(', ') + '</div>' : '<div class="azs-note">whole container</div>') + '</td><td>' + A.status(p.status) + why +
      (p['protected'] ? '<div class="azs-note">🔒 ' + A.num(p['protected']) + ' protected</div>' : '') + '</td>' +
      '<td class="text-end">' + A.num(p.scanned) + '</td><td class="text-end">' + (p.eligible ? '<b>' + A.num(p.eligible) + '</b>' : '0') + '</td>' +
      '<td class="text-end text-nowrap">' + size(p.bytesEligible) + '</td><td>' + res + '</td>' +
      '<td class="text-nowrap small"><a href="/Storage/Jobs?run=' + p.id + '" title="Every file and its decision">list</a> · <a href="' + A.API + '/runs/' + p.id + '/report.csv">CSV</a>' + (x ? ' · <a href="/Storage/Jobs?run=' + x.id + '">delete run</a>' : '') + '</td></tr>';
  }
  function table(d) {
    var v = S.view, f = v.filter.toLowerCase();
    var list = d.rows.filter(function (r) { return !f || (r.preview.accountName + ' ' + r.preview.container).toLowerCase().indexOf(f) >= 0; }).slice().sort(ORDERS[v.order] || ORDERS.activity);
    var pages = Math.max(1, Math.ceil(list.length / v.size));
    if (v.page > pages - 1) v.page = pages - 1;
    var from = v.page * v.size, shown = list.slice(from, from + v.size);
    var opt = function (val, label) { return '<option value="' + val + '"' + (v.order === val ? ' selected' : '') + '>' + label + '</option>'; };
    var bar = '<div class="d-flex flex-wrap align-items-center gap-2 mb-2">' +
      '<label class="small" for="bc-order">Order</label><select id="bc-order" class="form-select form-select-sm w-auto">' + opt('activity', 'Activity (deleting first)') + opt('eligible', 'Will delete (most first)') + opt('size', 'Size (largest first)') + opt('container', 'Account / container') + opt('status', 'Status') + '</select>' +
      '<input id="bc-filter" class="form-control form-control-sm" style="max-width:14rem" placeholder="Filter containers…" aria-label="Filter the results" value="' + esc(v.filter) + '">' +
      '<select id="bc-size" class="form-select form-select-sm w-auto" aria-label="Rows per page">' + [25, 50, 100, 200].map(function (n) { return '<option' + (v.size === n ? ' selected' : '') + '>' + n + '</option>'; }).join('') + '</select>' +
      '<span class="small text-muted ms-auto">' + (list.length ? 'Rows ' + (from + 1) + '–' + (from + shown.length) + ' of ' + list.length : 'No container matches') + '</span>' +
      '<div class="btn-group btn-group-sm" role="group" aria-label="Pages"><button type="button" class="btn btn-outline-secondary" data-pg="first"' + (v.page ? '' : ' disabled') + ' aria-label="First page">«</button>' +
      '<button type="button" class="btn btn-outline-secondary" data-pg="prev"' + (v.page ? '' : ' disabled') + ' aria-label="Previous page">‹</button>' +
      '<span class="btn btn-outline-secondary disabled">page ' + (v.page + 1) + ' of ' + pages + '</span>' +
      '<button type="button" class="btn btn-outline-secondary" data-pg="next"' + (v.page < pages - 1 ? '' : ' disabled') + ' aria-label="Next page">›</button>' +
      '<button type="button" class="btn btn-outline-secondary" data-pg="last"' + (v.page < pages - 1 ? '' : ' disabled') + ' aria-label="Last page">»</button></div></div>';
    return bar + '<div class="table-responsive"><table class="table table-sm table-hover align-middle" data-no-sort><thead><tr><th>Account</th><th>Container</th><th>Dry run</th><th class="text-end">Scanned</th><th class="text-end">Will delete</th><th class="text-end">Size</th><th>Delete</th><th>Details</th></tr></thead><tbody>' +
      shown.map(row).join('') + '</tbody></table></div>';
  }
  function redrawTable() {
    var el = document.getElementById('bc-table'); if (!el || !S.last) return;
    el.innerHTML = table(S.last); wireTable();
  }
  function wireTable() {
    var v = S.view, o = document.getElementById('bc-order'), f = document.getElementById('bc-filter'), z = document.getElementById('bc-size');
    if (!o) return;
    o.onchange = function () { v.order = o.value; v.page = 0; redrawTable(); };
    z.onchange = function () { v.size = Number(z.value); v.page = 0; redrawTable(); };
    f.oninput = function () { v.filter = f.value; v.page = 0; redrawTable(); var nf = document.getElementById('bc-filter'); nf.focus(); nf.setSelectionRange(nf.value.length, nf.value.length); };
    document.querySelectorAll('#bc-table [data-pg]').forEach(function (b) { b.onclick = function () {
      var pages = Math.max(1, Math.ceil(S.last.rows.length / v.size));
      v.page = b.dataset.pg === 'first' ? 0 : b.dataset.pg === 'last' ? pages - 1 : b.dataset.pg === 'next' ? v.page + 1 : Math.max(0, v.page - 1);
      redrawTable();
    }; });
  }

  function protectedList(batch) {
    var body = document.getElementById('bc-prot-body');
    A.api('GET', '/batches/' + encodeURIComponent(batch) + '/protected?take=300').then(function (l) {
      var kinds = {}; l.forEach(function (x) { kinds[x.kind] = (kinds[x.kind] || 0) + 1; });
      var portals = {}; l.forEach(function (x) { if (x.portalUrl) portals[x.storageAccount] = x.portalUrl; });
      body.classList.remove('text-muted');
      body.innerHTML = '<div class="mb-2">' + Object.keys(kinds).map(function (k) { return '<span class="badge text-bg-light border me-1">' + esc(k) + ': ' + A.num(kinds[k]) + '</span>'; }).join('') +
        ' <a class="ms-2" href="' + A.API + '/batches/' + encodeURIComponent(batch) + '/protected.csv">⬇ CSV of every protected file (with the portal steps and Azure CLI commands)</a>' +
        Object.keys(portals).map(function (n) { return ' · <a href="' + esc(portals[n]) + '" target="_blank" rel="noopener">Open ' + esc(n) + ' in the Azure portal ↗</a>'; }).join('') + '</div>' +
        '<div class="azs-note mb-2">Release only what you own: a lease is usually held by a running backup, a VM disk or another tool, and a legal hold or retention policy is often a compliance requirement. A locked time-based policy cannot be shortened by anyone; those files become deletable when it expires.</div>' +
        '<div class="table-responsive"><table class="table table-sm align-middle" data-no-sort><thead><tr><th>Container / file</th><th>Protection</th><th>How to release it</th></tr></thead><tbody>' +
        l.map(function (x) {
          return '<tr><td class="text-break"><b>' + esc(x.container) + '</b><div>' + esc(x.blob) + '</div><div class="azs-note">' + esc(x.account || '') + ' · ' + size(x.size) + '</div></td><td><span class="badge text-bg-warning">' + esc(x.kind) + '</span><div class="azs-note">' + esc(x.reason || '') + '</div></td>' +
            '<td><div>' + esc(x.portal) + '</div>' + (x.cli ? '<div class="d-flex gap-1 align-items-start mt-1"><code class="text-break flex-grow-1">' + esc(x.cli) + '</code><button type="button" class="btn btn-sm btn-outline-secondary py-0" data-copy="' + esc(x.cli) + '">Copy</button></div>' : '') + '</td></tr>';
        }).join('') + '</tbody></table></div>' + (l.length >= 300 ? '<div class="azs-note">The first 300 are shown; the CSV has all of them.</div>' : '');
      body.querySelectorAll('[data-copy]').forEach(function (b) { b.onclick = function () { try { navigator.clipboard.writeText(b.dataset.copy); b.textContent = 'Copied'; } catch (e) { /* no clipboard: the command is on screen */ } }; });
    }).catch(function (e) { body.innerHTML = '<div class="text-danger">' + esc(e.message) + '</div>'; });
  }

  function recent() {
    A.api('GET', '/batches?take=10').then(function (l) {
      var el = document.getElementById('bc-recent');
      if (!l.length) { el.innerHTML = 'None yet.'; return; }
      el.classList.remove('text-muted');
      el.innerHTML = '<ul class="list-unstyled mb-0">' + l.map(function (b) {
        return '<li class="mb-1"><a href="?batch=' + encodeURIComponent(b.batch) + '" data-batch="' + esc(b.batch) + '">' + esc(A.when(b.createdUtc)) + '</a> · ' + esc(b.createdBy || '–') + ' · ' + b.containers + ' container(s) · ' +
          (b.running ? '<span class="badge text-bg-primary">running</span>' : A.num(b.eligible) + ' file(s) found (' + size(b.bytesEligible) + ')') + (b.batch === S.batch ? ' <span class="badge text-bg-light border">shown above</span>' : '') + '</li>';
      }).join('') + '</ul>';
      el.querySelectorAll('[data-batch]').forEach(function (a) { a.onclick = function (e) { e.preventDefault(); open(a.dataset.batch); document.getElementById('bc-h3').scrollIntoView({ behavior: 'smooth', block: 'start' }); }; });
    }).catch(function (e) { document.getElementById('bc-recent').textContent = e.message; });
  }

  loadContainers();
  if (S.batch) open(S.batch);
  recent();
})();
