/* Storage overview: KPIs, per-account health and consumption from the latest inventory scan, growth, largest/oldest/newest, recent runs. */
(function () {
  var A = window.AZS; if (!A || A.root.dataset.mode !== 'overview') return;
  var esc = A.esc, size = A.size, root = A.root, data = null, sel = A.remember('ov-account') || '';

  function kpi(v, l, cls, href) { return (href ? '<a class="azs-kpi ' + (cls || '') + '" href="' + href + '">' : '<div class="azs-kpi ' + (cls || '') + '">') + '<div class="v">' + v + '</div><div class="l">' + esc(l) + '</div>' + (href ? '</a>' : '</div>'); }

  function load() {
    return A.api('GET', '/overview').then(function (d) { data = d; render(); }).catch(A.fail);
  }

  function render() {
    var accts = data.accounts;
    if (!accts.length) {
      root.innerHTML = '<div class="azs-card text-center py-4"><div class="fs-1">☁️</div><h5>No storage account connected yet</h5><p class="text-muted">' +
        (A.CAN.admin ? 'Connect your first Azure Storage account: it takes a connection string, a key, a SAS token or Microsoft Entra ID.</p><a class="btn btn-primary" href="/Storage/Accounts?new=1">🔌 Connect a storage account</a>'
          : 'An administrator has not connected an account yet, or none is shared with your role.</p>') + '</div>';
      return;
    }
    var scanned = accts.filter(function (a) { return a.inventory; });
    function sum(f) { return scanned.reduce(function (t, a) { return t + (f(a.inventory.summary) || 0); }, 0); }
    var bytes = sum(function (s) { return s.bytes; }), blobs = sum(function (s) { return s.blobs; }), conts = sum(function (s) { return s.containersTotal; }), bb = sum(function (s) { return s.backupBytes; });
    var errors = accts.filter(function (a) { return a.account.health === 'error'; }).length;
    var subs = {}; accts.forEach(function (a) { if (a.account.subscription) subs[a.account.subscription] = 1; });
    var k = kpi(accts.length, 'storage accounts', '', '/Storage/Accounts') +
      kpi(errors ? errors : '✓', errors ? 'accounts with errors' : 'all accounts reachable', errors ? 'bad' : '', '/Storage/Accounts') +
      kpi(Object.keys(subs).length || '–', 'subscriptions (as labelled)') +
      kpi(scanned.length ? A.num(conts) : '–', 'containers' + (scanned.length < accts.length ? ' (scanned accounts)' : '')) +
      kpi(scanned.length ? A.num(blobs) : '–', 'files') +
      kpi(scanned.length ? size(bytes) : '–', 'stored') +
      kpi(scanned.length ? size(bb) : '–', 'in backup files', '', '/Storage/Backups') +
      kpi(data.runs7.failed, 'failed runs (' + (data.runs7.resetUtc && A.utc(data.runs7.resetUtc) > Date.now() - 7 * 864e5 ? 'since reset' : '7 days') + ')', data.runs7.failed ? 'bad' : '', '/Storage/Jobs') +
      kpi(data.jobs.waitingApproval, 'jobs waiting for approval', data.jobs.waitingApproval ? 'warn' : '', '/Storage/Jobs') +
      kpi(size(data.runs7.reclaimed), 'reclaimed by cleanups (' + (data.runs7.resetUtc && A.utc(data.runs7.resetUtc) > Date.now() - 7 * 864e5 ? 'since reset' : '7 days') + ')', '', '/Storage/Jobs');

    var cards = accts.map(function (a) {
      var x = a.account, inv = a.inventory, s = inv && inv.summary;
      return '<div class="azs-card"><div class="d-flex align-items-start gap-2"><div class="me-auto"><h6 class="mb-0">' + esc(x.name) + '</h6><div class="small text-muted">' +
        esc([x.accountName, x.region, x.environment].filter(Boolean).join(' · ')) + '</div></div>' + A.health(x.health) + '</div>' +
        '<div class="small mt-1">' + esc([x.performanceTier, x.redundancy, x.accountKind, x.hierarchicalNamespace ? 'hierarchical namespace' : null].filter(Boolean).join(' · ') || 'Test the connection to read the account type.') + '</div>' +
        (x.softDeleteEnabled === false ? '<div class="small text-warning-emphasis">▲ Blob soft delete is off: deleted files cannot be recovered.</div>' : x.softDeleteEnabled ? '<div class="small text-muted">Soft delete on (' + esc(x.softDeleteDays) + ' days)</div>' : '') +
        (x.lastError ? '<div class="small text-danger">' + esc(x.lastError) + '</div>' : '') +
        (s ? '<div class="d-flex flex-wrap gap-3 mt-2 small"><span><b>' + size(s.bytes) + '</b> stored</span><span><b>' + A.num(s.blobs) + '</b> files</span><span><b>' + A.num(s.containersTotal) + '</b> containers</span><span><b>' + size(s.backupBytes) + '</b> backups</span></div>' +
          '<div class="azs-note">Scanned ' + esc(A.ago(inv.finishedUtc)) + (inv.truncated ? ' · stopped at the scan limit, figures are partial' : '') + '</div>'
          : '<div class="small text-muted mt-2">Not scanned yet.</div>') +
        '<div class="d-flex flex-wrap gap-2 mt-2"><a class="btn btn-sm btn-outline-primary" href="/Storage/Explorer?account=' + x.id + '">Browse</a>' +
        (A.CAN.manage && x.enabled ? '<button type="button" class="btn btn-sm btn-outline-secondary" data-scan="' + x.id + '">🔎 Scan inventory now</button>' : '') + '</div></div>';
    }).join('');

    var opts = '<option value="">All accounts</option>' + scanned.map(function (a) { return '<option value="' + a.account.id + '"' + (String(a.account.id) === String(sel) ? ' selected' : '') + '>' + esc(a.account.name) + '</option>'; }).join('');
    root.innerHTML = '<div class="azs-kpis mb-3">' + k + '</div><div class="azs-grid2 mb-3">' + cards + '</div>' +
      (scanned.length ? '<div class="d-flex flex-wrap align-items-center gap-2 mb-2"><label class="small" for="ov-acc">Details for</label><select id="ov-acc" class="form-select form-select-sm w-auto">' + opts + '</select>' +
        '<span class="azs-note">From the latest inventory scan: VishAi lists the blobs in Azure and adds up their sizes (actual Azure values). Snapshots, versions and soft-deleted blobs are not counted, so the bill can differ.</span></div>' +
        '<div id="ov-detail"></div>' : '<div class="azs-card small text-muted">Run an inventory scan on an account to see consumption, containers, extensions, largest and oldest files.</div>') +
      '<div class="azs-card mt-3"><h6>Recent storage runs (7 days)</h6><div id="ov-runs"></div></div>';
    root.querySelectorAll('[data-scan]').forEach(function (b) {
      b.onclick = function () { b.disabled = true; A.api('POST', '/inventory', { accountId: Number(b.dataset.scan) }).then(function (r) { A.msg('Inventory scan #' + r.id + ' started. The figures update when it finishes.', 'success'); setTimeout(load, 4000); }).catch(A.fail).then(function () { b.disabled = false; }); };
    });
    var accSel = document.getElementById('ov-acc'); if (accSel) accSel.onchange = function () { sel = accSel.value; A.remember('ov-account', sel); detail(scanned); };
    if (scanned.length) detail(scanned);
    runs();
  }

  function detail(scanned) {
    var el = document.getElementById('ov-detail'); if (!el) return;
    var chosen = sel ? scanned.filter(function (a) { return String(a.account.id) === String(sel); }) : scanned;
    if (!chosen.length) { sel = ''; chosen = scanned; }
    var conts = [], exts = {}, largest = [], oldest = [], newest = [], tiers = {};
    chosen.forEach(function (a) {
      var s = a.inventory.summary, n = a.account.name, id = a.account.id;
      (s.containers || []).forEach(function (c) { conts.push({ label: (chosen.length > 1 ? n + ' / ' : '') + c.name, value: c.bytes, sub: A.num(c.count) + ' files' + (c.backupBytes ? ', ' + size(c.backupBytes) + ' backups' : ''), href: '/Storage/Explorer?account=' + id + '&container=' + encodeURIComponent(c.name) }); });
      (s.extensions || []).forEach(function (e) { var x = exts[e.ext] || (exts[e.ext] = { c: 0, b: 0 }); x.c += e.count; x.b += e.bytes; });
      (s.tiers || []).forEach(function (t) { var x = tiers[t.tier] || (tiers[t.tier] = { c: 0, b: 0 }); x.c += t.count; x.b += t.bytes; });
      function tag(l) { return (l || []).map(function (f) { return { acc: n, id: id, f: f }; }); }
      largest = largest.concat(tag(s.largest)); oldest = oldest.concat(tag(s.oldest)); newest = newest.concat(tag(s.newest));
    });
    conts.sort(function (a, b) { return b.value - a.value; });
    var accRows = chosen.map(function (a) { return { label: a.account.name, value: a.inventory.summary.bytes, sub: A.num(a.inventory.summary.blobs) + ' files' }; }).sort(function (a, b) { return b.value - a.value; });
    var extRows = Object.keys(exts).map(function (k) { return { label: '.' + k, value: exts[k].b, sub: A.num(exts[k].c) + ' files' }; }).sort(function (a, b) { return b.value - a.value; }).slice(0, 12);
    var tierRows = Object.keys(tiers).map(function (k) { return { label: k, value: tiers[k].b, sub: A.num(tiers[k].c) + ' files' }; });
    function files(list, by) {
      list.sort(by); list = list.slice(0, 10);
      if (!list.length) return '<div class="text-muted small">None.</div>';
      return '<table class="table table-sm azs-table mb-0"><tbody>' + list.map(function (x) {
        var f = x.f; return '<tr><td class="name"><a href="/Storage/Explorer?account=' + x.id + '&container=' + encodeURIComponent(f.container) + '&prefix=' + encodeURIComponent(f.name.lastIndexOf('/') > 0 ? f.name.slice(0, f.name.lastIndexOf('/') + 1) : '') + '">' + esc(f.name) + '</a><div class="azs-note">' + esc((chosen.length > 1 ? x.acc + ' / ' : '') + f.container) + '</div></td><td class="text-end text-nowrap">' + size(f.size) + '</td><td class="text-nowrap text-muted">' + esc(A.ago(f.when)) + '</td></tr>';
      }).join('') + '</tbody></table>';
    }
    el.innerHTML = '<div class="azs-grid2">' +
      (chosen.length > 1 ? '<div class="azs-card"><h6>Consumption by account</h6>' + A.bars(accRows, size) + '</div>' : '') +
      '<div class="azs-card"><h6>Consumption by container</h6>' + A.bars(conts.slice(0, 15), size) + (conts.length > 15 ? '<div class="azs-note">' + (conts.length - 15) + ' smaller containers not shown.</div>' : '') + '</div>' +
      '<div class="azs-card"><h6>By file type</h6>' + A.bars(extRows, size) + '</div>' +
      '<div class="azs-card azs-adv"><h6>By access tier</h6>' + A.bars(tierRows, size) + '<div class="azs-note">"(default)" = the account\'s default tier (inferred).</div></div>' +
      (chosen.length === 1 ? '<div class="azs-card"><h6>Growth: stored bytes per inventory scan</h6><div id="ov-trend" class="azs-chart"></div></div>' : '') +
      '<div class="azs-card"><h6>Largest files</h6>' + files(largest, function (a, b) { return b.f.size - a.f.size; }) + '</div>' +
      '<div class="azs-card"><h6>Oldest files (last modified)</h6>' + files(oldest, function (a, b) { return (A.utc(a.f.when) || 0) - (A.utc(b.f.when) || 0); }) + '</div>' +
      '<div class="azs-card azs-adv"><h6>Recently modified</h6>' + files(newest, function (a, b) { return (A.utc(b.f.when) || 0) - (A.utc(a.f.when) || 0); }) + '</div></div>';
    if (chosen.length === 1)
      A.api('GET', '/overview/trend' + A.qs({ account: chosen[0].account.id })).then(function (pts) {
        A.line(document.getElementById('ov-trend'), pts.map(function (p) { return { x: A.utc(p.at), y: p.bytes }; }), size, 'Stored bytes per inventory scan of ' + chosen[0].account.name);
      }).catch(function () { });
  }

  function runs() {
    var el = document.getElementById('ov-runs'); if (!el) return;
    var r = data.recent;
    el.innerHTML = !r.length ? '<div class="text-muted small">No runs in the last 7 days.</div>' :
      '<div class="table-responsive"><table class="table table-sm azs-table mb-0"><thead><tr><th>Run</th><th>What</th><th>Status</th><th class="text-end">Scanned</th><th class="text-end">Deleted</th><th>When</th></tr></thead><tbody>' + r.map(function (x) {
        return '<tr><td><a href="/Storage/Jobs?run=' + x.id + '">#' + x.id + '</a></td><td>' + esc(x.kind + (x.mode === 'Delete' ? ' (deleting)' : '') + ' · ' + (x.accountName || '') + (x.container ? ' / ' + x.container : '')) + '</td><td>' + A.status(x.status) +
          (x.error ? '<div class="azs-note text-danger">' + esc(x.error) + '</div>' : '') + '</td><td class="text-end">' + A.num(x.scanned) + '</td><td class="text-end">' + A.num(x.deleted) + (x.bytesReclaimed ? ' <span class="text-muted">(' + size(x.bytesReclaimed) + ')</span>' : '') + '</td><td class="text-nowrap">' + esc(A.ago(x.createdUtc)) + '</td></tr>';
      }).join('') + '</tbody></table></div>';
  }

  load();
  setInterval(function () { if (!document.hidden && !(document.getElementById('azs-dlg') || {}).open) load(); }, 60000);
})();
