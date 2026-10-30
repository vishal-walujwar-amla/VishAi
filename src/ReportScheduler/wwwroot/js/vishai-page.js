/* The VishAI page: chat with history, and (for those allowed to teach) Knowledge, Memory and Settings. */
(function () {
  'use strict';
  var root = document.querySelector('[data-vishai-page]'); if (!root || !window.VishAiChat) return;
  var C = VishAiChat, esc = C.esc, $ = function (s) { return root.querySelector(s); };
  var chat = null, status = null;

  function msg(html, kind) { $('#vp-msg').innerHTML = html ? '<div class="alert alert-' + (kind || 'info') + ' py-2">' + html + '</div>' : ''; }
  function when(iso) { return iso ? new Date(iso + (/Z|[+-]\d\d:?\d\d$/.test(iso) ? '' : 'Z')).toLocaleString() : ''; }

  // ---------------------------------------------------------------- chat + history
  async function convs(active) {
    try {
      var list = await C.call('GET', '/conversations');
      $('#vp-convs').innerHTML = list.length ? list.map(function (c) {
        return '<div class="vp-conv' + (String(c.id) === String(active) ? ' on' : '') + '" data-conv="' + c.id + '"><span class="t">' + esc(c.title) + '</span><button class="x" data-del="' + c.id + '" title="Delete this chat">✕</button></div>';
      }).join('') : '<div class="text-muted small p-2">Your chats appear here.</div>';
    } catch (e) { /* the list is a convenience */ }
  }
  chat = C.mount($('#vp-host'), {
    onConversation: function (id) { convs(id); },
    onReady: function (s) {
      status = s; $('#vp-name').textContent = s.name;
      $('#vp-stats').textContent = s.documents + ' documents · ' + s.memories + ' memories' + (s.webSearch ? ' · web search on' : '');
      if (s.canTeach) { root.querySelectorAll('[data-teach]').forEach(function (e) { e.classList.remove('d-none'); }); loadKnowledge(); loadMemory(); loadSettings(); }
    },
    onUnavailable: function (e) { msg(esc(e.message) + ' — you may not have access to VishAI. Ask an administrator.', 'warning'); }
  });
  convs(null);
  $('#vp-new').addEventListener('click', function () { chat.reset(); convs(null); });
  $('#vp-convs').addEventListener('click', async function (e) {
    var d = e.target.closest('[data-del]');
    if (d) { e.stopPropagation(); if (confirm('Delete this chat?')) { await C.call('DELETE', '/conversations/' + d.getAttribute('data-del')); chat.reset(); convs(null); } return; }
    var c = e.target.closest('[data-conv]'); if (c) { await chat.open(Number(c.getAttribute('data-conv'))); convs(c.getAttribute('data-conv')); }
  });
  var preset = new URLSearchParams(location.search).get('ask'); if (preset) setTimeout(function () { chat.ask(preset); }, 700);

  // tabs always show fresh data (the chat can teach facts while another tab is hidden)
  document.addEventListener('shown.bs.tab', function (e) { var t = e.target.getAttribute('data-bs-target'); if (t === '#vp-mem') loadMemory(); else if (t === '#vp-know') loadKnowledge(); });

  // ---------------------------------------------------------------- knowledge
  async function loadKnowledge() {
    try {
      var list = await C.call('GET', '/knowledge');
      $('#k-count').textContent = '· ' + list.length;
      $('#k-list').innerHTML = list.length ? '<div class="list-group list-group-flush">' + list.map(function (d) {
        var icon = d.kind === 'url' ? '🌐' : d.kind === 'answer' ? '🎓' : d.kind === 'file' ? '📄' : '📝';
        return '<div class="list-group-item"><div class="d-flex gap-2 align-items-start"><div class="flex-grow-1" style="min-width:0"><div class="fw-semibold text-truncate">' + icon + ' ' + esc(d.title) + '</div>' +
          '<div class="small text-muted">' + d.chunkCount + ' pieces · ' + Math.round(d.chars / 1000) + 'k characters · by ' + esc(d.createdBy || '?') + ' · ' + esc(when(d.updatedUtc)) + '</div>' +
          (d.url ? '<div class="small text-truncate"><a href="' + esc(d.url) + '" target="_blank" rel="noopener noreferrer">' + esc(d.url) + '</a></div>' : '') + '</div>' +
          '<div class="text-nowrap"><button class="btn btn-sm btn-outline-secondary py-0 no-busy" data-view="' + d.id + '">View</button> ' +
          (d.kind === 'url' ? '<button class="btn btn-sm btn-outline-secondary py-0 no-busy" data-relearn="' + d.id + '" title="Fetch the page again">Refresh</button> ' : '') +
          '<button class="btn btn-sm btn-outline-danger py-0 no-busy" data-forget="' + d.id + '">Forget</button></div></div></div>';
      }).join('') + '</div>' : '<div class="p-4 text-center text-muted">Nothing yet. Teach it a runbook, paste a policy, or give it a web page.</div>';
    } catch (e) { $('#k-list').innerHTML = '<div class="p-3 text-danger">' + esc(e.message) + '</div>'; }
  }
  async function act(btn, fn, ok) { btn.disabled = true; var t = btn.textContent; btn.textContent = '…'; try { await fn(); if (ok) msg(ok, 'success'); await loadKnowledge(); refreshStats(); } catch (e) { msg(esc(e.message), 'danger'); } btn.disabled = false; btn.textContent = t; }
  async function refreshStats() { try { var s = await C.call('GET', '/status'); $('#vp-stats').textContent = s.documents + ' documents · ' + s.memories + ' memories' + (s.webSearch ? ' · web search on' : ''); } catch (e) { /* ignore */ } }

  $('#k-url-go').addEventListener('click', function (e) { var u = $('#k-url').value.trim(); if (!u) return; act(e.currentTarget, async function () { var r = await C.call('POST', '/knowledge/url', { url: u }); $('#k-url').value = ''; msg('Learned “' + esc(r.title) + '” (' + r.chunkCount + ' pieces).', 'success'); }); });
  $('#k-note-go').addEventListener('click', function (e) { act(e.currentTarget, async function () { var r = await C.call('POST', '/knowledge/note', { title: $('#k-title').value, text: $('#k-text').value }); $('#k-title').value = ''; $('#k-text').value = ''; msg('Saved (' + r.chunkCount + ' pieces).', 'success'); }); });
  $('#k-file').addEventListener('change', async function (e) {
    var f = e.target.files[0]; if (!f) return;
    if (f.size > 1000000) { msg('That file is over 1 MB. Split it or paste the important part.', 'warning'); return; }
    try { var text = await f.text(); await C.call('POST', '/knowledge/note', { title: f.name, text: text }); msg('Learned ' + esc(f.name) + '.', 'success'); loadKnowledge(); refreshStats(); } catch (x) { msg(esc(x.message), 'danger'); }
    e.target.value = '';
  });
  $('#k-list').addEventListener('click', async function (e) {
    var b;
    if ((b = e.target.closest('[data-forget]'))) { if (confirm('Make VishAI forget this?')) act(b, function () { return C.call('DELETE', '/knowledge/' + b.getAttribute('data-forget')); }); return; }
    if ((b = e.target.closest('[data-relearn]'))) { act(b, function () { return C.call('POST', '/knowledge/' + b.getAttribute('data-relearn') + '/relearn', {}); }, 'Refreshed from the web.'); return; }
    if ((b = e.target.closest('[data-view]'))) { try { var d = await C.call('GET', '/knowledge/' + b.getAttribute('data-view')); alert(d.title + '\n\n' + d.text.slice(0, 6000)); } catch (x) { msg(esc(x.message), 'danger'); } }
  });

  // ---------------------------------------------------------------- memory
  async function loadMemory() {
    try {
      var list = await C.call('GET', '/memory');
      $('#m-list').innerHTML = list.length ? '<ul class="list-group list-group-flush">' + list.map(function (m) { return '<li class="list-group-item d-flex gap-2 align-items-start"><div class="flex-grow-1">' + esc(m.text) + '<div class="small text-muted">' + esc(m.createdBy || '') + ' · ' + esc(when(m.createdUtc)) + '</div></div><button class="btn btn-sm btn-outline-danger py-0 no-busy" data-mdel="' + m.id + '">Forget</button></li>'; }).join('') + '</ul>' : '<div class="p-4 text-center text-muted">No memories yet.</div>';
    } catch (e) { $('#m-list').innerHTML = '<div class="p-3 text-danger">' + esc(e.message) + '</div>'; }
  }
  $('#m-add').addEventListener('click', async function () { try { await C.call('POST', '/memory', { text: $('#m-text').value }); $('#m-text').value = ''; loadMemory(); refreshStats(); } catch (e) { msg(esc(e.message), 'danger'); } });
  $('#m-list').addEventListener('click', async function (e) { var b = e.target.closest('[data-mdel]'); if (b) { await C.call('DELETE', '/memory/' + b.getAttribute('data-mdel')); loadMemory(); refreshStats(); } });

  // ---------------------------------------------------------------- settings
  async function loadSettings() {
    var s = await C.call('GET', '/settings');
    $('#s-form').innerHTML = '<div class="row g-3"><div class="col-md-4"><label class="form-label small mb-1">Assistant name</label><input id="s-name" class="form-control form-control-sm" maxlength="60" value="' + esc(s.name) + '"></div>' +
      '<div class="col-md-8"><label class="form-label small mb-1">Organisation (how it refers to “us”)</label><input id="s-org" class="form-control form-control-sm" maxlength="120" value="' + esc(s.organisation) + '"></div>' +
      '<div class="col-12"><label class="form-label small mb-1">House rules (optional)</label><textarea id="s-ins" class="form-control form-control-sm" rows="5" maxlength="4000" placeholder="e.g. Always mention the change-approval process before suggesting production changes. Keep answers short. Use IST for times.">' + esc(s.instructions || '') + '</textarea></div>' +
      '<div class="col-12 d-flex flex-wrap gap-4"><div class="form-check form-switch"><input class="form-check-input" type="checkbox" id="s-on"' + (s.enabled ? ' checked' : '') + '><label class="form-check-label" for="s-on">VishAI is on</label></div>' +
      '<div class="form-check form-switch"><input class="form-check-input" type="checkbox" id="s-web"' + (s.webSearch ? ' checked' : '') + '><label class="form-check-label" for="s-web">Let answers search the web <span class="text-muted small">(needs web search enabled for your Anthropic organisation)</span></label></div></div>' +
      '<div class="col-12 small text-muted">The language model and API key are set under <a href="/Monitor/Settings">Monitor &amp; AI settings</a>. VishAI sends Claude only the question, the relevant knowledge pieces, your memories and a read-only fleet summary: never table data or credentials.</div>' +
      '<div class="col-12"><button class="btn btn-primary btn-sm no-busy" id="s-save">Save settings</button></div></div>';
  }
  $('#s-form').addEventListener('click', async function (e) {
    if (!e.target.closest('#s-save')) return;
    try { await C.call('POST', '/settings', { enabled: $('#s-on').checked, name: $('#s-name').value, organisation: $('#s-org').value, instructions: $('#s-ins').value, webSearch: $('#s-web').checked }); msg('Settings saved.', 'success'); $('#vp-name').textContent = $('#s-name').value || 'VishAI'; } catch (x) { msg(esc(x.message), 'danger'); }
  });
})();
