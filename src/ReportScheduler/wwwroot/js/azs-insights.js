/* Blob insights: leased / held / immutable files, largest and oldest files of every account (latest inventory scans), each with Azure portal links.
   Read only. The page keeps its tab, filters and page across the live refresh (it refreshes only while a scan runs). Server text is always escaped. */
(function () {
  var A = window.AZS; if (!A || A.root.dataset.mode !== 'insights') return;
  var esc = A.esc, size = A.size, root = A.root;
  var DEF = { tab: 'protected', account: '', q: '', prot: '', backups: false, sort: '', page: 1, size: 50 };
  var S = load(), data = null, timer = null, wasScanning = false, open = {};

  function load() { try { var s = JSON.parse(A.remember('in-state') || '{}'); return Object.assign({}, DEF, s); } catch (e) { return Object.assign({}, DEF); } }
  function save() { A.remember('in-state', JSON.stringify(S)); }

  var TABS = [['protected', '🔒 Leased & protected'], ['largest', '📦 Largest files'], ['oldest', '🕰️ Oldest files']];
  var SORTS = { protected: [['size', 'Largest first'], ['oldest', 'Oldest first'], ['newest', 'Newest first'], ['name', 'Container and name']],
    largest: [['size', 'Largest first'], ['oldest', 'Oldest first'], ['name', 'Container and name']],
    oldest: [['oldest', 'Oldest first'], ['size', 'Largest first'], ['name', 'Container and name']] };
  var PROT = { leased: ['warning', '🔗 Leased'], hold: ['danger', '⚖️ Legal hold'], immutable: ['info', '🧊 Immutable'], other: ['secondary', '🔒 Protected'] };

  function shell() {
    root.innerHTML =
      '<div id="in-head" class="mb-2"></div><div id="in-kpis" class="azs-kpis mb-3"></div>' +
      '<div class="d-flex flex-wrap gap-2 align-items-center mb-2"><div class="btn-group btn-group-sm flex-wrap" role="tablist" aria-label="What to list">' +
      TABS.map(function (t) { return '<button type="button" class="btn btn-outline-primary" role="tab" data-tab="' + t[0] + '">' + t[1] + '</button>'; }).join('') + '</div></div>' +
      '<div class="azs-card mb-2"><div class="row g-2 align-items-end">' +
      '<div class="col-sm-6 col-lg-3"><label class="form-label small" for="in-acc">Account</label><select id="in-acc" class="form-select form-select-sm"></select></div>' +
      '<div class="col-sm-6 col-lg-3"><label class="form-label small" for="in-q">Search (file, container, backup set)</label><input id="in-q" class="form-control form-control-sm" placeholder="e.g. Znode_Prod or .bak" value="' + esc(S.q) + '"></div>' +
      '<div class="col-sm-4 col-lg-2" id="in-prot-wrap"><label class="form-label small" for="in-prot">Protection</label><select id="in-prot" class="form-select form-select-sm">' +
      '<option value="">All kinds</option><option value="leased">Leased</option><option value="hold">Legal hold</option><option value="immutable">Immutable</option></select></div>' +
      '<div class="col-sm-4 col-lg-2"><label class="form-label small" for="in-sort">Order</label><select id="in-sort" class="form-select form-select-sm"></select></div>' +
      '<div class="col-sm-4 col-lg-2"><label class="form-check small mb-1"><input type="checkbox" class="form-check-input" id="in-bk"' + (S.backups ? ' checked' : '') + '> Backup files only</label>' +
      '<a id="in-csv" class="btn btn-sm btn-outline-secondary w-100" href="#">⬇ CSV of this list</a></div></div></div>' +
      '<div id="in-extra"></div><div id="in-table" class="azs-card"><div class="text-muted small">Loading…</div></div>';
    root.querySelectorAll('[data-tab]').forEach(function (b) { b.onclick = function () { S.tab = b.dataset.tab; S.sort = ''; S.page = 1; if (S.tab !== 'protected') S.prot = ''; save(); fetchData(); }; });
    var qt; document.getElementById('in-q').oninput = function (e) { clearTimeout(qt); qt = setTimeout(function () { S.q = e.target.value.trim(); S.page = 1; save(); fetchData(); }, 350); };
    document.getElementById('in-acc').onchange = function (e) { S.account = e.target.value; S.page = 1; save(); fetchData(); };
    document.getElementById('in-prot').onchange = function (e) { S.prot = e.target.value; S.page = 1; save(); fetchData(); };
    document.getElementById('in-sort').onchange = function (e) { S.sort = e.target.value; S.page = 1; save(); fetchData(); };
    document.getElementById('in-bk').onchange = function (e) { S.backups = e.target.checked; S.page = 1; save(); fetchData(); };
  }

  function query(extra) { return Object.assign({ kind: S.tab, account: S.account, q: S.q, protection: S.tab === 'protected' ? S.prot : '', backups: S.backups ? 'true' : '', sort: S.sort }, extra || {}); }

  function fetchData() {
    clearTimeout(timer);
    return A.api('GET', '/insights' + A.qs(query({ page: S.page, size: S.size }))).then(function (d) {
      data = d; S.page = d.page; render();
      var scanning = d.accounts.some(function (a) { return a.scanning; });
      if (wasScanning && !scanning) A.msg('Inventory scans finished: the lists show the new results.', 'success');
      wasScanning = scanning;
      if (scanning) timer = setTimeout(function () { if (document.hidden || (document.getElementById('azs-dlg') || {}).open) { timer = setTimeout(fetchData, 4000); return; } fetchData(); }, 4000);
    }).catch(A.fail);
  }

  function render() {
    var d = data;
    // controls reflect the state (never rebuilt, so typing keeps focus)
    root.querySelectorAll('[data-tab]').forEach(function (b) { var on = b.dataset.tab === S.tab; b.classList.toggle('active', on); b.setAttribute('aria-selected', on ? 'true' : 'false'); });
    var acc = document.getElementById('in-acc');
    acc.innerHTML = '<option value="">All accounts</option>' + d.accounts.map(function (a) { return '<option value="' + a.id + '"' + (String(a.id) === String(S.account) ? ' selected' : '') + '>' + esc(a.name) + '</option>'; }).join('');
    document.getElementById('in-prot-wrap').hidden = S.tab !== 'protected';
    document.getElementById('in-prot').value = S.prot || '';
    document.getElementById('in-sort').innerHTML = SORTS[S.tab].map(function (s) { return '<option value="' + s[0] + '"' + (s[0] === d.sort ? ' selected' : '') + '>' + s[1] + '</option>'; }).join('');
    document.getElementById('in-csv').href = A.API + '/insights.csv' + A.qs(query());
    head(d); kpis(d); extra(d); table(d);
  }

  function head(d) {
    var el = document.getElementById('in-head');
    if (!d.accounts.length) { el.innerHTML = '<div class="azs-card small text-muted">No storage account is connected or shared with your role yet.</div>'; return; }
    var scanning = d.accounts.filter(function (a) { return a.scanning; });
    var never = d.accounts.filter(function (a) { return a.enabled && !a.runId && !a.scanning; });
    var old = d.accounts.filter(function (a) { return a.needsRescan && !a.scanning; });
    var noPortal = d.accounts.filter(function (a) { return !a.portalReady; });
    var scanned = d.accounts.filter(function (a) { return a.runId; });
    var lines = [];
    if (scanning.length) lines.push('<div class="alert alert-primary py-2 small mb-2">⏳ Scanning ' + scanning.map(function (a) { return '<b>' + esc(a.name) + '</b> (' + A.num(a.scanning.scanned) + ' files, ' + size(a.scanning.bytesScanned) + ')'; }).join(', ') +
      '. This page refreshes by itself until the scans finish; your tab, filters and page stay as they are.</div>');
    if (never.length) lines.push('<div class="alert alert-warning py-2 small mb-2">▲ Never scanned: ' + never.map(function (a) { return esc(a.name); }).join(', ') + '. Their files are not in these lists yet.</div>');
    if (old.length) lines.push('<div class="alert alert-warning py-2 small mb-2">▲ Scanned before Blob insights existed: ' + old.map(function (a) { return esc(a.name); }).join(', ') + '. Scan them again to list their leased and protected files.</div>');
    if (noPortal.length) lines.push('<div class="alert alert-secondary py-2 small mb-2">ℹ No Azure portal links for ' + noPortal.map(function (a) { return esc(a.name); }).join(', ') +
      ': the account needs its subscription id and resource group' + (A.CAN.admin ? ' (<a href="/Storage/Accounts">Storage accounts</a> › edit)' : ' (ask an administrator to add them in Storage accounts)') + '. The file path is still shown and can be copied.</div>');
    el.innerHTML = '<div class="d-flex flex-wrap align-items-center gap-2 mb-2">' +
      (A.CAN.manage ? '<button type="button" id="in-scan" class="btn btn-sm btn-primary"' + (scanning.length === d.accounts.filter(function (a) { return a.enabled; }).length ? ' disabled' : '') + '>🔎 Scan all accounts now</button>' : '') +
      '<span class="small text-muted">' + (scanned.length ? 'Latest scans: ' + scanned.map(function (a) { return esc(a.name) + ' ' + esc(A.ago(a.scannedUtc)) + (a.truncated ? ' (partial: scan limit reached)' : ''); }).join(' · ') : 'No inventory scan yet.') + '</span></div>' + lines.join('');
    var b = document.getElementById('in-scan');
    if (b) b.onclick = function () {
      b.disabled = true;
      A.api('POST', '/insights/scan').then(function (r) {
        var t = r.started.length ? 'Started ' + r.started.length + ' inventory scan(s).' : 'No scan started.';
        if (r.skipped.length) t += ' Not started: ' + r.skipped.map(function (s) { return s.account + ' (' + s.why + ')'; }).join('; ') + '.';
        A.msg(t, r.started.length ? 'success' : 'warning'); wasScanning = true; fetchData();
      }).catch(function (e) { A.fail(e); b.disabled = false; });
    };
  }

  function sum(d, f) { return d.accounts.reduce(function (t, a) { return t + (a.insights && (String(a.id) === String(S.account) || !S.account) ? (f(a.insights) || 0) : 0); }, 0); }

  function kpis(d) {
    function k(v, l, cls, act) { return '<button type="button" class="azs-kpi text-start ' + (cls || '') + '"' + (act ? ' data-go="' + act + '"' : '') + '><div class="v">' + v + '</div><div class="l">' + esc(l) + '</div></button>'; }
    var held = []; d.accounts.forEach(function (a) { if (a.insights && (!S.account || String(a.id) === String(S.account))) (a.insights.heldContainers || []).forEach(function (c) { held.push(c); }); });
    var leased = sum(d, function (i) { return i.leased; });
    document.getElementById('in-kpis').innerHTML =
      k(A.num(sum(d, function (i) { return i.protected; })), 'protected files (' + size(sum(d, function (i) { return i.protectedBytes; })) + ')', sum(d, function (i) { return i.protected; }) ? 'warn' : '', 'protected:') +
      k(A.num(leased), 'leased files', leased ? 'warn' : '', 'protected:leased') +
      k(A.num(sum(d, function (i) { return i.leasedBackups; })), 'leased backup files', sum(d, function (i) { return i.leasedBackups; }) ? 'bad' : '', 'protected:leased:bk') +
      k(A.num(sum(d, function (i) { return i.legalHold; })), 'under legal hold', '', 'protected:hold') +
      k(A.num(sum(d, function (i) { return i.immutable; })), 'immutable (retention)', '', 'protected:immutable') +
      k(A.num(held.length), 'containers with a legal hold or retention policy', held.length ? 'warn' : '');
    document.querySelectorAll('#in-kpis [data-go]').forEach(function (b) {
      b.onclick = function () { var p = b.dataset.go.split(':'); S.tab = p[0]; S.prot = p[1] || ''; S.backups = p[2] === 'bk'; S.sort = ''; S.page = 1; save(); document.getElementById('in-bk').checked = S.backups; fetchData(); };
    });
  }

  function extra(d) {
    var el = document.getElementById('in-extra'), h = '';
    if (S.tab === 'protected') {
      var held = []; d.accounts.forEach(function (a) { if (a.insights && (!S.account || String(a.id) === String(S.account))) (a.insights.heldContainers || []).forEach(function (c) { held.push({ a: a, c: c }); }); });
      if (held.length) h += '<div class="azs-card mb-2"><h6>Containers protected as a whole</h6><div class="table-responsive"><table class="table table-sm azs-table mb-0" data-no-sort><thead><tr><th>Container</th><th>Protection</th><th class="text-end">Files</th><th class="text-end">Size</th><th>Open</th></tr></thead><tbody>' +
        held.map(function (x) {
          return '<tr><td>' + esc(x.c.name) + '<div class="azs-note">' + esc(x.a.name) + '</div></td><td>' + esc([x.c.legalHold ? 'legal hold' : null, x.c.retentionPolicy ? 'time-based retention policy' : null].filter(Boolean).join(', ')) +
            '<div class="azs-note">' + (x.c.legalHold ? 'No file in it can be deleted until the hold tags are removed (Container › Access policy).' : 'Files younger than the retention period cannot be deleted.') + '</div></td><td class="text-end">' + A.num(x.c.files) + '</td><td class="text-end text-nowrap">' + size(x.c.bytes) + '</td><td class="text-nowrap">' +
            (x.a.portalUrl ? '<a href="' + esc(x.a.portalUrl) + '" target="_blank" rel="noopener noreferrer">Account in portal ↗</a>' : '–') + '</td></tr>';
        }).join('') + '</tbody></table></div></div>';
      if (d.leasedSets.length) h += '<details class="azs-card mb-2" id="in-sets"' + (open.sets ? ' open' : '') + '><summary class="fw-semibold">💾 Leased backups by backup set (' + d.leasedSets.length + ')</summary>' +
        '<div class="azs-note my-2">A backup file that stays leased is usually a SQL Server <b>BACKUP … TO URL</b> that failed or was cancelled: SQL Server keeps a lease on the file, so it cannot be overwritten or deleted. ' +
        'First make sure no backup or restore of that database is running, then break the lease and delete the file in the portal (or with the Azure CLI shown under "How to release").</div>' +
        '<div class="table-responsive"><table class="table table-sm azs-table mb-0" data-no-sort><thead><tr><th>Backup set</th><th class="text-end">Files</th><th class="text-end">Size</th><th>Newest</th><th></th></tr></thead><tbody>' +
        d.leasedSets.map(function (g) {
          return '<tr><td class="name">' + esc(g.set || '(unnamed)') + '<div class="azs-note">' + esc(g.account + ' / ' + g.container) + '</div></td><td class="text-end">' + A.num(g.files) + '</td><td class="text-end text-nowrap">' + size(g.bytes) + '</td><td class="text-nowrap">' + esc(A.ago(g.newestUtc)) + '</td>' +
            '<td><button type="button" class="btn btn-sm btn-outline-primary" data-set="' + esc(g.set || '') + '" data-acc="' + g.accountId + '">Show files</button></td></tr>';
        }).join('') + '</tbody></table></div></details>';
    }
    el.innerHTML = h;
    var sets = document.getElementById('in-sets'); if (sets) sets.ontoggle = function () { open.sets = sets.open; };
    el.querySelectorAll('[data-set]').forEach(function (b) {
      b.onclick = function () { S.q = b.dataset.set; S.account = b.dataset.acc; S.prot = 'leased'; S.backups = true; S.page = 1; save(); document.getElementById('in-q').value = S.q; document.getElementById('in-bk').checked = true; fetchData(); };
    });
  }

  function explorer(r) {
    var i = r.blob.lastIndexOf('/');
    return '/Storage/Explorer?account=' + r.accountId + '&container=' + encodeURIComponent(r.container) + '&prefix=' + encodeURIComponent(i > 0 ? r.blob.slice(0, i + 1) : '');
  }

  function table(d) {
    var el = document.getElementById('in-table');
    var empty = S.tab === 'protected' ? 'No leased, held or immutable file was found' + (S.q || S.prot || S.backups ? ' with these filters' : '') + '.' : 'Nothing to list' + (S.q || S.backups ? ' with these filters' : '') + '.';
    if (!d.rows.length) { el.innerHTML = '<div class="text-muted small">' + esc(d.accounts.some(function (a) { return a.runId; }) ? empty : 'Run an inventory scan first: the lists come from it.') + '</div>'; return; }
    var prot = S.tab === 'protected', first = (d.page - 1) * d.size + 1, last = first + d.rows.length - 1;
    var rows = d.rows.map(function (r, n) {
      var key = r.accountId + '/' + r.container + '/' + r.blob, p = PROT[r.protection] || null;
      var links = (r.portalBlob ? '<a class="btn btn-sm btn-primary" href="' + esc(r.portalBlob) + '" target="_blank" rel="noopener noreferrer" title="Opens the file in the Azure portal (sign in with your Azure account)">Open in Azure portal ↗</a>' : '<span class="azs-note">No portal link</span>') +
        (r.portalContainer ? ' <a class="btn btn-sm btn-outline-secondary" href="' + esc(r.portalContainer) + '" target="_blank" rel="noopener noreferrer">Container ↗</a>' : '') +
        ' <a class="btn btn-sm btn-outline-secondary" href="' + esc(explorer(r)) + '">Browse here</a>' +
        ' <button type="button" class="btn btn-sm btn-outline-secondary" data-copy="' + n + '" title="Copy container/path">Copy path</button>';
      var rel = r.reason ? '<details class="mt-1" data-key="' + esc(key) + '"' + (open[key] ? ' open' : '') + '><summary class="small">How to release</summary><div class="small mt-1">' + esc(r.portal) + '</div>' +
        (r.cli ? '<div class="d-flex gap-1 align-items-start mt-1"><code class="azs-cli flex-grow-1">' + esc(r.cli) + '</code><button type="button" class="btn btn-sm btn-outline-secondary" data-cli="' + n + '">Copy</button></div>' : '') + '</details>' : '';
      return '<tr><td class="text-muted">' + (first + n) + '</td><td class="name">' + esc(r.blob) + '<div class="azs-note">' + esc(r.account + ' / ' + r.container) +
        (r.category ? ' · ' + A.cat(r.category) + (r.set ? ' · set ' + esc(r.set) : '') : '') + '</div>' + (prot ? '' : (r.reason ? '<div><span class="badge text-bg-' + p[0] + '">' + p[1] + '</span></div>' : '')) + '<div class="mt-1 d-flex flex-wrap gap-1">' + links + '</div></td>' +
        '<td class="text-end text-nowrap">' + size(r.size) + '</td><td class="text-nowrap" title="' + esc(A.when(r.lastModifiedUtc)) + '">' + esc(A.ago(r.lastModifiedUtc)) + '</td>' +
        (prot ? '<td>' + (p ? '<span class="badge text-bg-' + p[0] + '">' + p[1] + '</span>' : '') + '<div class="azs-note">' + esc(r.reason || '') + '</div>' + rel + '</td>' : '') + '</tr>';
    }).join('');
    el.innerHTML = '<div class="table-responsive"><table class="table table-sm azs-table mb-2" data-no-sort><thead><tr><th>#</th><th>File</th><th class="text-end">Size</th><th>Last modified</th>' + (prot ? '<th>Why it cannot be deleted</th>' : '') + '</tr></thead><tbody>' + rows + '</tbody></table></div>' +
      '<div class="d-flex flex-wrap align-items-center gap-2 small"><span>Rows ' + first + '–' + last + ' of ' + A.num(d.total) + '</span>' +
      '<button type="button" class="btn btn-sm btn-outline-secondary" data-pg="prev"' + (d.page <= 1 ? ' disabled' : '') + '>‹ Previous</button><span>page ' + d.page + ' of ' + d.pages + '</span>' +
      '<button type="button" class="btn btn-sm btn-outline-secondary" data-pg="next"' + (d.page >= d.pages ? ' disabled' : '') + '>Next ›</button>' +
      '<label class="ms-auto">Rows per page <select id="in-size" class="form-select form-select-sm d-inline-block w-auto">' + [25, 50, 100, 200].map(function (n) { return '<option' + (n === d.size ? ' selected' : '') + '>' + n + '</option>'; }).join('') + '</select></label></div>' +
      (S.tab !== 'protected' ? '<div class="azs-note mt-1">The ' + (S.tab === 'largest' ? 'largest' : 'oldest') + ' 200 files of each account are kept from every inventory scan.</div>' : '');
    el.querySelectorAll('[data-pg]').forEach(function (b) { b.onclick = function () { S.page += b.dataset.pg === 'next' ? 1 : -1; save(); fetchData(); }; });
    document.getElementById('in-size').onchange = function (e) { S.size = Number(e.target.value); S.page = 1; save(); fetchData(); };
    el.querySelectorAll('details[data-key]').forEach(function (x) { x.ontoggle = function () { if (x.open) open[x.dataset.key] = 1; else delete open[x.dataset.key]; }; });
    function copy(t) { (navigator.clipboard ? navigator.clipboard.writeText(t) : Promise.reject()).then(function () { A.msg('Copied.', 'success'); }, function () { window.prompt('Copy:', t); }); }
    el.querySelectorAll('[data-copy]').forEach(function (b) { b.onclick = function () { var r = d.rows[Number(b.dataset.copy)]; copy(r.container + '/' + r.blob); }; });
    el.querySelectorAll('[data-cli]').forEach(function (b) { b.onclick = function () { copy(d.rows[Number(b.dataset.cli)].cli); }; });
  }

  shell();
  fetchData();
})();
