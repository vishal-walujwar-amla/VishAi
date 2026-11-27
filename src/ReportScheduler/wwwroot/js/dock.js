/* Movable helpers: Nexus, the Query Toolkit and VishAI can be dragged anywhere on screen. Their panels open next to wherever the button is.
 * Positions are remembered in this browser and for the signed-in user, so they follow the person. Right-click a helper to put them all back.
 * Keyboard: focus a helper and press Alt + arrow keys to move it. */
(function () {
  'use strict';
  var KEY = 'va-fab-pos', PREF = '/api/prefs/helper-positions';
  var SPECS = [{ id: 'nexus', fab: '.sg-fab', panel: '.sg-panel' }, { id: 'toolkit', fab: '.tkf-fab', panel: '.tkf-panel' }, { id: 'vishai', fab: '.vh-fab', panel: '.vh-panel' }];
  var pos = {}, wired = new WeakSet(), saveTimer = null, lastDrag = 0;

  function ls(v) { try { if (v === undefined) return JSON.parse(localStorage.getItem(KEY) || 'null'); if (v === null) localStorage.removeItem(KEY); else localStorage.setItem(KEY, JSON.stringify(v)); } catch (e) { /* storage unavailable */ } return null; }
  function clamp(n, lo, hi) { return Math.min(Math.max(n, lo), Math.max(lo, hi)); }
  function toast(t) { var d = document.createElement('div'); d.className = 'va-fab-toast'; d.textContent = t; document.body.appendChild(d); setTimeout(function () { d.remove(); }, 1800); }

  // positions are fractions of the free space, so a different window size never hides a helper
  function apply(el, p) {
    var w = el.offsetWidth, h = el.offsetHeight, vw = window.innerWidth, vh = window.innerHeight;
    el.style.left = Math.round(4 + clamp(p.fx, 0, 1) * (vw - w - 8)) + 'px'; el.style.top = Math.round(4 + clamp(p.fy, 0, 1) * (vh - h - 8)) + 'px';
    el.style.right = 'auto'; el.style.bottom = 'auto';
  }
  function remember(spec, el) {
    var w = el.offsetWidth, h = el.offsetHeight, r = el.getBoundingClientRect();
    pos[spec.id] = { fx: clamp((r.left - 4) / Math.max(1, window.innerWidth - w - 8), 0, 1), fy: clamp((r.top - 4) / Math.max(1, window.innerHeight - h - 8), 0, 1) };
    ls(pos);
    clearTimeout(saveTimer);
    saveTimer = setTimeout(function () { fetch(PREF, { method: 'PUT', credentials: 'same-origin', headers: { 'X-VishAi-Request': '1', 'Content-Type': 'application/json' }, body: JSON.stringify({ value: pos }) }).catch(function () { /* best effort */ }); }, 800);
  }

  // the panel opens beside its button, on the side with room
  function place(spec, el) {
    var panel = document.querySelector(spec.panel); if (!panel) return;
    if (window.innerWidth <= 575 || !pos[spec.id] || panel.classList.contains('d-none')) { if (window.innerWidth <= 575 || !pos[spec.id]) ['left', 'top', 'right', 'bottom'].forEach(function (k) { panel.style[k] = ''; }); return; }
    var r = el.getBoundingClientRect(), pw = panel.offsetWidth, ph = panel.offsetHeight, vw = window.innerWidth, vh = window.innerHeight, left, top;
    var below = vh - r.bottom - 16, above = r.top - 16;
    if (ph <= below || ph <= above) {                       // fits above or below the button: line up with it on the side that has room
      left = r.left + r.width / 2 > vw / 2 ? r.right - pw : r.left;
      top = ph <= below && (below >= above || ph > above) ? r.bottom + 8 : r.top - ph - 8;
    } else {                                                // a tall panel: put it beside the button instead of on top of it
      var roomRight = vw - r.right - 16, roomLeft = r.left - 16;
      left = roomRight >= pw || roomRight >= roomLeft ? r.right + 8 : r.left - pw - 8;
      top = r.top;
    }
    panel.style.left = clamp(left, 8, vw - pw - 8) + 'px'; panel.style.top = clamp(top, 8, vh - ph - 8) + 'px'; panel.style.right = 'auto'; panel.style.bottom = 'auto';
  }

  function wire(spec, el) {
    if (wired.has(el)) return; wired.add(el);
    el.classList.add('va-fab-drag');
    if (pos[spec.id]) apply(el, pos[spec.id]);
    var sx, sy, ox, oy, moving = false, down = false;

    el.addEventListener('pointerdown', function (e) {
      if (e.button !== 0) return; down = true; moving = false; sx = e.clientX; sy = e.clientY; var r = el.getBoundingClientRect(); ox = r.left; oy = r.top;
      // No native drag or text selection may start from here (it cancelled the pointer after the first move); the click still fires and focus is kept.
      if (e.pointerType === 'mouse') { e.preventDefault(); try { el.focus({ preventScroll: true }); } catch (x) { /* old browser */ } }
      try { el.setPointerCapture(e.pointerId); } catch (x) { /* a fast flick must not lose the button */ }
    });
    el.addEventListener('pointermove', function (e) {
      if (!down) return;
      var dx = e.clientX - sx, dy = e.clientY - sy;
      if (!moving && Math.abs(dx) + Math.abs(dy) < 7) return;
      if (!moving) { moving = true; el.classList.add('va-fab-moving'); }
      var w = el.offsetWidth, h = el.offsetHeight;
      el.style.left = clamp(ox + dx, 4, window.innerWidth - w - 4) + 'px'; el.style.top = clamp(oy + dy, 4, window.innerHeight - h - 4) + 'px'; el.style.right = 'auto'; el.style.bottom = 'auto';
      place(spec, el);
      e.preventDefault();
    });
    function end(e) {
      if (!down) return; down = false;
      if (moving) {
        el.classList.remove('va-fab-moving'); try { el.releasePointerCapture(e.pointerId); } catch (x) { /* already released */ }
        remember(spec, el); place(spec, el);
        lastDrag = Date.now();   // the drop must not count as a click that opens the panel (see the window listener below)
      }
      moving = false;
    }
    el.addEventListener('pointerup', end); el.addEventListener('pointercancel', end);
    // The browser's own drag (of the button's text or emoji) would cancel the pointer after the first move: the button then stopped half-way.
    el.setAttribute('draggable', 'false'); el.addEventListener('dragstart', function (e) { e.preventDefault(); });
    el.addEventListener('contextmenu', function (e) { e.preventDefault(); resetAll(); });
    el.addEventListener('keydown', function (e) {
      if (!e.altKey || !/^Arrow/.test(e.key)) return; e.preventDefault();
      var r = el.getBoundingClientRect(), step = e.shiftKey ? 80 : 24, w = el.offsetWidth, h = el.offsetHeight;
      var x = r.left + (e.key === 'ArrowRight' ? step : e.key === 'ArrowLeft' ? -step : 0), y = r.top + (e.key === 'ArrowDown' ? step : e.key === 'ArrowUp' ? -step : 0);
      el.style.left = clamp(x, 4, window.innerWidth - w - 4) + 'px'; el.style.top = clamp(y, 4, window.innerHeight - h - 4) + 'px'; el.style.right = 'auto'; el.style.bottom = 'auto';
      remember(spec, el); place(spec, el);
    });
    // a helper that was hidden when first positioned (VishAI appears later) is placed properly once it is shown
    new MutationObserver(function () { if (pos[spec.id] && el.offsetWidth && !el.classList.contains('va-fab-moving')) apply(el, pos[spec.id]); }).observe(el, { attributes: true, attributeFilter: ['class'] });
    // open panels follow the button
    var panel = document.querySelector(spec.panel);
    if (panel) new MutationObserver(function () { place(spec, el); }).observe(panel, { attributes: true, attributeFilter: ['class'] });
  }

  function resetAll() {
    pos = {}; ls(null);
    SPECS.forEach(function (s) { [s.fab, s.panel].forEach(function (sel) { var n = document.querySelector(sel); if (n) ['left', 'top', 'right', 'bottom'].forEach(function (k) { n.style[k] = ''; }); }); });
    fetch(PREF, { method: 'DELETE', credentials: 'same-origin', headers: { 'X-VishAi-Request': '1' } }).catch(function () { /* best effort */ });
    toast('Helper buttons are back in their corners');
  }

  // a window-level capture listener runs before any handler on the buttons, so it can cancel the click that follows a drop
  window.addEventListener('click', function (e) { if (Date.now() - lastDrag < 200 && e.target.closest && e.target.closest('.va-fab-drag')) { e.stopImmediatePropagation(); e.preventDefault(); } }, true);

  function scan() { SPECS.forEach(function (s) { var el = document.querySelector(s.fab); if (el) wire(s, el); }); }
  function reapply() { SPECS.forEach(function (s) { var el = document.querySelector(s.fab); if (el && pos[s.id]) { apply(el, pos[s.id]); place(s, el); } }); }

  pos = ls() || {};
  scan();
  // the helpers are built a moment after load (and VishAI only when it is switched on), so watch for them
  new MutationObserver(scan).observe(document.body, { childList: true });
  window.addEventListener('resize', reapply);
  if (!Object.keys(pos).length) {
    fetch(PREF, { credentials: 'same-origin' }).then(function (r) { return r.ok ? r.json() : null; }).then(function (d) {
      if (d && d.value && typeof d.value === 'object' && !Object.keys(pos).length) { pos = d.value; ls(pos); SPECS.forEach(function (s) { var el = document.querySelector(s.fab); if (el && pos[s.id]) apply(el, pos[s.id]); }); }
    }).catch(function () { /* offline or signed out */ });
  }
})();
