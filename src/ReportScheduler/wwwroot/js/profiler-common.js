/* Shared helpers of the SQL Profiler pages: API calls, formatting, small UI pieces. Text from the server is always escaped. */
(function () {
  var PF = window.PF = {};
  var HDR = { 'X-VishAi-Request': '1', 'Content-Type': 'application/json' };

  PF.api = function (method, path, body) {
    return fetch('/api/profiler' + path, { method: method, credentials: 'same-origin', headers: HDR, body: body === undefined ? undefined : JSON.stringify(body) }).then(function (r) {
      return r.json().catch(function () { return {}; }).then(function (j) {
        if (!r.ok) { var e = new Error(j.error || ('Request failed (' + r.status + ')')); e.data = j; throw e; }
        return j;
      });
    });
  };
  PF.get = function (p) { return PF.api('GET', p); };
  PF.post = function (p, b) { return PF.api('POST', p, b || {}); };

  PF.esc = function (s) { return String(s == null ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); };
  PF.ms = function (us) { return us == null ? '<span class="text-muted" title="not reported for this call">–</span>' : (us / 1000).toLocaleString(undefined, { maximumFractionDigits: us < 10000 ? 2 : 0 }); };
  PF.num = function (n) { return n == null ? '<span class="text-muted" title="not reported for this call">–</span>' : Number(n).toLocaleString(); };
  PF.time = function (s) { if (!s) return ''; var d = new Date(s.endsWith && !/Z$|[+-]\d\d:\d\d$/.test(s) ? s + 'Z' : s); return d.toLocaleString(); };
  PF.toast = function (msg, kind) {
    if (window.VA_toast) return window.VA_toast(msg);
    var t = document.createElement('div'); t.className = 'alert alert-' + (kind || 'dark') + ' position-fixed bottom-0 end-0 m-3 py-2 px-3 small'; t.style.zIndex = 2000; t.setAttribute('role', 'status'); t.textContent = msg;
    document.body.appendChild(t); setTimeout(function () { t.remove(); }, 3500);
  };
  PF.err = function (el, e) { el.innerHTML = '<div class="alert alert-danger small mb-0" role="alert">' + PF.esc(e.message || e) + '</div>'; };

  var STATUS = { Completed: 'success', Failed: 'danger', Cancelled: 'warning', TimedOut: 'warning', Running: 'primary', Incomplete: 'secondary' };
  PF.status = function (s) { return '<span class="badge text-bg-' + (STATUS[s] || 'secondary') + '">' + PF.esc(s === 'TimedOut' ? 'Timed out' : s) + '</span>'; };
  var STATE = {
    'Detected': 'secondary', 'Investigating': 'info', 'Candidate Ready': 'primary', 'Testing': 'primary', 'Awaiting Review': 'warning', 'Approved': 'info', 'Applied': 'primary', 'Verifying': 'primary', 'Done': 'success',
    'Manual Fix Required': 'secondary', 'Test Failed': 'danger', 'Rejected': 'dark', 'Deployment Failed': 'danger', 'Verification Failed': 'danger', 'Rolled Back': 'dark'
  };
  PF.state = function (s) { return '<span class="badge text-bg-' + (STATE[s] || 'secondary') + '">' + PF.esc(s) + '</span>'; };
  var SEV = { High: 'danger', Medium: 'warning', Low: 'info', Info: 'secondary' };
  PF.sev = function (s) { return '<span class="badge text-bg-' + (SEV[s] || 'secondary') + '">' + PF.esc(s) + '</span>'; };
  PF.env = function (e) { return '<span class="badge ' + (e === 'Production' ? 'text-bg-danger' : e === 'Staging' ? 'text-bg-warning' : 'text-bg-light border') + '">' + PF.esc(e) + '</span>'; };

  PF.download = function (url) { var a = document.createElement('a'); a.href = url; a.rel = 'noopener'; document.body.appendChild(a); a.click(); a.remove(); };

  /** Locks a button while a promise runs (no double submit). */
  PF.busy = function (btn, p) {
    if (!btn) return p; if (btn.disabled) return Promise.resolve();
    var t = btn.innerHTML; btn.disabled = true; btn.setAttribute('aria-busy', 'true');
    return Promise.resolve(p).finally(function () { btn.disabled = false; btn.removeAttribute('aria-busy'); btn.innerHTML = t; });
  };

  /** Searchable list: input + filtered options rendered in a box. */
  PF.qs = function (name) { return new URLSearchParams(location.search).get(name); };

  PF.diff = function (lines) {
    // side by side: left original, right proposal
    var rows = [], L = [], R = [];
    function flush() { var n = Math.max(L.length, R.length); for (var i = 0; i < n; i++) rows.push([L[i], R[i]]); L = []; R = []; }
    var ln = 0, rn = 0;
    lines.forEach(function (d) {
      if (d.op === ' ') { flush(); ln++; rn++; rows.push([{ n: ln, t: d.line, k: '' }, { n: rn, t: d.line, k: '' }]); }
      else if (d.op === '-') { ln++; L.push({ n: ln, t: d.line, k: 'del' }); }
      else { rn++; R.push({ n: rn, t: d.line, k: 'add' }); }
    });
    flush();
    function cell(c) { return c ? '<td class="pf-ln">' + c.n + '</td><td class="pf-code ' + c.k + '">' + PF.esc(c.t) + '</td>' : '<td class="pf-ln"></td><td class="pf-code empty"></td>'; }
    var changed = lines.filter(function (d) { return d.op !== ' '; }).length;
    return '<div class="small text-muted mb-1">' + changed + ' changed line(s). Left: original · right: proposal.</div><div class="pf-diff"><table class="pf-diff-t" data-no-sort><thead><tr><th colspan="2">Original</th><th colspan="2">Proposed</th></tr></thead><tbody>' +
      rows.map(function (r) { return '<tr>' + cell(r[0]) + cell(r[1]) + '</tr>'; }).join('') + '</tbody></table></div>';
  };

  PF.code = function (text, highlight) {
    var hl = highlight || {};
    return '<div class="pf-src"><table data-no-sort><tbody>' + String(text || '').split(/\r?\n/).map(function (l, i) {
      var n = i + 1; return '<tr id="pf-l' + n + '" class="' + (hl[n] ? 'hl' : '') + '"><td class="pf-ln">' + n + '</td><td class="pf-code">' + PF.esc(l) + (hl[n] ? ' <span class="badge text-bg-warning ms-1">' + PF.esc(hl[n]) + '</span>' : '') + '</td></tr>';
    }).join('') + '</tbody></table></div>';
  };

  // Buttons outside forms with data-confirm ask first (site.js covers forms and links); capture phase runs before the button's own handler.
  document.addEventListener('click', function (e) {
    var b = e.target.closest('button[data-confirm]');
    if (!b || b.form || b.disabled) return;
    if (!window.confirm(b.getAttribute('data-confirm'))) { e.preventDefault(); e.stopImmediatePropagation(); }
  }, true);

  PF.copyBtn = function (id) { return '<button type="button" class="btn btn-sm btn-outline-secondary no-busy" data-copy="' + id + '">Copy</button>'; };
  document.addEventListener('click', function (e) {
    var b = e.target.closest('[data-copy]'); if (!b) return;
    var el = document.getElementById(b.getAttribute('data-copy')); if (!el) return;
    navigator.clipboard && navigator.clipboard.writeText(el.textContent).then(function () { PF.toast('Copied.'); });
  });
})();
