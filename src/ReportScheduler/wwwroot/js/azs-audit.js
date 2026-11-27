/* Storage audit: filters, paging and CSV export of every storage operation. */
(function () {
  var A = window.AZS; if (!A || A.root.dataset.mode !== 'audit') return;
  var esc = A.esc, root = A.root, skip = 0, take = 100;
  var OPS = ['AccountAdd', 'AccountEdit', 'AccountRotateSecret', 'AccountTest', 'AccountRemove', 'AccountImport', 'BlobUpload', 'BlobUploadReplace', 'BlobDownload', 'BlobZipDownload', 'BlobPreview', 'BlobCopy', 'BlobMove', 'BlobRename', 'BlobDelete',
    'BlobSetTier', 'BlobSetMetadata', 'BlobSetTags', 'BlobLink', 'ContainerCreate', 'ContainerDelete', 'PolicyAdd', 'PolicyEdit', 'PolicyRemove', 'JobAdd', 'JobEdit', 'JobApprove', 'JobPause', 'JobResume', 'JobRunNow', 'JobRemove',
    'PreviewStart', 'InventoryStart', 'ExecuteStart', 'ExecuteRefused', 'ExecuteRun', 'CleanupRun', 'RunStop'];

  root.innerHTML = '<div class="azs-card mb-2"><form id="au-f" class="d-flex flex-wrap gap-2 align-items-end">' +
    '<div><label class="form-label small mb-0" for="au-q">File, container or detail</label><input id="au-q" class="form-control form-control-sm"></div>' +
    '<div><label class="form-label small mb-0" for="au-u">User</label><input id="au-u" class="form-control form-control-sm" style="width:130px"></div>' +
    '<div><label class="form-label small mb-0" for="au-op">Operation</label><select id="au-op" class="form-select form-select-sm"><option value="">Any</option>' + OPS.map(function (o) { return '<option>' + o + '</option>'; }).join('') + '</select></div>' +
    '<div><label class="form-label small mb-0" for="au-acc">Account</label><select id="au-acc" class="form-select form-select-sm"><option value="">Any</option></select></div>' +
    '<div><label class="form-label small mb-0" for="au-from">From</label><input id="au-from" type="date" class="form-control form-control-sm"></div>' +
    '<div><label class="form-label small mb-0" for="au-to">To</label><input id="au-to" type="date" class="form-control form-control-sm"></div>' +
    '<button class="btn btn-sm btn-primary">Filter</button><a id="au-csv" class="btn btn-sm btn-outline-secondary" href="#">⬇ CSV</a></form></div><div id="au-out"></div>';
  A.api('GET', '/accounts').then(function (l) { document.getElementById('au-acc').innerHTML += l.map(function (a) { return '<option value="' + a.id + '">' + esc(a.name) + '</option>'; }).join(''); }).catch(function () { });

  function filters() {
    var to = A.val('au-to');
    return { q: A.val('au-q'), user: A.val('au-u'), op: A.val('au-op'), account: A.val('au-acc'), from: A.val('au-from'), to: to ? to + 'T23:59:59' : null };
  }
  function load() {
    var f = filters(); document.getElementById('au-csv').href = A.API + '/audit.csv' + A.qs(f);
    f.skip = skip; f.take = take;
    A.api('GET', '/audit' + A.qs(f)).then(function (d) {
      var out = document.getElementById('au-out');
      out.innerHTML = !d.items.length ? '<div class="azs-card text-muted small">No entries.</div>' : '<div class="table-responsive"><table class="table table-sm azs-table"><thead><tr><th>When</th><th>User</th><th>Operation</th><th>Account / container</th><th>File</th><th>Result</th><th class="azs-adv">Detail</th></tr></thead><tbody>' + d.items.map(function (e) {
        return '<tr><td class="text-nowrap small">' + esc(A.when(e.whenUtc)) + '</td><td class="small">' + esc(e.userName) + (e.role ? '<div class="azs-note">' + esc(e.role) + '</div>' : '') + '</td><td class="small">' + esc(e.operation) +
          (e.runId ? ' <a href="/Storage/Jobs?run=' + e.runId + '">#' + e.runId + '</a>' : '') + '</td><td class="small">' + esc([e.accountName, e.container].filter(Boolean).join(' / ')) + '</td><td class="name small">' + esc(e.blobName || '') + '</td>' +
          '<td>' + (e.success ? '<span class="badge text-bg-success">✔ OK</span>' : '<span class="badge text-bg-danger">✖ ' + esc(e.error || 'failed') + '</span>') + '</td><td class="small azs-adv">' + esc(e.detail || '') + '</td></tr>';
      }).join('') + '</tbody></table></div><div class="d-flex gap-2 align-items-center small">' + (skip ? '<button type="button" class="btn btn-sm btn-outline-secondary" id="au-prev">‹ Newer</button>' : '') +
        '<span class="text-muted">' + (skip + 1) + '–' + (skip + d.items.length) + ' of ' + A.num(d.total) + '</span>' + (skip + d.items.length < d.total ? '<button type="button" class="btn btn-sm btn-outline-secondary" id="au-next">Older ›</button>' : '') + '</div>';
      var p = document.getElementById('au-prev'); if (p) p.onclick = function () { skip = Math.max(0, skip - take); load(); };
      var n = document.getElementById('au-next'); if (n) n.onclick = function () { skip += take; load(); };
    }).catch(A.fail);
  }
  document.getElementById('au-f').onsubmit = function (e) { e.preventDefault(); skip = 0; load(); };
  load();
})();
