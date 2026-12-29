/* Pain points (root-cause view) at the top of Database traffic and Website traffic, plus the trusted-address list.
 * window.VARca.mount(el, opts) once; then VARca.refresh(el, { hide, threats }) on every page refresh.
 *   opts: { scope: '' | 'webstores', canEdit, onAnalyse(threat), onFocus(targetId, database), onTrusted() }
 *   threats: [{ id, severity, title, detail, advice, addr, server, database, login, program, analysable }]
 * Data: GET /api/monitor/traffic/rca, GET/POST /api/monitor/traffic/trusted. Everything from the server is escaped; nothing is inserted as HTML. */
(function () {
  'use strict';
  function esc(s) { return String(s === null || s === undefined ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  var LV = { crit: ['Critical', 'va-rca-crit'], warn: ['Warning', 'va-rca-warn'], info: ['Worth a look', 'va-rca-info'] };
  var SEV = { critical: 'crit', high: 'warn', medium: 'info' };
  var KIND = { pool: 'Connection pool', tran: 'Open transaction', pileup: 'Idle connections', busy: 'Requests piling up', hog: 'One client dominates', storm: 'Connection storm', sec: 'Security' };

  async function json(url, body) {
    var r = await fetch(url, body ? { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) } : {});
    var j = null; try { j = await r.json(); } catch (e) { /* not JSON */ }
    if (!r.ok) throw new Error((j && j.error) || ('HTTP ' + r.status));
    return j;
  }
  function time(d) { try { return new Date(d).toLocaleTimeString(); } catch (e) { return ''; } }

  // ------------------------------------------------------------------ dialog (one, under <body>: a dialog inside the page sits under the backdrop)
  var dlg;
  function dialog() {
    if (dlg) return dlg;
    var m = document.createElement('div');
    m.className = 'modal fade'; m.id = 'va-trust-dlg'; m.tabIndex = -1; m.setAttribute('aria-labelledby', 'va-trust-title');
    m.innerHTML = '<div class="modal-dialog modal-lg modal-dialog-scrollable"><div class="modal-content">' +
      '<div class="modal-header"><h5 class="modal-title" id="va-trust-title">✓ Trusted addresses</h5><button type="button" class="btn-close" data-bs-dismiss="modal" aria-label="Close"></button></div>' +
      '<div class="modal-body">' +
      '<p class="small text-muted mb-2">A trusted address is a machine you know (a backup server, a reporting job, your own office). Its <strong>security findings</strong> are left out of Database traffic and Website traffic. Its traffic is still counted and shown. Every change is kept in the audit trail.</p>' +
      '<form class="row g-2 align-items-end mb-3" id="va-trust-form" novalidate>' +
      '<div class="col-sm-4"><label class="form-label small mb-0" for="va-trust-addr">Address or range</label><input class="form-control form-control-sm" id="va-trust-addr" maxlength="64" placeholder="10.20.4.15 or 10.20.0.0/16" autocomplete="off"></div>' +
      '<div class="col-sm-6"><label class="form-label small mb-0" for="va-trust-note">Why it is safe</label><input class="form-control form-control-sm" id="va-trust-note" maxlength="300" placeholder="Backup server in the Pune office" autocomplete="off"></div>' +
      '<div class="col-sm-2"><button type="submit" class="btn btn-sm btn-success w-100" id="va-trust-save">Trust</button></div>' +
      '<div class="col-12 small" id="va-trust-msg" role="status" aria-live="polite"></div></form>' +
      '<div id="va-trust-list"></div></div></div></div>';
    document.body.appendChild(m);
    dlg = { el: m, modal: bootstrap.Modal.getOrCreateInstance(m), onChange: null, canEdit: false };
    m.querySelector('#va-trust-form').addEventListener('submit', async function (e) {
      e.preventDefault();
      var msg = m.querySelector('#va-trust-msg'), b = m.querySelector('#va-trust-save');
      b.disabled = true; msg.className = 'col-12 small text-muted'; msg.textContent = 'Saving…';
      try {
        var r = await json('/api/monitor/traffic/trusted', { address: m.querySelector('#va-trust-addr').value, note: m.querySelector('#va-trust-note').value });
        msg.className = 'col-12 small text-success'; msg.textContent = r.cidr + ' is trusted. Its findings are gone from both traffic pages.';
        m.querySelector('#va-trust-addr').value = ''; m.querySelector('#va-trust-note').value = '';
        await list(); if (dlg.onChange) dlg.onChange();
      } catch (err) { msg.className = 'col-12 small text-danger'; msg.textContent = err.message; }
      finally { b.disabled = false; }
    });
    m.addEventListener('click', async function (e) {
      var rm = e.target.closest('[data-untrust]'); if (!rm) return;
      if (!confirm('Stop trusting ' + rm.getAttribute('data-cidr') + '? Its security findings come back.')) return;
      rm.disabled = true;
      try { await json('/api/monitor/traffic/trusted/remove', { id: +rm.getAttribute('data-untrust') }); await list(); if (dlg.onChange) dlg.onChange(); }
      catch (err) { alert(err.message); rm.disabled = false; }
    });
    return dlg;
  }
  async function list() {
    var box = dlg.el.querySelector('#va-trust-list');
    try {
      var rows = await json('/api/monitor/traffic/trusted');
      box.innerHTML = !rows.length ? '<div class="small text-muted">No trusted addresses yet.</div>' :
        '<table class="table table-sm align-middle mb-0" data-no-sort><thead><tr><th>Address</th><th>Why</th><th>By</th><th>When</th><th></th></tr></thead><tbody>' +
        rows.map(function (r) {
          return '<tr><td><code>' + esc(r.cidr) + '</code></td><td class="small">' + esc(r.note) + '</td><td class="small">' + esc(r.createdBy || '') + '</td><td class="small text-nowrap">' + esc(new Date(r.createdUtc).toLocaleString()) + '</td>' +
            '<td class="text-end">' + (dlg.canEdit ? '<button type="button" class="btn btn-sm btn-outline-danger py-0" data-untrust="' + r.id + '" data-cidr="' + esc(r.cidr) + '">Remove</button>' : '') + '</td></tr>';
        }).join('') + '</tbody></table>';
    } catch (e) { box.innerHTML = '<div class="small text-danger">' + esc(e.message) + '</div>'; }
    // The redraw removes the button that had focus; keep focus in the dialog so Escape still closes it.
    if (dlg.el.classList.contains('show') && !dlg.el.contains(document.activeElement)) dlg.el.focus();
  }
  /** Opens the trusted-address list, optionally with an address filled in. */
  function manage(opts) {
    var d = dialog(); opts = opts || {};
    d.canEdit = !!opts.canEdit; d.onChange = opts.onChange || null;
    d.el.querySelector('#va-trust-form').hidden = !d.canEdit;
    d.el.querySelector('#va-trust-msg').textContent = '';
    d.el.querySelector('#va-trust-addr').value = opts.addr || '';
    d.el.querySelector('#va-trust-note').value = '';
    list(); d.modal.show();
    if (opts.addr) setTimeout(function () { d.el.querySelector('#va-trust-note').focus(); }, 350);
  }

  // ------------------------------------------------------------------ pain points
  function item(x, st) {
    var lv = LV[x.level] || LV.info, open = !!st.open[x.id];
    var where = [x.server, x.database, x.host || x.addr, x.program, x.login].filter(function (s) { return s; });
    var acts = '';
    if (x.kind !== 'sec' && window.VADbCpu && x.database) acts += '<button type="button" class="btn btn-sm btn-primary" data-rca-cpu="' + esc(x.id) + '">⚡ CPU &amp; activity</button>';
    if (x.kind === 'sec' && x.threat && x.threat.analysable && st.opts.onAnalyse) acts += '<button type="button" class="btn btn-sm btn-primary" data-rca-analyse="' + esc(x.id) + '">🔎 Analyse</button>';
    if (x.kind === 'sec' && x.addr && st.opts.canEdit) acts += '<button type="button" class="btn btn-sm btn-outline-success" data-rca-trust="' + esc(x.id) + '" title="This machine is known and safe: leave its findings out from now on">✓ Trust this address</button>';
    if (x.database && x.targetId !== null && x.targetId !== undefined && st.opts.onFocus) acts += '<button type="button" class="btn btn-sm btn-outline-secondary" data-rca-focus="' + esc(x.id) + '">Only this database</button>';
    acts += '<button type="button" class="btn btn-sm btn-outline-secondary" data-rca-open="' + esc(x.id) + '" aria-expanded="' + open + '">' + (open ? 'Hide' : 'Why & what to do') + '</button>';
    var h = '<div class="va-rca-item ' + lv[1] + '" data-rca="' + esc(x.id) + '"><div class="va-rca-row">' +
      '<span class="va-rca-chip">' + esc(lv[0]) + '</span>' +
      '<div class="va-rca-what"><div class="fw-semibold">' + esc(x.title) + '</div><div class="small text-muted">' + esc(KIND[x.kind] || '') + (where.length ? ' · ' + esc(where.join(' · ')) : '') + '</div></div>' +
      '<div class="va-rca-acts">' + acts + '</div></div>';
    if (open) {
      h += '<div class="va-rca-more">' +
        (x.evidence && x.evidence.length ? '<div class="small fw-semibold">Evidence</div><ul class="small mb-2">' + x.evidence.map(function (e) { return '<li>' + esc(e) + '</li>'; }).join('') + '</ul>' : '') +
        (x.cause ? '<div class="small"><span class="fw-semibold">Likely cause:</span> ' + esc(x.cause) + '</div>' : '') +
        (x.steps && x.steps.length ? '<div class="small fw-semibold mt-2">What to do</div><ol class="small mb-2">' + x.steps.map(function (e) { return '<li>' + esc(e) + '</li>'; }).join('') + '</ol>' : '') +
        (x.sql ? '<div class="va-rca-sql"><div class="d-flex align-items-center gap-2"><span class="small text-muted">Read-only query to run on ' + esc(x.server) + ' (Query console)</span><button type="button" class="btn btn-sm btn-link p-0 ms-auto" data-rca-copy>Copy</button></div><pre class="mb-0">' + esc(x.sql) + '</pre></div>' : '') +
        '</div>';
    }
    return h + '</div>';
  }

  function draw(el) {
    var st = el._rca, d = st.data;
    var items = (d && d.items ? d.items.slice() : []).concat(st.sec);
    var order = { crit: 0, warn: 1, info: 2 };
    items.sort(function (a, b) { return (order[a.level] - order[b.level]) || (a.kind === 'sec') - (b.kind === 'sec'); });
    st.items = items;
    var c = { crit: 0, warn: 0, info: 0 }; items.forEach(function (x) { c[x.level] = (c[x.level] || 0) + 1; });
    var sub = st.err ? '<span class="text-danger">' + esc(st.err) + '</span>' : !d ? 'reading…' :
      'checked ' + d.checkedDatabases + ' database' + (d.checkedDatabases === 1 ? '' : 's') + ' · ' + esc(time(d.atUtc)) + (d.collecting === false ? ' · <span class="text-warning">this instance is not the collector</span>' : '');
    var head = '<div class="card-header d-flex flex-wrap align-items-center gap-2"><strong>🩺 Pain points</strong><span class="small text-muted">what to fix first · ' + sub + '</span>' +
      '<span class="ms-auto d-inline-flex flex-wrap gap-1 align-items-center">' +
      (c.crit ? '<span class="badge text-bg-danger">' + c.crit + ' critical</span>' : '') + (c.warn ? '<span class="badge text-bg-warning">' + c.warn + ' warning</span>' : '') + (c.info ? '<span class="badge text-bg-secondary">' + c.info + ' worth a look</span>' : '') +
      '<button type="button" class="btn btn-sm btn-outline-success" data-rca-trusted>✓ Trusted addresses' + (st.trusted ? ' · ' + st.trusted + ' finding' + (st.trusted === 1 ? '' : 's') + ' hidden' : '') + '</button>' +
      '<button type="button" class="btn btn-sm btn-outline-secondary" data-rca-reload title="Check again now" aria-label="Check pain points again">↻</button></span></div>';
    var body;
    if (!items.length) {
      body = d ? '<div class="va-rca-clear"><span class="fs-4" aria-hidden="true">✅</span><div><strong>No pain points right now.</strong><div class="small text-muted">Checked: machines at their connection pool limit, transactions left open by sleeping sessions, idle connection pile-ups, requests piling up, one client taking most of a database\'s CPU or reads in the last hour, connection storms' + (st.opts.scope === 'webstores' ? ' on the webstore databases' : '') + ', and security findings.</div></div></div>' : '<div class="small text-muted p-2">Reading the open connections…</div>';
    } else {
      var shown = st.all ? items : items.slice(0, 6);
      body = shown.map(function (x) { return item(x, st); }).join('') +
        (items.length > 6 ? '<div class="text-center"><button type="button" class="btn btn-sm btn-link" data-rca-all>' + (st.all ? 'Show the top 6 only' : 'Show all ' + items.length) + '</button></div>' : '');
    }
    el.innerHTML = head + '<div class="card-body p-2">' + body + '</div>';
  }

  function mount(el, opts) {
    el.classList.add('card', 'mb-3', 'va-rca'); el.setAttribute('data-no-filter', '');
    el._rca = { opts: opts || {}, data: null, sec: [], open: {}, all: false, hide: [], err: null, trusted: 0 };
    el.addEventListener('click', function (e) {
      var st = el._rca, t;
      function find(a) { var id = e.target.closest('[' + a + ']').getAttribute(a); return st.items.filter(function (x) { return x.id === id; })[0]; }
      if (e.target.closest('[data-rca-open]')) { t = find('data-rca-open'); st.open[t.id] = !st.open[t.id]; draw(el); return; }
      if (e.target.closest('[data-rca-all]')) { st.all = !st.all; draw(el); return; }
      if (e.target.closest('[data-rca-reload]')) { el._rca.at = Date.now(); load(el); return; }
      if (e.target.closest('[data-rca-trusted]')) { manage({ canEdit: st.opts.canEdit, onChange: st.opts.onTrusted }); return; }
      if (e.target.closest('[data-rca-copy]')) {
        var pre = e.target.closest('.va-rca-sql').querySelector('pre'), b = e.target.closest('[data-rca-copy]');
        (navigator.clipboard ? navigator.clipboard.writeText(pre.textContent) : Promise.reject()).then(function () { b.textContent = 'Copied ✔'; }, function () { b.textContent = 'Select and copy'; });
        return;
      }
      if (e.target.closest('[data-rca-cpu]')) { t = find('data-rca-cpu'); window.VADbCpu.open({ targetId: t.targetId, database: t.database, server: t.server }); return; }
      if (e.target.closest('[data-rca-focus]')) { t = find('data-rca-focus'); st.opts.onFocus(t.targetId, t.database); return; }
      if (e.target.closest('[data-rca-analyse]')) { t = find('data-rca-analyse'); st.opts.onAnalyse(t.threat); return; }
      if (e.target.closest('[data-rca-trust]')) { t = find('data-rca-trust'); manage({ canEdit: true, addr: t.addr, onChange: st.opts.onTrusted }); }
    });
    draw(el);
  }

  async function load(el) {
    var st = el._rca;
    var q = (st.hide || []).map(function (k) { return 'hide=' + encodeURIComponent(k); });
    if (st.opts.scope) q.push('scope=' + encodeURIComponent(st.opts.scope));
    try { st.data = await json('/api/monitor/traffic/rca' + (q.length ? '?' + q.join('&') : '')); st.err = null; }
    catch (e) { st.err = 'Could not check: ' + e.message; }
    draw(el);
  }

  /** Called on every page refresh: new hide list and the page's own security findings (only critical, high and medium become pain points). */
  function refresh(el, o) {
    var st = el._rca; if (!st) return;
    o = o || {};
    var hideKey = (o.hide || []).join('|'), fresh = Date.now() - (st.at || 0) > 15000 || hideKey !== st.hideKey;
    st.hide = o.hide || []; st.hideKey = hideKey;
    st.trusted = o.trusted || 0;
    st.sec = (o.threats || []).filter(function (t) { return SEV[t.severity]; }).slice(0, 8).map(function (t) {
      return { id: 'SEC-' + t.id, level: SEV[t.severity], kind: 'sec', title: t.title, targetId: t.targetId, server: t.server || '', database: t.database || '',
        addr: t.addr || null, host: null, program: t.program || null, login: t.login || null, evidence: t.evidence || [], cause: t.detail || '', steps: t.advice ? [t.advice] : [], sql: null, threat: t };
    });
    if (fresh) { st.at = Date.now(); load(el); } else draw(el);
  }

  window.VARca = { mount: mount, refresh: refresh, manage: manage };
})();
