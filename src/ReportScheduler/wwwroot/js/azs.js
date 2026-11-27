/* Azure Storage Command Center: shared helpers (API calls, escaping, sizes, dialogs, bars, level switch). Server text is always escaped. */
(function () {
  var root = document.getElementById('azs-root');
  if (!root) return;
  var CAN = { files: root.dataset.canFiles === '1', manage: root.dataset.canManage === '1', admin: root.dataset.isAdmin === '1', preview: root.dataset.canPreview === '1', del: root.dataset.canDelete === '1' };
  var API = '/api/azure-storage';

  function esc(s) { return String(s == null ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function size(b) {
    b = Number(b || 0); var u = ['B', 'KB', 'MB', 'GB', 'TB', 'PB'], i = 0;
    while (b >= 1024 && i < u.length - 1) { b /= 1024; i++; }
    return i === 0 ? b + ' B' : b.toFixed(b >= 100 ? 0 : b >= 10 ? 1 : 2) + ' ' + u[i];
  }
  function utc(s) { if (!s) return null; var d = new Date(/Z$|[+-]\d\d:?\d\d$/.test(s) ? s : s + 'Z'); return isNaN(d) ? null : d; }
  function when(s) { var d = utc(s); return d ? d.toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' }) : '–'; }
  function ago(s) {
    var d = utc(s); if (!d) return '–'; var m = Math.round((Date.now() - d.getTime()) / 60000);
    if (m < 1) return 'just now'; if (m < 60) return m + ' min ago'; if (m < 1440) return Math.round(m / 60) + ' h ago';
    var days = Math.round(m / 1440); return days < 60 ? days + ' days ago' : when(s);
  }
  function num(n) { return Number(n || 0).toLocaleString(); }

  function api(method, url, body) {
    var init = { method: method, credentials: 'same-origin', headers: { 'X-VishAi-Request': '1' } };
    if (body !== undefined) { init.headers['Content-Type'] = 'application/json'; init.body = JSON.stringify(body); }
    return fetch(API + url, init).then(function (r) {
      return r.text().then(function (t) {
        var j = null; try { j = t ? JSON.parse(t) : {}; } catch (e) { j = { error: t.slice(0, 300) }; }
        if (!r.ok) { var err = new Error((j && j.error) || ('Request failed (' + r.status + ')')); err.status = r.status; err.body = j; throw err; }
        return j;
      });
    });
  }
  function qs(o) { var p = []; Object.keys(o).forEach(function (k) { var v = o[k]; if (v === undefined || v === null || v === '') return; (Array.isArray(v) ? v : [v]).forEach(function (x) { p.push(encodeURIComponent(k) + '=' + encodeURIComponent(x)); }); }); return p.length ? '?' + p.join('&') : ''; }

  var msgEl = document.getElementById('azs-msg'), msgTimer;
  function msg(text, kind) {
    if (!msgEl) return; clearTimeout(msgTimer);
    msgEl.innerHTML = text ? '<div class="alert alert-' + (kind || 'info') + ' py-2 px-3 small mb-2 d-flex gap-2"><span class="me-auto">' + esc(text) + '</span><button type="button" class="btn-close btn-sm" aria-label="Dismiss"></button></div>' : '';
    var b = msgEl.querySelector('.btn-close'); if (b) b.onclick = function () { msg(''); };
    if (text && kind !== 'danger') msgTimer = setTimeout(function () { msg(''); }, 8000);
  }
  function fail(e) { msg(e && e.message ? e.message : String(e), 'danger'); }

  // ---- dialog: dialog(title, html, buttons[{label, cls, onClick(close, setErr) -> promise|void}])
  var dlg = document.getElementById('azs-dlg');
  function dialog(title, html, buttons, wide) {
    document.getElementById('azs-dlg-title').textContent = title;
    document.getElementById('azs-dlg-body').innerHTML = html;
    var err = document.getElementById('azs-dlg-err'); err.textContent = '';
    var foot = document.getElementById('azs-dlg-foot'); foot.innerHTML = '';
    dlg.classList.toggle('azs-wide', !!wide);
    function close() { if (dlg.open) dlg.close(); }
    function setErr(t) { err.textContent = t || ''; }
    (buttons || [{ label: 'Close', cls: 'btn-secondary' }]).forEach(function (b) {
      var el = document.createElement('button'); el.type = 'button'; el.className = 'btn btn-sm ' + (b.cls || 'btn-secondary'); el.textContent = b.label;
      el.onclick = function () {
        if (!b.onClick) { close(); return; }
        setErr(''); el.disabled = true;
        Promise.resolve().then(function () { return b.onClick(close, setErr); }).catch(function (e) { setErr(e && e.message ? e.message : String(e)); }).then(function () { el.disabled = false; });
      };
      foot.appendChild(el);
    });
    if (!dlg.open) dlg.showModal();
    var first = dlg.querySelector('#azs-dlg-body input, #azs-dlg-body select, #azs-dlg-body textarea'); if (first) first.focus();
    return { close: close, setErr: setErr, body: document.getElementById('azs-dlg-body') };
  }
  if (dlg) {
    dlg.querySelector('[data-azs-close]').onclick = function () { dlg.close(); };
    dlg.addEventListener('click', function (e) { if (e.target === dlg) dlg.close(); });
  }
  function val(id) { var el = document.getElementById(id); if (!el) return null; if (el.type === 'checkbox') return el.checked; var v = el.value.trim(); return v === '' ? null : v; }

  // ---- one-hue bar list (magnitude): rows [{label, value, sub, href}] ; values shown as text, never color-alone
  function bars(rows, fmt, opts) {
    opts = opts || {};
    if (!rows.length) return '<div class="text-muted small">' + esc(opts.empty || 'Nothing to show yet.') + '</div>';
    var max = Math.max.apply(null, rows.map(function (r) { return r.value || 0; })) || 1;
    return '<ul class="azs-bars" role="list">' + rows.map(function (r) {
      var pct = Math.max(0.5, (r.value || 0) / max * 100);
      var label = r.href ? '<a href="' + esc(r.href) + '">' + esc(r.label) + '</a>' : esc(r.label);
      return '<li title="' + esc(r.label + ': ' + fmt(r.value) + (r.sub ? ' · ' + r.sub : '')) + '"><span class="azs-bar-l text-truncate">' + label + '</span>' +
        '<span class="azs-bar-t"><span class="azs-bar-f" style="width:' + pct.toFixed(2) + '%"></span></span><span class="azs-bar-v">' + esc(fmt(r.value)) + (r.sub ? ' <span class="text-muted">· ' + esc(r.sub) + '</span>' : '') + '</span></li>';
    }).join('') + '</ul>';
  }

  // ---- single-series line with hover readout: points [{x: Date, y: number}]
  function line(el, points, fmt, label) {
    if (!el) return;
    if (points.length < 2) { el.innerHTML = '<div class="text-muted small">' + (points.length ? 'One scan so far: run another inventory scan later to see growth.' : 'No inventory scan yet.') + '</div>'; return; }
    var W = Math.max(280, el.clientWidth || 600), H = 180, P = { l: 64, r: 12, t: 10, b: 24 };
    var xs = points.map(function (p) { return p.x.getTime(); }), ys = points.map(function (p) { return p.y; });
    var x0 = Math.min.apply(null, xs), x1 = Math.max.apply(null, xs), y1 = Math.max.apply(null, ys) * 1.08 || 1;
    function X(v) { return P.l + (x1 === x0 ? 0 : (v - x0) / (x1 - x0)) * (W - P.l - P.r); }
    function Y(v) { return H - P.b - v / y1 * (H - P.t - P.b); }
    var d = points.map(function (p, i) { return (i ? 'L' : 'M') + X(p.x.getTime()).toFixed(1) + ',' + Y(p.y).toFixed(1); }).join(' ');
    var grid = [0, 0.5, 1].map(function (f) { var v = y1 * f; return '<line class="azs-grid" x1="' + P.l + '" x2="' + (W - P.r) + '" y1="' + Y(v) + '" y2="' + Y(v) + '"/><text class="azs-axis" x="' + (P.l - 6) + '" y="' + (Y(v) + 4) + '" text-anchor="end">' + esc(fmt(v)) + '</text>'; }).join('');
    var dots = points.map(function (p) { return '<circle class="azs-dot" cx="' + X(p.x.getTime()) + '" cy="' + Y(p.y) + '" r="4"/>'; }).join('');
    el.innerHTML = '<svg class="azs-line" viewBox="0 0 ' + W + ' ' + H + '" width="100%" height="' + H + '" role="img" aria-label="' + esc(label) + '">' + grid +
      '<path class="azs-path" d="' + d + '"/>' + dots + '<line class="azs-cross" y1="' + P.t + '" y2="' + (H - P.b) + '" visibility="hidden"/>' +
      '<text class="azs-axis" x="' + P.l + '" y="' + (H - 6) + '">' + esc(points[0].x.toLocaleDateString()) + '</text><text class="azs-axis" x="' + (W - P.r) + '" y="' + (H - 6) + '" text-anchor="end">' + esc(points[points.length - 1].x.toLocaleDateString()) + '</text>' +
      '<rect class="azs-hit" x="' + P.l + '" y="0" width="' + (W - P.l - P.r) + '" height="' + H + '"/></svg><div class="azs-tip small" hidden></div>';
    var svg = el.querySelector('svg'), tip = el.querySelector('.azs-tip'), cross = el.querySelector('.azs-cross');
    svg.addEventListener('mousemove', function (ev) {
      var r = svg.getBoundingClientRect(), mx = (ev.clientX - r.left) / r.width * W, best = 0;
      points.forEach(function (p, i) { if (Math.abs(X(p.x.getTime()) - mx) < Math.abs(X(points[best].x.getTime()) - mx)) best = i; });
      var p = points[best], cx = X(p.x.getTime());
      cross.setAttribute('x1', cx); cross.setAttribute('x2', cx); cross.setAttribute('visibility', 'visible');
      tip.hidden = false; tip.textContent = p.x.toLocaleString() + ': ' + fmt(p.y);
      tip.style.left = Math.min(r.width - 160, Math.max(0, cx / W * r.width - 80)) + 'px';
    });
    svg.addEventListener('mouseleave', function () { tip.hidden = true; cross.setAttribute('visibility', 'hidden'); });
  }

  var BADGE = { Succeeded: 'success', Running: 'primary', Queued: 'secondary', Failed: 'danger', CompletedWithErrors: 'warning', Stopped: 'dark', Skipped: 'light border' };
  var WORD = { CompletedWithErrors: 'Completed with errors', Succeeded: 'Succeeded' };
  function status(s) { return '<span class="badge text-bg-' + (BADGE[s] || 'secondary') + '">' + esc(WORD[s] || s) + '</span>'; }
  var DEC = { Delete: ['danger', '🗑️ Delete'], Keep: ['success', '✔ Keep'], Protected: ['primary', '🔒 Protected'], Marked: ['warning', '⏳ Grace'] };
  function decision(d) { var x = DEC[d] || ['secondary', d]; return '<span class="badge text-bg-' + x[0] + '">' + esc(x[1]) + '</span>'; }
  var CAT = { Full: 'Full', Differential: 'Differential', TransactionLog: 'Transaction log', DatabaseExport: 'Database export (.bacpac)', ApplicationBackup: 'Application backup', Custom: 'Custom' };
  function cat(c) { return c ? esc(CAT[c] || c) : '<span class="text-muted">–</span>'; }
  function health(h) {
    var m = { ok: ['success', '● Connected'], error: ['danger', '▲ Error'], unchecked: ['secondary', '○ Not tested'], disabled: ['dark', '■ Off'] }[h] || ['secondary', h];
    return '<span class="badge text-bg-' + m[0] + '">' + esc(m[1]) + '</span>';
  }

  // ---- accounts select, remembered per browser
  function accountOptions(list, selected) {
    return list.map(function (a) { return '<option value="' + a.id + '"' + (String(a.id) === String(selected) ? ' selected' : '') + (a.enabled ? '' : ' disabled') + '>' + esc(a.name) + (a.enabled ? '' : ' (off)') + '</option>'; }).join('');
  }
  function remember(k, v) { try { if (v === undefined) return localStorage.getItem('azs-' + k); localStorage.setItem('azs-' + k, v); } catch (e) { return null; } }

  // ---- Developer / DBA level (progressive disclosure)
  var level = remember('level') || (CAN.manage ? 'dba' : 'dev');
  function applyLevel() {
    document.body.classList.toggle('azs-dev', level === 'dev');
    document.querySelectorAll('[data-azs-level]').forEach(function (b) { var on = b.dataset.azsLevel === level; b.classList.toggle('active', on); b.setAttribute('aria-pressed', on ? 'true' : 'false'); });
  }
  document.querySelectorAll('[data-azs-level]').forEach(function (b) { b.onclick = function () { level = b.dataset.azsLevel; remember('level', level); applyLevel(); }; });
  applyLevel();

  // ---- cleanup selection form (Backup center dry run and storage jobs)
  function criteriaForm(c, prefix) {
    return '<div class="row g-2"><div class="col-12"><label class="form-label small" for="cr-prefix">Folder prefix (optional)</label><input id="cr-prefix" class="form-control form-control-sm" value="' + esc(prefix || '') + '"></div>' +
      '<div class="col-12"><div class="form-label small fw-semibold">What decides that a file may go?</div><div class="azs-choice">' +
      '<label><input type="radio" name="cr-mode" value="pol"' + (c.usePolicies ? ' checked' : '') + '><b>Retention policies</b><div class="azs-note">Keeps what the policies keep (daily/weekly/monthly, newest per set, restore chains). Recommended.</div></label>' +
      '<label><input type="radio" name="cr-mode" value="age"' + (c.usePolicies ? '' : ' checked') + '><b>Age only</b><div class="azs-note">Older than N days. The newest full backup of each set is still kept.</div></label></div></div>' +
      '<div class="col-sm-4"><label class="form-label small" for="cr-age">Older than (days)</label><input id="cr-age" type="number" min="1" class="form-control form-control-sm" value="' + esc(c.olderThanDays || '') + '" placeholder="' + (c.usePolicies ? 'optional' : '7') + '"></div>' +
      '<div class="col-sm-4"><label class="form-label small" for="cr-ext">Extensions (optional)</label><input id="cr-ext" class="form-control form-control-sm" value="' + esc(c.extensions || '') + '" placeholder="trn"></div>' +
      '<div class="col-sm-4"><label class="form-label small" for="cr-name">File name pattern</label><input id="cr-name" class="form-control form-control-sm" value="' + esc(c.namePattern || '') + '" placeholder="*_LOG_*"></div>' +
      '<div class="col-12 azs-adv"><label class="form-label small" for="cr-path">Full path pattern (optional)</label><input id="cr-path" class="form-control form-control-sm" value="' + esc(c.pathPattern || '') + '" placeholder="*/LOG/*"></div>' +
      '<div class="col-12"><label class="form-check small"><input type="checkbox" class="form-check-input" id="cr-bk"' + (c.backupsOnly !== false ? ' checked' : '') + '> Backup files only</label></div></div>';
  }
  function criteriaWire() {
    var bk = document.getElementById('cr-bk');
    document.querySelectorAll('input[name=cr-mode]').forEach(function (r) { r.onchange = function () { if (r.value === 'pol' && r.checked) bk.checked = true; }; });
  }
  function readCriteria() {
    var m = document.querySelector('input[name=cr-mode]:checked');
    return { usePolicies: !m || m.value === 'pol', olderThanDays: val('cr-age') ? Number(val('cr-age')) : null, extensions: val('cr-ext'), namePattern: val('cr-name'), pathPattern: val('cr-path'), backupsOnly: !!val('cr-bk') };
  }

  window.AZS = { root: root, CAN: CAN, API: API, esc: esc, size: size, utc: utc, when: when, ago: ago, num: num, api: api, qs: qs, msg: msg, fail: fail, dialog: dialog, val: val,
    bars: bars, line: line, criteriaForm: criteriaForm, readCriteria: readCriteria, criteriaWire: criteriaWire, status: status, decision: decision, cat: cat, CAT: CAT, health: health, accountOptions: accountOptions, remember: remember };
})();
