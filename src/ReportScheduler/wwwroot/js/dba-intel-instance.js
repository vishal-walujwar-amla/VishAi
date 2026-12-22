/* DBA Intelligence: one connection (overview, backups, disk, findings, capabilities, settings). */
(function () {
  'use strict';
  var D = window.VADba; if (!D) return;
  var esc = D.esc, $ = D.$, api = D.api, chip = D.chip, sevChip = D.sevChip, box = D.box, toast = D.toast;

  D.pages.instance = function (root) {
    var id = D.param('id'), tab = D.param('tab') || 'overview', data = null, selDb = null, occFilter = { kind: '', problems: true }, timer = null;
    var BASE_TABS = [['overview', 'Overview'], ['backups', 'Backups'], ['disk', 'Disk']];
    function tabs() { var x = D.instanceTabs || {}; return BASE_TABS.concat(Object.keys(x).filter(function (k) { return !x[k].visible || x[k].visible(data); }).map(function (k) { return [k, x[k].label]; })).concat([['findings', 'Findings'], ['capabilities', 'Capability matrix'], ['settings', 'Settings']]); }

    function tick() { if (!document.hidden && !document.querySelector('.modal.show') && tab !== 'settings') load(); else timer = setTimeout(tick, 30000); }
    async function load(keepTimer) {
      try { data = await api('GET', '/targets/' + encodeURIComponent(id)); }
      catch (e) { root.innerHTML = '<div class="p-3">' + box('danger', esc(e.message)) + '<a href="/Dba">← DBA Intelligence</a></div>'; return; }
      draw();
      if (!keepTimer) { clearTimeout(timer); timer = setTimeout(tick, 30000); }
    }

    function draw() {
      var d = data, st = d.status;
      root.innerHTML = '<div class="small"><a href="/Dba">← DBA Intelligence</a></div>' +
        '<div class="d-flex flex-wrap justify-content-between align-items-start gap-2 mb-2"><div><h3 class="mb-1">' + esc(d.name) + '</h3><div>' + chip(st.status) + ' <span class="text-muted small ms-2">' +
        esc(d.info ? d.info.platformLabel : 'Not discovered yet') + (d.info && d.info.productVersion ? ' · ' + esc(d.info.productVersion) : '') + ' · ' + esc(d.profile.environment) + (d.profile.customer ? ' · ' + esc(d.profile.customer) : '') + '</span></div>' +
        (st.reasons && st.reasons.length && st.status !== 'Healthy' ? '<div class="dba-reason mt-1">' + st.reasons.map(esc).join(' · ') + '</div>' : '') + '</div>' +
        '<div class="d-flex gap-2">' + (D.isOp() && d.profile.monitoringEnabled ? '<button class="btn btn-outline-primary btn-sm" id="i-run">Run all checks now</button>' : '') + '</div></div>' +
        '<ul class="nav nav-tabs dba-tabs mb-3">' + tabs().map(function (t) { return '<li class="nav-item"><a class="nav-link ' + (tab === t[0] ? 'active' : '') + '" data-tab="' + t[0] + '">' + t[1] + (t[0] === 'findings' && d.findings.length ? ' <span class="badge text-bg-secondary">' + d.findings.length + '</span>' : '') + '</a></li>'; }).join('') + '</ul><div id="i-tab"></div>';
      var el = $('#i-tab', root);
      var extra = (D.instanceTabs || {})[tab];
      if (extra) { extra.render(el, { id: id, data: data, reload: function () { return load(true); } }); return; }
      ({ overview: overview, backups: backups, disk: disk, findings: findings, capabilities: caps, settings: settings }[tab] || overview)(el);
    }

    // ------------------------------------------------------------------ overview
    function overview(el) {
      var d = data, st = d.status, az = isAzDb();
      el.innerHTML = (!d.profile.monitoringEnabled ? box('info', 'Monitoring is switched off for this connection, so nothing is collected. ' + (D.isAdmin() ? 'Switch it on in <a data-go="settings" href="#">Settings</a>. Monitoring only reads from the server.' : 'Ask an administrator to switch it on.')) : '') +
        '<div class="row g-3"><div class="col-lg-8"><div class="card"><div class="p-3 pb-0 fw-semibold">Collectors</div><div class="table-responsive"><table class="table table-sm align-middle mb-0"><thead><tr><th>Collector</th><th>State</th><th>Last run</th><th>Last good data</th><th>Every</th><th></th></tr></thead><tbody>' +
        (st.collectors.length ? st.collectors.map(function (c) {
          return '<tr><td><b>' + esc(({ availability: 'Availability', inventory: 'Inventory & capabilities', backup_history: az ? 'Backups (Azure automated)' : 'Backup history', disk: az ? 'Database space' : 'Disk volumes' })[c.collector] || c.collector) + '</b>' + (c.note ? '<div class="small text-muted">' + esc(c.note) + '</div>' : '') + (c.error && c.state !== 'Ok' ? '<div class="small text-danger">' + esc(c.error) + '</div>' : '') + '</td>' +
            '<td>' + chip(c.state) + '</td><td class="small">' + (c.lastRunUtc ? esc(D.ago(c.lastRunUtc)) : '—') + '</td><td class="small">' + (c.lastOkUtc ? esc(D.ago(c.lastOkUtc)) : '—') + '</td><td class="small">' + esc(D.dur(Math.round(c.intervalSeconds / 60)) || c.intervalSeconds + ' s') + '</td>' +
            '<td class="text-end">' + (D.isOp() && d.profile.monitoringEnabled && c.applicable && c.state !== 'Unsupported' ? '<button class="btn btn-sm btn-outline-secondary py-0" data-run="' + esc(c.collector) + '">Run now</button>' : '') + '</td></tr>';
        }).join('') : '<tr><td colspan="6" class="text-muted p-3">Nothing has run yet.</td></tr>') + '</tbody></table></div></div>' +
        '<div class="card p-3 mt-3"><div class="fw-semibold mb-2">Open incidents</div>' + (d.incidents.filter(function (i) { return i.status !== 'Resolved'; }).length ? d.incidents.filter(function (i) { return i.status !== 'Resolved'; }).map(function (i) {
          return '<div class="d-flex justify-content-between align-items-center border-top py-2"><div>' + sevChip(i.severity) + ' <a href="/Dba/Incident?id=' + i.id + '" class="ms-1 fw-semibold text-decoration-none">' + esc(i.title) + '</a>' + (i.databaseName ? ' <span class="text-muted small">' + esc(i.databaseName) + '</span>' : '') + '</div><div>' + chip(i.status) + '</div></div>';
        }).join('') : '<div class="text-muted small">None.</div>') + '</div></div>' +
        '<div class="col-lg-4"><div class="card p-3 mb-3"><div class="fw-semibold mb-2">Clocks</div>' + D.clocks(d.times) + '</div>' +
        (d.info ? '<div class="card p-3"><div class="fw-semibold mb-2">This connection</div><table class="table table-sm mb-0"><tr><td class="text-muted">Platform</td><td>' + esc(d.info.platformLabel) + '</td></tr>' + (d.info.edition ? '<tr><td class="text-muted">Edition</td><td>' + esc(d.info.edition) + '</td></tr>' : '') +
          (d.info.serviceTier ? '<tr><td class="text-muted">Tier</td><td>' + esc(d.info.serviceTier) + (d.info.serviceObjective ? ' · ' + esc(d.info.serviceObjective) : '') + (d.info.elasticPool ? ' · pool ' + esc(d.info.elasticPool) : '') + '</td></tr>' : '') +
          (d.info.cpuCount ? '<tr><td class="text-muted">CPU / memory</td><td>' + d.info.cpuCount + ' cores · ' + D.gb((d.info.memoryMb || 0) / 1024) + '</td></tr>' : '') + '<tr><td class="text-muted">Availability groups</td><td>' + (d.info.isHadrEnabled ? 'Enabled' : 'Not enabled') + '</td></tr><tr><td class="text-muted">Discovered</td><td>' + esc(D.ago(d.info.discoveredUtc)) + '</td></tr></table></div>' : '') + '</div></div>';
    }

    // Azure SQL Database (single, pool, Hyperscale): backups are the service's, "disk" is database space.
    function isAzDb() { return !!(data && data.info && /^(AzureSqlDatabase|ElasticPool|Hyperscale)$/.test(data.info.platformClass)); }

    // ------------------------------------------------------------------ backups
    function backups(el) {
      var d = data, b = d.backups;
      if (!d.info) { el.innerHTML = box('info', 'Run discovery first.'); return; }
      if (!d.profile.monitoringEnabled) { el.innerHTML = box('info', 'Monitoring is off.'); return; }
      if (!b) { var c = d.status.collectors.find(function (x) { return x.collector === 'backup_history'; }); el.innerHTML = '<div class="card p-4"><h6>Backups are not checked on this platform</h6><div class="text-muted">' + esc((c && c.note) || 'Not supported on this platform.') + '</div></div>'; return; }
      if (!b.available) { el.innerHTML = box('info', esc(b.note)); return; }
      var dbs = b.databases;
      el.innerHTML = (b.stale ? box('warning', '<b>This data is stale.</b> Backup history was last collected ' + esc(D.ago(b.collectedUtc)) + '. The verdicts below are not current.') : '') + (!b.complete ? box('warning', 'Backup evidence is partial (for example running backups or job outcomes could not be read), so verdicts cannot be Healthy with full confidence.') : '') +
        (isAzDb() ? '<div class="small text-muted mb-2">Azure SQL Database backs itself up: a full backup every week, a differential every 12–24 hours and a log backup every 5–10 minutes. Below is the newest of each that Azure lists (<code>sys.dm_database_backups</code>), collected ' + esc(D.ago(b.collectedUtc)) + '. A log backup older than an hour, or a full backup older than 8 days, is reported.</div>' :
        '<div class="small text-muted mb-2">History collected ' + esc(D.ago(b.collectedUtc)) + (b.horizonUtc ? ' · msdb remembers back to ' + esc(D.utc(b.horizonUtc)) : '') + '. Media accessibility and restore tests are not measured by msdb history: a successful backup or a running one proves nothing about whether it can be restored. <b>RESTORE VERIFYONLY</b> is not a restore test.</div>') +
        '<div class="card mb-3"><div class="table-responsive"><table class="table table-sm table-hover align-middle mb-0"><thead><tr><th>Database</th><th>Verdict</th><th>Recovery</th><th>Schedule</th><th>Log chain</th><th>Diff base</th><th>Latest full / diff / log</th><th>Verification</th></tr></thead><tbody>' +
        dbs.map(function (x) {
          var fr = {}; (x.freshness || []).forEach(function (f) { fr[f.kind] = f; });
          function fcell(k) { var f = fr[k]; if (!f) return '<span class="text-muted">—</span>'; return f.never ? '<span class="text-danger">never</span>' : '<span class="' + (f.alertBreached ? 'text-danger' : f.breached ? 'text-warning' : '') + '">' + esc(D.dur(f.ageMinutes)) + '</span>'; }
          return '<tr style="cursor:pointer" data-db="' + esc(x.name) + '" class="' + (selDb === x.name ? 'table-active' : '') + '"><td><b>' + esc(x.name) + '</b>' + (x.isSystem ? ' <span class="badge text-bg-light border">system</span>' : '') + (!x.included ? ' <span class="badge text-bg-light border">excluded</span>' : '') + '</td>' +
            '<td>' + (x.applicable ? chip(x.verdict) : chip('NotApplicable')) + (x.applicable && x.issues.length ? '<div class="dba-reason">' + x.issues.slice(0, 2).map(function (i) { return esc(i.title); }).join(' · ') + '</div>' : '') + (!x.applicable ? '<div class="dba-reason">' + esc(x.notApplicableReason) + '</div>' : '') + '</td>' +
            '<td class="small">' + esc(x.recoveryModel || '') + '<div class="text-muted">' + esc(x.state) + '</div></td><td>' + (x.applicable ? chip(x.schedule) : '') + '</td><td>' + (x.applicable ? chip(x.chain) : '') + '</td><td>' + (x.applicable ? chip(x.diffBase) : '') + '</td>' +
            '<td class="small text-nowrap">' + (x.applicable ? fcell('Full') + ' / ' + fcell('Differential') + ' / ' + fcell('Log') : '') + '</td><td>' + (x.applicable ? chip(x.verification) : '') + '</td></tr>';
        }).join('') + '</tbody></table></div></div><div id="b-detail">' + (selDb ? '<div class="p-3 text-muted">Loading…</div>' : '<div class="text-muted small">Select a database to see every expected backup, when it was due and whether it happened.</div>') + '</div>';
      if (selDb) loadOcc();
    }
    async function loadOcc() {
      var el = $('#b-detail', root); if (!el) return;
      try {
        var r = await api('GET', '/targets/' + id + '/backups?' + D.qs({ database: selDb, kind: occFilter.kind, problemsOnly: occFilter.problems ? 'true' : '', take: 400 }));
        if (!r.applicable) { el.innerHTML = box('info', esc(r.reason || 'Not applicable.')); return; }
        var azb = isAzDb();
        el.innerHTML = (azb ? '' : '<div class="card"><div class="p-3 pb-2 d-flex flex-wrap gap-2 align-items-center justify-content-between"><div class="fw-semibold">' + esc(selDb) + ' · expected backups <span class="text-muted small">(schedule zone: ' + esc(r.scheduleZone) + ')</span></div>' +
          '<div class="d-flex gap-2 align-items-center"><select id="o-kind" class="form-select form-select-sm w-auto"><option value="">All types</option><option ' + (occFilter.kind === 'Full' ? 'selected' : '') + '>Full</option><option ' + (occFilter.kind === 'Differential' ? 'selected' : '') + '>Differential</option><option ' + (occFilter.kind === 'Log' ? 'selected' : '') + '>Log</option></select>' +
          '<div class="form-check form-switch mb-0"><input class="form-check-input" type="checkbox" id="o-prob" ' + (occFilter.problems ? 'checked' : '') + '><label class="form-check-label small" for="o-prob">Problems only</label></div><button class="btn btn-outline-secondary btn-sm" data-exp="gaps">Export gaps</button></div></div>' +
          '<div class="px-3 small text-muted">Each row is one expected backup. Missed ones stay listed after a later backup succeeds: the recovery point in between is still gone. Times: SQL Server clock, the backup schedule\'s zone, UTC and your own.</div>' +
          '<div class="table-responsive"><table class="table table-sm align-middle mb-0"><thead><tr><th>Type</th><th>Due (SQL Server)</th><th>Due (schedule)</th><th>Due (UTC)</th><th>Your time</th><th>Status</th><th>Finished (SQL Server)</th><th>Note</th></tr></thead><tbody>' +
          (r.occurrences.length ? r.occurrences.map(function (o) {
            var bad = o.status === 'Missed' || o.status === 'Failed' || o.status === 'Overdue';
            return '<tr class="' + (bad ? 'dba-occ-bad' : o.status === 'CompletedLate' ? 'dba-occ-late' : '') + '"><td>' + esc(o.kind) + '</td><td class="small text-nowrap">' + esc(o.scheduledServer) + '</td><td class="small text-nowrap">' + esc(o.scheduledSchedule) + '</td><td class="small text-nowrap">' + esc(D.utc(o.scheduledUtc)) + '</td><td class="small text-nowrap">' + esc(D.local(o.scheduledUtc)) + '</td>' +
              '<td>' + chip(o.status) + (o.delayMinutes ? '<div class="small text-muted">' + o.delayMinutes + ' min late</div>' : '') + '</td><td class="small text-nowrap">' + esc(o.completedServer || '') + '</td><td class="small">' + esc(o.evidence || '') + '</td></tr>';
          }).join('') : '<tr><td colspan="8" class="p-3 text-muted">' + (occFilter.problems ? 'No problems in the look-back window.' : 'No occurrences.') + '</td></tr>') + '</tbody></table></div></div>') +
          '<div class="card mt-3"><div class="p-3 pb-2 fw-semibold">' + (azb ? 'Azure\'s automated backups of ' + esc(selDb) : 'Most recent backups recorded in msdb') + '</div><div class="table-responsive"><table class="table table-sm mb-0"><thead><tr><th>Type</th><th>Finished (UTC)</th><th>Size</th><th>Copy-only</th><th>Checksum</th><th>Encrypted</th><th>Damaged</th><th>Device</th></tr></thead><tbody>' +
          r.recent.map(function (x) { return '<tr><td>' + ({ D: 'Full', I: 'Differential', L: 'Log' }[x.type] || esc(x.type)) + '</td><td class="small text-nowrap">' + esc(D.utc(x.finishUtc)) + '</td><td class="small">' + (x.sizeBytes ? D.gb(x.sizeBytes / 1073741824) : '') + '</td><td>' + (x.isCopyOnly ? 'yes' : '') + '</td><td>' + (x.hasChecksum ? 'yes' : '') + '</td><td>' + (x.isEncrypted ? 'yes' : '') + '</td><td>' + (x.isDamaged ? '<span class="text-danger">yes</span>' : '') + '</td><td class="small">' + esc(x.deviceType || '') + '</td></tr>'; }).join('') + '</tbody></table></div></div>';
      } catch (e) { el.innerHTML = box('danger', esc(e.message)); }
    }

    // ------------------------------------------------------------------ disk
    function spark(h) {
      if (!h || h.length < 2) return '';
      var w = 160, hgt = 34, max = 100, pts = h.map(function (p, i) { return (i / (h.length - 1) * w).toFixed(1) + ',' + (hgt - p.used / max * hgt).toFixed(1); }).join(' ');
      return '<svg width="' + w + '" height="' + hgt + '" viewBox="0 0 ' + w + ' ' + hgt + '" aria-label="usage history"><polyline fill="none" stroke="#6366f1" stroke-width="1.6" points="' + pts + '"/></svg>';
    }
    function disk(el) {
      var d = data, v = d.volumes;
      if (!d.info) { el.innerHTML = box('info', 'Run discovery first.'); return; }
      if (!v) { var c = d.status.collectors.find(function (x) { return x.collector === 'disk'; }); el.innerHTML = '<div class="card p-4"><h6>Host disk is not checked on this platform</h6><div class="text-muted">' + esc((c && c.note) || 'Not supported on this platform.') + '</div></div>'; return; }
      if (!v.length) { el.innerHTML = box('info', 'No volume data has been collected yet.'); return; }
      var az = isAzDb();
      el.innerHTML = '<div class="d-flex justify-content-between align-items-center mb-2"><div class="small text-muted">' + (az ? 'Azure SQL Database has no disk to watch: each bar is a database\'s data space against its maximum size. When it reaches the maximum, writes fail.' : 'Only volumes that hold database files are visible to SQL Server. A volume that holds only backups is not observed here: see the findings tab for coverage.') + '</div><button class="btn btn-outline-secondary btn-sm" data-exp="volumes">Export</button></div><div class="row g-3">' +
        v.map(function (x) {
          var col = x.severity === 'Emergency' || x.severity === 'Critical' ? '#dc2626' : x.severity === 'Warning' ? '#ea8a0c' : '#16a34a';
          var r = x.roles || {};
          return '<div class="col-lg-6"><div class="dba-vol"><div class="d-flex justify-content-between"><div class="fw-semibold">' + esc(x.mount) + (r.label ? ' <span class="text-muted small">' + esc(r.label) + '</span>' : '') + '</div><div>' + (x.severity === 'Info' ? chip('Healthy') : chip(x.status, x.severity)) + '</div></div>' +
            '<div class="dba-bar my-2"><span style="width:' + Math.min(100, x.usedPct) + '%;background:' + col + '"></span><i class="mark" style="left:70%" title="Warning 70%"></i><i class="mark" style="left:85%" title="Critical 85%"></i><i class="mark" style="left:95%" title="Emergency 95%"></i></div>' +
            '<div class="d-flex justify-content-between small"><span><b>' + x.usedPct.toFixed(1) + '%</b> used</span><span>' + D.gb(x.freeGb) + ' free of ' + D.gb(x.totalGb) + '</span></div>' +
            '<div class="d-flex justify-content-between align-items-end mt-2"><div class="small text-muted">' + (x.daysToFull != null ? 'Growth ' + x.growthGbPerDay.toFixed(2) + ' GB/day · full in about <b>' + Math.round(x.daysToFull) + ' days</b>' : esc(x.forecastNote || '')) + '<div>' +
            (r.kind === 'azure-database' ? (r.noMaximum ? 'No fixed maximum size (Hyperscale). ' : '') + 'Data used ' + D.gb(r.dataUsedGb) + ' · allocated ' + D.gb(r.dataAllocatedGb) + ' · log ' + D.gb(r.logAllocatedGb) : '') +
            (r.dataGb != null ? 'Allocated: data ' + D.gb(r.dataGb) + ' · log ' + D.gb(r.logGb) + ' · tempdb ' + D.gb(r.tempdbGb) + ' · ' + r.databases + ' db(s)' : '') + '</div><div>Sampled ' + esc(D.ago(x.collectedUtc)) + '</div></div>' + spark(x.history) + '</div></div></div>';
        }).join('') + '</div>';
    }

    // ------------------------------------------------------------------ findings
    function findings(el) {
      var f = data.findings;
      el.innerHTML = !f.length ? '<div class="card p-4 text-center text-muted">No open findings.</div>' : f.map(function (x) {
        return '<details class="card mb-2"><summary class="p-3" style="cursor:pointer">' + sevChip(x.severity) + ' ' + chip(x.status) + ' <b class="ms-1">' + esc(x.title) + '</b> <span class="text-muted small ms-1">' + esc(x.ruleId) + (x.databaseName ? ' · ' + esc(x.databaseName) : '') + ' · since ' + esc(D.ago(x.firstSeenUtc)) + '</span>' +
          (x.incidentId ? ' <a href="/Dba/Incident?id=' + x.incidentId + '" class="small ms-2">incident</a>' : '') + '<div class="small text-muted mt-1">' + esc(x.summary || '') + '</div></summary><div class="px-3 pb-3" data-finding="' + x.id + '"><div class="small text-muted">Open the incident for the full recommendation.</div></div></details>';
      }).join('');
    }

    // ------------------------------------------------------------------ capabilities
    function caps(el) {
      var c = data.capabilities;
      el.innerHTML = '<div class="small text-muted mb-2">What this connection can and cannot be checked for, and exactly why. Collectors only run what is supported. Permission scripts are for you to review and run; this product never runs them.</div>' +
        (!c.length ? box('info', 'Discovery has not run yet.') : '<div class="card"><div class="table-responsive"><table class="table table-sm align-middle mb-0"><thead><tr><th>Capability</th><th>Status</th><th>Detail</th><th>Checked</th></tr></thead><tbody>' + c.map(function (x) {
          return '<tr><td><b>' + esc(x.label) + '</b></td><td>' + chip(x.status) + '</td><td class="small">' + esc(x.detail || '') + (x.remediation && x.status === 'PermissionMissing' ? '<div class="mt-2"><div class="small text-muted">Minimum permission (review before running):</div><div class="dba-script">' + esc(x.remediation) + '</div></div>' : '') + '</td><td class="small text-muted">' + esc(D.ago(x.checkedUtc)) + '</td></tr>';
        }).join('') + '</tbody></table></div></div>') +
        (c.some(function (x) { return x.status === 'PermissionMissing'; }) ? '<div class="mt-3 small">Complete least-privilege scripts for every platform are in the <code>sql/dba</code> folder of the product.</div>' : '');
    }

    // ------------------------------------------------------------------ settings
    function settings(el) {
      var p = data.profile, ro = !D.isAdmin();
      var zones = (Intl.supportedValuesOf ? Intl.supportedValuesOf('timeZone') : []);
      el.innerHTML = (ro ? box('info', 'Only an administrator can change these settings.') : '') +
        '<datalist id="tzlist">' + zones.map(function (z) { return '<option value="' + esc(z) + '">'; }).join('') + '</datalist>' +
        '<div class="card p-3"><div class="row g-3"><div class="col-12"><div class="form-check form-switch"><input class="form-check-input" type="checkbox" id="s-on" ' + (p.monitoringEnabled ? 'checked' : '') + (ro ? ' disabled' : '') + '><label class="form-check-label fw-semibold" for="s-on">Monitor this connection</label></div><div class="dba-help">Collectors read from the server only (DMVs, msdb history, volume statistics). Nothing is changed on it. Off by default.</div></div>' +
        field('s-env', 'Environment', '<select id="s-env" class="form-select form-select-sm" ' + (ro ? 'disabled' : '') + '>' + ['Production', 'Staging', 'Test', 'Development', 'DR'].map(function (e) { return '<option ' + (p.environment === e ? 'selected' : '') + '>' + e + '</option>'; }).join('') + '</select>', 'Non-production Critical findings are routed as Warning.') +
        field('s-dep', 'Deployment', '<select id="s-dep" class="form-select form-select-sm" ' + (ro ? 'disabled' : '') + '><option value="">Detect automatically</option><option value="AzureVm" ' + (p.deploymentOverride === 'AzureVm' ? 'selected' : '') + '>SQL Server on an Azure VM</option><option value="OnPremSqlServer" ' + (p.deploymentOverride === 'OnPremSqlServer' ? 'selected' : '') + '>SQL Server on-premises</option></select>', 'A SQL Server in an Azure VM cannot be told apart from on-premises automatically.') +
        field('s-cust', 'Customer', inp('s-cust', p.customer, ro)) + field('s-reg', 'Region', inp('s-reg', p.region, ro)) + field('s-app', 'Application', inp('s-app', p.application, ro)) +
        field('s-pool', 'Collector pool', inp('s-pool', p.collectorPool || 'default', ro), 'Which collector workers serve this connection. A worker only claims connections in the pools it was started with, so a worker next to servers behind a firewall can have its own pool (see Collectors).') +
        field('s-szone', 'SQL Server time zone', inp('s-szone', p.serverTimeZoneId, ro, 'tzlist'), 'The zone msdb\'s backup times are written in. Set it so backup times stay right across daylight-saving changes.') +
        field('s-zone', 'Backup schedule time zone', inp('s-zone', p.scheduleTimeZoneId, ro, 'tzlist'), 'The zone the backup schedule is written in. Empty = the SQL Server\'s zone.') +
        field('s-inc', 'Only these databases', inp('s-inc', p.includeDatabases, ro), 'Patterns with *, comma separated. Empty = all.') + field('s-exc', 'Exclude databases', inp('s-exc', p.excludeDatabases, ro), 'For example ReportServer*, rsvr_*') +
        '<div class="col-12"><label class="form-label small mb-1" for="s-notes">Notes</label><textarea id="s-notes" class="form-control form-control-sm" rows="2" ' + (ro ? 'disabled' : '') + '>' + esc(p.notes || '') + '</textarea></div>' +
        (ro ? '' : '<div class="col-12"><button class="btn btn-primary" id="s-save">Save</button> <span class="small text-muted ms-2">Policies (backup schedule, disk thresholds, alerting) are edited in <a href="/Dba/Policies?targetId=' + id + '">Policies</a>.</span></div>') + '</div></div>';
      function inp(i, v, r, list) { return '<input id="' + i + '" class="form-control form-control-sm" value="' + esc(v || '') + '" ' + (r ? 'disabled' : '') + (list ? ' list="' + list + '"' : '') + '>'; }
      function field(i, l, ctl, help) { return '<div class="col-md-6"><label class="form-label small mb-1" for="' + i + '">' + l + '</label>' + ctl + (help ? '<div class="dba-help">' + esc(help) + '</div>' : '') + '</div>'; }
    }

    // ------------------------------------------------------------------ events
    root.addEventListener('click', async function (e) {
      var t = e.target.closest('[data-tab]'); if (t) { tab = t.getAttribute('data-tab'); history.replaceState(null, '', '?id=' + id + '&tab=' + tab); draw(); return; }
      var g = e.target.closest('[data-go]'); if (g) { e.preventDefault(); tab = g.getAttribute('data-go'); draw(); return; }
      var dbRow = e.target.closest('[data-db]'); if (dbRow) { selDb = dbRow.getAttribute('data-db'); draw(); return; }
      var x = e.target.closest('[data-exp]'); if (x) { D.download(x.getAttribute('data-exp'), 'csv', id); return; }
      var run = e.target.closest('[data-run]') || e.target.closest('#i-run');
      if (run) {
        var which = run.id === 'i-run' ? 'all' : run.getAttribute('data-run'); run.disabled = true; var old = run.textContent; run.textContent = 'Running…';
        try { var r = await api('POST', '/targets/' + id + '/collect', { collector: which }); var bad = r.runs.filter(function (z) { return z.status === 'Failed' || z.status === 'PermissionMissing'; }); toast(bad.length ? 'Done, with problems: ' + bad.map(function (z) { return z.collector + ' ' + z.status; }).join(', ') : 'Done.', bad.length ? 'warning' : 'success'); }
        catch (err) { toast(err.message, 'danger'); }
        run.disabled = false; run.textContent = old; load(true); return;
      }
      if (e.target.id === 's-save') {
        var body = { monitoringEnabled: $('#s-on', root).checked, environment: $('#s-env', root).value, deploymentOverride: $('#s-dep', root).value, customer: $('#s-cust', root).value, region: $('#s-reg', root).value, application: $('#s-app', root).value,
          collectorPool: $('#s-pool', root).value, serverTimeZoneId: $('#s-szone', root).value, scheduleTimeZoneId: $('#s-zone', root).value, includeDatabases: $('#s-inc', root).value, excludeDatabases: $('#s-exc', root).value, notes: $('#s-notes', root).value };
        e.target.disabled = true;
        try { await api('PUT', '/targets/' + id + '/profile', body); toast('Saved.' + (body.monitoringEnabled && !data.profile.monitoringEnabled ? ' Discovery starts within a minute.' : '')); await load(true); }
        catch (err) { toast(err.message, 'danger'); }
        e.target.disabled = false;
      }
    });
    root.addEventListener('change', function (e) {
      if (e.target.id === 'o-kind') { occFilter.kind = e.target.value; loadOcc(); }
      if (e.target.id === 'o-prob') { occFilter.problems = e.target.checked; loadOcc(); }
    });
    load();
  };
})();
