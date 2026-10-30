/* Left menu: collapsible groups (remembered), collapsed desktop rail (remembered), phone drawer, search filter.
   The current page's group is always open; the server marks it, this script only remembers what the person opened or closed. */
(function () {
  'use strict';
  var side = document.getElementById('va-side'); if (!side) return;
  var body = document.body, toggle = document.getElementById('va-side-toggle'), closeBtn = document.getElementById('va-side-close');
  var backdrop = document.getElementById('va-backdrop'), pin = document.getElementById('va-side-collapse'), q = document.getElementById('va-side-q');
  var phone = window.matchMedia('(max-width: 991.98px)');

  function load(k, d) { try { var v = localStorage.getItem(k); return v === null ? d : v; } catch (e) { return d; } }
  function save(k, v) { try { localStorage.setItem(k, v); } catch (e) {} }

  // ---- groups: open/closed state survives navigation; the active group is always open
  var openSet = {}; try { openSet = JSON.parse(load('va-side-open', '{}')) || {}; } catch (e) { openSet = {}; }
  function setOpen(group, open, remember) {
    var head = group.querySelector('.va-side-head'), items = group.querySelector('.va-side-items');
    head.setAttribute('aria-expanded', open ? 'true' : 'false');
    items.classList.toggle('show', open);
    if (remember) { openSet[group.getAttribute('data-group')] = open; save('va-side-open', JSON.stringify(openSet)); }
  }
  Array.prototype.forEach.call(side.querySelectorAll('.va-side-group'), function (g) {
    var head = g.querySelector('.va-side-head'), id = g.getAttribute('data-group');
    var active = head.classList.contains('has-active');
    if (!active && openSet[id] === true) setOpen(g, true, false);
    head.addEventListener('click', function () {
      if (body.classList.contains('va-side-collapsed') && !phone.matches) { setCollapsed(false); setOpen(g, true, true); return; }
      setOpen(g, head.getAttribute('aria-expanded') !== 'true', true);
    });
  });

  // ---- collapsed rail (desktop)
  function setCollapsed(on) {
    body.classList.toggle('va-side-collapsed', on);
    save('va-side-collapsed', on ? '1' : '0');
    if (pin) { pin.setAttribute('aria-pressed', on ? 'true' : 'false'); pin.setAttribute('aria-label', on ? 'Expand menu' : 'Collapse menu'); pin.title = on ? 'Expand menu' : 'Collapse menu'; }
  }
  if (pin) { pin.addEventListener('click', function () { setCollapsed(!body.classList.contains('va-side-collapsed')); }); setCollapsed(body.classList.contains('va-side-collapsed')); }

  // ---- drawer (phones/tablets)
  function openDrawer() {
    side.classList.add('open'); if (backdrop) backdrop.hidden = false;
    if (toggle) toggle.setAttribute('aria-expanded', 'true');
    var a = side.querySelector('.va-side-link.active') || side.querySelector('.va-side-link'); if (a) a.focus();
  }
  function closeDrawer(refocus) {
    if (!side.classList.contains('open')) return;
    side.classList.remove('open'); if (backdrop) backdrop.hidden = true;
    if (toggle) { toggle.setAttribute('aria-expanded', 'false'); if (refocus) toggle.focus(); }
  }
  if (toggle) toggle.addEventListener('click', function () { side.classList.contains('open') ? closeDrawer(true) : openDrawer(); });
  if (closeBtn) closeBtn.addEventListener('click', function () { closeDrawer(true); });
  if (backdrop) backdrop.addEventListener('click', function () { closeDrawer(true); });
  document.addEventListener('keydown', function (e) { if (e.key === 'Escape') closeDrawer(true); });
  side.addEventListener('click', function (e) { if (e.target.closest('.va-side-link') && phone.matches) closeDrawer(false); });
  // Returning with Back must not show a drawer left open, and a resize to desktop closes it.
  window.addEventListener('pageshow', function () { closeDrawer(false); });
  (phone.addEventListener ? phone.addEventListener.bind(phone, 'change') : phone.addListener.bind(phone))(function () { closeDrawer(false); });

  // ---- keep the active entry visible
  var act = side.querySelector('.va-side-link.active'); if (act && act.scrollIntoView) act.scrollIntoView({ block: 'nearest' });

  // ---- Fix Review badge: fixes awaiting review (only rendered for people who may open Fix Review)
  var badge = document.getElementById('va-fix-badge');
  function loadBadge() {
    fetch('/api/profiler/badge', { credentials: 'same-origin' }).then(function (r) { return r.ok ? r.json() : null; }).then(function (j) {
      if (!j) return; var n = j.awaitingReview || 0;
      badge.textContent = n > 99 ? '99+' : String(n); badge.classList.toggle('d-none', n === 0);
      var tab = document.getElementById('pf-tab-badge'); if (tab) { tab.textContent = badge.textContent; tab.classList.toggle('d-none', n === 0); }
      badge.setAttribute('aria-label', n + ' fix' + (n === 1 ? '' : 'es') + ' awaiting review');
    }).catch(function () { });
  }
  if (badge) { loadBadge(); setInterval(function () { if (!document.hidden) loadBadge(); }, 60000); }

  // ---- search
  if (q) q.addEventListener('input', function () {
    var v = q.value.trim().toLowerCase(), total = 0;
    Array.prototype.forEach.call(side.querySelectorAll('.va-side-group'), function (g) {
      var any = false, label = (g.querySelector('.va-side-head .lbl') || {}).textContent || '';
      var groupHit = v && label.toLowerCase().indexOf(v) >= 0;
      Array.prototype.forEach.call(g.querySelectorAll('.va-side-link'), function (a) {
        var hit = !v || groupHit || (a.getAttribute('data-label') || '').indexOf(v) >= 0; a.style.display = hit ? '' : 'none'; if (hit) { any = true; total++; }
      });
      g.style.display = any ? '' : 'none';
      if (v && any) g.querySelector('.va-side-items').classList.add('show');
      else if (!v) setOpen(g, g.querySelector('.va-side-head').classList.contains('has-active') || openSet[g.getAttribute('data-group')] === true, false);
    });
    var home = side.querySelector('.va-side-home'); if (home) { var h = !v || 'dashboard'.indexOf(v) >= 0; home.style.display = h ? '' : 'none'; if (h) total++; }
    Array.prototype.forEach.call(side.querySelectorAll('.va-side-top'), function (a) { var hit = !v || (a.getAttribute('data-label') || '').indexOf(v) >= 0; a.style.display = hit ? '' : 'none'; if (hit) total++; });
    var none = document.getElementById('va-side-none'); if (none) none.classList.toggle('d-none', total > 0);
  });
  q && q.addEventListener('keydown', function (e) {
    if (e.key !== 'Enter') return;
    var first = Array.prototype.find.call(side.querySelectorAll('.va-side-link'), function (a) { return a.offsetParent !== null; });
    if (first) { e.preventDefault(); first.click(); }
  });
})();
