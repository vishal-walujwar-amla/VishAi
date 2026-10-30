/* The VishAI floating assistant: a button on every page that opens a chat which knows the page you are on.
 * Any element with data-vishai-ask="question" opens it and asks that question. Hidden when the account may not use VishAI, and on the VishAI page itself. */
(function () {
  'use strict';
  if (!window.VishAiChat || /^\/VishAI/i.test(location.pathname) || /^\/m(\/|$)/i.test(location.pathname)) return;
  var chat = null, panel = null, btn = null, pending = null;

  function build() {
    btn = document.createElement('button'); btn.type = 'button'; btn.id = 'vh-fab'; btn.className = 'vh-fab d-none'; btn.setAttribute('aria-label', 'Open VishAI assistant'); btn.title = 'VishAI: ask the AI assistant of your organisation (drag to move, right-click to reset)';
    btn.innerHTML = '<span class="vh-fab-ico" aria-hidden="true">🤖</span><span class="vh-fab-txt">VishAI<small>Ask the AI</small></span>';
    panel = document.createElement('div'); panel.id = 'vh-panel'; panel.className = 'vh-panel d-none'; panel.setAttribute('role', 'dialog'); panel.setAttribute('aria-label', 'VishAI assistant');
    panel.innerHTML = '<div class="vh-head"><div><b id="vh-title">VishAI</b><div class="vh-sub">your organisation\'s assistant</div></div>' +
      '<div class="vh-head-btn"><a href="/VishAI" title="Open the full VishAI page" class="vh-hb">⤢</a><button type="button" data-new title="New chat" class="vh-hb">＋</button><button type="button" data-close title="Close" class="vh-hb">✕</button></div></div><div class="vh-host"></div>';
    document.body.appendChild(btn); document.body.appendChild(panel);
    chat = VishAiChat.mount(panel.querySelector('.vh-host'), {
      onUnavailable: function () { btn.remove(); panel.remove(); },   // not signed in or not allowed: no widget
      onReady: function (s) { btn.classList.remove('d-none'); panel.querySelector('#vh-title').textContent = s.name; if (pending) { var q = pending; pending = null; openPanel(); chat.ask(q); } }
    });
    btn.addEventListener('click', function () { panel.classList.contains('d-none') ? openPanel() : closePanel(); });
    panel.addEventListener('click', function (e) { if (e.target.closest('[data-close]')) closePanel(); if (e.target.closest('[data-new]')) chat.reset(); });
    document.addEventListener('keydown', function (e) { if (e.key === 'Escape' && !panel.classList.contains('d-none') && !document.querySelector('.modal.show')) closePanel(); });
  }
  function openPanel() { panel.classList.remove('d-none'); btn.classList.add('open'); setTimeout(function () { chat.focus(); }, 50); }
  function closePanel() { panel.classList.add('d-none'); btn.classList.remove('open'); }

  document.addEventListener('click', function (e) {
    var a = e.target.closest('[data-vishai-ask]'); if (!a) return;
    e.preventDefault(); e.stopPropagation();
    var q = a.getAttribute('data-vishai-ask');
    if (!chat || btn.classList.contains('d-none')) { pending = q; return; }
    openPanel(); chat.ask(q);
  }, true);
  window.VishAiWidget = { ask: function (q) { if (!chat || btn.classList.contains('d-none')) pending = q; else { openPanel(); chat.ask(q); } } };

  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', build); else build();
})();
