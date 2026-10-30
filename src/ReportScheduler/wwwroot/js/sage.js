/* Nexus 100+: the application guide. A chat that opens the right screen when you type a menu, report, server or keyword.
 * Left-bottom button (or Ctrl+K, or "/" on any page). Quick-access chips, live suggestions while typing, "Browse everything" index.
 * No AI key needed: matching is done by the server (/api/sage/ask) over the menus, reports, backup jobs and servers you may open. */
(function () {
  'use strict';
  if (/^\/m(\/|$)/i.test(location.pathname) || !document.getElementById('va-bell')) return;   // not on the mobile app, not signed out
  var HDR = { 'X-VishAi-Request': '1', 'Content-Type': 'application/json' };
  var RECENT_KEY = 'va-sage-recent', COUNT_KEY = 'va-sage-count';
  var root, fab, panel, msgs, input, sug, chips, browse, indexCache = null, open = false, busy = false, pendingNav = null, selIdx = -1, sugTimer = null, sugSeq = 0, reduce = window.matchMedia && matchMedia('(prefers-reduced-motion: reduce)').matches;
  var DEFAULTS = ['Alerts', 'Databases', 'Reports', 'Backups', 'SQL Agent jobs', 'Users & roles', 'Command center', 'Performance Advisor'];

  function esc(s) { return String(s === null || s === undefined ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function md(s) { return esc(s).replace(/\*\*([^*]+)\*\*/g, '<b>$1</b>').replace(/\*([^*]+)\*/g, '<i>$1</i>').replace(/\n- /g, '<br>• ').replace(/\n/g, '<br>'); }
  function ls(key, val) { try { if (val === undefined) return JSON.parse(localStorage.getItem(key) || 'null'); localStorage.setItem(key, JSON.stringify(val)); } catch (e) { /* storage unavailable */ } return null; }
  function api(method, path, body) {
    return fetch('/api/sage' + path, { method: method, credentials: 'same-origin', headers: HDR, body: body ? JSON.stringify(body) : undefined }).then(function (r) {
      if (r.redirected && /\/Login/i.test(r.url)) { location.href = '/Login'; throw new Error('Signed out'); }
      if (!r.ok) throw new Error('Nexus could not answer (' + r.status + ')'); return r.json();
    });
  }

  // ------------------------------------------------------------------ build
  function build() {
    fab = document.createElement('button'); fab.type = 'button'; fab.id = 'sg-fab'; fab.className = 'sg-fab'; fab.setAttribute('aria-label', 'Open Nexus, the application guide (Ctrl+K)'); fab.title = 'Nexus: find any screen or report (Ctrl+K) · drag to move, right-click to reset';
    fab.innerHTML = '<span class="sg-ring"></span><span class="sg-fab-ico">🧭</span><span class="sg-fab-txt">Nexus<small>Find any page</small></span>';
    panel = document.createElement('div'); panel.id = 'sg-panel'; panel.className = 'sg-panel d-none'; panel.setAttribute('role', 'dialog'); panel.setAttribute('aria-label', 'Nexus, the application guide');
    panel.innerHTML =
      '<div class="sg-head"><div class="sg-avatar"><span>🧭</span></div><div class="sg-who"><b>Nexus <span class="sg-badge">100+ yrs experience</span></b><small>Your guide to every screen, report and server</small></div>' +
      '<div class="sg-head-btn"><button type="button" data-tab="chat" class="on" title="Chat">💬</button><button type="button" data-tab="browse" title="Browse everything">📚</button><button type="button" data-close title="Close (Esc)">✕</button></div></div>' +
      '<div class="sg-body"><div class="sg-chat"><div class="sg-msgs" role="log" aria-live="polite"></div><div class="sg-chips"></div></div>' +
      '<div class="sg-browse d-none"><input type="search" class="sg-bsearch" placeholder="Filter the index…" aria-label="Filter the index"><div class="sg-blist"></div></div></div>' +
      '<div class="sg-sug d-none" role="listbox"></div>' +
      '<form class="sg-input" autocomplete="off"><input type="text" maxlength="200" placeholder="Type a menu, report, server or keyword…" aria-label="Where do you want to go?"><button type="submit" aria-label="Go">➜</button></form>' +
      '<div class="sg-foot">↑↓ pick · Enter opens · Ctrl+Enter new tab · Esc closes</div>';
    document.body.appendChild(fab); document.body.appendChild(panel);
    msgs = panel.querySelector('.sg-msgs'); input = panel.querySelector('.sg-input input'); sug = panel.querySelector('.sg-sug'); chips = panel.querySelector('.sg-chips'); browse = panel.querySelector('.sg-browse');

    fab.addEventListener('click', function () { open ? close() : show(); });
    panel.addEventListener('click', function (e) {
      if (e.target.closest('[data-close]')) return close();
      var tab = e.target.closest('[data-tab]'); if (tab) return switchTab(tab.getAttribute('data-tab'));
      var chip = e.target.closest('[data-q]'); if (chip) { input.value = ''; return ask(chip.getAttribute('data-q'), false); }
      var go = e.target.closest('[data-go]'); if (go) return navigate({ title: go.getAttribute('data-title'), url: go.getAttribute('data-go'), icon: go.getAttribute('data-icon') }, e.ctrlKey || e.metaKey);
      if (e.target.closest('[data-stay]')) return cancelNav();
      if (e.target.closest('[data-vishai]')) { var q = e.target.closest('[data-vishai]').getAttribute('data-vishai'); close(); if (window.VishAiWidget) window.VishAiWidget.ask(q); }
      if (e.target.closest('[data-browse]')) switchTab('browse');
    });
    panel.querySelector('form').addEventListener('submit', function (e) { e.preventDefault(); var t = input.value.trim(); if (!t) return; var picked = selIdx >= 0 ? sug.querySelectorAll('[data-go]')[selIdx] : null; if (picked) { navigate({ title: picked.getAttribute('data-title'), url: picked.getAttribute('data-go'), icon: picked.getAttribute('data-icon') }, e.ctrlKey || e.metaKey); return; } input.value = ''; hideSug(); ask(t, e.ctrlKey || e.metaKey); });
    input.addEventListener('input', function () { clearTimeout(sugTimer); var t = input.value.trim(); if (t.length < 2) return hideSug(); sugTimer = setTimeout(function () { suggest(t); }, 140); });
    input.addEventListener('keydown', function (e) {
      var items = sug.querySelectorAll('[data-go]');
      if (e.key === 'ArrowDown' && items.length) { e.preventDefault(); selIdx = (selIdx + 1) % items.length; markSel(items); }
      else if (e.key === 'ArrowUp' && items.length) { e.preventDefault(); selIdx = (selIdx - 1 + items.length) % items.length; markSel(items); }
      else if (e.key === 'Enter' && e.ctrlKey && selIdx < 0 && input.value.trim()) { e.preventDefault(); var t = input.value.trim(); input.value = ''; hideSug(); ask(t, true); }
    });
    sug.addEventListener('mousedown', function (e) { var go = e.target.closest('[data-go]'); if (go) { e.preventDefault(); navigate({ title: go.getAttribute('data-title'), url: go.getAttribute('data-go'), icon: go.getAttribute('data-icon') }, e.ctrlKey || e.metaKey); } });
    panel.querySelector('.sg-bsearch').addEventListener('input', function (e) { drawBrowse(e.target.value); });
  }

  function markSel(items) { Array.prototype.forEach.call(items, function (n, i) { n.classList.toggle('sel', i === selIdx); }); if (items[selIdx]) items[selIdx].scrollIntoView({ block: 'nearest' }); }
  function hideSug() { sug.classList.add('d-none'); sug.innerHTML = ''; selIdx = -1; }

  // ------------------------------------------------------------------ open / close
  function show() {
    if (!panel) build();
    open = true; panel.classList.remove('d-none'); panel.classList.add('sg-in'); fab.classList.add('open'); setTimeout(function () { input.focus(); }, 60);
    if (!msgs.children.length) { greet(); }
    loadIndex(); drawChips();
  }
  function close() { open = false; cancelNav(); hideSug(); panel.classList.add('d-none'); panel.classList.remove('sg-in'); fab.classList.remove('open'); }
  function switchTab(t) {
    panel.querySelectorAll('[data-tab]').forEach(function (b) { b.classList.toggle('on', b.getAttribute('data-tab') === t); });
    panel.querySelector('.sg-chat').classList.toggle('d-none', t !== 'chat'); browse.classList.toggle('d-none', t !== 'browse');
    if (t === 'browse') { loadIndex().then(function () { drawBrowse(''); }); panel.querySelector('.sg-bsearch').focus(); } else input.focus();
  }

  // ------------------------------------------------------------------ messages
  function bubble(role, html, cls) {
    var d = document.createElement('div'); d.className = 'sg-msg sg-' + role + (cls ? ' ' + cls : ''); d.innerHTML = html; msgs.appendChild(d);
    msgs.scrollTop = msgs.scrollHeight; return d;
  }
  /** The bot "types": dots first, then the words appear one by one. */
  function botSay(text, then) {
    var wait = bubble('bot', '<span class="sg-dots"><i></i><i></i><i></i></span>');
    var delay = reduce ? 0 : Math.min(650, 260 + text.length * 4);
    setTimeout(function () {
      var words = md(text).split(/(\s+)/), i = 0; wait.innerHTML = '';
      if (reduce) { wait.innerHTML = md(text); msgs.scrollTop = msgs.scrollHeight; if (then) then(wait); return; }
      (function step() { wait.innerHTML += words[i++] || ''; msgs.scrollTop = msgs.scrollHeight; if (i < words.length) setTimeout(step, 18); else if (then) then(wait); })();
    }, delay);
    return wait;
  }
  function greet() {
    var hour = new Date().getHours(), part = hour < 12 ? 'Good morning' : hour < 17 ? 'Good afternoon' : 'Good evening';
    bubble('bot', '<span class="sg-wave">👋</span> ' + part + '! I am <b>Nexus</b>, with <b>100+ years</b> of combined DBA and operations experience packed into this app. Type any <b>menu</b>, <b>report</b>, <b>server</b> or <b>keyword</b> and I will open the screen for you.', 'sg-first');
  }

  // ------------------------------------------------------------------ asking
  function ask(text, newTab) {
    if (busy) return; busy = true; cancelNav(); hideSug();
    bubble('user', esc(text));
    api('POST', '/ask', { text: text }).then(function (r) {
      busy = false; reply(r, text, newTab);
    }).catch(function (e) { busy = false; bubble('bot', '<span class="text-danger">' + esc(e.message) + '</span>'); });
  }

  function cardHtml(m) {
    return '<button type="button" class="sg-card" data-go="' + esc(m.url) + '" data-title="' + esc(m.title) + '" data-icon="' + esc(m.icon) + '"><span class="ic">' + esc(m.icon) + '</span><span class="tx"><b>' + esc(m.title) + '</b><small>' + esc(m.group) + (m.description ? ' · ' + esc(m.description) : '') + '</small></span><span class="go">➜</span></button>';
  }

  function reply(r, text, newTab) {
    botSay(r.reply, function (b) {
      if (r.intent === 'open' && r.matches.length) {
        var m = r.matches[0];
        var bar = document.createElement('div'); bar.className = 'sg-nav';
        bar.innerHTML = '<div class="sg-prog"><i></i></div><div class="sg-nav-row"><span>' + esc(m.icon) + ' ' + esc(m.title) + '</span><button type="button" data-stay>Stay here</button></div>';
        b.appendChild(bar); msgs.scrollTop = msgs.scrollHeight;
        pendingNav = setTimeout(function () { navigate(m, newTab); }, reduce ? 50 : 1050);
      } else if (r.matches && r.matches.length) {
        var wrap = document.createElement('div'); wrap.className = 'sg-cards'; wrap.innerHTML = r.matches.map(function (m, i) { return cardHtml(m).replace('class="sg-card"', 'class="sg-card" style="--i:' + i + '"'); }).join(''); b.appendChild(wrap); msgs.scrollTop = msgs.scrollHeight;
      } else if (r.intent === 'none') {
        var a = document.createElement('div'); a.className = 'sg-actions';
        a.innerHTML = '<button type="button" data-browse>📚 Browse everything</button>' + (window.VishAiWidget ? '<button type="button" data-vishai="' + esc(text) + '">🤖 Ask VishAI</button>' : ''); b.appendChild(a);
      }
      drawChips();
    });
  }

  function cancelNav() { if (pendingNav) { clearTimeout(pendingNav); pendingNav = null; var n = msgs && msgs.querySelector('.sg-nav'); if (n) n.innerHTML = '<span class="sg-cancelled">Okay, staying here.</span>'; } }

  function remember(m) {
    var r = (ls(RECENT_KEY) || []).filter(function (x) { return x.url !== m.url; }); r.unshift({ title: m.title, url: m.url, icon: m.icon || '➜' }); ls(RECENT_KEY, r.slice(0, 8));
    var c = ls(COUNT_KEY) || {}; c[m.url] = (c[m.url] || 0) + 1; ls(COUNT_KEY, c);
  }
  function navigate(m, newTab) {
    cancelNav(); remember(m);
    if (newTab) { window.open(m.url, '_blank', 'noopener'); bubble('bot', '↗ Opened <b>' + esc(m.title) + '</b> in a new tab.'); return; }
    var here = location.pathname + location.search + location.hash;
    if (m.url === here) { bubble('bot', 'You are already on <b>' + esc(m.title) + '</b>.'); return; }
    panel.classList.add('sg-leave'); fab.classList.add('sg-go');
    setTimeout(function () { location.href = m.url; }, reduce ? 0 : 160);
  }

  // ------------------------------------------------------------------ live suggestions
  function suggest(t) {
    var seq = ++sugSeq;
    api('POST', '/ask', { text: t }).then(function (r) {
      if (seq !== sugSeq || !input.value.trim()) return;
      var list = (r.matches || []).slice(0, 5);
      if (!list.length) return hideSug();
      sug.innerHTML = list.map(function (m) { return '<div class="sg-row" role="option" data-go="' + esc(m.url) + '" data-title="' + esc(m.title) + '" data-icon="' + esc(m.icon) + '"><span class="ic">' + esc(m.icon) + '</span><span class="tx"><b>' + esc(m.title) + '</b><small>' + esc(m.group) + '</small></span></div>'; }).join('');
      sug.classList.remove('d-none'); selIdx = -1;
    }).catch(function () { /* suggestions are a convenience */ });
  }

  // ------------------------------------------------------------------ quick access + index
  function loadIndex() { if (indexCache) return Promise.resolve(indexCache); return api('GET', '/index').then(function (l) { indexCache = l; drawChips(); return l; }).catch(function () { return []; }); }

  function drawChips() {
    if (!chips) return;
    var recent = ls(RECENT_KEY) || [], counts = ls(COUNT_KEY) || {}, seen = {}, out = [];
    recent.slice(0, 3).forEach(function (r) { if (!seen[r.url]) { seen[r.url] = 1; out.push({ label: r.icon + ' ' + r.title, q: r.title, recent: true }); } });
    var avail = indexCache || [];
    var freq = avail.filter(function (d) { return counts[d.url] > 1 && !seen[d.url]; }).sort(function (a, b) { return counts[b.url] - counts[a.url]; }).slice(0, 2);
    freq.forEach(function (d) { seen[d.url] = 1; out.push({ label: '⭐ ' + d.title, q: d.title }); });
    DEFAULTS.forEach(function (n) { var d = avail.filter(function (x) { return x.title === n; })[0]; if (d && !seen[d.url] && out.length < 9) { seen[d.url] = 1; out.push({ label: d.icon + ' ' + d.title, q: d.title }); } });
    if (!avail.length) DEFAULTS.slice(0, 5).forEach(function (n) { out.push({ label: n, q: n }); });
    chips.innerHTML = '<div class="sg-chips-h">Quick access</div><div class="sg-chips-r">' + out.map(function (c, i) { return '<button type="button" class="sg-chip' + (c.recent ? ' rec' : '') + '" style="--i:' + i + '" data-q="' + esc(c.q) + '">' + esc(c.label) + '</button>'; }).join('') + '</div>';
  }

  function drawBrowse(filter) {
    var list = indexCache || [], f = (filter || '').toLowerCase().trim(), groups = {}, order = ['Operate', 'Monitor', 'Intelligence', 'Administer', 'Reports', 'Backups'];
    list.filter(function (d) { return !f || (d.title + ' ' + d.group + ' ' + d.description).toLowerCase().indexOf(f) >= 0; }).forEach(function (d) { var g = d.kind === 'server' ? 'Servers' : d.kind === 'report' ? 'Your reports' : d.kind === 'backup' ? 'Your backup jobs' : d.group; (groups[g] = groups[g] || []).push(d); });
    var names = Object.keys(groups).sort(function (a, b) { var ia = order.indexOf(a), ib = order.indexOf(b); return (ia < 0 ? 99 : ia) - (ib < 0 ? 99 : ib) || a.localeCompare(b); });
    panel.querySelector('.sg-blist').innerHTML = names.length ? names.map(function (g) { return '<div class="sg-bgroup">' + esc(g) + ' <span>' + groups[g].length + '</span></div>' + groups[g].map(cardHtml).join(''); }).join('') : '<div class="sg-empty">Nothing matches “' + esc(filter) + '”.</div>';
  }

  // ------------------------------------------------------------------ keyboard
  document.addEventListener('keydown', function (e) {
    var typing = /^(input|textarea|select)$/i.test((e.target.tagName || '')) || e.target.isContentEditable;
    if ((e.key === 'k' || e.key === 'K') && (e.ctrlKey || e.metaKey)) { e.preventDefault(); open ? close() : show(); return; }
    if (e.key === '/' && !typing && !e.ctrlKey && !e.metaKey && !e.altKey) { e.preventDefault(); show(); return; }
    if (e.key === 'Escape' && open && !document.querySelector('.modal.show')) { if (!sug.classList.contains('d-none')) hideSug(); else close(); }
  });

  function init() { build(); window.Nexus = window.Sage = { open: show, close: close, ask: function (t) { show(); ask(t, false); } }; }
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', init); else init();
})();
