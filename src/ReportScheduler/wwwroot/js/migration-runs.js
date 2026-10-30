/* Migration runs page: the list of runs and the run viewer. */
(function () {
  'use strict';
  var root = document.getElementById('mgr-root'); if (!root) return;
  var MG = window.MG, esc = MG.esc, view = null, current = new URLSearchParams(location.search).get('run');
  function load() {
    MG.api('GET', '/runs').then(function (l) {
      document.getElementById('mgr-list').innerHTML = l.length ? '<table class="table table-sm small mb-0"><tbody>' + l.map(function (r) { return '<tr data-run="' + r.id + '" style="cursor:pointer" class="' + (r.id === current ? 'table-active' : '') + '"><td><b>' + esc(r.planName) + '</b><div class="text-muted">' + esc(new Date(r.createdUtc + (/Z$/.test(r.createdUtc) ? '' : 'Z')).toLocaleString()) + ' · ' + esc(r.createdBy || '') + '</div></td><td class="text-end">' + MG.badge(r.state) + '<div class="text-muted">' + esc(r.mode) + (r.dryRun ? ' · dry' : '') + '</div></td></tr>'; }).join('') + '</tbody></table>' : '<div class="text-muted small p-2">No runs yet. Start with the <a href="/Migration/Wizard">Migration wizard</a>.</div>';
      document.querySelectorAll('#mgr-list [data-run]').forEach(function (tr) { tr.addEventListener('click', function () { current = tr.dataset.run; open(); load(); }); });
    }).catch(function (e) { document.getElementById('mgr-list').innerHTML = '<div class="alert alert-danger small">' + esc(e.message) + '</div>'; });
  }
  function open() { if (view) view.stop(); if (!current) return; document.getElementById('mgr-view').innerHTML = ''; view = MG.runView(document.getElementById('mgr-view'), current, {}); }
  load(); if (current) open(); setInterval(load, 15000);
})();
