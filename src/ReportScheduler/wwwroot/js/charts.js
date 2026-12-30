/* VishAi charts: gauges, donuts, sparklines, interactive line / area / bar charts, health timeline. Plain SVG, no dependencies. */
(function () {
  'use strict';
  var NS = 'http://www.w3.org/2000/svg';
  var COLORS = { ok: '#22c55e', warn: '#f59e0b', crit: '#ef4444', offline: '#94a3b8', pending: '#94a3b8', blue: '#6366f1', cyan: '#06b6d4', violet: '#8b5cf6', pink: '#ec4899', teal: '#14b8a6', amber: '#f59e0b', slate: '#64748b' };

  function esc(s) { return String(s === null || s === undefined ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function pad(n) { return (n < 10 ? '0' : '') + n; }
  function colorFor(v, warn, crit) { return v >= crit ? COLORS.crit : v >= warn ? COLORS.warn : COLORS.ok; }

  // ------------------------------------------------------------------ gauge (semicircle, 0-100)
  function gauge(value, o) {
    o = o || {};
    var size = o.size || 92, sw = Math.round(size * 0.11), r = size * 0.4, cx = size / 2, cy = size * 0.56;
    var v = value === null || value === undefined || isNaN(value) ? null : Math.max(0, Math.min(100, Number(value)));
    var col = v === null ? COLORS.offline : (o.invert ? (v <= o.crit ? COLORS.crit : v <= o.warn ? COLORS.warn : COLORS.ok) : colorFor(v, o.warn === undefined ? 75 : o.warn, o.crit === undefined ? 90 : o.crit));
    var start = 'M ' + (cx - r) + ' ' + cy;
    var bg = start + ' A ' + r + ' ' + r + ' 0 0 1 ' + (cx + r) + ' ' + cy;
    var fg = '';
    if (v !== null && v > 0) {
      var th = Math.PI * (v / 100), x = cx - r * Math.cos(th), y = cy - r * Math.sin(th);
      fg = '<path d="' + start + ' A ' + r + ' ' + r + ' 0 0 1 ' + x.toFixed(2) + ' ' + y.toFixed(2) + '" fill="none" stroke="' + col + '" stroke-width="' + sw + '" stroke-linecap="round"/>';
    }
    var text = v === null ? '–' : Math.round(v) + '<tspan font-size="' + Math.round(size * 0.14) + '">%</tspan>';
    return '<svg class="vac-gauge" width="' + size + '" height="' + Math.round(size * 0.68) + '" viewBox="0 0 ' + size + ' ' + Math.round(size * 0.68) + '" role="img" aria-label="' + esc(o.label || 'gauge') + ' ' + (v === null ? 'no data' : Math.round(v) + '%') + '">' +
      '<path d="' + bg + '" fill="none" stroke="var(--bs-border-color)" stroke-width="' + sw + '" stroke-linecap="round" opacity=".7"/>' + fg +
      '<text x="' + cx + '" y="' + (cy - 2) + '" text-anchor="middle" font-weight="700" font-size="' + Math.round(size * 0.24) + '" fill="currentColor">' + text + '</text></svg>' +
      (o.label ? '<div class="vac-gauge-label">' + esc(o.label) + '</div>' : '');
  }

  // ------------------------------------------------------------------ donut
  function donut(items, o) {
    o = o || {}; var size = o.size || 120, r = size * 0.38, c = 2 * Math.PI * r, cx = size / 2, total = items.reduce(function (s, i) { return s + i.value; }, 0);
    var h = '<svg width="' + size + '" height="' + size + '" viewBox="0 0 ' + size + ' ' + size + '" role="img"><circle cx="' + cx + '" cy="' + cx + '" r="' + r + '" fill="none" stroke="var(--bs-border-color)" stroke-width="' + size * 0.14 + '" opacity=".6"/>';
    var off = 0;
    if (total > 0) items.forEach(function (i) {
      if (i.value <= 0) return; var len = c * i.value / total;
      h += '<circle cx="' + cx + '" cy="' + cx + '" r="' + r + '" fill="none" stroke="' + i.color + '" stroke-width="' + size * 0.14 + '" stroke-dasharray="' + len.toFixed(2) + ' ' + (c - len).toFixed(2) + '" stroke-dashoffset="' + (-off).toFixed(2) + '" transform="rotate(-90 ' + cx + ' ' + cx + ')"><title>' + esc(i.label) + ': ' + i.value + '</title></circle>';
      off += len;
    });
    return h + '<text x="' + cx + '" y="' + (cx + size * 0.07) + '" text-anchor="middle" font-size="' + size * 0.24 + '" font-weight="700" fill="currentColor">' + (o.center === undefined ? total : o.center) + '</text></svg>';
  }

  // ------------------------------------------------------------------ sparkline
  function spark(values, w, h, color) {
    w = w || 90; h = h || 24; values = (values || []).filter(function (v) { return v !== null && v !== undefined; });
    if (values.length < 2) return '<svg width="' + w + '" height="' + h + '"></svg>';
    var max = Math.max(100, Math.max.apply(null, values)), step = w / (values.length - 1);
    var pts = values.map(function (v, i) { return (i * step).toFixed(1) + ',' + (h - 1 - (v / max) * (h - 3)).toFixed(1); });
    return '<svg class="spark" width="' + w + '" height="' + h + '" viewBox="0 0 ' + w + ' ' + h + '"><polygon points="0,' + h + ' ' + pts.join(' ') + ' ' + w + ',' + h + '" fill="' + (color || COLORS.blue) + '" opacity=".14"/><polyline fill="none" stroke="' + (color || COLORS.blue) + '" stroke-width="1.6" stroke-linejoin="round" points="' + pts.join(' ') + '"/></svg>';
  }

  // ------------------------------------------------------------------ horizontal bars (HTML)
  function hbars(rows, o) {
    o = o || {}; var max = o.max || Math.max.apply(null, [1].concat(rows.map(function (r) { return r.value || 0; })));
    return rows.map(function (r) {
      var pct = r.value === null || r.value === undefined ? 0 : Math.max(0, Math.min(100, 100 * r.value / max));
      return '<div class="vac-hbar"><div class="vac-hbar-label" title="' + esc(r.label) + '">' + (r.href ? '<a href="' + esc(r.href) + '">' + esc(r.label) + '</a>' : esc(r.label)) + '</div>' +
        '<div class="vac-hbar-track"><div class="vac-hbar-fill" style="width:' + pct.toFixed(1) + '%;background:' + (r.color || COLORS.blue) + '"></div></div>' +
        '<div class="vac-hbar-val">' + esc(r.text === undefined ? (r.value === null || r.value === undefined ? '–' : r.value) : r.text) + '</div></div>';
    }).join('');
  }

  // ------------------------------------------------------------------ line / area / bar chart
  function fmtTime(ms, spanMs, utc) {
    var d = new Date(ms), p = utc ? { h: d.getUTCHours(), m: d.getUTCMinutes(), mo: d.getUTCMonth() + 1, d: d.getUTCDate() } : { h: d.getHours(), m: d.getMinutes(), mo: d.getMonth() + 1, d: d.getDate() };
    return spanMs > 36 * 3600e3 ? pad(p.d) + '/' + pad(p.mo) + ' ' + pad(p.h) + ':' + pad(p.m) : pad(p.h) + ':' + pad(p.m);
  }
  function niceMax(v) { if (v <= 0) return 1; var p = Math.pow(10, Math.floor(Math.log10(v))), n = v / p; return (n <= 1 ? 1 : n <= 2 ? 2 : n <= 5 ? 5 : 10) * p; }

  /**
   * series: [{name, color, data: [[tMs, value|null], ...], type: 'line'|'area'|'bar', unit}]
   * o: {height, yMax, yMin, unit, thresholds: [{v, color, label}], legend: true}
   */
  function line(el, series, o) {
    o = o || {};
    var H = o.height || 170, padL = 40, padR = 12, padT = 8, padB = 22;
    // A click on a legend entry hides or shows that line (kept across refreshes of the same chart); the scale follows the lines shown.
    var hidden = el._vacHidden = el._vacHidden || {};
    var allSeries = series;
    function legendHtml() {
      return o.legend === false ? '' : '<div class="vac-legend">' + allSeries.map(function (s, i) {
        return '<button type="button" class="vac-leg no-busy' + (hidden[s.name] ? ' off' : '') + '" data-vac-s="' + i + '" aria-pressed="' + !hidden[s.name] + '" title="' + (hidden[s.name] ? 'Show' : 'Hide') + ' ' + esc(s.name) + '"><i style="background:' + (s.color || COLORS.blue) + '"></i>' + esc(s.name) + '</button>'; }).join('') + '</div>';
    }
    if (!el._vacLegend) {
      el._vacLegend = true;
      el.addEventListener('click', function (e) {
        var b = e.target.closest && e.target.closest('[data-vac-s]'); if (!b || !el._vacRender) return;
        var sr = el._vacSeries[Number(b.getAttribute('data-vac-s'))]; if (!sr) return;
        el._vacHidden[sr.name] = !el._vacHidden[sr.name]; el._vacRender();
      });
    }
    el._vacSeries = allSeries;
    function render() {
      series = allSeries.filter(function (s) { return !hidden[s.name]; });
      var W = Math.max(240, el.clientWidth || 480);
      var all = [], tmin = Infinity, tmax = -Infinity, vmax = 0;
      if (!series.length && allSeries.length) { el.classList.add('vac-chart'); el.innerHTML = legendHtml() + '<div class="vac-empty">Every line is hidden: click a name above to show it again.</div>'; return; }
      series.forEach(function (s) { s.data.forEach(function (p) { if (p[0] < tmin) tmin = p[0]; if (p[0] > tmax) tmax = p[0]; if (p[1] !== null && p[1] !== undefined) { all.push(p[1]); if (p[1] > vmax) vmax = p[1]; } }); });
      if (!isFinite(tmin) || all.length === 0) { el.innerHTML = '<div class="vac-empty">No data yet. Samples appear here after the next few polls.</div>'; return; }
      if (tmax === tmin) tmax = tmin + 60000;
      var yMin = o.yMin === undefined ? 0 : o.yMin, yMax = o.yMax || niceMax(vmax * 1.1);
      var iw = W - padL - padR, ih = H - padT - padB;
      function X(t) { return padL + iw * (t - tmin) / (tmax - tmin); }
      function Y(v) { return padT + ih * (1 - (Math.min(Math.max(v, yMin), yMax) - yMin) / (yMax - yMin)); }
      var svg = '<svg width="' + W + '" height="' + H + '" viewBox="0 0 ' + W + ' ' + H + '" class="vac-svg">';
      for (var g = 0; g <= 4; g++) {
        var gv = yMin + (yMax - yMin) * g / 4, gy = Y(gv);
        svg += '<line x1="' + padL + '" x2="' + (W - padR) + '" y1="' + gy + '" y2="' + gy + '" stroke="var(--bs-border-color)" stroke-width="1" opacity=".7"/>' +
          '<text x="' + (padL - 5) + '" y="' + (gy + 3) + '" text-anchor="end" class="vac-text">' + (yMax >= 10 ? Math.round(gv) : gv.toFixed(1)) + (g === 4 && o.unit ? '' : '') + '</text>';
      }
      var span = tmax - tmin;
      for (var k = 0; k <= 4; k++) {
        var tt = tmin + span * k / 4;
        svg += '<text x="' + X(tt) + '" y="' + (H - 6) + '" text-anchor="' + (k === 0 ? 'start' : k === 4 ? 'end' : 'middle') + '" class="vac-text">' + fmtTime(tt, span, o.utc) + '</text>';
      }
      (o.thresholds || []).forEach(function (th) {
        if (th.v > yMax) return;
        svg += '<line x1="' + padL + '" x2="' + (W - padR) + '" y1="' + Y(th.v) + '" y2="' + Y(th.v) + '" stroke="' + (th.color || COLORS.warn) + '" stroke-width="1" stroke-dasharray="4 3" opacity=".8"/>' +
          (th.label ? '<text x="' + (W - padR - 2) + '" y="' + (Y(th.v) - 3) + '" text-anchor="end" class="vac-text" fill="' + (th.color || COLORS.warn) + '">' + esc(th.label) + '</text>' : '');
      });
      series.forEach(function (s) {
        var col = s.color || COLORS.blue, type = s.type || 'line';
        if (type === 'bar') {
          var bw = Math.max(2, Math.min(18, iw / Math.max(20, s.data.length) * 0.8));
          s.data.forEach(function (p) { if (p[1] === null || p[1] === undefined || p[1] <= 0) return; var y = Y(p[1]), x = X(p[0]); svg += '<rect x="' + (x - bw / 2).toFixed(1) + '" y="' + y.toFixed(1) + '" width="' + bw.toFixed(1) + '" height="' + (padT + ih - y).toFixed(1) + '" fill="' + col + '" opacity=".85" rx="1"/>'; });
          return;
        }
        var segs = [], cur = [];
        s.data.forEach(function (p) { if (p[1] === null || p[1] === undefined) { if (cur.length) segs.push(cur); cur = []; } else cur.push([X(p[0]), Y(p[1])]); });
        if (cur.length) segs.push(cur);
        segs.forEach(function (seg) {
          var d = seg.map(function (q, i) { return (i ? 'L' : 'M') + q[0].toFixed(1) + ' ' + q[1].toFixed(1); }).join(' ');
          if (type === 'area' && seg.length > 1) svg += '<path d="' + d + ' L' + seg[seg.length - 1][0].toFixed(1) + ' ' + (padT + ih) + ' L' + seg[0][0].toFixed(1) + ' ' + (padT + ih) + ' Z" fill="' + col + '" opacity=".13"/>';
          if (seg.length === 1) svg += '<circle cx="' + seg[0][0] + '" cy="' + seg[0][1] + '" r="2.5" fill="' + col + '"/>';
          else svg += '<path d="' + d + '" fill="none" stroke="' + col + '" stroke-width="1.8" stroke-linejoin="round" stroke-linecap="round"' + (s.dash ? ' stroke-dasharray="' + s.dash + '"' : '') + '/>';
        });
      });
      svg += '<line class="vac-cursor" x1="0" x2="0" y1="' + padT + '" y2="' + (padT + ih) + '" stroke="currentColor" stroke-width="1" opacity="0" />';
      svg += '<rect class="vac-hit" x="' + padL + '" y="' + padT + '" width="' + iw + '" height="' + ih + '" fill="transparent"/></svg>';

      var legend = legendHtml();
      el.classList.add('vac-chart'); el.innerHTML = legend + svg + '<div class="vac-tip d-none"></div>';

      var hit = el.querySelector('.vac-hit'), cursor = el.querySelector('.vac-cursor'), tip = el.querySelector('.vac-tip');
      function nearest(data, t) {
        var lo = 0, hi = data.length - 1; if (hi < 0) return null;
        while (lo < hi) { var mid = (lo + hi) >> 1; if (data[mid][0] < t) lo = mid + 1; else hi = mid; }
        if (lo > 0 && Math.abs(data[lo - 1][0] - t) < Math.abs(data[lo][0] - t)) lo--;
        return data[lo];
      }
      hit.addEventListener('mousemove', function (e) {
        var rect = hit.getBoundingClientRect(), px = e.clientX - rect.left, t = tmin + span * px / iw;
        var first = nearest(series[0].data, t); if (!first) return;
        var x = X(first[0]);
        cursor.setAttribute('x1', x); cursor.setAttribute('x2', x); cursor.setAttribute('opacity', '.35');
        var rows = series.map(function (s) { var p = nearest(s.data, t); var v = p && p[1] !== null && p[1] !== undefined ? (Math.abs(p[1]) >= 100 ? Math.round(p[1]) : Math.round(p[1] * 10) / 10) + (s.unit || o.unit || '') : '–'; return '<div><i style="background:' + (s.color || COLORS.blue) + '"></i>' + esc(s.name) + ': <b>' + esc(v) + '</b></div>'; }).join('');
        tip.innerHTML = '<div class="vac-tip-time">' + esc(fmtTime(first[0], 0, o.utc) + (span > 36 * 3600e3 ? '' : '')) + '</div>' + rows;
        tip.classList.remove('d-none');
        var left = x + 14; if (left + tip.offsetWidth > W - 4) left = x - tip.offsetWidth - 14;
        tip.style.left = Math.max(4, left) + 'px'; tip.style.top = (padT + 18) + 'px';
      });
      hit.addEventListener('mouseleave', function () { cursor.setAttribute('opacity', '0'); tip.classList.add('d-none'); });
    }
    render();
    if (window.ResizeObserver && !el._vacObserved) { el._vacObserved = true; var last = el.clientWidth; new ResizeObserver(function () { if (Math.abs(el.clientWidth - last) > 4) { last = el.clientWidth; el._vacRender && el._vacRender(); } }).observe(el); }
    el._vacRender = render;
  }

  // ------------------------------------------------------------------ health timeline: one coloured block per sample
  function timeline(points, o) {
    o = o || {};
    if (!points.length) return '';
    var map = ['ok', 'warn', 'crit', 'offline'];
    return '<div class="vac-timeline" title="Server health over time (green healthy, amber warning, red critical, grey unreachable)">' + points.map(function (p) {
      return '<span style="background:' + COLORS[map[p.state] || 'ok'] + '" title="' + esc(fmtTime(p.t, 0, o.utc) + ' ' + (map[p.state] || '')) + '"></span>';
    }).join('') + '</div>';
  }

  window.VAC = { colors: COLORS, gauge: gauge, donut: donut, spark: spark, hbars: hbars, line: line, timeline: timeline, fmtTime: fmtTime };
})();
