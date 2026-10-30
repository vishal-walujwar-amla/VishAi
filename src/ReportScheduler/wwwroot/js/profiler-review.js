/* Fix Review (queue + decisions) and Fix History (everything, read-only). One script, chosen by the page's root element. */
(function () {
  var $ = function (id) { return document.getElementById(id); };
  var esc = PF.esc;
  var review = !!$('pr-root');
  var P = review ? 'pr' : 'ph';
  var ALL = ['Detected', 'Investigating', 'Candidate Ready', 'Testing', 'Awaiting Review', 'Approved', 'Applied', 'Verifying', 'Done', 'Manual Fix Required', 'Test Failed', 'Rejected', 'Deployment Failed', 'Verification Failed', 'Rolled Back'];
  if (!review) $('ph-state').innerHTML = '<option value="">All states</option>' + ALL.map(function (s) { return '<option>' + esc(s) + '</option>'; }).join('');

  function load() {
    var q = '?q=' + encodeURIComponent($(P + '-q').value) + '&state=' + encodeURIComponent($(P + '-state').value) + (review ? '&queue=review' : '');
    PF.get('/fixes' + q).then(function (list) {
      $(P + '-list').innerHTML = list.length === 0 ? '<div class="text-muted small p-2">' + (review ? 'Nothing is waiting for review.' : 'No fixes yet.') + '</div>' :
        '<table class="table table-sm table-hover align-middle"><caption class="visually-hidden">' + list.length + ' fix(es)</caption><thead><tr><th scope="col">#</th><th scope="col">Database / environment</th><th scope="col">Procedure</th><th scope="col">Issue</th><th scope="col">Severity</th><th scope="col">Candidate</th><th scope="col">State</th><th scope="col">Updated</th><th scope="col" data-no-sort></th></tr></thead><tbody>' +
        list.map(function (f) {
          return '<tr><td data-sort="' + f.id + '">' + f.id + '</td><td>' + esc(f.database || '') + ' ' + PF.env(f.environment) + '</td><td>' + esc(f.procedure) + '</td><td class="small">' + esc(f.title) + '</td><td data-sort="' + ({ High: 0, Medium: 1, Low: 2 }[f.severity] ?? 3) + '">' + PF.sev(f.severity) + '</td>' +
            '<td class="small">' + (f.candidate ? 'v' + f.candidate.version + ' · ' + esc(f.candidate.author || '') + ' · ' + esc(f.candidate.kind) : '<span class="text-muted">none</span>') + '</td><td>' + PF.state(f.state) + '</td><td class="small" data-sort="' + esc(f.updatedUtc) + '">' + PF.time(f.updatedUtc) + '</td>' +
            '<td><button type="button" class="btn btn-sm btn-outline-primary no-busy" data-open="' + f.id + '">Open</button></td></tr>';
        }).join('') + '</tbody></table>';
    }).catch(function (e) { PF.err($(P + '-list'), e); });
  }
  function open(id) {
    var u = new URL(location.href); u.searchParams.set('fix', id); history.replaceState(null, '', u);
    PFX.render($(P + '-detail'), id, { mode: review ? 'review' : 'history', onChange: load });
    setTimeout(function () { $(P + '-detail').scrollIntoView({ behavior: 'smooth', block: 'start' }); }, 300);
  }
  $(P + '-list').addEventListener('click', function (e) { var b = e.target.closest('[data-open]'); if (b) open(+b.getAttribute('data-open')); });
  $(P + '-state').addEventListener('change', load);
  var t; $(P + '-q').addEventListener('input', function () { clearTimeout(t); t = setTimeout(load, 250); });
  if ($('pr-refresh')) $('pr-refresh').addEventListener('click', load);
  load();
  if (PF.qs('fix')) open(+PF.qs('fix'));
})();
