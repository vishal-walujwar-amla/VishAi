/* Site24x7 page: the collected report, history, export / e-mail, and the connection form. Needs monitor.js (VAMon helpers). */
(function () {
  'use strict';
  var M = window.VAMon, esc = M.esc, api = M.api, $ = M.$;
  var root = document.querySelector('[data-mon-page="site24x7"]'); if (!root) return;
  var admin = root.getAttribute('data-admin') === '1' || (window.VA && window.VA.role === 'Admin');
  var modalEl = null, modal = null, current = null, filter = { q: '', status: '' };

  var COLORS = { Up: 'text-bg-success', Down: 'text-bg-danger', Critical: 'text-bg-danger', Trouble: 'text-bg-warning', Suspended: 'text-bg-secondary', Maintenance: 'text-bg-info', Unknown: 'text-bg-secondary' };
  function when(iso) { return iso ? new Date(iso + (/Z|[+-]\d\d:?\d\d$/.test(iso) ? '' : 'Z')).toLocaleString() : ''; }
  function pct(v) { return v === null || v === undefined ? '–' : Number(v).toFixed(3).replace(/\.?0+$/, '') + '%'; }
  function msg(html) { $('#s7-msg', root).innerHTML = html || ''; }

  function tiles(r) {
    var card = function (l, v, cls) { return '<div class="col-6 col-md"><div class="card p-3 h-100"><div class="small text-muted">' + l + '</div><div class="fs-3 fw-bold ' + (cls || '') + '">' + v + '</div></div></div>'; };
    return '<div class="row g-3 mb-3">' + card('Monitors', r.monitors.length) + card('Up', r.up, 'text-success') + card('Down', r.down, r.down ? 'text-danger' : '') + card('Trouble', r.trouble, r.trouble ? 'text-warning' : '') +
      card('Avg availability', r.avgAvailability === null || r.avgAvailability === undefined ? '–' : pct(r.avgAvailability), r.avgAvailability !== null && r.avgAvailability < 99.9 ? 'text-warning' : 'text-success') + '</div>';
  }

  function table(r) {
    var q = filter.q.toLowerCase();
    var rows = r.monitors.filter(function (m) { return (!filter.status || (filter.status === 'Down' ? (m.status === 'Down' || m.status === 'Critical') : m.status === filter.status)) && (!q || (m.name + ' ' + m.type + ' ' + (m.group || '')).toLowerCase().indexOf(q) >= 0); });
    var h = '<div class="d-flex flex-wrap gap-2 align-items-center mb-2"><input id="s7-q" class="form-control form-control-sm" style="width:220px" placeholder="Search monitors…" value="' + esc(filter.q) + '">' +
      ['', 'Down', 'Trouble', 'Up'].map(function (s) { return '<span class="chip' + (filter.status === s ? ' on' : '') + '" data-status="' + s + '">' + (s || 'All') + '</span>'; }).join('') + '<span class="small text-muted ms-auto">' + rows.length + ' of ' + r.monitors.length + '</span></div>';
    h += '<div class="card"><div class="table-responsive"><table class="table table-sm align-middle mb-0"><thead><tr><th>Monitor</th><th>Type</th><th>Status</th><th>Availability</th><th>Outages</th><th>Downtime</th><th>Avg response</th><th></th></tr></thead><tbody>' +
      (rows.length ? rows.sort(function (a, b) { return (b.status === 'Down' || b.status === 'Critical') - (a.status === 'Down' || a.status === 'Critical') || (a.availability === null ? 101 : a.availability) - (b.availability === null ? 101 : b.availability); }).map(function (m) {
        return '<tr><td><a href="#" class="fw-bold text-decoration-none" data-raw="' + esc(m.id) + '">' + esc(m.name || m.id) + '</a>' + (m.group ? '<div class="small text-muted">' + esc(m.group) + '</div>' : '') + (m.error ? '<div class="small text-danger" title="' + esc(m.error) + '">summary failed</div>' : '') + '</td><td class="small">' + esc(m.type) + '</td>' +
          '<td><span class="badge ' + (COLORS[m.status] || 'text-bg-secondary') + '">' + esc(m.status) + '</span></td><td>' + pct(m.availability) + '</td><td>' + (m.outages === null || m.outages === undefined ? '–' : m.outages) + '</td><td class="small">' + esc(m.downtime || '–') + '</td>' +
          '<td>' + (m.responseMs === null || m.responseMs === undefined ? '–' : Math.round(m.responseMs) + ' ms') + '</td><td class="text-end"><button class="btn btn-sm btn-outline-secondary py-0 no-busy" data-raw="' + esc(m.id) + '">Full details</button></td></tr>';
      }).join('') : '<tr><td colspan="8" class="text-muted p-3">No monitors match.</td></tr>') + '</tbody></table></div></div>';
    return h;
  }

  function draw() {
    var body = $('#s7-body', root);
    if (!current || current.empty) { body.innerHTML = '<div class="card p-4 text-center"><div class="fs-5 mb-1">No Site24x7 report yet</div><div class="text-muted">' + (admin ? '<button class="btn btn-primary mt-2 no-busy" data-s7-go="settings">🔌 Connect Site24x7 (two minutes)</button>' : 'Ask an administrator to connect Site24x7.') + '</div></div>'; return; }
    var r = current.report;
    if (!current.ok || !r) { body.innerHTML = M.alertBox('danger', '<b>The last collection failed.</b> ' + esc(current.error || '')); return; }
    body.innerHTML = '<div class="small text-muted mb-2">' + esc(r.periodLabel) + ' · collected ' + esc(when(r.collectedUtc)) + '</div>' +
      (r.notes && r.notes.length ? M.alertBox('warning', r.notes.map(esc).join('<br>')) : '') + tiles(r) + table(r);
  }

  function actions() {
    $('#s7-actions', root).innerHTML = '<a class="btn btn-sm btn-outline-secondary" href="/api/monitor/site24x7/export.csv">⬇ CSV</a>' +
      (admin ? '<button class="btn btn-sm btn-outline-secondary no-busy" id="s7-email">✉ E-mail report</button><button class="btn btn-sm btn-primary no-busy" id="s7-collect">⟳ Collect now</button>' : '');
    if (!admin) $('#s7-settings-tab', root).style.display = 'none';
  }

  async function load(id) {
    try { current = await api('/site24x7/report' + (id ? '?id=' + id : '')); draw(); } catch (e) { $('#s7-body', root).innerHTML = M.alertBox('danger', esc(e.message)); }
  }

  async function history() {
    try {
      var rows = await api('/site24x7/history');
      $('#s7-hist', root).innerHTML = rows.length ? '<div class="table-responsive"><table class="table table-sm mb-0"><thead><tr><th>Collected</th><th>Period</th><th>Monitors</th><th>Down</th><th>Avg availability</th><th>Result</th><th></th></tr></thead><tbody>' + rows.map(function (x) {
        return '<tr><td>' + esc(when(x.collectedUtc)) + '</td><td>' + x.period + '</td><td>' + x.monitorCount + '</td><td class="' + (x.downCount ? 'text-danger' : '') + '">' + x.downCount + '</td><td>' + pct(x.avgAvailability) + '</td><td class="small">' + (x.ok ? '<span class="text-success">ok</span>' : '<span class="text-danger">failed</span>') + (x.error ? ' · ' + esc(x.error) : '') + '</td><td class="text-end"><button class="btn btn-sm btn-outline-secondary py-0 no-busy" data-open="' + x.id + '">Open</button> <a class="btn btn-sm btn-outline-secondary py-0" href="/api/monitor/site24x7/export.csv?id=' + x.id + '">CSV</a></td></tr>'; }).join('') + '</tbody></table></div>' : '<div class="p-3 text-muted">Nothing collected yet.</div>';
    } catch (e) { $('#s7-hist', root).innerHTML = '<div class="p-3">' + M.alertBox('danger', esc(e.message)) + '</div>'; }
  }

  var lastSettings = null;

  /** The setup: connect in one go (three boxes), then the schedule. */
  async function form() {
    if (!admin) return;
    var s = lastSettings = await api('/site24x7/settings');
    var dcOpts = '<option value="auto">Find it for me (recommended)</option>' + s.dataCenters.map(function (d) { return '<option value="' + esc(d.key) + '"' + (s.configured && d.key === s.dataCenter ? ' selected' : '') + '>' + esc(d.label) + '</option>'; }).join('');
    var sel = function (list, val, k, l) { return list.map(function (x) { return '<option value="' + esc(x[k]) + '"' + (String(x[k]) === String(val) ? ' selected' : '') + '>' + esc(x[l]) + '</option>'; }).join(''); };
    var dcLabel = (s.dataCenters.filter(function (d) { return d.key === s.dataCenter; })[0] || {}).label || s.dataCenter;

    var status = s.configured
      ? '<div class="alert alert-success d-flex flex-wrap align-items-center gap-2 mb-3"><b>✔ Connected</b><span>to Site24x7 (' + esc(dcLabel) + '), client ' + esc(s.clientId || '') + '. Secrets are stored encrypted.</span><span class="ms-auto d-flex gap-2"><button class="btn btn-sm btn-outline-secondary no-busy" id="f-test">Test again</button><button class="btn btn-sm btn-outline-danger no-busy" id="c-disc">Disconnect</button></span></div>'
      : '<div class="alert alert-secondary mb-3"><b>Not connected yet.</b> It takes about two minutes: follow the three steps below.</div>';

    var steps = '<div class="card p-3 mb-3"><div class="fw-semibold mb-2">' + (s.configured ? 'Reconnect or change the account' : 'Connect Site24x7') + '</div>' +
      '<ol class="s7-steps">' +
      '<li><b>Open the Zoho API Console</b> and sign in with the account that owns Site24x7. <a id="c-console" class="btn btn-sm btn-outline-primary ms-1" target="_blank" rel="noopener" href="' + esc(s.dataCenters[0].console) + '">Open API Console ↗</a> <span class="text-muted small">(your data center decides the address; the button follows your choice below, or try .com first)</span></li>' +
      '<li>Click <b>Add Client</b> → choose <b>Self Client</b> → <b>Create</b>. Then open the <b>Generate Code</b> tab and enter:<div class="s7-kv"><span>Scope</span><code id="c-scopes">' + esc(s.scopes) + '</code><button class="btn btn-sm btn-outline-secondary no-busy" id="c-copy">Copy</button></div>' +
      '<div class="s7-kv"><span>Time duration</span><code>10 minutes</code></div><div class="s7-kv"><span>Scope description</span><code>VishAi report</code></div>Click <b>Create</b> and copy the <b>code</b> it shows. Also open the <b>Client Secret</b> tab to copy the <b>Client ID</b> and <b>Client Secret</b>.</li>' +
      '<li><b>Paste them here</b> and press <b>Connect</b>. A code works once and only for a few minutes, so connect straight away. (A long-lived refresh token works too.)</li></ol>' +
      '<div class="row g-2"><div class="col-md-4"><label class="form-label small mb-1">Data center</label><select id="c-dc" class="form-select form-select-sm">' + dcOpts + '</select></div>' +
      '<div class="col-md-4"><label class="form-label small mb-1">Client ID</label><input id="c-id" class="form-control form-control-sm" autocomplete="off" spellcheck="false" placeholder="1000.XXXXXXXXXXXX…" value=""></div>' +
      '<div class="col-md-4"><label class="form-label small mb-1">Client Secret</label><input id="c-secret" type="password" class="form-control form-control-sm" autocomplete="new-password" spellcheck="false"></div>' +
      '<div class="col-12"><label class="form-label small mb-1">Code <span class="text-muted">(or refresh token)</span></label><input id="c-token" class="form-control form-control-sm" autocomplete="off" spellcheck="false" placeholder="1000.xxxxxxxxxxxxxxxx.xxxxxxxxxxxxxxxx"></div>' +
      '<div class="col-12 d-flex align-items-center gap-2"><button class="btn btn-primary no-busy" id="c-go">🔌 Connect</button><span class="small text-muted">Nothing is saved until the whole chain works.</span></div></div>' +
      '<div id="c-steps" class="mt-3"></div></div>';

    var sched = '<div class="card p-3"><div class="fw-semibold mb-2">Schedule and e-mail</div><div class="row g-3">' +
      '<div class="col-md-4"><label class="form-label small mb-1">Report period</label><select id="f-period" class="form-select form-select-sm">' + sel(s.periods, s.period, 'id', 'label') + '</select></div>' +
      '<div class="col-md-4"><label class="form-label small mb-1">Collect every (minutes)</label><input id="f-poll" type="number" min="5" max="1440" class="form-control form-control-sm" value="' + s.pollMinutes + '"></div>' +
      '<div class="col-md-4"><label class="form-label small mb-1">Report recipients (comma separated)</label><input id="f-mails" class="form-control form-control-sm" value="' + esc(s.reportEmails || '') + '" placeholder="dba@company.com, ops@company.com"></div>' +
      '<div class="col-12 d-flex flex-wrap gap-4"><div class="form-check form-switch"><input class="form-check-input" type="checkbox" id="f-enabled"' + (s.enabled ? ' checked' : '') + '><label class="form-check-label" for="f-enabled">Collect automatically</label></div>' +
      '<div class="form-check form-switch"><input class="form-check-input" type="checkbox" id="f-daily"' + (s.emailDaily ? ' checked' : '') + '><label class="form-check-label" for="f-daily">E-mail the report once a day (after 03:00 UTC)</label></div></div>' +
      '<div class="col-12"><button class="btn btn-primary btn-sm no-busy" id="f-save"' + (s.configured ? '' : ' disabled title="Connect first"') + '>Save schedule</button></div></div></div>';

    $('#s7-form', root).innerHTML = status + steps + sched;
    $('#c-dc', root).addEventListener('change', function () {
      var d = s.dataCenters.filter(function (x) { return x.key === this.value; }.bind(this))[0] || s.dataCenters[0];
      $('#c-console', root).href = d.console;
    });
  }

  function stepsHtml(r) {
    return '<div class="s7-log">' + r.steps.map(function (x) { return '<div class="s7-st ' + (x.ok ? 'ok' : 'bad') + '"><span>' + (x.ok ? '✔' : '✖') + '</span><div><b>' + esc(x.title) + '</b>' + (x.detail ? '<div class="small text-muted">' + esc(x.detail) + '</div>' : '') + '</div></div>'; }).join('') + '</div>' +
      '<div class="alert alert-' + (r.ok ? 'success' : 'danger') + ' mt-2 mb-0">' + esc(r.message) + '</div>';
  }

  async function connect(btn) {
    var box = $('#c-steps', root);
    var body = { dataCenter: $('#c-dc', root).value, clientId: $('#c-id', root).value, clientSecret: $('#c-secret', root).value, token: $('#c-token', root).value };
    btn.disabled = true; var t = btn.textContent; btn.innerHTML = '<span class="spinner-border spinner-border-sm"></span> Connecting…';
    box.innerHTML = '<div class="text-muted small">Talking to Zoho (it may try several data centers)…</div>';
    try {
      var r = await api('/site24x7/connect', body);
      box.innerHTML = stepsHtml(r);
      if (r.ok) { $('#c-secret', root).value = ''; $('#c-token', root).value = ''; setTimeout(function () { form(); load(); }, 1600); msg(M.alertBox('success', esc(r.message) + ' Press <b>Collect now</b> to fetch the first report.')); }
    } catch (e) { box.innerHTML = M.alertBox('danger', esc(e.message)); }
    btn.disabled = false; btn.textContent = t;
  }

  async function saveSchedule() {
    var s = lastSettings || await api('/site24x7/settings');
    await api('/site24x7/settings', {
      dataCenter: s.dataCenter, clientId: null, clientSecret: '', refreshToken: '',
      enabled: $('#f-enabled', root).checked, pollMinutes: Number($('#f-poll', root).value) || 60, period: Number($('#f-period', root).value), reportEmails: $('#f-mails', root).value, emailDaily: $('#f-daily', root).checked
    });
  }

  // ---------------------------------------------------------------- live detail: every report Site24x7 offers, shown as it comes
  function human(k) { return String(k).replace(/_/g, ' ').replace(/\b\w/g, function (c) { return c.toUpperCase(); }); }
  function scalar(v) { return v === null || v === undefined || typeof v !== 'object'; }
  function cell(k, v) {
    if (v === null || v === undefined || v === '') return '<span class="text-muted">–</span>';
    if (/^status$|_status$/.test(k) && /^-?\d+$/.test(String(v))) { var st = ({ '0': 'Down', '1': 'Up', '2': 'Trouble', '3': 'Critical', '5': 'Suspended', '7': 'Maintenance', '9': 'Unknown' })[String(v)] || v; return '<span class="badge ' + (COLORS[st] || 'text-bg-secondary') + '">' + esc(st) + '</span>'; }
    if (typeof v === 'string' && /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}/.test(v)) return esc(new Date(v).toLocaleString());
    if (typeof v === 'string' && /^https?:\/\//.test(v)) return '<span class="text-break">' + esc(v) + '</span>';
    return esc(String(v));
  }
  /** Numbers over time anywhere in a report (Site24x7 chart data): [[time, value], ...] or [{time..., value...}]. */
  function series(v) {
    if (!Array.isArray(v) || v.length < 2) return null;
    var pts = v.map(function (x) {
      if (Array.isArray(x) && x.length >= 2 && typeof x[0] === 'string' && !isNaN(parseFloat(x[1]))) return [Date.parse(x[0]), parseFloat(x[1])];
      if (x && typeof x === 'object' && !Array.isArray(x) && Object.keys(x).length <= 3) {   // a point, not a record (records stay a table)
        var tk = Object.keys(x).filter(function (k) { return /time|date/i.test(k) && typeof x[k] === 'string' && !isNaN(Date.parse(x[k])); })[0];
        var vk = Object.keys(x).filter(function (k) { return /response|value|avg|average/i.test(k) && !isNaN(parseFloat(x[k])); })[0];
        if (tk && vk) return [Date.parse(x[tk]), parseFloat(x[vk])];
      }
      return null;
    }).filter(function (p) { return p && !isNaN(p[0]); });
    return pts.length >= 2 ? pts : null;
  }
  function chart(pts) {
    var w = 640, h = 120, x0 = pts[0][0], x1 = pts[pts.length - 1][0] || x0 + 1, ys = pts.map(function (p) { return p[1]; }), lo = Math.min.apply(null, ys), hi = Math.max.apply(null, ys) || 1;
    var d = pts.map(function (p, i) { return (i ? 'L' : 'M') + ((p[0] - x0) / (x1 - x0 || 1) * (w - 10) + 5).toFixed(1) + ' ' + (h - 5 - (p[1] - lo) / ((hi - lo) || 1) * (h - 20)).toFixed(1); }).join(' ');
    return '<svg viewBox="0 0 ' + w + ' ' + h + '" class="w-100" style="max-height:140px" role="img" aria-label="Trend: min ' + lo + ', max ' + hi + '"><path d="' + d + '" fill="none" stroke="currentColor" stroke-width="1.6" class="text-primary"/></svg>' +
      '<div class="small text-muted">' + pts.length + ' points · min ' + lo + ' · max ' + hi + ' · avg ' + (ys.reduce(function (a, b) { return a + b; }, 0) / ys.length).toFixed(1) + '</div>';
  }
  function render(v, depth) {
    depth = depth || 0;
    if (scalar(v)) return cell('', v);
    var pts = series(v); if (pts) return chart(pts) + (depth < 3 ? '<details class="small"><summary>Values</summary>' + renderArray(v, depth) + '</details>' : '');
    return Array.isArray(v) ? renderArray(v, depth) : renderObject(v, depth);
  }
  function renderArray(a, depth) {
    if (!a.length) return '<span class="text-muted">none</span>';
    if (a.every(scalar)) return esc(a.join(', '));
    var objs = a.filter(function (x) { return x && typeof x === 'object' && !Array.isArray(x); });
    if (objs.length === a.length) {
      var cols = []; objs.forEach(function (o) { Object.keys(o).forEach(function (k) { if (cols.indexOf(k) < 0 && scalar(o[k])) cols.push(k); }); });
      var nested = []; objs.forEach(function (o) { Object.keys(o).forEach(function (k) { if (nested.indexOf(k) < 0 && !scalar(o[k])) nested.push(k); }); });
      return '<div class="table-responsive"><table class="table table-sm small align-middle mb-2"><thead><tr>' + cols.map(function (k) { return '<th>' + esc(human(k)) + '</th>'; }).join('') + (nested.length ? '<th>More</th>' : '') + '</tr></thead><tbody>' +
        objs.slice(0, 500).map(function (o) {
          return '<tr>' + cols.map(function (k) { return '<td>' + cell(k, o[k]) + '</td>'; }).join('') +
            (nested.length ? '<td>' + nested.filter(function (k) { return o[k] !== undefined; }).map(function (k) { return '<details><summary>' + esc(human(k)) + '</summary>' + render(o[k], depth + 1) + '</details>'; }).join('') + '</td>' : '') + '</tr>';
        }).join('') + '</tbody></table></div>' + (objs.length > 500 ? '<div class="small text-muted">First 500 of ' + objs.length + ' rows.</div>' : '');
    }
    return a.map(function (x) { return '<div class="border-start ps-2 mb-1">' + render(x, depth + 1) + '</div>'; }).join('');
  }
  function renderObject(o, depth) {
    var keys = Object.keys(o); if (!keys.length) return '<span class="text-muted">empty</span>';
    var flat = keys.filter(function (k) { return scalar(o[k]); }), deep = keys.filter(function (k) { return !scalar(o[k]); });
    return (flat.length ? '<table class="table table-sm small mb-2"><tbody>' + flat.map(function (k) { return '<tr><th class="text-nowrap" style="width:1%">' + esc(human(k)) + '</th><td>' + cell(k, o[k]) + '</td></tr>'; }).join('') + '</tbody></table>' : '') +
      deep.map(function (k) { return '<details class="mb-1"' + (depth < 1 ? ' open' : '') + '><summary class="fw-semibold small">' + esc(human(k)) + '</summary><div class="ps-2">' + render(o[k], depth + 1) + '</div></details>'; }).join('');
  }
  function sectionsHtml(list, idp) {
    return '<ul class="nav nav-pills small mb-2 flex-wrap" role="tablist">' + list.map(function (s, i) {
      return '<li class="nav-item"><button class="nav-link py-1' + (i === 0 ? ' active' : '') + ' no-busy" type="button" data-bs-toggle="pill" data-bs-target="#' + idp + i + '">' + esc(s.title) + (s.ok ? '' : ' <span class="text-danger" title="' + esc(s.error) + '">!</span>') + '</button></li>';
    }).join('') + '</ul><div class="tab-content">' + list.map(function (s, i) {
      return '<div class="tab-pane fade' + (i === 0 ? ' show active' : '') + '" id="' + idp + i + '"><div class="small text-muted mb-1">Site24x7 API <code>' + esc(s.path) + '</code></div>' +
        (s.ok ? render(s.data) + '<details class="small mt-2"><summary>As returned by Site24x7 (JSON)</summary><pre class="sql-view" style="white-space:pre-wrap;max-height:300px;overflow:auto">' + esc(JSON.stringify(s.data, null, 2)) + '</pre></details>'
          : M.alertBox('warning', 'Not available: ' + esc(s.error || '') + '<div class="small">The plan, the token scopes or the monitor type may not offer this report.</div>')) + '</div>';
    }).join('') + '</div>';
  }
  function periodSelect(id, val) { return '<select class="form-select form-select-sm w-auto" id="' + id + '">' + PERIODS.map(function (p) { return '<option value="' + p.id + '"' + (String(p.id) === String(val) ? ' selected' : '') + '>' + esc(p.label) + '</option>'; }).join('') + '</select>'; }
  var PERIODS = [{ id: 0, label: 'Last 1 hour' }, { id: 17, label: 'Last 6 hours' }, { id: 1, label: 'Last 24 hours' }, { id: 3, label: 'Today' }, { id: 4, label: 'Yesterday' }, { id: 2, label: 'Last 7 days' }, { id: 5, label: 'Last 30 days' }, { id: 13, label: 'This month' }, { id: 7, label: 'Last month' }, { id: 25, label: 'Last 3 months' }];

  async function detailModal(m, period) {
    if (!modalEl) {
      modalEl = document.createElement('div'); modalEl.className = 'modal fade'; modalEl.tabIndex = -1;
      modalEl.innerHTML = '<div class="modal-dialog modal-xl modal-dialog-scrollable"><div class="modal-content"><div class="modal-header"><h6 class="modal-title"></h6><button type="button" class="btn-close" data-bs-dismiss="modal" aria-label="Close"></button></div><div class="modal-body"></div></div></div>';
      document.body.appendChild(modalEl); modal = new bootstrap.Modal(modalEl);
    }
    var p = period === undefined ? (current && current.report ? current.report.period : 1) : period;
    modalEl.querySelector('.modal-title').innerHTML = esc(m.name || m.id) + ' <span class="badge ' + (COLORS[m.status] || 'text-bg-secondary') + '">' + esc(m.status) + '</span> <span class="small text-muted">' + esc(m.type) + (m.group ? ' · ' + esc(m.group) : '') + '</span>';
    var body = modalEl.querySelector('.modal-body');
    body.innerHTML = '<div class="d-flex gap-2 align-items-center mb-2"><label class="small" for="s7-mp">Period</label>' + periodSelect('s7-mp', p) + '<span class="small text-muted">Read live from Site24x7 (read-only).</span></div><div id="s7-md" class="text-muted small"><span class="spinner-border spinner-border-sm me-1"></span>Reading configuration, status by location, summary, availability, performance, outages and poll logs…</div>';
    modal.show();
    body.querySelector('#s7-mp').onchange = function () { detailModal(m, Number(this.value)); };
    try { var r = await api('/site24x7/monitor/' + encodeURIComponent(m.id) + '?period=' + p); body.querySelector('#s7-md').innerHTML = sectionsHtml(r.sections, 's7m'); }
    catch (x) { body.querySelector('#s7-md').innerHTML = M.alertBox('danger', esc(x.message)); }
  }

  async function overview(period) {
    var box = $('#s7-acct', root); if (!box) return;
    var p = period === undefined ? (current && current.report ? current.report.period : 1) : period;
    box.innerHTML = '<div class="d-flex gap-2 align-items-center mb-2"><label class="small" for="s7-ap">Period</label>' + periodSelect('s7-ap', p) + '<span class="small text-muted">Outages of every monitor, monitor groups, maintenance, today\'s alert logs, threshold, location and notification profiles.</span></div><div id="s7-ad" class="text-muted small"><span class="spinner-border spinner-border-sm me-1"></span>Reading the account…</div>';
    $('#s7-ap', root).onchange = function () { overview(Number(this.value)); };
    try { var r = await api('/site24x7/overview?period=' + p); $('#s7-ad', root).innerHTML = sectionsHtml(r.sections, 's7a'); }
    catch (x) { $('#s7-ad', root).innerHTML = M.alertBox('danger', esc(x.message)); }
  }

  function rawModal(m) {
    if (!modalEl) {
      modalEl = document.createElement('div'); modalEl.className = 'modal fade'; modalEl.tabIndex = -1;
      modalEl.innerHTML = '<div class="modal-dialog modal-lg modal-dialog-scrollable"><div class="modal-content"><div class="modal-header"><h6 class="modal-title"></h6><button type="button" class="btn-close" data-bs-dismiss="modal"></button></div><div class="modal-body"><pre class="sql-view mb-0" style="white-space:pre-wrap"></pre></div></div></div>';
      document.body.appendChild(modalEl); modal = new bootstrap.Modal(modalEl);
    }
    modalEl.querySelector('.modal-title').textContent = m.name + ' · summary as returned by Site24x7';
    var t = m.raw || m.error || 'No summary data.'; try { t = JSON.stringify(JSON.parse(m.raw), null, 2); } catch (e) { /* truncated raw text */ }
    modalEl.querySelector('pre').textContent = t; modal.show();
  }

  root.addEventListener('click', async function (e) {
    var b;
    if ((b = e.target.closest('#s7-collect'))) { b.disabled = true; msg(M.alertBox('info', 'Collecting from Site24x7… this can take a minute for many monitors.')); try { var r = await api('/site24x7/collect', {}); msg(r.ok ? M.alertBox('success', 'Collected.' + (r.error ? ' ' + esc(r.error) : '')) : M.alertBox('danger', esc(r.error || 'Failed'))); await load(); history(); } catch (x) { msg(M.alertBox('danger', esc(x.message))); } b.disabled = false; return; }
    if ((b = e.target.closest('#s7-email'))) { var to = prompt('Send the latest report to (comma separated). Leave empty for the saved recipients.', ''); if (to === null) return; try { var r2 = await api('/site24x7/email', { to: to }); msg(M.alertBox(r2.ok ? 'success' : 'danger', esc(r2.message))); } catch (x) { msg(M.alertBox('danger', esc(x.message))); } return; }
    if ((b = e.target.closest('[data-s7-go]'))) { var tb = document.querySelector('[data-bs-target="#s7-settings"]'); if (tb) new bootstrap.Tab(tb).show(); return; }
    if ((b = e.target.closest('#c-go'))) { await connect(b); return; }
    if ((b = e.target.closest('#c-copy'))) { try { await navigator.clipboard.writeText($('#c-scopes', root).textContent); b.textContent = 'Copied ✔'; } catch (x) { prompt('Copy the scopes', $('#c-scopes', root).textContent); } return; }
    if ((b = e.target.closest('#c-disc'))) { if (confirm('Disconnect from Site24x7? The saved login is removed (collected reports stay).')) { try { await api('/site24x7/disconnect', {}); msg(M.alertBox('info', 'Disconnected.')); form(); } catch (x) { msg(M.alertBox('danger', esc(x.message))); } } return; }
    if ((b = e.target.closest('#f-save'))) { try { await saveSchedule(); msg(M.alertBox('success', 'Schedule saved.')); form(); } catch (x) { msg(M.alertBox('danger', esc(x.message))); } return; }
    if ((b = e.target.closest('#f-test'))) { try { var t = await api('/site24x7/test', {}); msg(M.alertBox(t.ok ? 'success' : 'danger', esc(t.message))); } catch (x) { msg(M.alertBox('danger', esc(x.message))); } return; }
    if ((b = e.target.closest('[data-raw]'))) { e.preventDefault(); var m = current && current.report && current.report.monitors.filter(function (x) { return x.id === b.getAttribute('data-raw'); })[0]; if (m) detailModal(m); return; }
    if ((b = e.target.closest('[data-open]'))) { await load(b.getAttribute('data-open')); var tab = document.querySelector('[data-bs-target="#s7-report"]'); if (tab) new bootstrap.Tab(tab).show(); return; }
    if ((b = e.target.closest('[data-status]'))) { filter.status = b.getAttribute('data-status'); draw(); return; }
  });
  root.addEventListener('input', function (e) { if (e.target.id === 's7-q') { filter.q = e.target.value; var pos = e.target.selectionStart; draw(); var q = $('#s7-q', root); if (q) { q.focus(); q.setSelectionRange(pos, pos); } } });

  var acctTab = document.querySelector('[data-bs-target="#s7-account"]');
  if (acctTab) acctTab.addEventListener('shown.bs.tab', function () { if (!$('#s7-acct', root).dataset.loaded) { $('#s7-acct', root).dataset.loaded = '1'; overview(); } });
  actions(); load(); history(); form();
  setInterval(function () { if (!document.hidden) load(); }, 120000);
})();
