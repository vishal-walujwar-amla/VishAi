/* VishAi navigation state and search.
 *
 * 1. VAState: the state a person sees (tab, panel, database, filters) lives in the URL, so Back / Forward / reload return to exactly that point.
 *    Pages call VAState.set({...}, push) when the user changes something and VAState.onPop(fn) to re-apply it on Back / Forward.
 * 2. Scroll position is saved per history entry and restored once the page has finished loading its data.
 * 3. Bootstrap tabs keep their selection in the address (#tab-id).
 * 4. Search: every table with enough rows gets a "Search this table" box, and every page of tiles gets a tile search. No per-page code needed.
 */
(function () {
  'use strict';

  // ------------------------------------------------------------------ 1. URL state
  var popHandlers = [];
  var VAState = {
    get: function (k) { return new URLSearchParams(location.search).get(k); },
    set: function (obj, push) {
      var u = new URL(location.href), changed = false;
      Object.keys(obj).forEach(function (k) {
        var v = obj[k], cur = u.searchParams.get(k);
        if (v === null || v === undefined || v === '') { if (cur !== null) { u.searchParams.delete(k); changed = true; } }
        else if (String(v) !== cur) { u.searchParams.set(k, String(v)); changed = true; }
      });
      if (!changed) return;
      try { (push ? history.pushState : history.replaceState).call(history, { va: 1 }, '', u.pathname + u.search + u.hash); } catch (e) { /* sandboxed */ }
    },
    onPop: function (fn) { popHandlers.push(fn); }
  };
  window.VAState = VAState;
  window.addEventListener('popstate', function (e) {
    if (overlayPop(e)) return;                                              // Back closed a dialog or drawer: the page itself did not change
    popHandlers.forEach(function (fn) { try { fn(); } catch (err) { /* one page's handler must not break the others */ } });
    restoreScroll(true);
  });

  // ------------------------------------------------------------------ 2. scroll
  try { history.scrollRestoration = 'manual'; } catch (e) { /* ignore */ }
  var scrollKey = function () { return 'va-sy:' + location.pathname + location.search; };
  var saveTimer = null, restoring = null;
  function saveScroll() { if (restoring) return; try { sessionStorage.setItem(scrollKey(), String(Math.round(window.scrollY))); } catch (e) { /* ignore */ } }
  window.addEventListener('scroll', function () { clearTimeout(saveTimer); saveTimer = setTimeout(saveScroll, 120); }, { passive: true });
  window.addEventListener('pagehide', function () { if (restoring) restoring(); saveScroll(); });
  /** Pages draw their data after load, and panels above the saved spot often arrive later still (the Command center's maintenance panel, alerts,
   *  charts). One scrollTo at the first moment the page is tall enough left people far below where they were (900 px came back as 2352 px), so
   *  the position is held: re-applied whenever the page grows, with the browser's scroll anchoring off, until the height has been steady for
   *  1.5 s, 15 s have passed, or the person scrolls, clicks or types themselves. */
  function restoreScroll(force) {
    var y = 0;
    try { y = Number(sessionStorage.getItem(scrollKey())) || 0; } catch (e) { /* ignore */ }
    if (restoring) restoring();
    if (!y) return;
    var nav = (performance.getEntriesByType && performance.getEntriesByType('navigation')[0]) || {};
    if (!force && nav.type !== 'back_forward' && nav.type !== 'reload') return;
    var root = document.documentElement, anchor = root.style.overflowAnchor, start = Date.now(), lastH = -1, steady = start, done = false;
    var stops = ['wheel', 'touchstart', 'keydown', 'mousedown'];
    function end() {
      if (done) return; done = true; clearInterval(t); restoring = null; root.style.overflowAnchor = anchor;
      stops.forEach(function (n) { window.removeEventListener(n, end, true); });
    }
    root.style.overflowAnchor = 'none';
    stops.forEach(function (n) { window.addEventListener(n, end, { capture: true, passive: true }); });
    restoring = end;
    var t = setInterval(function () {
      var h = root.scrollHeight, tall = h >= y + window.innerHeight - 40, late = Date.now() - start > 15000;
      if (h !== lastH) { lastH = h; steady = Date.now(); }
      if ((tall || late) && Math.abs(window.scrollY - y) > 2) window.scrollTo({ top: y, left: 0, behavior: 'instant' });   // never the theme's smooth scroll: it fights the re-apply
      if (late || (tall && Date.now() - steady > 1500)) end();
    }, 100);
  }

  // ------------------------------------------------------------------ 2b. Back closes a dialog or drawer instead of leaving the page
  // Opening a Bootstrap modal or offcanvas adds one history entry (same address); Back then closes it, as people expect from a phone or a
  // modern web app. Closing it any other way (✕, Escape, a button) removes that entry again, so Back afterwards still leaves the page.
  // An overlay that should not do this carries data-va-no-history.
  var overlays = [], skipPops = 0, pushWhenPopped = false, leaving = false;
  if (window.navigation && navigation.addEventListener) {
    navigation.addEventListener('navigate', function (e) { if (e.destination && e.destination.sameDocument === false) leaving = true; });
  }
  window.addEventListener('pagehide', function () { leaving = true; });
  window.addEventListener('pageshow', function () { leaving = false; overlays = []; skipPops = 0; pushWhenPopped = false; });
  function overlayEntry() {
    if (history.state && history.state.vaOverlay) return;
    try { history.pushState(Object.assign({}, history.state || {}, { va: 1, vaOverlay: 1 }), '', location.href); } catch (e) { /* sandboxed */ }
  }
  function overlayShown(e) {
    var el = e.target;
    if (!el || !el.classList || el.hasAttribute('data-va-no-history') || overlays.indexOf(el) >= 0) return;
    if (!el.classList.contains('modal') && !el.classList.contains('offcanvas')) return;
    overlays.push(el);
    if (overlays.length === 1) { if (skipPops > 0) pushWhenPopped = true; else overlayEntry(); }
  }
  function overlayHidden(e) {
    var el = e.target, i = overlays.indexOf(el);
    if (i < 0) return;
    overlays.splice(i, 1);
    if (el.__vaPopped) { el.__vaPopped = false; return; }                 // closed by Back: its entry is already gone
    if (overlays.length) return;
    // a short wait: one dialog often closes as the next opens (Fix -> action dialog); that one keeps the entry
    setTimeout(function () {
      if (overlays.length || leaving || !(history.state && history.state.vaOverlay)) return;
      skipPops++; history.back();
    }, 400);
  }
  function overlayPop(e) {
    if (skipPops > 0) {                                                     // our own back() after a dialog was closed
      skipPops--;
      if (pushWhenPopped) { pushWhenPopped = false; if (overlays.length) overlayEntry(); }
      return true;
    }
    if (overlays.length) {
      overlays.slice().forEach(function (el) {
        el.__vaPopped = true;
        var B = window.bootstrap, inst = B && (el.classList.contains('modal') ? B.Modal.getInstance(el) : B.Offcanvas.getInstance(el));
        if (inst) inst.hide(); else el.__vaPopped = false;
      });
      return true;
    }
    return !!(e && e.state && e.state.vaOverlay);                         // Forward onto an entry of a dialog that is closed: nothing to do
  }
  ['shown.bs.modal', 'shown.bs.offcanvas'].forEach(function (n) { document.addEventListener(n, overlayShown); });
  ['hidden.bs.modal', 'hidden.bs.offcanvas'].forEach(function (n) { document.addEventListener(n, overlayHidden); });
  window.addEventListener('load', function () { restoreScroll(false); });

  // ------------------------------------------------------------------ 3. bootstrap tabs in the address
  document.addEventListener('shown.bs.tab', function (e) {
    var t = e.target && e.target.getAttribute && e.target.getAttribute('data-bs-target');
    if (!t || t.charAt(0) !== '#' || e.target.closest('#group-tabs, .modal, .offcanvas')) return;   // a tab inside a dialog is not a page state
    if (location.hash !== t) { try { history.pushState({ va: 1 }, '', location.pathname + location.search + t); } catch (err) { /* ignore */ } }
  });
  var initialTabs = [];
  document.addEventListener('DOMContentLoaded', function () { initialTabs = Array.prototype.slice.call(document.querySelectorAll('[data-bs-toggle="tab"].active')).filter(function (b) { return !b.closest('#group-tabs'); }); });
  function showTabFromHash() {
    if (!window.bootstrap) return;
    if (!location.hash) { initialTabs.forEach(function (b) { if (b.isConnected && !b.classList.contains('active')) bootstrap.Tab.getOrCreateInstance(b).show(); }); return; }
    var btn = document.querySelector('[data-bs-toggle="tab"][data-bs-target="' + CSS.escape(location.hash).replace(/^\\#/, '#') + '"]') || document.querySelector('[data-bs-toggle="tab"][data-bs-target="' + location.hash + '"]');
    if (btn && !btn.classList.contains('active')) bootstrap.Tab.getOrCreateInstance(btn).show();
  }
  window.addEventListener('hashchange', showTabFromHash);
  window.addEventListener('popstate', showTabFromHash);
  document.addEventListener('DOMContentLoaded', function () { setTimeout(showTabFromHash, 0); });

  // ------------------------------------------------------------------ 4a. table search
  var remembered = {};   // page + table position -> last query, so a table that is redrawn (live refresh) keeps its filter
  function plain(s) { return (s || '').toLowerCase(); }

  function attachTable(t, idx) {
    if (t.getAttribute('data-va-filter') || t.closest('[data-no-filter], .modal, .va-tfilter') || t.closest('thead') ) return;
    var body = t.tBodies[0]; if (!body) return;
    var isDetail = function (r) { return r.classList.contains('collapse') || r.hasAttribute('data-histrow'); };
    var rows = Array.prototype.filter.call(body.rows, function (r) { return !isDetail(r); });
    if (rows.length < 4) return;
    t.setAttribute('data-va-filter', '1');
    var wrap = t.closest('.table-responsive') || t;
    // A page that redraws its table (refresh every minute) keeps the same wrapper: reuse its box, never stack a new one above it.
    var prev = wrap.previousElementSibling, box;
    if (prev && prev.classList.contains('va-tfilter')) { box = prev.cloneNode(true); prev.replaceWith(box); }
    else {
      box = document.createElement('div'); box.className = 'va-tfilter px-3 py-2';
      box.innerHTML = '<input type="search" class="form-control form-control-sm" style="max-width:340px" placeholder="Search this table…" aria-label="Search this table"><span class="small text-muted ms-2" data-count></span>';
      wrap.parentNode.insertBefore(box, wrap);
    }
    var input = box.firstChild, count = box.querySelector('[data-count]'), key = location.pathname + '#' + idx;
    function apply() {
      var q = plain(input.value).trim(), shown = 0;
      Array.prototype.forEach.call(body.rows, function (r, i) {
        if (isDetail(r)) return;
        var hit = !q || plain(r.textContent).indexOf(q) >= 0;
        r.style.display = hit ? '' : 'none'; if (hit) shown++;
        var n = body.rows[i + 1]; while (n && isDetail(n)) { n.style.display = hit ? '' : 'none'; n = n.nextElementSibling; }
      });
      count.textContent = q ? shown + ' of ' + rows.length : '';
      remembered[key] = input.value;
    }
    input.addEventListener('input', apply);
    if (remembered[key]) { input.value = remembered[key]; apply(); }
  }
  function wrapTables() {
    Array.prototype.forEach.call(document.querySelectorAll('main table.table'), function (t) {
      if (t.closest('.table-responsive') || t.closest('.modal') || t.getAttribute('data-va-wrapped')) return;
      t.setAttribute('data-va-wrapped', '1');
      var w = document.createElement('div'); w.className = 'table-responsive'; t.parentNode.insertBefore(w, t); w.appendChild(t);
    });
  }
  // A box whose table was replaced by other content (or removed) is left behind: drop it.
  function dropOrphans() {
    Array.prototype.forEach.call(document.querySelectorAll('main .va-tfilter'), function (b) {
      var n = b.nextElementSibling;
      // Kept only while the next element is (or holds) the table it searches; a redrawn table gets its box again from attachTable.
      var t = n && (n.matches('table') ? n : n.querySelector('table[data-va-filter]'));
      if (!t || !t.getAttribute('data-va-filter')) b.remove();
    });
  }
  function attachAll() {
    dropOrphans(); wrapTables(); Array.prototype.forEach.call(document.querySelectorAll('main table.table'), attachTable); }

  // ------------------------------------------------------------------ 4b. tile search (home, dashboard, hubs)
  function attachTiles() {
    var main = document.querySelector('main'); if (!main || main.querySelector('#va-tile-q')) return;
    var sections = main.querySelectorAll('.va-tile-section:not(.va-tile-section-compact)');
    if (!sections.length) return;
    var box = document.createElement('div'); box.className = 'mb-3';
    box.innerHTML = '<input id="va-tile-q" type="search" class="form-control" style="max-width:420px" placeholder="Search tools…" aria-label="Search tools">';
    sections[0].parentNode.insertBefore(box, sections[0]);
    box.firstChild.addEventListener('input', function (e) {
      var q = plain(e.target.value).trim();
      Array.prototype.forEach.call(sections, function (s) {
        var any = false;
        Array.prototype.forEach.call(s.querySelectorAll('.va-tile'), function (t) { var hit = !q || plain(t.textContent).indexOf(q) >= 0; t.style.display = hit ? '' : 'none'; if (hit) any = true; });
        s.style.display = any ? '' : 'none';
      });
    });
  }

  var pending = null;
  function scan() { pending = null; attachAll(); attachTiles(); }
  new MutationObserver(function () { if (!pending) pending = setTimeout(scan, 250); }).observe(document.documentElement, { childList: true, subtree: true });
  document.addEventListener('DOMContentLoaded', scan);
})();
