/* One-click fix for an alert: asks the server for the relevant repair (worked out on the live server), explains it, and runs it through the
 * audited DBA action dialog (preview the T-SQL, confirm) or, for a runaway session, a confirmed KILL.
 * Buttons: any element with data-fix="<alertId>" data-fix-target="<serverId>". */
(function () {
  'use strict';
  var M = window.VAMon; if (!M) return;
  var esc = M.esc, api = M.api;
  var el = null, modal = null;

  function ensure() {
    if (el) return;
    el = document.createElement('div'); el.className = 'modal fade'; el.tabIndex = -1;
    el.innerHTML = '<div class="modal-dialog"><div class="modal-content"><div class="modal-header"><h5 class="modal-title">Resolve this alert</h5><button type="button" class="btn-close" data-bs-dismiss="modal"></button></div>' +
      '<div class="modal-body" id="af-body"></div><div class="modal-footer" id="af-foot"></div></div></div>';
    document.body.appendChild(el); modal = new bootstrap.Modal(el);
    el.addEventListener('shown.bs.modal', function () { el.focus(); });
    document.addEventListener('keydown', function (e) { if (e.key === 'Escape' && el.classList.contains('show')) modal.hide(); });   // Escape works wherever the focus is
  }
  function foot(html) { el.querySelector('#af-foot').innerHTML = html; }
  function body(html) { el.querySelector('#af-body').innerHTML = html; }

  async function run(alertId, targetId, db, session) {
    ensure();
    body('<div class="text-muted"><span class="spinner-border spinner-border-sm me-2"></span>Looking at the server to find the right fix…</div>');
    foot('<button class="btn btn-secondary" data-bs-dismiss="modal">Close</button>'); modal.show();
    var fix;
    try { fix = await api('/fix/' + alertId + (db ? '?db=' + encodeURIComponent(db) : session ? '?session=' + encodeURIComponent(session) : '')); } catch (e) { body(M.alertBox('danger', esc(e.message))); return; }
    if (fix.type === 'none') { body('<b>' + esc(fix.title) + '</b><p class="mb-0 mt-2">' + esc(fix.explain || '') + '</p>'); return; }
    body('<h6>' + esc(fix.title) + '</h6><p class="mb-1">' + esc(fix.explain || '') + '</p><div class="small text-muted">Nothing runs until you confirm' +
      (fix.type === 'action' ? ' the preview of the T-SQL on the next screen' : '') + '. The server must allow changes, and the action is written to the audit log.</div>');
    if (fix.type === 'kill') {
      foot('<button class="btn btn-secondary" data-bs-dismiss="modal">Cancel</button><button class="btn btn-danger" id="af-go">Kill session ' + fix.sessionId + '</button>');
      el.querySelector('#af-go').onclick = async function () {
        this.disabled = true;
        try {
          var r = await api('/kill', { targetId: targetId, sessionId: fix.sessionId });
          body(r.changed ? M.alertBox('success', 'Session ' + fix.sessionId + ' was ended. The alert clears by itself once the condition is gone.') : M.alertBox('warning', esc(r.blocked || r.error || 'Nothing changed.')));
          foot('<button class="btn btn-secondary" data-bs-dismiss="modal">Close</button>');
        } catch (e) { body(M.alertBox('danger', esc(e.message))); }
      };
      return;
    }
    foot('<button class="btn btn-secondary" data-bs-dismiss="modal">Cancel</button><button class="btn btn-primary" id="af-go">Preview &amp; run</button>');
    el.querySelector('#af-go').onclick = function () {
      modal.hide();
      var payload = { key: fix.actionKey, values: fix.values || {}, database: fix.database || null };
      var values = Object.assign({}, payload.values); if (payload.database && !values.database) values.database = payload.database;
      if (M.openAction) M.openAction(payload.key, values, Number(targetId));   // stays on the current page (alert drawer, alerts page, server page)
      else location.href = '/Monitor/Instance?id=' + targetId + '&fix=' + encodeURIComponent(JSON.stringify(payload));
    };
  }

  document.addEventListener('click', function (e) {
    var b = e.target.closest('[data-fix]'); if (!b || !/^[0-9]+$/.test(b.getAttribute('data-fix') || '')) return;   // the health check's data-fix='{json}' buttons belong to dba.js
    e.preventDefault(); e.stopPropagation(); run(Number(b.getAttribute('data-fix')), Number(b.getAttribute('data-fix-target')), b.getAttribute('data-fix-db'), b.getAttribute('data-fix-session'));
  }, true);
  window.VAFix = { run: run };
})();
