/* Shared run diagrams (window.VAFlow): a flow chart of sequential steps coloured by status, and a step timeline (Gantt).
   Used by Scheduled script jobs, ZnodeUpgrade and Post 10x Migration. Pure SVG built as text; every text is escaped. Colours come from
   va-flow.css (Bootstrap variables), so light and dark themes both work. */
(function () {
  function esc(s) { return String(s == null ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function trunc(s, n) { s = String(s == null ? '' : s); return s.length > n ? s.slice(0, n - 1) + '…' : s; }
  function utc(u) { return u ? new Date(u + (/Z$|[+-]\d\d:\d\d$/.test(u) ? '' : 'Z')) : null; }
  function exact(ms) {
    if (ms == null) return ''; if (ms < 1000) return 'under a second';
    var s = Math.floor(ms / 1000), h = Math.floor(s / 3600), m = Math.floor(s % 3600 / 60); s = s % 60;
    return h ? h + ' h ' + (m < 10 ? '0' : '') + m + ' min' : m ? m + ' min ' + (s < 10 ? '0' : '') + s + ' s' : s + ' s';
  }
  function txt(x, y, s, cls, extra) { return '<text x="' + x + '" y="' + y + '"' + (cls ? ' class="' + cls + '"' : '') + (extra || '') + '>' + esc(s) + '</text>'; }

  /* Every module's status words mapped to the five colours of the diagrams. */
  var NORMAL = { Succeeded: 'ok', Completed: 'ok', CompletedWithExclusions: 'warn', CompletedWithErrors: 'warn', Failed: 'bad', Paused: 'bad', Running: 'run', Queued: 'wait', Pending: 'wait',
    Skipped: 'skip', 'Skipped by User': 'skip', Cancelled: 'skip', Stopped: 'skip' };
  function tone(status) { return NORMAL[status] || (status ? 'wait' : 'none'); }

  /* nodes: { seq, name, sub, detail, status, statusText, durationMs, tail, tailTone ('warn'|'bad'|''), tip, disabled }
     opts:  { start, startTip, endStatus, endText, label } */
  function flow(el, nodes, opts) {
    if (!el) return;
    opts = opts || {};
    var W = Math.max(280, el.clientWidth || 600), NW = 200, NH = 88, R = 20, GAP = 34, ROWGAP = 48, PAD = 8;
    var items = [{ t: 'start' }].concat(nodes.map(function (n) { return { t: 'step', n: n }; })).concat([{ t: 'end' }]);
    var x = PAD, y = PAD + 4, pos = [];
    items.forEach(function (it) {
      var w = it.t === 'step' ? NW : R * 2;
      if (x + w > W - PAD && x > PAD) { x = PAD; y += NH + ROWGAP; }
      pos.push({ x: x, y: y, w: w, cy: y + NH / 2 }); x += w + GAP;
    });
    var H = y + NH + 30, s = [], id = 'vaf' + Math.random().toString(36).slice(2, 8);
    s.push('<svg class="va-flow" width="' + W + '" height="' + H + '" viewBox="0 0 ' + W + ' ' + H + '" role="img" aria-label="' + esc(opts.label || ('Flow of ' + nodes.length + ' step(s)')) + '">');
    s.push('<defs><marker id="' + id + '" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="7" markerHeight="7" orient="auto-start-reverse"><path class="va-arrow" d="M0,0 L10,5 L0,10 z"/></marker></defs>');
    for (var i = 0; i < items.length - 1; i++) {
      var a = pos[i], b = pos[i + 1], from = items[i].t === 'step' ? items[i].n : null;
      var passed = items[i].t === 'start' ? (nodes.length && nodes[0].status && tone(nodes[0].status) !== 'wait') : from && (tone(from.status) === 'ok' || tone(from.status) === 'warn' || (tone(from.status) === 'skip' && from.status !== 'Cancelled'));
      var cls = 'va-edge' + (passed ? ' done' : '');
      if (Math.abs(a.cy - b.cy) < 1) s.push('<path class="' + cls + '" marker-end="url(#' + id + ')" d="M' + (a.x + a.w) + ',' + a.cy + ' H' + (b.x - 2) + '"/>');
      else { var mid = a.y + NH + ROWGAP / 2 + 6; s.push('<path class="' + cls + '" marker-end="url(#' + id + ')" d="M' + (a.x + a.w) + ',' + a.cy + ' h10 V' + mid + ' H' + (b.x - 12) + ' V' + b.cy + ' H' + (b.x - 2) + '"/>'); }
    }
    items.forEach(function (it, k) {
      var p = pos[k];
      if (it.t === 'start') {
        s.push('<g class="va-term">' + (opts.startTip ? '<title>' + esc(opts.startTip) + '</title>' : '') + '<circle cx="' + (p.x + R) + '" cy="' + p.cy + '" r="' + R + '"/>' + txt(p.x + R, p.cy + 4, '▶', '', ' text-anchor="middle"'));
        if (opts.start) s.push(txt(p.x, p.cy + R + 14, trunc(opts.start, 24), 'muted', ' font-size="10"'));
        s.push('</g>'); return;
      }
      if (it.t === 'end') {
        var et = tone(opts.endStatus);
        s.push('<g class="va-term t-' + et + '"><circle cx="' + (p.x + R) + '" cy="' + p.cy + '" r="' + R + '"/>' + txt(p.x + R, p.cy + 4, et === 'ok' ? '✓' : et === 'bad' ? '✕' : et === 'run' ? '…' : '■', '', ' text-anchor="middle"'));
        if (opts.endText) s.push(txt(p.x + R, p.cy + R + 14, trunc(opts.endText, 22), 'muted', ' text-anchor="middle" font-size="10"'));
        s.push('</g>'); return;
      }
      var n = it.n, t = tone(n.status);
      s.push('<g class="va-node t-' + t + (n.disabled ? ' disabled' : '') + '">' + (n.tip ? '<title>' + esc(n.tip) + '</title>' : ''));
      s.push('<rect x="' + p.x + '" y="' + p.y + '" width="' + NW + '" height="' + NH + '" rx="10"/>');
      s.push(txt(p.x + 10, p.y + 19, trunc((n.seq != null ? n.seq + '. ' : '') + (n.name || 'Step'), 27), '', ' font-weight="600" font-size="12.5"'));
      if (n.sub) s.push(txt(p.x + 10, p.y + 37, trunc(n.sub, 32), '', ' font-size="10.5"'));
      if (n.detail) s.push(txt(p.x + 10, p.y + 54, trunc(n.detail, 31), 'muted', ' font-size="11"'));
      var line4 = n.disabled ? 'disabled' : n.status ? (n.statusText || n.status) + (n.durationMs ? ' · ' + exact(n.durationMs) : '') : '';
      if (line4) s.push(txt(p.x + 10, p.y + 75, trunc(line4, n.tail ? 22 : 30), '', ' font-size="11" font-weight="600"'));
      if (n.tail) s.push(txt(p.x + NW - 8, p.y + 75, n.tail, 'tail-' + (n.tailTone || 'none'), ' text-anchor="end" font-size="10"'));
      s.push('</g>');
    });
    s.push('</svg>');
    el.innerHTML = nodes.length ? s.join('') : '<div class="text-muted small">' + esc(opts.empty || 'Add a step to see the flow.') + '</div>';
  }

  /* rows: { seq, name, status, startedUtc, finishedUtc } — when each step ran, relative to the first start. */
  function gantt(el, rows, opts) {
    if (!el) return;
    opts = opts || {};
    var started = rows.filter(function (r) { return r.startedUtc; });
    if (!started.length) { el.innerHTML = '<div class="text-muted small">' + esc(opts.empty || 'No step has started yet.') + '</div>'; return; }
    var now = Date.now(), t0 = Math.min.apply(null, started.map(function (r) { return utc(r.startedUtc).getTime(); }));
    var t1 = Math.max.apply(null, started.map(function (r) { return r.finishedUtc ? utc(r.finishedUtc).getTime() : now; })); if (t1 - t0 < 1000) t1 = t0 + 1000;
    var W = Math.max(320, el.clientWidth || 700), LW = Math.min(200, Math.round(W * 0.32)), PR = 76, TOP = 22, LH = 26, H = TOP + rows.length * LH + 4, s = [];
    function X(t) { return LW + (W - LW - PR) * (t - t0) / (t1 - t0); }
    s.push('<svg class="va-flow" width="' + W + '" height="' + H + '" viewBox="0 0 ' + W + ' ' + H + '" role="img" aria-label="When each step ran">');
    for (var k = 0; k <= 4; k++) { var tt = t0 + (t1 - t0) * k / 4, xx = X(tt); s.push('<line class="va-grid" x1="' + xx + '" x2="' + xx + '" y1="' + (TOP - 4) + '" y2="' + H + '"/>' + txt(xx, 13, '+' + exact(tt - t0).replace('under a second', '0 s'), 'muted', ' text-anchor="middle" font-size="10"')); }
    rows.forEach(function (r, i) {
      var y = TOP + i * LH;
      s.push(txt(4, y + LH / 2 + 4, trunc((r.seq != null ? r.seq + '. ' : '') + r.name, Math.max(8, Math.floor(LW / 7))), '', ' font-size="12"'));
      if (!r.startedUtc) { s.push(txt(LW + 4, y + LH / 2 + 4, tone(r.status) === 'wait' ? 'waiting' : String(r.status || '').toLowerCase(), 'muted', ' font-size="11"')); return; }
      var a = utc(r.startedUtc).getTime(), b = r.finishedUtc ? utc(r.finishedUtc).getTime() : now, x1 = X(a), x2 = Math.max(X(b), x1 + 3);
      s.push('<rect class="va-bar t-' + tone(r.status) + '" x="' + x1 + '" y="' + (y + 6) + '" width="' + (x2 - x1) + '" height="' + (LH - 12) + '" rx="2"><title>' + esc(r.name + ' · ' + r.status + ' · ' + exact(b - a)) + '</title></rect>');
      s.push(txt(x2 + 4, y + LH / 2 + 4, exact(b - a), 'muted', ' font-size="10"'));
    });
    s.push('</svg>');
    el.innerHTML = s.join('');
  }

  /* Redraws on resize (diagrams are sized to their container). */
  function onResize(fn) { var t; window.addEventListener('resize', function () { clearTimeout(t); t = setTimeout(fn, 150); }); }

  window.VAFlow = { flow: flow, gantt: gantt, tone: tone, onResize: onResize, exact: exact, esc: esc, trunc: trunc, utc: utc };
})();
