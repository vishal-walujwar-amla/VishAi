/* Column sorting for every list table (main table.table): click a column header, or focus it and press Enter / Space, to sort
   ascending, again for descending, a third time for the original order. Works for tables drawn by the server and by scripts.
   Values are compared by type: numbers (with thousands separators, %, units such as 12 MB or 3.5 s), dates, then text (natural order).
   A cell may carry data-sort="..." for an exact sort value. Opt out with data-no-sort on the table or on a header.
   The chosen order is remembered for the page, so a table that is redrawn by a live refresh keeps it. */
(function () {
  'use strict';
  var remembered = {};   // page + table position -> { col, dir }
  var UNITS = { b: 1, kb: 1024, mb: 1048576, gb: 1073741824, tb: 1099511627776, ms: 0.001, s: 1, sec: 1, min: 60, h: 3600, d: 86400 };

  function isDetail(r) { return r.classList.contains('collapse') || r.hasAttribute('data-histrow') || r.classList.contains('al-detail-row'); }
  function isFiller(r) { return r.cells.length === 1 && r.cells[0].colSpan > 1; }   // "No rows yet" placeholder
  function cellText(row, col) {
    var c = row.cells[col]; if (!c) return '';
    var v = c.getAttribute('data-sort'); return (v !== null ? v : c.textContent).trim();
  }
  function num(s) {
    var m = /^([-+]?[\d.,  ]*\d)\s*(%|[a-z]{1,3})?$/i.exec(s.replace(/^[$€£₹]\s*/, ''));
    if (!m) return null;
    var n = parseFloat(m[1].replace(/[,  ]/g, '')); if (isNaN(n)) return null;
    var u = (m[2] || '').toLowerCase(); if (u && u !== '%') { if (!(u in UNITS)) return null; n *= UNITS[u]; }
    return n;
  }
  // "just now", "5 min ago", "3 h ago", "2 days ago", "12 d ago" (what the pages print for recent times) sort as times
  var AGO = { s: 1e3, sec: 1e3, second: 1e3, m: 6e4, min: 6e4, minute: 6e4, h: 36e5, hr: 36e5, hour: 36e5, d: 864e5, day: 864e5, w: 6048e5, week: 6048e5, month: 2592e6, year: 31536e6 };
  function ago(s) {
    if (/^just now$/i.test(s)) return Date.now();
    var m = /^(?:[▲▼]\s*)?(\d+(?:\.\d+)?)\s*([a-z]+?)s?\s+ago$/i.exec(s); if (!m) return null;
    var u = AGO[m[2].toLowerCase()]; return u ? Date.now() - parseFloat(m[1]) * u : null;
  }
  function date(s) {
    var a = ago(s); if (a !== null) return a;
    if (!/\d/.test(s) || !/[-/:]|\b(jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)/i.test(s)) return null;
    var t = Date.parse(s.replace(/ UTC$/, 'Z').replace(/^(\d{4}-\d{2}-\d{2}) /, '$1T')); return isNaN(t) ? null : t;
  }
  function empty(v) { return v === '' || /^(—|–|-|n\/a|none|never|not yet|unknown)$/i.test(v); }
  function kindOf(values) {
    var filled = values.filter(function (v) { return !empty(v); });
    if (!filled.length) return 'text';
    if (filled.every(function (v) { return num(v) !== null; })) return 'num';
    if (filled.every(function (v) { return date(v) !== null; })) return 'date';
    return 'text';
  }

  function groups(body) {   // a row plus the detail rows that belong to it move together
    var out = [], cur = null;
    Array.prototype.forEach.call(body.rows, function (r) {
      if (isDetail(r) && cur) cur.push(r); else { cur = [r]; out.push(cur); }
    });
    return out;
  }

  function sort(table, col, dir) {
    var body = table.tBodies[0]; if (!body) return;
    var gs = groups(body);
    if (!table.__vaOrder || table.__vaOrder.length !== gs.length || table.__vaOrder.some(function (g) { return g[0].parentNode !== body; })) table.__vaOrder = gs.slice();
    var real = gs.filter(function (g) { return !isFiller(g[0]); });
    if (real.length < 2) return;
    var ordered;
    if (!dir) ordered = table.__vaOrder.slice();
    else {
      var vals = real.map(function (g) { return cellText(g[0], col); }), kind = kindOf(vals);
      var key = function (v) { return empty(v) ? null : kind === 'num' ? num(v) : kind === 'date' ? date(v) : v; };
      var decorated = real.map(function (g, i) { return { g: g, k: key(vals[i]), i: i }; });
      decorated.sort(function (a, b) {
        var ea = a.k === null || a.k === '', eb = b.k === null || b.k === '';
        if (ea !== eb) return ea ? 1 : -1;                                 // empty values always last
        var c = ea ? 0 : kind === 'text' ? String(a.k).localeCompare(String(b.k), undefined, { numeric: true, sensitivity: 'base' }) : a.k - b.k;
        return (c === 0 ? a.i - b.i : c) * (dir === 'desc' ? -1 : 1);
      });
      ordered = decorated.map(function (d) { return d.g; });
    }
    var frag = document.createDocumentFragment();
    ordered.forEach(function (g) { g.forEach(function (r) { frag.appendChild(r); }); });
    body.appendChild(frag);
    table.__vaSig = signature(table);
    page(table, 0);
    Array.prototype.forEach.call(table.tHead.rows[table.tHead.rows.length - 1].cells, function (th, i) {
      if (!th.classList.contains('va-sortable')) return;
      th.setAttribute('aria-sort', i === col && dir ? (dir === 'asc' ? 'ascending' : 'descending') : 'none');
    });
  }

  function signature(t) { var b = t.tBodies[0]; return b ? b.rows.length + '|' + (b.rows[0] ? b.rows[0].textContent.slice(0, 120) : '') : ''; }
  function keyOf(t) { return location.pathname + '#' + Array.prototype.indexOf.call(document.querySelectorAll('main table.table'), t); }

  function prepare(t) {
    if (t.hasAttribute('data-no-sort') || t.closest('.modal, [data-no-sort]') || !t.tHead || !t.tBodies[0]) return;
    var head = t.tHead.rows[t.tHead.rows.length - 1]; if (!head) return;
    if (!t.hasAttribute('data-va-sort')) {
      t.setAttribute('data-va-sort', '1');
      Array.prototype.forEach.call(head.cells, function (th) {
        if (th.hasAttribute('data-no-sort') || th.colSpan > 1 || !th.textContent.trim() || th.querySelector('input, button, select')) return;
        th.classList.add('va-sortable'); th.tabIndex = 0; th.setAttribute('aria-sort', 'none');
        th.title = th.title || 'Sort by ' + th.textContent.trim();
      });
    }
    var saved = remembered[keyOf(t)];
    if (saved && t.__vaSig !== signature(t)) sort(t, saved.col, saved.dir);   // the table was redrawn: keep the chosen order
  }

  function activate(th) {
    var t = th.closest('table'), col = th.cellIndex, key = keyOf(t), saved = remembered[key];
    var dir = !saved || saved.col !== col || !saved.dir ? 'asc' : saved.dir === 'asc' ? 'desc' : null;
    remembered[key] = { col: col, dir: dir };
    sort(t, col, dir);
  }
  document.addEventListener('click', function (e) { var th = e.target.closest('main th.va-sortable'); if (th && !e.target.closest('a, button, input, select')) activate(th); });
  document.addEventListener('keydown', function (e) { var th = e.target.closest && e.target.closest('main th.va-sortable'); if (th && (e.key === 'Enter' || e.key === ' ')) { e.preventDefault(); activate(th); } });

  // ---- Paging: a table with more than PAGE rows shows them a page at a time. Rows hidden by the table search stay hidden and are not counted.
  var PAGE = 50;
  function page(t, n) {
    var body = t.tBodies[0]; if (!body) return;
    var gs = groups(body).filter(function (g) { return !isFiller(g[0]); });
    gs.forEach(function (g) { g.forEach(function (r) { r.classList.remove('va-pg-hide'); }); });
    var visible = gs.filter(function (g) { return g[0].style.display !== 'none'; });
    var bar = t.__vaPager, pages = Math.ceil(visible.length / PAGE);
    if (pages <= 1) { if (bar) bar.hidden = true; return; }
    n = Math.max(0, Math.min(n, pages - 1)); t.__vaPage = n;
    visible.forEach(function (g, i) { if (i < n * PAGE || i >= (n + 1) * PAGE) g.forEach(function (r) { r.classList.add('va-pg-hide'); }); });
    if (!bar) {
      bar = t.__vaPager = document.createElement('nav'); bar.className = 'va-pager'; bar.setAttribute('aria-label', 'Table pages'); bar.__vaTable = t;
      bar.innerHTML = '<button type="button" class="btn btn-sm btn-outline-secondary no-busy" data-pg="-1" aria-label="Previous page">‹ Previous</button><span class="small text-muted" aria-live="polite"></span><button type="button" class="btn btn-sm btn-outline-secondary no-busy" data-pg="1" aria-label="Next page">Next ›</button>';
      var wrap = t.closest('.table-responsive') || t; wrap.parentNode.insertBefore(bar, wrap.nextSibling);
      bar.addEventListener('click', function (e) { var b = e.target.closest('[data-pg]'); if (b) page(t, (t.__vaPage || 0) + Number(b.getAttribute('data-pg'))); });
    }
    bar.hidden = false;
    bar.querySelector('span').textContent = 'Rows ' + (n * PAGE + 1) + '–' + Math.min((n + 1) * PAGE, visible.length) + ' of ' + visible.length + ' · page ' + (n + 1) + ' of ' + pages;
    bar.querySelector('[data-pg="-1"]').disabled = n === 0; bar.querySelector('[data-pg="1"]').disabled = n >= pages - 1;
  }
  // The table search (va-nav.js) filters first; then the pages are counted again from the first page.
  document.addEventListener('input', function (e) {
    var box = e.target.closest && e.target.closest('.va-tfilter'); if (!box) return;
    var wrap = box.nextElementSibling, t = wrap && (wrap.matches('table') ? wrap : wrap.querySelector('table.table'));
    if (t) setTimeout(function () { page(t, 0); }, 0);
  });

  var pending = null;
  function scan() {
    pending = null;
    // A page that rebuilds a table (refresh) leaves the old table's pager behind: remove pagers whose table is gone, else they pile up.
    Array.prototype.forEach.call(document.querySelectorAll('nav.va-pager'), function (bar) { if (bar.__vaTable && !bar.__vaTable.isConnected) bar.remove(); });
    Array.prototype.forEach.call(document.querySelectorAll('main table.table'), function (t) {
      prepare(t);
      var sig = signature(t); if (t.__vaPgSig !== sig) { t.__vaPgSig = sig; page(t, t.__vaPage || 0); }
    });
  }
  new MutationObserver(function () { if (!pending) pending = setTimeout(scan, 200); }).observe(document.documentElement, { childList: true, subtree: true });
  document.addEventListener('DOMContentLoaded', scan);
})();
