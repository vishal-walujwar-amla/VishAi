/* VishAi tile layout: drag to reorder, S / M / L / XL sizes, saved per user (database) and per browser (localStorage).
 *
 * Markup contract: a container has data-layout-key="<key>"; each tile inside it has data-tile-id="<unique id>".
 * Several containers can share one key (one order list, one toolbar). An element with data-layout-host="<key>" hosts the toolbar,
 * otherwise it is placed before the first container. Pages that rebuild their tiles call VATiles.init() again afterwards.
 * Sizes: s = compact (secondary details hidden via .va-hide-s), m = normal, l = twice as wide, xl = three times as wide.
 */
(function () {
  'use strict';
  var HDR = { 'X-VishAi-Request': '1' };
  var SIZES = ['s', 'm', 'l', 'xl'];
  var states = {};

  function lsGet(key) { try { return JSON.parse(localStorage.getItem('va-layout-' + key) || 'null'); } catch (e) { return null; } }
  function lsSet(key, val) { try { if (val === null) localStorage.removeItem('va-layout-' + key); else localStorage.setItem('va-layout-' + key, JSON.stringify(val)); } catch (e) { /* storage unavailable */ } }
  function containers(key) { return Array.prototype.slice.call(document.querySelectorAll('[data-layout-key="' + key + '"]')); }
  function tilesOf(c) { return Array.prototype.filter.call(c.children, function (e) { return e.hasAttribute && e.hasAttribute('data-tile-id'); }); }
  function idOf(el) { return el.getAttribute('data-tile-id'); }
  function clean(layout) {
    var out = { order: [], sizes: {} };
    if (layout && Array.isArray(layout.order)) out.order = layout.order.filter(function (x) { return typeof x === 'string'; }).slice(0, 500);
    if (layout && layout.sizes && typeof layout.sizes === 'object') Object.keys(layout.sizes).slice(0, 500).forEach(function (k) { if (SIZES.indexOf(layout.sizes[k]) >= 0) out.sizes[k] = layout.sizes[k]; });
    return out;
  }

  function state(key) {
    if (!states[key]) states[key] = { key: key, layout: clean(lsGet(key)), editing: false, drag: null, timer: null, bar: null, loaded: false, defaults: {} };
    return states[key];
  }

  function defaultSize(el, c) { return el.getAttribute('data-default-size') || c.getAttribute('data-default-size') || 'm'; }

  function apply(c) {
    var st = state(c.getAttribute('data-layout-key'));
    var items = tilesOf(c);
    var rank = {}; st.layout.order.forEach(function (id, i) { rank[id] = i; });
    var indexed = items.map(function (el, i) { return { el: el, i: i, r: rank[idOf(el)] === undefined ? 1e6 : rank[idOf(el)] }; });
    indexed.sort(function (a, b) { return a.r - b.r || a.i - b.i; });
    indexed.forEach(function (x) { c.appendChild(x.el); });
    items.forEach(function (el) { el.setAttribute('data-size', st.layout.sizes[idOf(el)] || defaultSize(el, c)); });
    if (st.editing) decorate(c, true);
  }

  function decorate(c, on) {
    c.classList.toggle('va-editing', on);
    tilesOf(c).forEach(function (el) {
      var bar = el.querySelector(':scope > .va-edit-bar');
      if (!on) { if (bar) bar.remove(); var rh = el.querySelector(':scope > .va-resize'); if (rh) rh.remove(); el.removeAttribute('draggable'); return; }
      el.setAttribute('draggable', 'true');
      if (!bar) {
        bar = document.createElement('span'); bar.className = 'va-edit-bar'; bar.setAttribute('role', 'toolbar'); bar.setAttribute('aria-label', 'Tile layout');
        bar.innerHTML = '<span role="button" tabindex="0" data-va="left" title="Move earlier" aria-label="Move earlier">◀</span><span role="button" tabindex="0" data-va="right" title="Move later" aria-label="Move later">▶</span>' +
          '<i></i>' + SIZES.map(function (s) { return '<span role="button" tabindex="0" data-va-size="' + s + '" title="Size ' + s.toUpperCase() + '" aria-label="Size ' + s.toUpperCase() + '">' + s.toUpperCase() + '</span>'; }).join('');
        el.appendChild(bar);
      }
      if (!el.querySelector(':scope > .va-resize')) {
        var h = document.createElement('span'); h.className = 'va-resize'; h.title = 'Drag to resize'; h.setAttribute('aria-hidden', 'true'); h.setAttribute('draggable', 'false'); el.appendChild(h);
      }
      Array.prototype.forEach.call(bar.querySelectorAll('[data-va-size]'), function (b) { b.classList.toggle('on', b.getAttribute('data-va-size') === el.getAttribute('data-size')); });
    });
  }

  function collect(key) {
    var st = state(key), order = [], sizes = {};
    containers(key).forEach(function (c) {
      tilesOf(c).forEach(function (el) {
        order.push(idOf(el));
        var s = el.getAttribute('data-size');
        if (s && s !== defaultSize(el, c)) sizes[idOf(el)] = s;
      });
    });
    st.layout = { order: order, sizes: sizes };
  }

  function save(key) {
    var st = state(key);
    collect(key); lsSet(key, st.layout);
    clearTimeout(st.timer);
    st.timer = setTimeout(function () {
      fetch('/api/prefs/layout-' + key, { method: 'PUT', headers: Object.assign({ 'Content-Type': 'application/json' }, HDR), credentials: 'same-origin', body: JSON.stringify({ value: st.layout }) }).catch(function () { /* signed out: the browser copy still works */ });
    }, 400);
  }

  function toolbar(key) {
    var st = state(key);
    var cs = containers(key); if (!cs.length) return;
    var host = document.querySelector('[data-layout-host="' + key + '"]');
    if (st.bar && st.bar.isConnected) return st.bar;
    var bar = document.createElement('div'); bar.className = 'va-layout-bar'; bar.setAttribute('data-layout-bar', key);
    if (host) host.appendChild(bar); else cs[0].parentElement.insertBefore(bar, cs[0]);
    st.bar = bar; paintBar(key); return bar;
  }

  function paintBar(key) {
    var st = state(key); if (!st.bar) return;
    st.bar.innerHTML = st.editing
      ? '<span class="va-layout-hint">Drag a tile to move it, drag its bottom-right corner to resize, or use ◀ ▶ and S M L XL.</span><button type="button" class="btn btn-sm btn-primary no-busy" data-va-done>Done</button><button type="button" class="btn btn-sm btn-outline-secondary no-busy" data-va-reset>Reset layout</button>'
      : '<button type="button" class="btn btn-sm btn-outline-secondary no-busy" data-va-edit title="Reorder and resize these tiles">✎ Customize layout</button>';
  }

  function setEditing(key, on) {
    var st = state(key); st.editing = on;
    containers(key).forEach(function (c) { decorate(c, on); });
    paintBar(key);
    if (!on) save(key);
  }

  function reset(key) {
    var st = state(key);
    st.layout = { order: [], sizes: {} }; lsSet(key, null);
    containers(key).forEach(function (c) {
      var items = tilesOf(c);
      items.sort(function (a, b) { return Number(a.getAttribute('data-va-pos') || 0) - Number(b.getAttribute('data-va-pos') || 0); });
      items.forEach(function (el) { c.appendChild(el); el.setAttribute('data-size', defaultSize(el, c)); });
      decorate(c, st.editing);
    });
    fetch('/api/prefs/layout-' + key, { method: 'DELETE', headers: HDR, credentials: 'same-origin' }).catch(function () { /* ignore */ });
  }

  function init() {
    var seen = {};
    Array.prototype.forEach.call(document.querySelectorAll('[data-layout-key]'), function (c) {
      var key = c.getAttribute('data-layout-key'); var st = state(key);
      tilesOf(c).forEach(function (el, i) { if (!el.hasAttribute('data-va-pos')) el.setAttribute('data-va-pos', String(i)); });   // the default order, for Reset
      apply(c);
      if (!seen[key]) { seen[key] = true; toolbar(key); if (!st.loaded) { st.loaded = true; fromServer(key); } }
    });
  }

  function fromServer(key) {
    fetch('/api/prefs/layout-' + key, { headers: HDR, credentials: 'same-origin' }).then(function (r) { return r.ok && !r.redirected ? r.json() : null; }).then(function (d) {
      if (!d || !d.value) return;
      var st = state(key); if (st.editing) return;
      st.layout = clean(d.value); lsSet(key, st.layout);
      containers(key).forEach(apply);
    }).catch(function () { /* anonymous or offline: keep the browser copy */ });
  }

  // ---- events (delegated, so they survive pages that rebuild their tiles)
  function containerOf(el) { return el && el.closest ? el.closest('[data-layout-key]') : null; }
  function tileOf(el) { return el && el.closest ? el.closest('[data-tile-id]') : null; }

  function move(tile, dir) {
    var c = tile.parentElement, items = tilesOf(c), i = items.indexOf(tile), j = i + dir;
    if (j < 0 || j >= items.length) return;
    if (dir < 0) c.insertBefore(tile, items[j]); else c.insertBefore(tile, items[j].nextSibling);
    save(c.getAttribute('data-layout-key'));
    tile.focus && tile.scrollIntoView({ block: 'nearest', behavior: 'smooth' });
  }

  document.addEventListener('click', function (e) {
    var edit = e.target.closest('[data-va-edit]'), done = e.target.closest('[data-va-done]'), rst = e.target.closest('[data-va-reset]');
    var bar = e.target.closest('[data-layout-bar]');
    if (bar && (edit || done || rst)) {
      var key = bar.getAttribute('data-layout-bar');
      if (edit) setEditing(key, true); else if (done) setEditing(key, false); else if (rst && confirm('Put these tiles back in the default order and size?')) reset(key);
      return;
    }
    var c = containerOf(e.target);
    if (!c || !c.classList.contains('va-editing')) return;
    var tile = tileOf(e.target); if (!tile) return;
    var btn = e.target.closest('.va-edit-bar [role=button]');
    e.preventDefault(); e.stopPropagation();   // while customizing, tiles never navigate
    if (!btn) return;
    if (btn.hasAttribute('data-va-size')) { tile.setAttribute('data-size', btn.getAttribute('data-va-size')); decorate(c, true); save(c.getAttribute('data-layout-key')); }
    else if (btn.getAttribute('data-va') === 'left') move(tile, -1);
    else if (btn.getAttribute('data-va') === 'right') move(tile, 1);
  }, true);

  // Drag the corner handle sideways to resize: the tile snaps to S / M / L / XL by how many grid columns it covers.
  document.addEventListener('pointerdown', function (e) {
    var h = e.target.closest && e.target.closest('.va-resize'); if (!h) return;
    var tile = tileOf(h), c = containerOf(h); if (!tile || !c || !c.classList.contains('va-editing')) return;
    e.preventDefault(); e.stopPropagation();
    tile.removeAttribute('draggable');
    var key = c.getAttribute('data-layout-key'), rect = tile.getBoundingClientRect();
    var cols = getComputedStyle(c).gridTemplateColumns.split(' ').length || 1, colW = (c.getBoundingClientRect().width) / cols;
    var startSize = tile.getAttribute('data-size') || 'm', startSpan = startSize === 'xl' ? 3 : startSize === 'l' ? 2 : 1;
    var x0 = e.clientX; tile.classList.add('va-resizing');
    function move(ev) {
      var span = Math.max(1, Math.min(3, Math.round((rect.width + (ev.clientX - x0)) / colW)));
      // S (compact) when dragged narrower than a normal tile by more than a third of a column
      var size = span >= 3 ? 'xl' : span === 2 ? 'l' : (rect.width + (ev.clientX - x0)) < colW * 0.62 ? 's' : 'm';
      if (tile.getAttribute('data-size') !== size) tile.setAttribute('data-size', size);
    }
    function up() {
      document.removeEventListener('pointermove', move); document.removeEventListener('pointerup', up);
      tile.classList.remove('va-resizing'); tile.setAttribute('draggable', 'true'); decorate(c, true); save(key);
    }
    document.addEventListener('pointermove', move); document.addEventListener('pointerup', up);
  }, true);

  document.addEventListener('keydown', function (e) {
    if ((e.key === 'Enter' || e.key === ' ') && e.target.matches && e.target.matches('.va-edit-bar [role=button]')) { e.preventDefault(); e.target.click(); }
  });

  document.addEventListener('dragstart', function (e) {
    var c = containerOf(e.target), tile = tileOf(e.target);
    if (!c || !tile || !c.classList.contains('va-editing')) return;
    var st = state(c.getAttribute('data-layout-key')); st.drag = tile;
    e.dataTransfer.effectAllowed = 'move'; try { e.dataTransfer.setData('text/plain', idOf(tile)); } catch (err) { /* old browsers */ }
    setTimeout(function () { tile.classList.add('va-dragging'); }, 0);
  });
  document.addEventListener('dragover', function (e) {
    var c = containerOf(e.target); if (!c || !c.classList.contains('va-editing')) return;
    var st = state(c.getAttribute('data-layout-key')); var drag = st.drag;
    if (!drag || drag.parentElement !== c) return;
    e.preventDefault(); e.dataTransfer.dropEffect = 'move';
    var over = tileOf(e.target); if (!over || over === drag || over.parentElement !== c) return;
    var r = over.getBoundingClientRect();
    // later half of the tile in reading order: below its middle band, or right of centre when level with it
    var midY = r.top + r.height / 2, band = r.height * 0.25;
    var after = e.clientY > midY + band || (Math.abs(e.clientY - midY) <= band && e.clientX > r.left + r.width / 2);
    c.insertBefore(drag, after ? over.nextSibling : over);
  });
  function endDrag() {
    Object.keys(states).forEach(function (k) {
      var st = states[k]; if (!st.drag) return;
      st.drag.classList.remove('va-dragging'); st.drag = null; save(k);
    });
  }
  document.addEventListener('drop', function (e) { if (containerOf(e.target)) e.preventDefault(); endDrag(); });
  document.addEventListener('dragend', endDrag);

  window.VATiles = {
    init: init,
    isEditing: function (key) { return !!(states[key] && states[key].editing); },
    /** Saves the current order and sizes of a key's tiles (a page that moved tiles itself, e.g. the Command center's arrange mode). */
    save: function (key) { save(key); },
    layout: function (key) { return state(key).layout; }
  };
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', init); else init();
})();
