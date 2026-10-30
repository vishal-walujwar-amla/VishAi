/* DBA Intelligence: shared helpers, dashboard, incidents. Other page scripts register into window.VADba.pages. */
(function () {
  'use strict';
  var HDR = { 'X-VishAi-Request': '1' };
  var LABEL = { PermissionMissing: 'Permission missing', MaintenanceSuppressed: 'Maintenance', NotMonitored: 'Not monitored', DeadLetter: 'Dead letter', NeverRun: 'Not run yet', NotApplicable: 'N/A', CompletedLate: 'Completed late', BrokenHistorical: 'Broken (older)', PartiallyCompliant: 'Partly compliant', NonCompliant: 'Non-compliant', Superseded: 'Newer full exists', NotChecked: 'Not checked', NotCollected: 'Not collected', ChecksumRecorded: 'Checksum recorded', NoChecksum: 'No checksum', NoLogBackups: 'No log backups' };

  function esc(s) { return String(s == null ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function $(sel, root) { return (root || document).querySelector(sel); }
  function $all(sel, root) { return Array.prototype.slice.call((root || document).querySelectorAll(sel)); }
  function qs(o) { return Object.keys(o).filter(function (k) { return o[k] !== undefined && o[k] !== null && o[k] !== ''; }).map(function (k) { return encodeURIComponent(k) + '=' + encodeURIComponent(o[k]); }).join('&'); }
  function param(name) { return new URLSearchParams(location.search).get(name); }

  async function api(method, path, body) {
    var o = { method: method, credentials: 'same-origin', headers: Object.assign({}, HDR) };
    if (body !== undefined) { o.headers['Content-Type'] = 'application/json'; o.body = JSON.stringify(body); }
    var r = await fetch('/api/dba' + path, o), j = null;
    try { j = await r.json(); } catch (e) { /* not JSON */ }
    if (!r.ok) throw new Error((j && j.error) || ('Request failed (' + r.status + ')'));
    return j;
  }
  var role = (window.VA && window.VA.role) || 'Viewer';
  function isAdmin() { return role === 'Admin'; }
  function isOp() { return role === 'Admin' || role === 'Operator'; }

  function label(s) { return LABEL[s] || s; }
  function chip(s, text) { return s ? '<span class="dst dst-' + esc(String(s).replace(/[^A-Za-z]/g, '')) + '">' + esc(text || label(s)) + '</span>' : ''; }
  function sevChip(s) { return chip(s === 'Emergency' ? 'Critical' : s, s); }
  function box(kind, html) { return '<div class="alert alert-' + kind + ' small mb-2">' + html + '</div>'; }
  function toast(msg, kind) {
    var host = $('#dba-toasts'); if (!host) { host = document.createElement('div'); host.id = 'dba-toasts'; host.style.cssText = 'position:fixed;right:1rem;bottom:1rem;z-index:2000;display:flex;flex-direction:column;gap:.5rem'; document.body.appendChild(host); }
    var t = document.createElement('div'); t.className = 'alert alert-' + (kind || 'success') + ' shadow small mb-0'; t.textContent = msg; host.appendChild(t); setTimeout(function () { t.remove(); }, kind === 'danger' ? 8000 : 3500);
  }
  function local(iso) { // the viewer's own clock, with its zone
    if (!iso) return '';
    var d = new Date(iso); if (isNaN(d)) return esc(iso);
    return d.toLocaleString(undefined, { year: 'numeric', month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', hour12: false }) + ' ' + (Intl.DateTimeFormat().resolvedOptions().timeZone || '');
  }
  function utc(iso) { return iso ? String(iso).replace('T', ' ').slice(0, 16) + ' UTC' : ''; }
  function ago(iso) {
    if (!iso) return 'never'; var s = Math.max(0, (Date.now() - Date.parse(iso)) / 1000);
    return s < 90 ? 'just now' : s < 5400 ? Math.round(s / 60) + ' min ago' : s < 172800 ? Math.round(s / 3600) + ' h ago' : Math.round(s / 86400) + ' d ago';
  }
  function dur(min) { return min == null ? '' : min < 90 ? min + ' min' : min < 2880 ? (min / 60).toFixed(1) + ' h' : Math.round(min / 1440) + ' d'; }
  function gb(v) { return v == null ? '' : v >= 1024 ? (v / 1024).toFixed(2) + ' TB' : Number(v).toFixed(1) + ' GB'; }

  function modal(title, bodyHtml, buttons, size) {
    var el = document.createElement('div'); el.className = 'modal fade'; el.tabIndex = -1;
    el.innerHTML = '<div class="modal-dialog modal-dialog-scrollable ' + (size || '') + '"><div class="modal-content"><div class="modal-header"><h5 class="modal-title">' + esc(title) + '</h5><button type="button" class="btn-close" data-bs-dismiss="modal"></button></div>' +
      '<div class="modal-body">' + bodyHtml + '</div><div class="modal-footer"></div></div></div>';
    document.body.appendChild(el);
    var m = new bootstrap.Modal(el); var foot = $('.modal-footer', el);
    (buttons || [{ text: 'Close', cls: 'btn-outline-secondary' }]).forEach(function (b) {
      var btn = document.createElement('button'); btn.type = 'button'; btn.className = 'btn ' + (b.cls || 'btn-primary'); btn.textContent = b.text;
      btn.addEventListener('click', async function () {
        if (!b.onClick) { m.hide(); return; }
        btn.disabled = true; var err = $('.dba-modal-err', el); if (err) err.remove();
        try { var keep = await b.onClick(el); if (!keep) m.hide(); }
        catch (e) { var d = document.createElement('div'); d.className = 'alert alert-danger small dba-modal-err'; d.textContent = e.message; $('.modal-body', el).prepend(d); }
        finally { btn.disabled = false; }
      });
      foot.appendChild(btn);
    });
    el.addEventListener('hidden.bs.modal', function () { m.dispose(); el.remove(); });
    m.show(); return { el: el, hide: function () { m.hide(); } };
  }

  /** Server / schedule / UTC / your own clock, side by side: one glance shows whether two numbers are the same moment. */
  function clocks(t) {
    if (!t) return '';
    return '<div class="dba-clock"><b>UTC</b><span>' + esc(utc(t.utc)) + '</span><b>SQL Server</b><span>' + esc(t.server) + '</span><b>Schedule</b><span>' + esc(t.schedule) + '</span><b>This computer</b><span>' + esc(t.machine) + '</span><b>Your browser</b><span>' + esc(local(t.utc)) + '</span></div>' +
      (t.warning ? '<div class="dba-banner warning mt-2">' + esc(t.warning) + '</div>' : '');
  }

  function download(what, fmt, targetId) { location.href = '/api/dba/export?' + qs({ what: what, format: fmt, targetId: targetId }); }

  var pages = {};
  window.VADba = { api: api, esc: esc, $: $, $all: $all, qs: qs, param: param, chip: chip, sevChip: sevChip, label: label, box: box, toast: toast, local: local, utc: utc, ago: ago, dur: dur, gb: gb, modal: modal, clocks: clocks,
    isAdmin: isAdmin, isOp: isOp, download: download, pages: pages };

  // ================================================================= dashboard
  pages.dashboard = function (root) {
    var state = { status: '', env: '', q: '', monitored: '' }, data = null, timer = null;
    root.innerHTML = '<div class="d-flex flex-wrap justify-content-between align-items-start gap-2 mb-3"><div><h3 class="mb-0">🩺 DBA Intelligence</h3>' +
      '<div class="text-muted small">Every SQL Server, from rules rather than guesses. A server is Healthy only when its data is fresh and complete and nothing is open: missing permissions, stale data and unreachable servers each have their own state.</div></div>' +
      '<div class="d-flex flex-wrap gap-2"><a class="btn btn-outline-primary btn-sm" href="/Dba/Incidents">Incidents</a><a class="btn btn-outline-primary btn-sm" href="/Dba/Recommendations">Recommendations</a><a class="btn btn-outline-secondary btn-sm" href="/Dba/Collectors">Collectors</a>' + (isAdmin() ? '<a class="btn btn-outline-secondary btn-sm" href="/Dba/Policies">Policies</a>' : '') +
      (isOp() ? '<a class="btn btn-outline-secondary btn-sm" href="/Dba/Notifications">Notifications</a>' : '') + '<a class="btn btn-outline-secondary btn-sm" href="/Dba/Maintenance">Maintenance</a><a class="btn btn-outline-secondary btn-sm" href="/Dba/Rules">Rule catalog</a>' +
      '<div class="btn-group btn-group-sm"><button class="btn btn-outline-secondary dropdown-toggle" data-bs-toggle="dropdown">Export</button><ul class="dropdown-menu dropdown-menu-end">' +
      '<li><a class="dropdown-item" data-exp="incidents:csv">Incidents (CSV)</a></li><li><a class="dropdown-item" data-exp="incidents:xlsx">Incidents (Excel)</a></li><li><a class="dropdown-item" data-exp="findings:csv">Open findings (CSV)</a></li>' +
      '<li><a class="dropdown-item" data-exp="gaps:csv">Backup gaps (CSV)</a></li><li><a class="dropdown-item" data-exp="volumes:csv">Disk volumes (CSV)</a></li></ul></div></div></div>' +
      '<div id="d-banners"></div><div class="dba-kpis mb-3" id="d-kpis"></div>' +
      '<div class="card p-2 mb-3"><div class="d-flex flex-wrap gap-2 align-items-center"><input id="d-q" class="form-control form-control-sm w-auto" placeholder="Search server, customer, application" style="min-width:240px">' +
      '<select id="d-env" class="form-select form-select-sm w-auto"><option value="">All environments</option><option>Production</option><option>Staging</option><option>Test</option><option>Development</option><option>DR</option></select>' +
      '<select id="d-mon" class="form-select form-select-sm w-auto"><option value="">Monitored or not</option><option value="true">Monitored</option><option value="false">Not monitored</option></select>' +
      '<span class="small text-muted ms-auto" id="d-count"></span></div></div><div class="card"><div id="d-body"><div class="p-3 text-muted">Loading…</div></div></div>';

    function kpi(key, n, text) { return '<button class="dba-kpi ' + (state.status === key ? 'on' : '') + '" data-status="' + esc(key) + '"><div class="n">' + n + '</div><div class="l">' + esc(text) + '</div></button>'; }
    function render() {
      var s = data.summary.byStatus || {}, inc = data.incidents;
      $('#d-banners', root).innerHTML = (data.banners || []).map(function (b) { return '<div class="dba-banner ' + esc(b.kind) + ' mb-2">' + esc(b.text) + '</div>'; }).join('');
      $('#d-kpis', root).innerHTML = kpi('', data.summary.total, 'All connections') + kpi('Healthy', s.Healthy || 0, 'Healthy') + kpi('Warning', s.Warning || 0, 'Warning') + kpi('Critical', s.Critical || 0, 'Critical') +
        kpi('Unreachable', s.Unreachable || 0, 'Unreachable') + kpi('Stale', s.Stale || 0, 'Stale data') + kpi('PermissionMissing', s.PermissionMissing || 0, 'Permission missing') + kpi('Unknown', s.Unknown || 0, 'Unknown') +
        kpi('MaintenanceSuppressed', s.MaintenanceSuppressed || 0, 'In maintenance') + kpi('NotMonitored', s.NotMonitored || 0, 'Not monitored') +
        '<a class="dba-kpi text-decoration-none text-reset" href="/Dba/Incidents"><div class="n ' + (inc.critical ? 'text-danger' : '') + '">' + inc.open + '</div><div class="l">Open incidents' + (inc.critical ? ' · ' + inc.critical + ' critical' : '') + '</div></a>' +
        (isOp() ? '<a class="dba-kpi text-decoration-none text-reset" href="/Dba/Notifications"><div class="n ' + ((data.outbox.failed + data.outbox.deadLetter) ? 'text-danger' : '') + '">' + (data.outbox.failed + data.outbox.deadLetter) + '</div><div class="l">Failed notifications</div></a>' : '');
      var rows = data.targets.filter(function (t) {
        return (!state.status || t.status === state.status) && (!state.env || t.environment === state.env) && (state.monitored === '' || String(t.monitored) === state.monitored) &&
          (!state.q || (t.name + ' ' + (t.group || '')).toLowerCase().indexOf(state.q.toLowerCase()) >= 0);
      });
      $('#d-count', root).textContent = rows.length + ' of ' + data.targets.length + ' · updated ' + new Date().toLocaleTimeString();
      $('#d-body', root).innerHTML = !rows.length ? '<div class="p-4 text-center text-muted">No connections match.</div>' :
        '<div class="table-responsive"><table class="table table-hover align-middle mb-0"><thead><tr><th>Server</th><th>Environment</th><th>Platform</th><th>Status</th><th>Open incidents</th><th></th></tr></thead><tbody>' +
        rows.map(function (t) {
          return '<tr><td><a class="fw-semibold text-decoration-none" href="/Dba/Instance?id=' + t.id + '">' + esc(t.name) + '</a>' + (t.group ? '<div class="small text-muted">' + esc(t.group) + '</div>' : '') + '</td>' +
            '<td>' + esc(t.environment) + '</td><td class="small">' + esc(t.platformLabel || (t.monitored ? 'Discovering…' : '')) + '</td>' +
            '<td>' + chip(t.status) + (t.reasons && t.reasons.length ? '<div class="dba-reason mt-1">' + t.reasons.map(esc).join(' · ') + '</div>' : '') + '</td>' +
            '<td>' + (t.openIncidents ? '<a href="/Dba/Incidents?targetId=' + t.id + '">' + t.openIncidents + '</a> ' + sevChip(t.worstSeverity) : '<span class="text-muted">0</span>') + '</td>' +
            '<td class="text-end"><a class="btn btn-sm btn-outline-primary py-0" href="/Dba/Instance?id=' + t.id + '">' + (t.monitored ? 'Open' : (isAdmin() ? 'Set up' : 'Details')) + '</a></td></tr>';
        }).join('') + '</tbody></table></div>';
    }
    async function load() {
      try { data = await api('GET', '/overview'); render(); }
      catch (e) { $('#d-body', root).innerHTML = '<div class="p-3">' + box('danger', esc(e.message)) + '</div>'; }
      clearTimeout(timer); timer = setTimeout(load, 30000);
    }
    root.addEventListener('click', function (e) {
      var k = e.target.closest('[data-status]'); if (k) { state.status = k.getAttribute('data-status'); render(); return; }
      var x = e.target.closest('[data-exp]'); if (x) { var p = x.getAttribute('data-exp').split(':'); download(p[0], p[1]); }
    });
    root.addEventListener('input', function (e) { if (e.target.id === 'd-q') { state.q = e.target.value; if (data) render(); } });
    root.addEventListener('change', function (e) { if (e.target.id === 'd-env') state.env = e.target.value; if (e.target.id === 'd-mon') state.monitored = e.target.value; if (data) render(); });
    load();
  };

  // ================================================================= incidents list
  pages.incidents = function (root) {
    var f = { status: 'active', severity: '', q: '', targetId: param('targetId') || '', page: 1 }, timer = null;
    root.innerHTML = '<div class="mb-3"><div class="small"><a href="/Dba">← DBA Intelligence</a></div><h3 class="mb-0">🚨 Incidents</h3><div class="text-muted small">One incident per problem: one per volume, one per database and backup type. It opens when a rule holds, escalates if nobody acknowledges it, and resolves itself when the condition clears.</div></div>' +
      '<div class="card p-2 mb-3"><div class="d-flex flex-wrap gap-2 align-items-center"><div class="btn-group btn-group-sm" id="i-state"></div>' +
      '<select id="i-sev" class="form-select form-select-sm w-auto"><option value="">All severities</option><option>Emergency</option><option>Critical</option><option>Warning</option></select>' +
      '<input id="i-q" class="form-control form-control-sm w-auto" placeholder="Search title or database"><span class="small text-muted ms-auto" id="i-count"></span>' +
      '<div class="btn-group btn-group-sm"><button class="btn btn-outline-secondary" data-exp="incidents:csv">CSV</button><button class="btn btn-outline-secondary" data-exp="incidents:xlsx">Excel</button></div></div></div>' +
      '<div class="card"><div id="i-body"><div class="p-3 text-muted">Loading…</div></div></div><div class="d-flex justify-content-between align-items-center mt-2"><div id="i-pager" class="small"></div></div>';
    var states = [['active', 'Open'], ['Acknowledged', 'Acknowledged'], ['Suppressed', 'Suppressed'], ['resolved', 'Resolved'], ['all', 'All']];
    function btns() { $('#i-state', root).innerHTML = states.map(function (s) { return '<button class="btn btn-outline-secondary ' + (f.status === s[0] ? 'active' : '') + '" data-st="' + s[0] + '">' + s[1] + '</button>'; }).join(''); }
    async function load() {
      btns();
      try {
        var d = await api('GET', '/incidents?' + qs({ status: f.status, severity: f.severity, q: f.q, targetId: f.targetId, page: f.page, pageSize: 50 }));
        $('#i-count', root).textContent = d.total + ' incident(s)';
        $('#i-body', root).innerHTML = !d.items.length ? '<div class="p-4 text-center text-muted">Nothing here. ' + (f.status === 'active' ? 'No open incidents.' : '') + '</div>' :
          '<div class="table-responsive"><table class="table table-hover align-middle mb-0"><thead><tr><th>Severity</th><th>Incident</th><th>Server</th><th>Opened</th><th>Last seen</th><th>Status</th></tr></thead><tbody>' +
          d.items.map(function (i) {
            return '<tr style="cursor:pointer" data-open="' + i.id + '"><td>' + sevChip(i.severity) + '</td><td><b>' + esc(i.title) + '</b><div class="small text-muted">' + esc(i.ruleId) + (i.databaseName ? ' · ' + esc(i.databaseName) : '') + (i.gapCount > 1 ? ' · ' + i.gapCount + ' related findings' : '') + '</div></td>' +
              '<td><a href="/Dba/Instance?id=' + i.targetId + '" onclick="event.stopPropagation()">' + esc(i.target) + '</a></td><td class="small text-nowrap">' + esc(utc(i.openedUtc)) + '<div class="text-muted">' + esc(ago(i.openedUtc)) + '</div></td><td class="small">' + esc(ago(i.lastSeenUtc)) + '</td>' +
              '<td>' + chip(i.status) + (i.ackedBy ? '<div class="small text-muted">by ' + esc(i.ackedBy) + '</div>' : '') + (i.suppressionReason ? '<div class="small text-muted">' + esc(i.suppressionReason) + '</div>' : '') + '</td></tr>';
          }).join('') + '</tbody></table></div>';
        var pages_ = Math.max(1, Math.ceil(d.total / d.pageSize));
        $('#i-pager', root).innerHTML = pages_ > 1 ? 'Page ' + d.page + ' of ' + pages_ + ' <button class="btn btn-sm btn-outline-secondary py-0 ms-2" data-pg="-1" ' + (d.page <= 1 ? 'disabled' : '') + '>Prev</button> <button class="btn btn-sm btn-outline-secondary py-0" data-pg="1" ' + (d.page >= pages_ ? 'disabled' : '') + '>Next</button>' : '';
      } catch (e) { $('#i-body', root).innerHTML = '<div class="p-3">' + box('danger', esc(e.message)) + '</div>'; }
      clearTimeout(timer); timer = setTimeout(load, 20000);
    }
    root.addEventListener('click', function (e) {
      var s = e.target.closest('[data-st]'); if (s) { f.status = s.getAttribute('data-st'); f.page = 1; load(); return; }
      var o = e.target.closest('[data-open]'); if (o) { location.href = '/Dba/Incident?id=' + o.getAttribute('data-open'); return; }
      var p = e.target.closest('[data-pg]'); if (p) { f.page += Number(p.getAttribute('data-pg')); load(); return; }
      var x = e.target.closest('[data-exp]'); if (x) { var a = x.getAttribute('data-exp').split(':'); download(a[0], a[1], f.targetId || undefined); }
    });
    root.addEventListener('change', function (e) { if (e.target.id === 'i-sev') { f.severity = e.target.value; f.page = 1; load(); } });
    var qt = null; root.addEventListener('input', function (e) { if (e.target.id === 'i-q') { clearTimeout(qt); qt = setTimeout(function () { f.q = e.target.value; f.page = 1; load(); }, 300); } });
    load();
  };

  // ================================================================= recommendation contract
  function contract(d) {
    if (!d) return '<div class="text-muted small">No detail was recorded.</div>';
    function list(a) { return a && a.length ? '<ul class="mb-0 ps-3">' + a.map(function (x) { return '<li>' + esc(x) + '</li>'; }).join('') + '</ul>' : '<span class="text-muted">None</span>'; }
    var obs = d.observed && Object.keys(d.observed).length ? '<table class="table table-sm mb-0 w-auto">' + Object.keys(d.observed).map(function (k) { return '<tr><td class="text-muted pe-3">' + esc(k) + '</td><td>' + esc(d.observed[k]) + '</td></tr>'; }).join('') + '</table>' : '<span class="text-muted">None</span>';
    return '<dl class="dba-contract mb-0"><dt>Rule</dt><dd>' + esc(d.ruleId) + ' · version ' + d.ruleVersion + ' · ' + esc(d.title) + '</dd>' +
      '<dt>Affected object</dt><dd>' + esc(d.affectedObject) + '</dd><dt>Severity · confidence</dt><dd>' + sevChip(d.severity) + ' · ' + esc(d.confidence) + ' confidence · evidence ' + esc((d.completeness || '').toLowerCase()) + '</dd>' +
      '<dt>Observed (measured)</dt><dd>' + obs + '</dd><dt>Window · source</dt><dd>' + esc(d.observationWindow) + ' · ' + esc(d.source) + '</dd>' +
      (d.policyDeviation ? '<dt>Policy</dt><dd>' + esc(d.policyDeviation) + '</dd>' : '') +
      '<dt>Impact</dt><dd>' + esc(d.impact) + '</dd><dt>Evidence</dt><dd>' + list(d.evidence) + '</dd><dt>Inference (reasoning, not measured)</dt><dd>' + list(d.inference) + '</dd>' +
      '<dt>Recommended action</dt><dd>' + esc(d.action) + '</dd><dt>Alternatives</dt><dd>' + list(d.alternatives) + '</dd><dt>Expected benefit</dt><dd>' + esc(d.expectedBenefit) + '</dd>' +
      '<dt>Risks</dt><dd>' + list(d.risks) + '</dd><dt>Prerequisites</dt><dd>' + list(d.prerequisites) + '</dd><dt>Permissions needed</dt><dd>' + esc(d.requiredPermissions) + '</dd><dt>Applies to</dt><dd>' + esc(d.applicability) + '</dd>' +
      '<dt>How to confirm it is fixed</dt><dd>' + esc(d.validation) + '</dd><dt>Rollback</dt><dd>' + esc(d.rollback) + '</dd>' +
      (d.reviewScript ? '<dt>Script for review (never run by this product)</dt><dd><div class="dba-script">' + esc(d.reviewScript) + '</div></dd>' : '') +
      (d.referenceUrl ? '<dt>Microsoft documentation</dt><dd><a href="' + esc(d.referenceUrl) + '" target="_blank" rel="noopener noreferrer">' + esc(d.referenceUrl) + '</a></dd>' : '') + '</dl>';
  }
  window.VADba.contract = contract;

  // ================================================================= incident detail
  pages.incident = function (root) {
    var id = param('id');
    async function load() {
      var i;
      try { i = await api('GET', '/incidents/' + encodeURIComponent(id)); } catch (e) { root.innerHTML = '<div class="p-3">' + box('danger', esc(e.message)) + '<a href="/Dba/Incidents">← Incidents</a></div>'; return; }
      var active = i.status !== 'Resolved';
      root.innerHTML = '<div class="small"><a href="/Dba/Incidents">← Incidents</a></div>' +
        '<div class="d-flex flex-wrap justify-content-between align-items-start gap-2 mb-3"><div><h3 class="mb-1">' + esc(i.title) + '</h3><div>' + sevChip(i.severity) + ' ' + chip(i.status) + ' <span class="text-muted small ms-2">' + esc(i.ruleId) + ' · <a href="/Dba/Instance?id=' + i.targetId + '">' + esc(i.target) + '</a>' + (i.databaseName ? ' · ' + esc(i.databaseName) : '') + '</span></div></div>' +
        '<div class="d-flex gap-2">' + (isOp() && active && i.status !== 'Acknowledged' ? '<button class="btn btn-primary btn-sm" id="x-ack">Acknowledge</button>' : '') + (isOp() && active ? '<button class="btn btn-outline-secondary btn-sm" id="x-sup">Accept for a while…</button>' : '') + (isOp() ? '<button class="btn btn-outline-secondary btn-sm" id="x-com">Add comment</button>' : '') + '</div></div>' +
        '<div class="row g-3"><div class="col-lg-7"><div class="card p-3"><h6>Why and what to do</h6>' + contract(i.detail) + '</div>' +
        (i.findings && i.findings.length > 1 ? '<div class="card p-3 mt-3"><h6>All findings behind this incident</h6>' + i.findings.map(function (f) { return '<details class="mb-2"><summary>' + sevChip(f.severity) + ' <b>' + esc(f.title) + '</b> ' + chip(f.status) + (f.active ? '' : ' <span class="text-muted small">cleared</span>') + '</summary><div class="mt-2">' + contract(f.detail) + '</div></details>'; }).join('') + '</div>' : '') + '</div>' +
        '<div class="col-lg-5"><div class="card p-3 mb-3"><h6>Facts</h6><table class="table table-sm mb-0"><tr><td class="text-muted">Opened</td><td>' + esc(utc(i.openedUtc)) + '<div class="small text-muted">' + esc(local(i.openedUtc)) + '</div></td></tr><tr><td class="text-muted">Last seen</td><td>' + esc(ago(i.lastSeenUtc)) + '</td></tr>' +
        (i.resolvedUtc ? '<tr><td class="text-muted">Resolved</td><td>' + esc(utc(i.resolvedUtc)) + '</td></tr>' : '') + (i.ackedBy ? '<tr><td class="text-muted">Acknowledged</td><td>' + esc(i.ackedBy) + ' ' + esc(ago(i.ackedUtc)) + '</td></tr>' : '') +
        '<tr><td class="text-muted">Escalation level</td><td>' + i.escalationLevel + '</td></tr>' + (i.suppressedUntilUtc ? '<tr><td class="text-muted">Suppressed until</td><td>' + esc(utc(i.suppressedUntilUtc)) + '<div class="small text-muted">' + esc(i.suppressionReason || '') + '</div></td></tr>' : '') + '</table></div>' +
        '<div class="card p-3 mb-3"><h6>Timeline</h6><div class="dba-timeline">' + i.events.map(function (e) { return '<div class="ev"><div class="small"><b>' + esc(e.kind) + '</b>' + (e.by ? ' · ' + esc(e.by) : '') + ' <span class="text-muted">' + esc(utc(e.atUtc)) + '</span></div>' + (e.text ? '<div class="small">' + esc(e.text) + '</div>' : '') + '</div>'; }).join('') + '</div></div>' +
        (i.notifications ? '<div class="card p-3"><h6>Notifications</h6>' + (i.notifications.length ? '<table class="table table-sm mb-0"><tbody>' + i.notifications.map(function (n) { return '<tr><td>' + esc(n.kind) + '</td><td>' + chip(n.status) + '</td><td class="small text-muted">' + esc(n.attempts) + ' attempt(s)' + (n.lastError ? '<div class="text-danger">' + esc(n.lastError) + '</div>' : '') + '</td></tr>'; }).join('') + '</tbody></table>' : '<div class="small text-muted">None sent.</div>') + '</div>' : '') + '</div></div>';

      function act(path, body, ok) { return api('POST', '/incidents/' + id + path, body).then(function () { toast(ok); load(); }); }
      var ack = $('#x-ack', root); if (ack) ack.onclick = function () { modal('Acknowledge', '<label class="form-label small">Comment (optional)</label><textarea id="m-c" class="form-control" rows="3" placeholder="What are you doing about it?"></textarea>', [{ text: 'Cancel', cls: 'btn-outline-secondary' }, { text: 'Acknowledge', onClick: function (el) { return act('/ack', { comment: $('#m-c', el).value }, 'Acknowledged.').then(function () { return false; }); } }]); };
      var com = $('#x-com', root); if (com) com.onclick = function () { modal('Add a comment', '<textarea id="m-c" class="form-control" rows="4"></textarea>', [{ text: 'Cancel', cls: 'btn-outline-secondary' }, { text: 'Add', onClick: function (el) { return act('/comment', { text: $('#m-c', el).value }, 'Comment added.').then(function () { return false; }); } }]); };
      var sup = $('#x-sup', root); if (sup) sup.onclick = function () {
        var d = new Date(Date.now() + 86400000); var v = new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 16);
        modal('Accept this problem for a while', '<p class="small text-muted">Alerts for this server, database and rule stop until the time below. It ends by itself, needs a reason, and is recorded in the audit log.</p><label class="form-label small">Until (your local time)</label><input id="m-u" type="datetime-local" class="form-control mb-2" value="' + v + '"><label class="form-label small">Reason</label><input id="m-r" class="form-control" placeholder="e.g. Known issue, ticket 1234">',
          [{ text: 'Cancel', cls: 'btn-outline-secondary' }, { text: 'Accept', onClick: function (el) { var u = new Date($('#m-u', el).value); if (isNaN(u)) throw new Error('Choose when it ends.'); return act('/suppress', { untilUtc: u.toISOString(), reason: $('#m-r', el).value }, 'Suppressed until ' + u.toLocaleString() + '.').then(function () { return false; }); } }]);
      };
    }
    load();
  };

  document.addEventListener('DOMContentLoaded', function () {
    var root = document.getElementById('dba-root'); if (!root) return;
    var key = root.getAttribute('data-dba-page'); var fn = pages[key];
    if (fn) { try { fn(root); } catch (e) { root.innerHTML = '<div class="p-3">' + box('danger', esc(e.message)) + '</div>'; console.error(e); } }
  });
})();
