/* Containers & files: account › container › folder (prefix) › file. Paged listing (continuation tokens), search, upload with progress,
   download / zip, preview, copy, move/rename, delete (ETag-checked), tier, metadata, tags, temporary links, containers. */
(function () {
  var A = window.AZS; if (!A || A.root.dataset.mode !== 'explorer') return;
  var esc = A.esc, size = A.size, root = A.root, CAN = A.CAN;
  var params = new URLSearchParams(location.search);
  var S = { accounts: [], account: params.get('account') || A.remember('ex-account') || '', container: params.get('container') || '', prefix: params.get('prefix') || '', containers: [], cNext: null,
    folders: [], items: [], next: null, sel: {}, filter: '' };

  function acct() { return S.accounts.filter(function (a) { return String(a.id) === String(S.account); })[0]; }
  function url() {
    var q = A.qs({ account: S.account, container: S.container, prefix: S.prefix });
    history.replaceState(null, '', location.pathname + q);
    if (S.account) A.remember('ex-account', S.account);
  }

  function shell() {
    root.innerHTML = '<div class="d-flex flex-wrap gap-2 align-items-center mb-2"><label class="small" for="ex-acc">Account</label><select id="ex-acc" class="form-select form-select-sm w-auto"></select>' +
      '<form id="ex-search" class="d-flex gap-1 ms-auto" role="search"><input id="ex-q" class="form-control form-control-sm" placeholder="Search files (name, or *.bak)" aria-label="Search files"><button class="btn btn-sm btn-outline-secondary">🔎</button></form></div>' +
      '<div class="azs-explorer"><aside class="azs-card"><div class="d-flex align-items-center mb-1"><h6 class="mb-0 me-auto">Containers</h6>' + (CAN.manage ? '<button type="button" class="btn btn-sm btn-outline-secondary" id="ex-newc" title="New container">＋</button>' : '') + '</div>' +
      '<input id="ex-cf" class="form-control form-control-sm mb-1" placeholder="Filter" aria-label="Filter containers"><div id="ex-conts" class="azs-containers"></div></aside>' +
      '<section class="azs-card" id="ex-main"><div class="text-muted small">Choose a container.</div></section></div>';
    document.getElementById('ex-acc').onchange = function (e) { S.account = e.target.value; S.container = ''; S.prefix = ''; url(); containers(); };
    document.getElementById('ex-cf').oninput = function (e) { S.filter = e.target.value.toLowerCase(); drawContainers(); };
    document.getElementById('ex-search').onsubmit = function (e) { e.preventDefault(); search(); };
    var nc = document.getElementById('ex-newc'); if (nc) nc.onclick = newContainer;
  }

  function start() {
    shell();
    A.api('GET', '/accounts').then(function (l) {
      S.accounts = l.filter(function (a) { return a.enabled; });
      if (!S.accounts.length) { root.innerHTML = '<div class="azs-card text-muted">No storage account is available. ' + (CAN.admin ? '<a href="/Storage/Accounts?new=1">Connect one</a>.' : '') + '</div>'; return; }
      if (!acct()) S.account = String(S.accounts[0].id);
      document.getElementById('ex-acc').innerHTML = A.accountOptions(S.accounts, S.account);
      containers();
    }).catch(A.fail);
  }

  function containers(more) {
    if (!more) { S.containers = []; S.cNext = null; }
    document.getElementById('ex-conts').innerHTML = more ? document.getElementById('ex-conts').innerHTML : '<div class="text-muted small">Loading…</div>';
    return A.api('GET', '/containers' + A.qs({ account: S.account, next: more ? S.cNext : null })).then(function (r) {
      S.containers = S.containers.concat(r.items); S.cNext = r.next; drawContainers();
      if (S.container) list(); else document.getElementById('ex-main').innerHTML = '<div class="text-muted small">Choose a container on the left.</div>';
    }).catch(function (e) { document.getElementById('ex-conts').innerHTML = '<div class="text-danger small">' + esc(e.message) + '</div>'; });
  }
  function drawContainers() {
    var el = document.getElementById('ex-conts');
    var c = S.containers.filter(function (x) { return !S.filter || x.name.indexOf(S.filter) >= 0; });
    el.innerHTML = (c.length ? c.map(function (x) {
      return '<button type="button" data-c="' + esc(x.name) + '" class="' + (x.name === S.container ? 'active' : '') + '" title="' + esc(x.name + (x.publicAccess && x.publicAccess !== 'None' ? ' · public access: ' + x.publicAccess : '') + (x.hasImmutability ? ' · immutability policy' : '') + (x.hasLegalHold ? ' · legal hold' : '')) + '">📦 ' + esc(x.name) +
        (x.publicAccess && x.publicAccess !== 'None' ? ' <span title="anonymous read access">🌐</span>' : '') + (x.hasImmutability || x.hasLegalHold ? ' 🔒' : '') + '</button>';
    }).join('') : '<div class="text-muted small">No containers.</div>') + (S.cNext ? '<button type="button" id="ex-cmore" class="text-primary">Load more…</button>' : '');
    el.querySelectorAll('[data-c]').forEach(function (b) { b.onclick = function () { S.container = b.dataset.c; S.prefix = ''; url(); drawContainers(); list(); }; });
    var m = document.getElementById('ex-cmore'); if (m) m.onclick = function () { containers(true); };
  }

  function list(more) {
    var main = document.getElementById('ex-main');
    if (!more) { S.folders = []; S.items = []; S.next = null; S.sel = {}; main.innerHTML = '<div class="text-muted small">Loading…</div>'; }
    return A.api('GET', '/list' + A.qs({ account: S.account, container: S.container, prefix: S.prefix, next: more ? S.next : null, size: 200 })).then(function (r) {
      S.folders = S.folders.concat(r.folders); S.items = S.items.concat(r.items); S.next = r.next; draw();
    }).catch(function (e) { main.innerHTML = '<div class="text-danger small">' + esc(e.message) + '</div>'; });
  }

  function crumbs() {
    var parts = S.prefix.split('/').filter(Boolean), acc = '';
    return '<nav class="azs-crumbs mb-2" aria-label="Folder"><a href="#" data-p="">📦 ' + esc(S.container) + '</a>' + parts.map(function (p) { acc += p + '/'; return ' / <a href="#" data-p="' + esc(acc) + '">' + esc(p) + '</a>'; }).join('') + '</nav>';
  }

  // Azure lists names in order only, so the order is applied here to the files already loaded (folders stay on top, by name).
  (function () { var r = (A.remember('ex-sort') || '').split(':'); if (r[0]) S.sort = { col: r[0], dir: r[1] === 'desc' ? 'desc' : 'asc' }; })();
  function sorted() {
    var sd = S.sort || { col: 'name', dir: 'asc' }, k = sd.dir === 'desc' ? -1 : 1;
    var key = { name: function (i) { return i.file || i.name; }, size: function (i) { return Number(i.size || 0); }, modified: function (i) { var d = A.utc(i.lastModifiedUtc); return d ? d.getTime() : 0; },
      tier: function (i) { return i.tier || ''; }, type: function (i) { return i.contentType || ''; } }[sd.col] || function (i) { return i.name; };
    return S.items.map(function (i, n) { return { i: i, v: key(i), n: n }; }).sort(function (a, b) {
      var c = typeof a.v === 'number' ? a.v - b.v : String(a.v).localeCompare(String(b.v), undefined, { numeric: true, sensitivity: 'base' });
      return (c || a.n - b.n) * k;
    }).map(function (x) { return x.i; });
  }

  function selected() { return S.items.filter(function (i) { return S.sel[i.name]; }); }
  var CAN_DEL = CAN.manage || CAN.del;

  // The bar above the list: how many files are ticked, their size, and the actions for them (Delete is the obvious one).
  function selbar() {
    var bar = document.getElementById('ex-selbar'); if (!bar) return;
    var sel = selected(), total = sel.reduce(function (t, i) { return t + i.size; }, 0);
    if (!sel.length) { bar.className = 'azs-selbar small text-muted mb-2'; bar.innerHTML = CAN_DEL ? 'Tick files (or use 🗑 on a row) to delete, download or copy them.' : 'Tick files to download or copy them.'; return; }
    bar.className = 'azs-selbar on small mb-2';
    bar.innerHTML = '<b>' + sel.length + ' selected</b> <span class="text-muted">(' + size(total) + ')</span>' +
      (CAN.files ? ' <button type="button" class="btn btn-sm btn-outline-secondary" data-bar="download">⬇ Download</button>' : '') +
      (CAN_DEL ? ' <button type="button" class="btn btn-sm btn-danger" data-bar="delete" id="ex-del-sel">🗑 Delete selected</button>' : '') +
      ' <button type="button" class="btn btn-sm btn-link" data-bar="clear">Clear selection</button>';
    bar.querySelectorAll('[data-bar]').forEach(function (b) { b.onclick = function () {
      if (b.dataset.bar === 'clear') { S.sel = {}; draw(); return; }
      action(b.dataset.bar);
    }; });
  }

  function draw() {
    var main = document.getElementById('ex-main');
    var tb = '<div class="azs-toolbar mb-2">' +
      (CAN.files ? '<button type="button" class="btn btn-sm btn-primary" id="ex-up">⬆ Upload</button>' : '') +
      '<button type="button" class="btn btn-sm btn-outline-secondary" id="ex-folder" title="Folders are name prefixes: a folder exists once a file is uploaded into it">📁 New folder</button>' +
      (CAN.files ? '<button type="button" class="btn btn-sm btn-outline-secondary" data-act="download">⬇ Download</button><button type="button" class="btn btn-sm btn-outline-secondary" data-act="zip">🗜 Zip</button><button type="button" class="btn btn-sm btn-outline-secondary" data-act="copy">⧉ Copy</button>' : '') +
      (CAN.manage ? '<button type="button" class="btn btn-sm btn-outline-secondary" data-act="move">✎ Rename / move</button><button type="button" class="btn btn-sm btn-outline-secondary azs-adv" data-act="tier">🌡 Tier</button>' +
        '<button type="button" class="btn btn-sm btn-outline-secondary" data-act="link">🔗 Link</button>' : '') +
      (CAN_DEL ? '<button type="button" class="btn btn-sm btn-outline-danger" data-act="delete" id="ex-del">🗑 Delete</button>' : '') +
      '<button type="button" class="btn btn-sm btn-outline-secondary ms-auto" id="ex-refresh" title="Refresh">⟳</button>' +
      (CAN.admin ? '<button type="button" class="btn btn-sm btn-outline-danger azs-adv" id="ex-delc">Delete container</button>' : '') + '</div>';
    var items = sorted(), sd = S.sort || { col: 'name', dir: 'asc' };
    function th(col, label, cls) {
      var on = sd.col === col, aria = on ? (sd.dir === 'asc' ? 'ascending' : 'descending') : 'none';
      return '<th class="azs-sort ' + (cls || '') + '" aria-sort="' + aria + '"><button type="button" class="azs-sort-btn" data-sort-col="' + col + '" title="Sort by ' + label.toLowerCase() + '">' + label + '<span aria-hidden="true">' + (on ? (sd.dir === 'asc' ? ' ▲' : ' ▼') : ' ↕') + '</span></button></th>';
    }
    var rows = S.folders.map(function (f) {
      return '<tr><td></td><td class="name"><a href="#" data-p="' + esc(f) + '">📁 ' + esc(f.slice(S.prefix.length).replace(/\/$/, '')) + '</a></td><td class="text-muted small" colspan="4">folder (prefix)</td>' + (CAN_DEL ? '<td></td>' : '') + '</tr>';
    }).concat(items.map(function (i) {
      return '<tr><td><input type="checkbox" class="form-check-input" data-sel="' + esc(i.name) + '"' + (S.sel[i.name] ? ' checked' : '') + ' aria-label="Select ' + esc(i.file) + '"></td>' +
        '<td class="name"><a href="#" data-f="' + esc(i.name) + '">' + esc(i.file) + '</a>' + (i.protection ? ' <span title="' + esc(i.protection) + '">🔒</span>' : '') + (i.backup ? ' <span class="badge text-bg-light border" title="Recognised as a backup">' + A.cat(i.backup) + '</span>' : '') + '</td>' +
        '<td class="text-end text-nowrap" data-sort="' + i.size + '">' + size(i.size) + '</td><td class="text-nowrap small">' + esc(A.when(i.lastModifiedUtc)) + '</td><td class="small azs-adv">' + esc(i.tier || '') + '</td><td class="small azs-adv">' + esc(i.contentType || '') + '</td>' +
        (CAN_DEL ? '<td class="text-end"><button type="button" class="btn btn-sm btn-link text-danger p-0 azs-row-del" data-del="' + esc(i.name) + '" title="Delete ' + esc(i.file) + '" aria-label="Delete ' + esc(i.file) + '">🗑</button></td>' : '') + '</tr>';
    }));
    main.innerHTML = tb + crumbs() + '<div id="ex-drop" class="azs-drop small text-muted mb-2' + (CAN.files ? '' : ' d-none') + '">Drop files here to upload them into <b>' + esc(S.container + '/' + S.prefix) + '</b></div><div id="ex-upl"></div><div id="ex-selbar" role="status" aria-live="polite"></div>' +
      (rows.length ? '<div class="table-responsive"><table class="table table-sm table-hover azs-table" data-no-sort><thead><tr><th><input type="checkbox" class="form-check-input" id="ex-all" aria-label="Select all"></th>' + th('name', 'Name') + th('size', 'Size', 'text-end') + th('modified', 'Modified') + th('tier', 'Tier', 'azs-adv') + th('type', 'Type', 'azs-adv') + (CAN_DEL ? '<th class="text-end" aria-label="Delete"></th>' : '') + '</tr></thead><tbody>' + rows.join('') + '</tbody></table></div>'
        : '<div class="text-muted small py-3">This folder is empty.</div>') +
      (S.next ? '<button type="button" class="btn btn-sm btn-outline-secondary" id="ex-more">Load more…</button> ' : '') + '<span class="azs-note">' + S.items.length + ' file(s)' + (S.next ? ' loaded so far: sorting applies to these; Load more (or Load all) for the rest' : '') + '</span>' +
      (S.next ? ' <button type="button" class="btn btn-sm btn-link" id="ex-all-pages">Load all</button>' : '');
    main.querySelectorAll('[data-p]').forEach(function (a) { a.onclick = function (e) { e.preventDefault(); S.prefix = a.dataset.p; url(); list(); }; });
    main.querySelectorAll('[data-f]').forEach(function (a) { a.onclick = function (e) { e.preventDefault(); details(a.dataset.f); }; });
    main.querySelectorAll('[data-sel]').forEach(function (c) { c.onchange = function () { S.sel[c.dataset.sel] = c.checked; selbar(); }; });
    main.querySelectorAll('[data-del]').forEach(function (b) { b.onclick = function () {
      var f = S.items.filter(function (i) { return i.name === b.dataset.del; });
      if (f.length) action('delete', f);
    }; });
    var all = document.getElementById('ex-all'); if (all) all.onchange = function () { S.items.forEach(function (i) { S.sel[i.name] = all.checked; }); main.querySelectorAll('[data-sel]').forEach(function (c) { c.checked = all.checked; }); selbar(); };
    var more = document.getElementById('ex-more'); if (more) more.onclick = function () { list(true); };
    main.querySelectorAll('[data-sort-col]').forEach(function (b) { b.onclick = function () {
      var c = b.dataset.sortCol, cur = S.sort || { col: 'name', dir: 'asc' };
      S.sort = { col: c, dir: cur.col === c && cur.dir === 'asc' ? 'desc' : (cur.col === c ? 'asc' : (c === 'size' || c === 'modified' ? 'desc' : 'asc')) };
      A.remember('ex-sort', S.sort.col + ':' + S.sort.dir); draw();
      var again = document.querySelector('[data-sort-col="' + c + '"]'); if (again) again.focus();
    }; });
    var allp = document.getElementById('ex-all-pages'); if (allp) allp.onclick = function () {
      allp.disabled = true;
      (function next(n) { if (!S.next || n > 50) return; list(true).then(function () { next(n + 1); }); })(0);   // at most 50 pages of 200 = 10,000 files
    };
    document.getElementById('ex-refresh').onclick = function () { list(); };
    document.getElementById('ex-folder').onclick = newFolder;
    var up = document.getElementById('ex-up'); if (up) up.onclick = pickUpload;
    var dc = document.getElementById('ex-delc'); if (dc) dc.onclick = deleteContainer;
    main.querySelectorAll('[data-act]').forEach(function (b) { b.onclick = function () { action(b.dataset.act); }; });
    selbar();
    var drop = document.getElementById('ex-drop');
    if (drop && CAN.files) {
      ['dragenter', 'dragover'].forEach(function (t) { main.addEventListener(t, function (e) { e.preventDefault(); drop.classList.add('over'); }); });
      main.addEventListener('dragleave', function (e) { if (e.target === drop) drop.classList.remove('over'); });
      main.addEventListener('drop', function (e) { e.preventDefault(); drop.classList.remove('over'); if (e.dataTransfer.files.length) upload(Array.prototype.slice.call(e.dataTransfer.files), false); });
    }
  }

  function dl(i, inline) { return A.API + '/files/download' + A.qs({ account: S.account, container: S.container, name: i, inline: inline ? 'true' : null }); }

  // ---------------------------------------------------------------- actions on the selection
  function action(act, only) {
    var sel = only || selected();
    if (act === 'zip') {
      if (!sel.length) { if (!S.prefix) { A.msg('Choose files, or open a folder to zip the whole folder.', 'warning'); return; } location.href = A.API + '/files/zip' + A.qs({ account: S.account, container: S.container, prefix: S.prefix }); return; }
      location.href = A.API + '/files/zip' + A.qs({ account: S.account, container: S.container, name: sel.map(function (i) { return i.name; }) }); return;
    }
    if (!sel.length) { A.msg('Tick one or more files first.', 'warning'); return; }
    var one = sel[0];
    if (act === 'download') { sel.slice(0, 10).forEach(function (i, n) { setTimeout(function () { location.href = dl(i.name); }, n * 700); }); if (sel.length > 10) A.msg('Downloading the first 10; use Zip for more.', 'info'); return; }
    if (act === 'copy' || act === 'move') {
      if (sel.length > 1) { A.msg('Copy and move work on one file at a time.', 'warning'); return; }
      var others = S.accounts.map(function (a) { return '<option value="' + a.id + '"' + (String(a.id) === String(S.account) ? ' selected' : '') + '>' + esc(a.name) + '</option>'; }).join('');
      A.dialog(act === 'copy' ? 'Copy "' + one.file + '"' : 'Rename or move "' + one.file + '"',
        '<div class="row g-2"><div class="col-sm-6"><label class="form-label small" for="cp-acc">To account</label><select id="cp-acc" class="form-select form-select-sm">' + others + '</select></div>' +
        '<div class="col-sm-6"><label class="form-label small" for="cp-c">To container</label><input id="cp-c" class="form-control form-control-sm" value="' + esc(S.container) + '"></div>' +
        '<div class="col-12"><label class="form-label small" for="cp-n">New full name (folders separated by /)</label><input id="cp-n" class="form-control form-control-sm font-monospace" value="' + esc(act === 'copy' ? one.name.replace(/(\.[^./]+)?$/, ' - copy$1') : one.name) + '"></div>' +
        (CAN.manage ? '<div class="col-12"><label class="form-check small"><input type="checkbox" class="form-check-input" id="cp-ow"> Replace a file that already has that name</label></div>' : '') + '</div>' +
        (act === 'move' ? '<p class="azs-note mt-2">Azure has no rename: VishAi copies the file, then deletes the original only if it has not changed since (ETag check).</p>' : ''),
        [{ label: 'Cancel' }, { label: act === 'copy' ? 'Copy' : 'Rename / move', cls: 'btn-primary', onClick: function (close) {
          return A.api('POST', '/files/' + act, { accountId: Number(S.account), container: S.container, name: one.name, toAccountId: Number(A.val('cp-acc')), toContainer: A.val('cp-c'), toName: A.val('cp-n'), overwrite: !!A.val('cp-ow'), eTag: one.eTag })
            .then(function (r) { close(); A.msg(r.warning || (act === 'copy' ? 'Copied.' : 'Done.'), r.warning ? 'warning' : 'success'); list(); });
        } }]);
      return;
    }
    if (act === 'delete') {
      var total = sel.reduce(function (t, i) { return t + i.size; }, 0), a = acct(), backups = sel.filter(function (i) { return i.backup; }).length;
      A.dialog('Delete ' + sel.length + ' file(s)?', '<dl class="azs-kv mb-2"><dt>Account</dt><dd>' + esc(a.name) + '</dd><dt>Container</dt><dd>' + esc(S.container) + '</dd><dt>Files</dt><dd>' + sel.length + ' (' + size(total) + ')</dd>' +
        (backups ? '<dt>Backups</dt><dd class="text-danger">' + backups + ' of them are backup files. For backups, prefer a retention preview in the Backup center.</dd>' : '') +
        '<dt>Recovery</dt><dd>' + (a.softDeleteEnabled ? 'Soft delete is on: recoverable in Azure for ' + esc(a.softDeleteDays) + ' days.' : a.softDeleteEnabled === false ? '<b class="text-danger">Soft delete is off: this is permanent.</b>' : 'Unknown (test the account to read the soft-delete setting).') + '</dd>' +
        '</dl>' +
        '<ul class="small mt-2 mb-2" style="max-height:20vh;overflow:auto">' + sel.slice(0, 50).map(function (i) { return '<li>' + esc(i.name) + ' <span class="text-muted">' + size(i.size) + '</span></li>'; }).join('') + (sel.length > 50 ? '<li>… and ' + (sel.length - 50) + ' more</li>' : '') + '</ul>' +
        '<p class="azs-note">Each file is deleted only if it has not changed since this list was loaded. Leased, immutable and legal-hold files are skipped.</p>' +
        (sel.length > 1 ? '<label class="form-label small" for="del-c">Type the container name <b>' + esc(S.container) + '</b> to confirm</label><input id="del-c" class="form-control form-control-sm" autocomplete="off">' : ''),
        [{ label: 'Cancel' }, { label: 'Delete', cls: 'btn-danger', onClick: function (close) {
          return A.api('POST', '/files/delete', { accountId: Number(S.account), container: S.container, files: sel.map(function (i) { return { name: i.name, eTag: i.eTag }; }), confirm: A.val('del-c') }).then(function (r) {
            close(); sel.forEach(function (i) { delete S.sel[i.name]; }); var ok = r.results.filter(function (x) { return x.result === 'Deleted'; }).length, bad = r.results.filter(function (x) { return x.result !== 'Deleted' && x.result !== 'Gone'; });
            A.msg(ok + ' deleted.' + (bad.length ? ' Not deleted: ' + bad.map(function (x) { return x.name + ' (' + x.note + ')'; }).join('; ') : ''), bad.length ? 'warning' : 'success'); list();
          });
        } }]);
      return;
    }
    if (act === 'tier') {
      A.dialog('Access tier for ' + sel.length + ' file(s)', '<select id="tr-t" class="form-select form-select-sm"><option>Hot</option><option>Cool</option><option>Cold</option><option>Archive</option></select>' +
        '<p class="azs-note mt-2">Cool and Cold cost less to store and more to read, with minimum storage periods (30 / 90 days). Archive is offline: reading needs hours of rehydration and early deletion is charged. Premium and some account types do not support every tier.</p>',
        [{ label: 'Cancel' }, { label: 'Change tier', cls: 'btn-primary', onClick: function (close) {
          return A.api('POST', '/files/tier', { accountId: Number(S.account), container: S.container, names: sel.map(function (i) { return i.name; }), tier: A.val('tr-t') }).then(function (r) {
            close(); var bad = r.results.filter(function (x) { return !x.ok; }); A.msg((r.results.length - bad.length) + ' changed.' + (bad.length ? ' Failed: ' + bad.map(function (x) { return x.name + ' (' + x.error + ')'; }).join('; ') : '') + (r.note ? ' ' + r.note : ''), bad.length ? 'warning' : 'success'); list();
          });
        } }]);
      return;
    }
    if (act === 'link') {
      if (sel.length > 1) { A.msg('Links are made one file at a time.', 'warning'); return; }
      A.dialog('Temporary download link', '<label class="form-label small" for="ln-h">Valid for (hours)</label><input id="ln-h" type="number" min="1" max="168" value="24" class="form-control form-control-sm w-auto"><div id="ln-out" class="mt-2"></div>' +
        '<p class="azs-note mt-2">Read-only, HTTPS only. Anyone with the link can download the file until it expires. Creating it is audited; the link itself is not stored.</p>',
        [{ label: 'Close' }, { label: 'Create link', cls: 'btn-primary', onClick: function () {
          return A.api('POST', '/files/sas', { accountId: Number(S.account), container: S.container, name: one.name, hours: Number(A.val('ln-h') || 24) }).then(function (r) {
            document.getElementById('ln-out').innerHTML = '<textarea class="form-control form-control-sm font-monospace" rows="3" readonly id="ln-u"></textarea><div class="azs-note">Expires ' + esc(A.when(r.expires)) + '</div>';
            var t = document.getElementById('ln-u'); t.value = r.url; t.select(); try { navigator.clipboard.writeText(r.url); A.msg('Link copied to the clipboard.', 'success'); } catch (e) { }
          });
        } }]);
    }
  }

  // ---------------------------------------------------------------- upload
  function pickUpload() {
    var inp = document.createElement('input'); inp.type = 'file'; inp.multiple = true;
    inp.onchange = function () { if (inp.files.length) upload(Array.prototype.slice.call(inp.files), false); };
    inp.click();
  }
  function upload(files, overwrite) {
    var box = document.getElementById('ex-upl'), done = 0, failed = [];
    function next(i) {
      if (i >= files.length) { box.innerHTML = ''; A.msg(done + ' uploaded.' + (failed.length ? ' Not uploaded: ' + failed.join('; ') : ''), failed.length ? 'warning' : 'success'); list(); return; }
      var f = files[i], name = S.prefix + f.name;
      box.innerHTML = '<div class="small">Uploading ' + esc(f.name) + ' (' + (i + 1) + ' of ' + files.length + ', ' + size(f.size) + ')</div><div class="progress azs-progress mb-2" role="progressbar" aria-label="Upload progress"><div class="progress-bar" id="ex-pb" style="width:0%"></div></div>';
      var x = new XMLHttpRequest();
      x.open('POST', A.API + '/files/upload' + A.qs({ account: S.account, container: S.container, name: name, overwrite: overwrite ? 'true' : null }));
      x.setRequestHeader('X-VishAi-Request', '1'); x.setRequestHeader('Content-Type', f.type || 'application/octet-stream');
      x.upload.onprogress = function (e) { if (e.lengthComputable) document.getElementById('ex-pb').style.width = (e.loaded / e.total * 100).toFixed(1) + '%'; };
      x.onload = function () {
        if (x.status >= 200 && x.status < 300) done++;
        else if (x.status === 409 && CAN.manage && confirm('"' + f.name + '" already exists. Replace it?')) { upload([f], true); }
        else { var m = ''; try { m = JSON.parse(x.responseText).error; } catch (e) { m = 'error ' + x.status; } failed.push(f.name + ': ' + m); }
        next(i + 1);
      };
      x.onerror = function () { failed.push(f.name + ': network error'); next(i + 1); };
      x.send(f);
    }
    next(0);
  }

  function newFolder() {
    A.dialog('New folder', '<label class="form-label small" for="nf-n">Folder name</label><input id="nf-n" class="form-control form-control-sm"><p class="azs-note mt-2">Blob Storage has no empty folders: a folder is part of a file name. VishAi opens the new folder so you can upload into it; it appears in the list once it holds a file.</p>',
      [{ label: 'Cancel' }, { label: 'Open folder', cls: 'btn-primary', onClick: function (close) {
        var n = (A.val('nf-n') || '').replace(/^\/+|\/+$/g, ''); if (!n || /(^|\/)\.\.?(\/|$)/.test(n)) throw new Error('Give a folder name.');
        close(); S.prefix = S.prefix + n + '/'; url(); list();
      } }]);
  }
  function newContainer() {
    A.dialog('New container', '<label class="form-label small" for="nc-n">Container name</label><input id="nc-n" class="form-control form-control-sm" placeholder="db-backups"><p class="azs-note mt-2">3-63 lower-case letters, digits and single hyphens. Created private (no anonymous access).</p>',
      [{ label: 'Cancel' }, { label: 'Create', cls: 'btn-primary', onClick: function (close) { var n = A.val('nc-n'); return A.api('POST', '/containers', { accountId: Number(S.account), name: n }).then(function () { close(); S.container = n; S.prefix = ''; url(); containers(); }); } }]);
  }
  function deleteContainer() {
    A.dialog('Delete container "' + S.container + '"?', '<p class="small">Azure deletes the container <b>and every file in it</b>. ' + (acct().softDeleteEnabled ? 'Container soft delete may allow recovery if it is enabled on the account.' : 'This is usually permanent.') +
      ' VishAi refuses when any file is leased, immutable or on legal hold.</p><label class="form-label small" for="dc-c">Type <b>' + esc(S.container) + '</b> to confirm</label><input id="dc-c" class="form-control form-control-sm" autocomplete="off">',
      [{ label: 'Cancel' }, { label: 'Delete container', cls: 'btn-danger', onClick: function (close) {
        return A.api('POST', '/containers/delete', { accountId: Number(S.account), name: S.container, confirm: A.val('dc-c') }).then(function (r) { close(); A.msg('Container deleted (' + A.num(r.files) + ' file(s)).', 'success'); S.container = ''; S.prefix = ''; url(); containers(); });
      } }]);
  }

  // ---------------------------------------------------------------- file details
  function details(name) {
    A.api('GET', '/files/props' + A.qs({ account: S.account, container: S.container, name: name })).then(function (p) {
      var i = p.item;
      function kv(k, v) { return v === null || v === undefined || v === '' ? '' : '<dt>' + esc(k) + '</dt><dd>' + v + '</dd>'; }
      var md = i.metadata || {}, tags = i.tags || {};
      function pairs(id, o) { return '<textarea id="' + id + '" class="form-control form-control-sm font-monospace" rows="3"' + (CAN.manage ? '' : ' readonly') + '>' + esc(Object.keys(o).map(function (k) { return k + '=' + o[k]; }).join('\n')) + '</textarea>'; }
      var html = '<dl class="azs-kv">' + kv('Full path', esc(S.container + '/' + i.name)) + kv('Size', size(i.size) + ' (' + A.num(i.size) + ' bytes)') + kv('Content type', esc(i.contentType)) + kv('Blob type', esc(i.blobType)) +
        kv('Last modified', esc(A.when(i.lastModifiedUtc))) + kv('Created', esc(A.when(i.createdUtc))) + kv('Access tier', esc(i.tier || 'account default') + (i.archiveStatus ? ' (' + esc(i.archiveStatus) + ')' : '')) +
        kv('Lease', esc(i.leaseState)) + kv('Protection', p.protection ? '<b>' + esc(p.protection) + '</b>' : 'none') + kv('Backup', p.backup ? A.cat(p.backup) + ' <span class="text-muted">(' + esc(p.backupReason) + ')</span>' : 'not recognised as a backup') +
        '<span class="azs-adv contents">' + kv('ETag', esc(i.eTag)) + kv('Version', esc(i.versionId)) + kv('MD5', esc(i.contentMd5)) + (p.backupSet ? kv('Backup set', esc(p.backupSet)) : '') + '</span></dl>' +
        '<div class="row g-2 mt-2"><div class="col-md-6"><div class="small fw-semibold">Metadata <span class="text-muted fw-normal">(name=value per line)</span></div>' + pairs('pm-md', md) + '</div><div class="col-md-6"><div class="small fw-semibold">Index tags</div>' + pairs('pm-tg', tags) + '</div></div>' +
        (CAN.files ? '<div class="mt-3"><button type="button" class="btn btn-sm btn-outline-secondary" id="pm-prev">👁 Preview</button><div id="pm-out" class="mt-2"></div></div>' : '');
      var btns = [{ label: 'Close' }];
      if (CAN.files) btns.unshift({ label: '⬇ Download', cls: 'btn-outline-primary', onClick: function () { location.href = dl(i.name); } });
      if (CAN.manage) btns.push({ label: 'Save metadata & tags', cls: 'btn-primary', onClick: function (close) {
        function parse(id) { var o = {}; (document.getElementById(id).value || '').split('\n').forEach(function (l) { var k = l.indexOf('='); if (k > 0) o[l.slice(0, k).trim()] = l.slice(k + 1).trim(); }); return o; }
        return A.api('POST', '/files/metadata', { accountId: Number(S.account), container: S.container, name: i.name, values: parse('pm-md'), eTag: i.eTag })
          .then(function () { return A.api('POST', '/files/tags', { accountId: Number(S.account), container: S.container, name: i.name, values: parse('pm-tg') }); })
          .then(function () { close(); A.msg('Saved.', 'success'); list(); });
      } });
      A.dialog(AZSname(i.name), html, btns, true);
      var pv = document.getElementById('pm-prev');
      if (pv) pv.onclick = function () {
        pv.disabled = true;
        A.api('GET', '/files/preview' + A.qs({ account: S.account, container: S.container, name: i.name })).then(function (r) {
          var out = document.getElementById('pm-out');
          if (r.kind === 'image') out.innerHTML = '<img alt="Preview of ' + esc(i.name) + '" style="max-width:100%;max-height:50vh" src="' + esc(dl(i.name, true)) + '">';
          else if (r.kind === 'text') { out.innerHTML = '<pre class="azs-pre"></pre>' + (r.cut ? '<div class="azs-note">First 256 KB of ' + size(r.size) + '.</div>' : ''); out.querySelector('pre').textContent = r.text; }
          else out.innerHTML = '<div class="text-muted small">' + esc(r.note) + '</div>';
        }).catch(A.fail);
      };
    }).catch(A.fail);
  }
  function AZSname(n) { var i = n.lastIndexOf('/'); return i >= 0 ? n.slice(i + 1) : n; }

  // ---------------------------------------------------------------- search
  function search() {
    var q = document.getElementById('ex-q').value.trim(), main = document.getElementById('ex-main');
    main.innerHTML = '<div class="d-flex flex-wrap gap-2 mb-2 align-items-end"><div><label class="form-label small mb-0" for="sx-ext">Extensions</label><input id="sx-ext" class="form-control form-control-sm" placeholder="bak, trn"></div>' +
      '<div><label class="form-label small mb-0" for="sx-min">Min MB</label><input id="sx-min" type="number" min="0" class="form-control form-control-sm" style="width:90px"></div>' +
      '<div><label class="form-label small mb-0" for="sx-after">Modified after</label><input id="sx-after" type="date" class="form-control form-control-sm"></div>' +
      '<div><label class="form-label small mb-0" for="sx-before">before</label><input id="sx-before" type="date" class="form-control form-control-sm"></div>' +
      '<label class="form-check small"><input type="checkbox" class="form-check-input" id="sx-all"' + (S.container ? '' : ' checked') + '> all containers</label><button type="button" class="btn btn-sm btn-primary" id="sx-go">Search</button></div><div id="sx-out" class="text-muted small">Searching…</div>';
    function go() {
      var out = document.getElementById('sx-out'); out.innerHTML = '<span class="text-muted">Searching (listing the files in Azure)…</span>';
      var mb = Number(A.val('sx-min') || 0);
      A.api('GET', '/search' + A.qs({ account: S.account, container: document.getElementById('sx-all').checked ? null : S.container, q: q, ext: A.val('sx-ext'), minSize: mb ? mb * 1048576 : null, after: A.val('sx-after'), before: A.val('sx-before') })).then(function (r) {
        out.className = ''; out.innerHTML = '<div class="azs-note mb-1">' + A.num(r.items.length) + ' match(es) in ' + A.num(r.scanned) + ' file(s) of ' + r.containers + ' container(s).' + (r.note ? ' ' + esc(r.note) : '') + '</div>' +
          (r.items.length ? '<div class="table-responsive"><table class="table table-sm azs-table"><thead><tr><th>Container</th><th>Name</th><th class="text-end">Size</th><th>Modified</th></tr></thead><tbody>' + r.items.map(function (i) {
            var folder = i.name.lastIndexOf('/') > 0 ? i.name.slice(0, i.name.lastIndexOf('/') + 1) : '';
            return '<tr><td>' + esc(i.container) + '</td><td class="name"><a href="?account=' + encodeURIComponent(S.account) + '&container=' + encodeURIComponent(i.container) + '&prefix=' + encodeURIComponent(folder) + '">' + esc(i.name) + '</a></td><td class="text-end">' + size(i.size) + '</td><td class="small text-nowrap">' + esc(A.when(i.lastModifiedUtc)) + '</td></tr>';
          }).join('') + '</tbody></table></div>' : '');
      }).catch(function (e) { out.innerHTML = '<span class="text-danger">' + esc(e.message) + '</span>'; });
    }
    document.getElementById('sx-go').onclick = go; go();
  }

  start();
})();
