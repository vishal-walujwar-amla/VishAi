/* Storage accounts: list, guided connection wizard (test before save), edit, rotate secret, enable/disable, remove. Secrets are sent once and never returned. */
(function () {
  var A = window.AZS; if (!A || A.root.dataset.mode !== 'accounts') return;
  var esc = A.esc, root = A.root, list = [], roles = null;

  var KINDS = [
    { k: 'ConnectionString', t: '🔗 Connection string', d: 'Easiest. Azure portal › storage account › Access keys › Connection string.' },
    { k: 'AccountKey', t: '🔑 Account name + key', d: 'The account name and one of its two access keys.' },
    { k: 'Sas', t: '🎫 SAS token', d: 'A shared access signature (account or container). Least privilege, but VishAi cannot create download links with it.' },
    { k: 'ServicePrincipal', t: '🏢 Microsoft Entra app', d: 'Tenant id, client id and secret of an app registration with a Storage Blob Data role.' },
    { k: 'ManagedIdentity', t: '🪪 Managed identity', d: 'When VishAi runs in Azure (App Service, Container Apps, VM). No secret stored at all.' }
  ];
  var SECRET = { ConnectionString: 'Connection string', AccountKey: 'Account key', Sas: 'SAS token (starts with sv= or ?sv=)', ServicePrincipal: 'Client secret' };

  function load() {
    return A.api('GET', '/accounts').then(function (l) { list = l; render(); }).catch(A.fail);
  }

  function render() {
    var head = '<div class="d-flex flex-wrap gap-2 mb-3">' + (A.CAN.admin ? '<button type="button" class="btn btn-sm btn-primary" id="ac-new">➕ Connect a storage account</button>' +
      '<button type="button" class="btn btn-sm btn-outline-secondary azs-adv" id="ac-import" title="Copies the Azure Storage destinations from Backups › Settings">⤵ Import backup destinations</button>' : '') +
      '<span class="azs-note align-self-center">Permissions to grant in Azure: <b>Storage Blob Data Reader</b> to browse and scan; <b>Storage Blob Data Contributor</b> to upload, delete, change tiers, metadata and tags; <b>Storage Blob Delegator</b> for links with Microsoft Entra ID. Keys and connection strings carry full access, so prefer Entra ID or a SAS with only the rights you need.</span></div>';
    if (!list.length) { root.innerHTML = head + '<div class="azs-card text-muted">No storage account is connected' + (A.CAN.admin ? ' yet.' : ' or shared with your role.') + '</div>'; wire(); return; }
    root.innerHTML = head + '<div class="table-responsive"><table class="table table-sm azs-table align-middle"><thead><tr><th>Name</th><th>Status</th><th>Storage account</th><th class="azs-adv">Type</th><th class="azs-adv">Labels</th><th>Sign-in</th><th>Last checked</th><th></th></tr></thead><tbody>' +
      list.map(function (a) {
        return '<tr><td class="name"><b>' + esc(a.name) + '</b>' + (a.allowedRoles ? '<div class="azs-note">Only for: ' + esc(a.allowedRoles) + '</div>' : '') + '</td><td>' + A.health(a.health) + (a.lastError ? '<div class="azs-note text-danger">' + esc(a.lastError) + '</div>' : '') + '</td>' +
          '<td>' + esc(a.accountName || '–') + (a.endpoint ? '<div class="azs-note">' + esc(a.endpoint) + '</div>' : '') + '</td>' +
          '<td class="azs-adv small">' + esc([a.performanceTier, a.redundancy, a.accountKind].filter(Boolean).join(' · ') || '–') + (a.hierarchicalNamespace ? '<div class="azs-note">hierarchical namespace (Data Lake)</div>' : '') +
          (a.softDeleteEnabled === false ? '<div class="azs-note text-warning-emphasis">soft delete off</div>' : a.softDeleteEnabled ? '<div class="azs-note">soft delete ' + esc(a.softDeleteDays) + ' d</div>' : '') + '</td>' +
          '<td class="azs-adv small">' + esc([a.subscription, a.resourceGroup, a.region, a.environment].filter(Boolean).join(' · ') || '–') + '</td>' +
          '<td class="small">' + esc((KINDS.filter(function (k) { return k.k === a.authKind; })[0] || { t: a.authKind }).t) + (a.secretHint ? ' <span class="text-muted">' + esc(a.secretHint) + '</span>' : '') +
          (a.secretUpdatedUtc ? '<div class="azs-note">secret set ' + esc(A.ago(a.secretUpdatedUtc)) + '</div>' : '') + '</td>' +
          '<td class="small text-nowrap">' + esc(A.ago(a.lastCheckUtc)) + (a.lastOkUtc ? '<div class="azs-note">last OK ' + esc(A.ago(a.lastOkUtc)) + '</div>' : '') + '</td>' +
          '<td class="text-nowrap"><a class="btn btn-sm btn-outline-primary" href="/Storage/Explorer?account=' + a.id + '">Browse</a> ' + (A.CAN.admin ?
            '<button type="button" class="btn btn-sm btn-outline-secondary" data-test="' + a.id + '">Test</button> <button type="button" class="btn btn-sm btn-outline-secondary" data-edit="' + a.id + '">Edit</button> ' +
            '<button type="button" class="btn btn-sm btn-outline-secondary" data-onoff="' + a.id + '">' + (a.enabled ? 'Switch off' : 'Switch on') + '</button> <button type="button" class="btn btn-sm btn-outline-danger" data-remove="' + a.id + '">Remove</button>' : '') + '</td></tr>';
      }).join('') + '</tbody></table></div>';
    wire();
  }

  function byId(id) { return list.filter(function (a) { return String(a.id) === String(id); })[0]; }

  function wire() {
    var n = document.getElementById('ac-new'); if (n) n.onclick = function () { editor(null); };
    var imp = document.getElementById('ac-import'); if (imp) imp.onclick = function () {
      imp.disabled = true; A.api('POST', '/accounts/import-backup-destinations').then(function (r) { A.msg(r.imported ? r.imported + ' account(s) imported. Test them before use.' : 'Nothing new to import.', 'success'); load(); }).catch(A.fail).then(function () { imp.disabled = false; });
    };
    root.querySelectorAll('[data-test]').forEach(function (b) {
      b.onclick = function () { b.disabled = true; b.textContent = 'Testing…'; A.api('POST', '/accounts/' + b.dataset.test + '/test').then(function (r) { showTest(r); load(); }).catch(A.fail).then(function () { b.disabled = false; b.textContent = 'Test'; }); };
    });
    root.querySelectorAll('[data-edit]').forEach(function (b) { b.onclick = function () { editor(byId(b.dataset.edit)); }; });
    root.querySelectorAll('[data-onoff]').forEach(function (b) {
      b.onclick = function () { var a = byId(b.dataset.onoff); A.api('POST', '/accounts/' + a.id + '/enabled', { enabled: !a.enabled }).then(load).catch(A.fail); };
    });
    root.querySelectorAll('[data-remove]').forEach(function (b) {
      b.onclick = function () {
        var a = byId(b.dataset.remove);
        A.dialog('Remove "' + a.name + '"?', '<p class="small">This removes the connection and its stored secret from VishAi. <b>Nothing in Azure changes.</b> Jobs that use it must be removed first; the audit history is kept.</p>' +
          '<label class="form-label small" for="rm-c">Type <b>' + esc(a.name) + '</b> to confirm</label><input id="rm-c" class="form-control form-control-sm" autocomplete="off">',
          [{ label: 'Cancel' }, { label: 'Remove connection', cls: 'btn-danger', onClick: function (close) { return A.api('POST', '/accounts/' + a.id + '/remove', { confirm: A.val('rm-c') }).then(function () { close(); A.msg('Connection removed.', 'success'); load(); }); } }]);
      };
    });
  }

  function showTest(r) {
    if (!r.ok) { A.msg('Connection failed: ' + r.error, 'danger'); return; }
    A.msg('Connected to ' + r.account + ': ' + [r.performanceTier, r.redundancy, r.accountKind].filter(Boolean).join(', ') + ', ' + r.containers + ' container(s)' + (r.softDelete === false ? '. Warning: blob soft delete is off.' : '.') + (r.notes && r.notes.length ? ' ' + r.notes.join(' ') : ''), r.softDelete === false ? 'warning' : 'success');
  }

  function rolesHtml(sel) {
    var chosen = (sel || '').split(',').map(function (s) { return s.trim(); }).filter(Boolean);
    if (!roles || !roles.length) return '<div class="azs-note">No custom roles exist; every role with Azure Storage rights can use the account.</div>';
    return roles.map(function (r, i) { return '<label class="form-check form-check-inline small"><input class="form-check-input" type="checkbox" data-role value="' + esc(r) + '"' + (chosen.indexOf(r) >= 0 ? ' checked' : '') + '> ' + esc(r) + '</label>'; }).join('') +
      '<div class="azs-note">None ticked = every role with Azure Storage rights. Administrators can always use it.</div>';
  }

  function editor(a) {
    var go = function () {
      var kind = a ? a.authKind : 'ConnectionString';
      var html = (a ? '' : '<p class="small text-muted mb-2">Three steps: choose how to sign in, paste the details, test. Nothing is saved until the test passes or you save anyway.</p>') +
        '<div class="mb-2"><div class="form-label small fw-semibold">1. How does VishAi sign in?</div><div class="azs-choice">' + KINDS.map(function (k) {
          return '<label><input type="radio" name="ak" value="' + k.k + '"' + (k.k === kind ? ' checked' : '') + '><b>' + esc(k.t) + '</b><div class="azs-note">' + esc(k.d) + '</div></label>';
        }).join('') + '</div></div>' +
        '<div class="form-label small fw-semibold mt-3">2. Details</div><div class="row g-2">' +
        '<div class="col-sm-6"><label class="form-label small" for="ac-name">Name in VishAi</label><input id="ac-name" class="form-control form-control-sm" maxlength="100" value="' + esc(a ? a.name : '') + '" placeholder="Production backups"></div>' +
        '<div class="col-sm-6" data-for="AccountKey Sas ServicePrincipal ManagedIdentity"><label class="form-label small" for="ac-acct">Storage account name</label><input id="ac-acct" class="form-control form-control-sm" value="' + esc(a ? a.accountName || '' : '') + '" placeholder="mystorageaccount" autocomplete="off"></div>' +
        '<div class="col-12" data-for="ConnectionString AccountKey Sas ServicePrincipal"><label class="form-label small" for="ac-secret" id="ac-secret-l"></label><textarea id="ac-secret" class="form-control form-control-sm font-monospace" rows="2" autocomplete="off" spellcheck="false" placeholder="' + (a ? 'Leave empty to keep the stored secret; paste a new one to rotate it' : '') + '"></textarea>' +
        (a && a.secretHint ? '<div class="azs-note">Stored: ' + esc(a.secretHint) + ' (set ' + esc(A.ago(a.secretUpdatedUtc)) + ')</div>' : '') + '</div>' +
        '<div class="col-sm-6" data-for="ServicePrincipal"><label class="form-label small" for="ac-tenant">Tenant id</label><input id="ac-tenant" class="form-control form-control-sm" value="' + esc(a ? a.tenantId || '' : '') + '"></div>' +
        '<div class="col-sm-6" data-for="ServicePrincipal ManagedIdentity"><label class="form-label small" for="ac-client">Client id <span class="text-muted" data-for="ManagedIdentity">(user-assigned identity only)</span></label><input id="ac-client" class="form-control form-control-sm" value="' + esc(a ? a.clientId || '' : '') + '"></div>' +
        '<div class="col-12 azs-adv" data-for="AccountKey Sas ServicePrincipal ManagedIdentity"><label class="form-label small" for="ac-ep">Custom blob endpoint (optional: sovereign clouds, private endpoints, the storage emulator)</label><input id="ac-ep" class="form-control form-control-sm" value="' + esc(a ? a.endpoint || '' : '') + '" placeholder="https://name.blob.core.windows.net"></div>' +
        '</div><details class="mt-3"' + (a ? ' open' : '') + '><summary class="small fw-semibold">Labels and access (optional)</summary><div class="row g-2 mt-1">' +
        ['subscription:Subscription', 'resourceGroup:Resource group', 'region:Region', 'environment:Environment (Production, Test…)'].map(function (p) {
          var f = p.split(':'); return '<div class="col-sm-6"><label class="form-label small" for="ac-' + f[0] + '">' + esc(f[1]) + '</label><input id="ac-' + f[0] + '" class="form-control form-control-sm" value="' + esc(a ? a[f[0]] || '' : '') + '"></div>';
        }).join('') + '<div class="col-12"><div class="form-label small">Which custom roles may use it</div><div id="ac-roles">' + rolesHtml(a && a.allowedRoles) + '</div></div></div></details>' +
        '<div id="ac-test" class="small mt-2"></div>';
      var d = A.dialog(a ? 'Edit "' + a.name + '"' : 'Connect a storage account', html, [
        { label: 'Cancel' },
        { label: '3. Test connection', cls: 'btn-outline-primary', onClick: function () {
          var out = document.getElementById('ac-test'); out.innerHTML = '<span class="text-muted">Testing…</span>';
          var b = body();
          var p = a && !b.secret && b.authKind === a.authKind ? A.api('POST', '/accounts/' + a.id + '/test') : A.api('POST', '/accounts/test', b);
          return p.then(function (r) {
            out.innerHTML = r.ok ? '<div class="alert alert-success py-2 mb-0">✔ Connected to <b>' + esc(r.account) + '</b>: ' + esc([r.performanceTier, r.redundancy, r.accountKind].filter(Boolean).join(', ')) + ', ' + r.containers + ' container(s).' +
              (r.softDelete === false ? '<br>▲ Blob soft delete is off: deleted files cannot be recovered. Consider turning it on in Azure.' : '') + (r.canCreateLinks ? '' : '<br>Links (SAS) cannot be created with this sign-in.') + (r.notes || []).map(function (n) { return '<br><span class="text-muted">' + esc(n) + '</span>'; }).join('') + '</div>'
              : '<div class="alert alert-danger py-2 mb-0">✖ ' + esc(r.error) + '</div>';
          });
        } },
        { label: a ? 'Save' : 'Save account', cls: 'btn-primary', onClick: function (close) {
          return A.api('POST', a ? '/accounts/' + a.id : '/accounts', body()).then(function (saved) {
            close(); A.msg('Saved "' + saved.name + '". Testing it…', 'success');
            return A.api('POST', '/accounts/' + saved.id + '/test').then(showTest).catch(A.fail).then(load);
          });
        } }
      ], true);
      function kindNow() { var c = d.body.querySelector('input[name=ak]:checked'); return c ? c.value : 'ConnectionString'; }
      function show() {
        var k = kindNow();
        d.body.querySelectorAll('[data-for]').forEach(function (el) { el.hidden = el.dataset.for.split(' ').indexOf(k) < 0; });
        document.getElementById('ac-secret-l').textContent = SECRET[k] || 'Secret';
      }
      function body() {
        var r = []; d.body.querySelectorAll('[data-role]:checked').forEach(function (c) { r.push(c.value); });
        return { name: A.val('ac-name'), authKind: kindNow(), secret: A.val('ac-secret'), accountName: A.val('ac-acct'), endpoint: A.val('ac-ep'), tenantId: A.val('ac-tenant'), clientId: A.val('ac-client'),
          subscription: A.val('ac-subscription'), resourceGroup: A.val('ac-resourceGroup'), region: A.val('ac-region'), environment: A.val('ac-environment'), allowedRoles: r.join(', '), enabled: a ? a.enabled : true };
      }
      d.body.querySelectorAll('input[name=ak]').forEach(function (r) { r.onchange = show; });
      show();
    };
    if (roles) go(); else A.api('GET', '/roles').then(function (r) { roles = r; }).catch(function () { roles = []; }).then(go);
  }

  load().then(function () { if (/[?&]new=1/.test(location.search) && A.CAN.admin) editor(null); });
})();
