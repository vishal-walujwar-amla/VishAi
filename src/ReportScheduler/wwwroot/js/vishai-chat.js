/* VishAI chat: one component used by the floating widget (every page), the VishAI page and the mobile app.
 * VishAiChat.mount(el, { getPage }) draws the conversation into el. Talks to /api/vishai/* (the server calls Claude and holds the knowledge). */
(function () {
  'use strict';
  var HDR = { 'X-VishAi-Request': '1' };

  function esc(s) { return String(s === null || s === undefined ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }

  async function call(method, path, body) {
    var opt = { method: method, credentials: 'same-origin', headers: Object.assign({}, HDR, body === undefined ? {} : { 'Content-Type': 'application/json' }) };
    if (body !== undefined) opt.body = JSON.stringify(body);
    var r = await fetch('/api/vishai' + path, opt);
    if (r.redirected && /\/Login/i.test(r.url)) { location.href = '/Login'; throw new Error('Signed out'); }
    var data = null; try { data = await r.json(); } catch (e) { /* not json */ }
    if (!r.ok) { var err = new Error((data && (data.error || data.title)) || r.status + ' ' + r.statusText); err.status = r.status; throw err; }
    return data;
  }

  /** A small, safe markdown subset: code blocks, inline code, bold, bullet and numbered lists, paragraphs. Everything is escaped first. */
  function md(text) {
    var blocks = [], s = String(text || '').replace(/```(\w*)\n?([\s\S]*?)```/g, function (m, lang, code) { blocks.push('<pre class="vh-code"><code>' + esc(code.replace(/\n$/, '')) + '</code></pre>'); return '\u0000' + (blocks.length - 1) + '\u0000'; });
    s = esc(s).replace(/`([^`\n]+)`/g, '<code>$1</code>').replace(/\*\*([^*\n]+)\*\*/g, '<b>$1</b>').replace(/\[K(\d+)\]/g, '<sup class="vh-cite">K$1</sup>');
    var out = [], list = null;
    s.split('\n').forEach(function (line) {
      var b = /^\s*[-*]\s+(.*)$/.exec(line), n = /^\s*\d+[.)]\s+(.*)$/.exec(line);
      if (b || n) { var tag = b ? 'ul' : 'ol'; if (list !== tag) { if (list) out.push('</' + list + '>'); out.push('<' + tag + '>'); list = tag; } out.push('<li>' + (b ? b[1] : n[1]) + '</li>'); return; }
      if (list) { out.push('</' + list + '>'); list = null; }
      if (/^#{1,4}\s+/.test(line)) out.push('<div class="vh-h">' + line.replace(/^#{1,4}\s+/, '') + '</div>');
      else if (line.trim() === '') out.push('<div class="vh-gap"></div>'); else out.push('<div>' + line + '</div>');
    });
    if (list) out.push('</' + list + '>');
    return out.join('').replace(/\u0000(\d+)\u0000/g, function (m, i) { return blocks[Number(i)]; });
  }

  function pageInfo() {
    var h = document.querySelector('main h3, main h2, main h1');
    var sel = (window.getSelection && String(window.getSelection()) || '').trim();
    var q = new URLSearchParams(location.search), id = q.get('id') || q.get('targetId');
    return { path: location.pathname + location.search, title: document.title.replace(/\s*·.*$/, ''), heading: h ? h.innerText.trim().slice(0, 160) : null, serverId: id && /^\d+$/.test(id) ? Number(id) : null, selection: sel.slice(0, 1500) || null };
  }

  function mount(root, opt) {
    opt = opt || {};
    var st = { conv: null, busy: false, status: null, lastAnswerId: null };
    root.classList.add('vh-chat');
    root.innerHTML = '<div class="vh-msgs" role="log" aria-live="polite"></div>' +
      '<div class="vh-suggest"></div>' +
      '<form class="vh-input"><textarea rows="1" maxlength="6000" placeholder="Ask VishAI anything…" aria-label="Message VishAI"></textarea><button type="submit" class="btn btn-primary" aria-label="Send">➤</button></form>';
    var box = root.querySelector('.vh-msgs'), ta = root.querySelector('textarea'), form = root.querySelector('form'), suggest = root.querySelector('.vh-suggest');

    function scroll() { box.scrollTop = box.scrollHeight; }
    function bubble(role, html, extra) { var d = document.createElement('div'); d.className = 'vh-msg vh-' + role + (extra || ''); d.innerHTML = html; box.appendChild(d); scroll(); return d; }

    function sourcesHtml(list) {
      if (!list || !list.length) return '';
      return '<div class="vh-sources">' + list.map(function (s) {
        var label = (s.kind === 'web' ? '🌐 ' : '📚 ') + esc(s.title || s.url || 'source');
        return s.url ? '<a class="vh-src" href="' + esc(s.url) + '" target="_blank" rel="noopener noreferrer" title="' + esc(s.url) + '">' + label + '</a>' : '<span class="vh-src" title="' + esc(s.snippet || '') + '">' + label + '</span>';
      }).join('') + '</div>';
    }

    function assistantHtml(m) {
      var tools = m.id ? '<div class="vh-tools"><button type="button" data-copy title="Copy">⧉</button><button type="button" data-rate="1" title="Helpful">👍</button><button type="button" data-rate="-1" title="Not helpful">👎</button>' +
        (st.status && st.status.canTeach && m.kind !== 'remembered' && m.kind !== 'denied' ? '<button type="button" data-teach title="Teach VishAI this answer">🎓 Learn this</button>' : '') + '</div>' : '';
      return '<div class="vh-body">' + md(m.content) + '</div>' + sourcesHtml(m.sources) + (m.usedWeb ? '<div class="vh-web">answer used a web search</div>' : '') +
        (m.id && m.kind !== 'remembered' && st.status && st.status.ai ? '<div class="vh-web">answered by ' + esc(st.status.ai) + '</div>' : '') + tools;
    }

    function addAssistant(m) { var el = bubble('assistant', assistantHtml(m)); el.setAttribute('data-id', m.id || ''); el.__text = m.content; return el; }

    function welcome() {
      var name = (st.status && st.status.name) || 'VishAI';
      bubble('assistant', '<div class="vh-body"><b>Hi, I am ' + esc(name) + '</b> 👋<div class="vh-gap"></div>I know your servers, your alerts and what you have taught me. Ask about a failing job, a blocked session, an alert, a T-SQL question — or tell me <i>“remember that …”</i> to teach me a fact.</div>');
      var ideas = ['Which servers need attention right now?', 'Explain the alert I am looking at', 'How do I find the head blocker?', 'Write a query for the biggest tables'];
      suggest.innerHTML = ideas.map(function (t) { return '<button type="button" class="vh-chip">' + esc(t) + '</button>'; }).join('');
    }

    async function ask(text) {
      text = (text || '').trim(); if (!text || st.busy) return;
      st.busy = true; suggest.innerHTML = '';
      bubble('user', esc(text).replace(/\n/g, '<br>'));
      var wait = bubble('assistant', '<div class="vh-typing"><span></span><span></span><span></span></div>', ' vh-wait');
      form.querySelector('button').disabled = true;
      try {
        var r = await call('POST', '/chat', { conversationId: st.conv, message: text, page: (opt.getPage || pageInfo)() });
        st.conv = r.conversationId; wait.remove();
        addAssistant({ id: r.messageId, content: r.answer, sources: r.sources, usedWeb: r.usedWeb, kind: r.kind });
        if (opt.onConversation) opt.onConversation(st.conv);
      } catch (e) {
        wait.remove(); bubble('assistant', '<div class="vh-body text-danger">' + esc(e.message) + '</div>', ' vh-err');
      }
      st.busy = false; form.querySelector('button').disabled = false; ta.focus();
    }

    async function open(convId) {
      box.innerHTML = ''; suggest.innerHTML = ''; st.conv = convId;
      try {
        var msgs = await call('GET', '/conversations/' + convId);
        msgs.forEach(function (m) { if (m.role === 'user') bubble('user', esc(m.content).replace(/\n/g, '<br>')); else addAssistant({ id: m.id, content: m.content, sources: m.sources, usedWeb: m.usedWeb }); });
      } catch (e) { bubble('assistant', '<div class="vh-body text-danger">' + esc(e.message) + '</div>'); }
    }

    function reset() { st.conv = null; box.innerHTML = ''; welcome(); if (opt.onConversation) opt.onConversation(null); }

    form.addEventListener('submit', function (e) { e.preventDefault(); var t = ta.value; ta.value = ''; ta.style.height = ''; ask(t); });
    ta.addEventListener('keydown', function (e) { if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); form.requestSubmit(); } });
    ta.addEventListener('input', function () { ta.style.height = 'auto'; ta.style.height = Math.min(140, ta.scrollHeight) + 'px'; });
    suggest.addEventListener('click', function (e) { var c = e.target.closest('.vh-chip'); if (c) ask(c.textContent); });
    box.addEventListener('click', async function (e) {
      var m = e.target.closest('.vh-msg'); if (!m) return; var id = m.getAttribute('data-id');
      if (e.target.closest('[data-copy]')) { try { await navigator.clipboard.writeText(m.__text || m.innerText); e.target.closest('button').textContent = '✔'; } catch (x) { /* no clipboard */ } }
      var rate = e.target.closest('[data-rate]');
      if (rate && id) { try { await call('POST', '/feedback', { messageId: Number(id), rating: Number(rate.getAttribute('data-rate')) }); m.querySelectorAll('[data-rate]').forEach(function (b) { b.classList.toggle('on', b === rate); }); } catch (x) { /* ignore */ } }
      if (e.target.closest('[data-teach]') && id) { var b = e.target.closest('button'); b.disabled = true; try { await call('POST', '/messages/' + id + '/teach', {}); b.textContent = '🎓 Learned'; } catch (x) { b.textContent = x.message; } }
    });

    (async function init() {
      try { st.status = await call('GET', '/status'); } catch (e) { if (opt.onUnavailable) opt.onUnavailable(e); return; }
      if (!st.status.enabled) { bubble('assistant', '<div class="vh-body">' + esc(st.status.name) + ' is switched off by an administrator.</div>'); form.style.display = 'none'; return; }
      if (!st.status.configured) bubble('assistant', '<div class="vh-body text-warning">No AI service key (Claude, Gemini or ChatGPT) is set yet, so I cannot answer. An administrator can add it under <a href="/Monitor/Settings">Monitor &amp; AI settings</a>.</div>');
      if (opt.conversationId) await open(opt.conversationId); else welcome();
      if (opt.onReady) opt.onReady(st.status);
    })();

    return { ask: ask, open: open, reset: reset, focus: function () { ta.focus(); }, status: function () { return st.status; } };
  }

  window.VishAiChat = { mount: mount, call: call, md: md, esc: esc, pageInfo: pageInfo };
})();
