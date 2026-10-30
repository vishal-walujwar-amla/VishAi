// Backup forms: fills the "database" list from the selected server and shows a live time estimate.
(function () {
  var form = document.querySelector('[data-backup-form]');
  if (!form) return;
  var target = form.querySelector('[data-target]');
  var db = form.querySelector('[data-db]');
  var list = form.querySelector('#db-options');
  var hint = form.querySelector('[data-db-hint]');
  var mode = form.querySelector('[data-mode]');
  var box = form.querySelector('[data-estimate]');
  var t1 = null, t2 = null, seq = 0;

  function esc(s) { var d = document.createElement('div'); d.textContent = s == null ? '' : s; return d.innerHTML; }

  function loadDatabases(keep) {
    list.innerHTML = '';
    if (!target.value) { hint.textContent = 'Choose a connection first.'; return; }
    hint.textContent = 'Loading databases from the server…';
    var my = ++seq;
    fetch('/api/backups/databases?targetId=' + encodeURIComponent(target.value), { credentials: 'same-origin', headers: { Accept: 'application/json' } })
      .then(function (r) { if (!r.ok) throw new Error('HTTP ' + r.status); return r.json(); })
      .then(function (j) {
        if (my !== seq) return;
        list.innerHTML = j.databases.map(function (n) { return '<option value="' + esc(n) + '"></option>'; }).join('');
        if (!keep || !db.value) db.value = j.current || (j.databases[0] || '');
        hint.innerHTML = j.warning ? '<span class="text-warning-emphasis">' + esc(j.warning) + '</span>'
          : j.databases.length + ' database' + (j.databases.length === 1 ? '' : 's') + ' found on this server. Pick one, or type a name.';
        estimate();
      })
      .catch(function (e) { if (my === seq) hint.textContent = 'Could not load databases (' + e.message + '). Type the name instead.'; });
  }

  function estimate() {
    clearTimeout(t2);
    if (!box) return;
    if (!target.value) { box.textContent = 'Choose a connection and database to see an estimate.'; return; }
    box.innerHTML = '<span class="text-muted">Estimating…</span>';
    t2 = setTimeout(function () {
      var url = '/api/backups/estimate?targetId=' + encodeURIComponent(target.value) + '&database=' + encodeURIComponent(db.value || '') + '&mode=' + encodeURIComponent(mode.value);
      fetch(url, { credentials: 'same-origin', headers: { Accept: 'application/json' } })
        .then(function (r) { if (!r.ok) throw new Error('HTTP ' + r.status); return r.json(); })
        .then(function (j) {
          box.innerHTML = j.estimate
            ? '⏱ <b>Estimated time:</b> ' + esc(j.estimate) + '<div class="text-muted">Database size: ' + esc(j.sizeText) + '</div>'
            : '<span class="text-muted">' + esc(j.note || 'No estimate available.') + '</span>';
        })
        .catch(function () { box.innerHTML = '<span class="text-muted">No estimate available.</span>'; });
    }, 300);
  }

  target.addEventListener('change', function () { db.value = ''; loadDatabases(false); });
  db.addEventListener('input', function () { clearTimeout(t1); t1 = setTimeout(estimate, 400); });
  db.addEventListener('change', estimate);
  mode.addEventListener('change', estimate);
  loadDatabases(true);
})();
