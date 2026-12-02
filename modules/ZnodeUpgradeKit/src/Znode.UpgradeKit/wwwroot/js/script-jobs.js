/* Scheduled script jobs (ZnodeUpgrade menu): overview with timeline, job editor with live flow diagram, run viewer with step timeline.
   The server checks every rule again; every text from the server is escaped before it is shown. */
(function () {
  var ZUK = window.ZUK;
  var root = document.getElementById('sj-root'); if (!root) return;
  var HDR = { 'X-ZnodeUpgrade-Request': '1', 'Content-Type': 'application/json' };
  var mode = root.getAttribute('data-mode');
  // what this person may do (the server checks every request again)
  var CAN_EDIT = root.getAttribute('data-can-edit') === '1', CAN_RUN = root.getAttribute('data-can-run') === '1', CAN_APPROVE = root.getAttribute('data-can-approve') === '1';

  // ================================================================ helpers
  function $(id) { return document.getElementById(id); }
  function esc(s) { return String(s == null ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function q(s) { return encodeURIComponent(s == null ? '' : s); }
  function api(method, path, body) {
    return fetch(ZUK.base + '/api/script-jobs' + path, { method: method, credentials: 'same-origin', headers: HDR, body: body === undefined ? undefined : JSON.stringify(body) }).then(function (r) {
      return r.json().catch(function () { return {}; }).then(function (j) { if (!r.ok) { var e = new Error(j.error || ('Request failed (' + r.status + ')')); e.data = j; throw e; } return j; });
    });
  }
  function box(kind, html) { return '<div class="alert alert-' + kind + ' small py-2 mb-2" role="' + (kind === 'danger' ? 'alert' : 'status') + '">' + html + '</div>'; }
  function msg(kind, text) { var m = $('sj-msg'); if (m) m.innerHTML = text ? box(kind, esc(text)) : ''; }
  function fail(el, e) { if (el) el.innerHTML = box('danger', esc(e && e.message || e)); }
  function badge(kind, text) { return '<span class="badge text-bg-' + kind + '">' + esc(text) + '</span>'; }
  function utc(u) { return u ? new Date(u + (/Z$|[+-]\d\d:\d\d$/.test(u) ? '' : 'Z')) : null; }
  function when(u) { var d = utc(u); return d ? d.toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' }) : ''; }
  function hm(d) { return d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }); }
  function exact(ms) {
    if (ms == null) return ''; if (ms < 1000) return 'under a second';
    var s = Math.floor(ms / 1000), h = Math.floor(s / 3600), m = Math.floor(s % 3600 / 60); s = s % 60;
    return h ? h + ' h ' + (m < 10 ? '0' : '') + m + ' min' : m ? m + ' min ' + (s < 10 ? '0' : '') + s + ' s' : s + ' s';
  }
  function trunc(s, n) { s = String(s == null ? '' : s); return s.length > n ? s.slice(0, n - 1) + '…' : s; }
  var RUN = { Queued: 'secondary', Running: 'primary', Succeeded: 'success', Failed: 'danger', CompletedWithErrors: 'warning', Stopped: 'dark', Skipped: 'light border' };
  var RUN_TEXT = { CompletedWithErrors: 'Completed with errors', Skipped: 'Skipped (not run)' };
  var STEP = { Pending: 'light border', Running: 'primary', Succeeded: 'success', Failed: 'danger', Skipped: 'secondary', Cancelled: 'warning' };
  function runBadge(s) { return badge(RUN[s] || 'secondary', RUN_TEXT[s] || s); }
  function stepBadge(s) { return badge(STEP[s] || 'secondary', s); }
  var PLAT = { SqlServer: ['🖥️', 'SQL Server'], ManagedInstance: ['☁️', 'Managed Instance'], AzureSqlDatabase: ['☁️', 'Azure SQL Database'] };
  function plat(p) { return PLAT[p] || ['❔', 'not tested yet']; }
  function platText(p) { var x = plat(p); return x[0] + ' ' + x[1]; }
  function txt(x, y, s, cls, extra) { return '<text x="' + x + '" y="' + y + '"' + (cls ? ' class="' + cls + '"' : '') + (extra || '') + '>' + esc(s) + '</text>'; }
  function every(fn, ms) { var t = null; function tick() { if (document.hidden) { t = setTimeout(tick, ms); return; } Promise.resolve(fn()).catch(function () { }).then(function (again) { if (again !== false) t = setTimeout(tick, typeof again === 'number' ? again : ms); }); } tick(); return function () { clearTimeout(t); }; }

  // ================================================================ diagram: flow of steps (shared VAFlow)
  /* nodes: { seq, name, instance, db, platform, enabled, onFailure, status, durationMs, error }; opts: { start, endStatus, endText } */
  function flow(el, nodes, opts) {
    VAFlow.flow(el, nodes.map(function (n) {
      var pl = plat(n.platform);
      return { seq: n.seq, name: n.name, sub: pl[0] + ' ' + pl[1], detail: (n.instance || '?') + ' / ' + (n.db || '?'), status: n.status, durationMs: n.durationMs, disabled: n.enabled === false,
        tail: n.onFailure === 'continue' ? '↷ continue' : '✕ stop', tailTone: n.onFailure === 'continue' ? 'warn' : 'bad',
        tip: n.seq + '. ' + n.name + '\n' + pl[1] + ': ' + (n.instance || '') + ' / ' + (n.db || '') + (n.status ? '\nStatus: ' + n.status : '') + (n.error ? '\n' + n.error : '') + '\nOn failure: ' + (n.onFailure === 'continue' ? 'continue with the next step' : 'stop the job') };
    }), { start: opts && opts.start, endStatus: opts && opts.endStatus, endText: opts && opts.endText, label: 'Flow of the job: ' + nodes.length + ' step(s)' });
  }

  // ================================================================ diagram: 48 h schedule timeline (overview)
  function timeline(el, data) {
    var jobs = data.jobs || [], now = utc(data.now) || new Date();
    if (!jobs.length) { el.innerHTML = '<div class="text-muted small">No job yet. Create one with ➕ New job.</div>'; return; }
    var W = Math.max(320, el.clientWidth || 700), LW = Math.min(170, Math.round(W * 0.3)), PR = 10, TOP = 26, LH = 28;
    var t0 = now.getTime() - 864e5, t1 = now.getTime() + 864e5, span = t1 - t0;
    function X(t) { return LW + (W - LW - PR) * (Math.min(Math.max(t, t0), t1) - t0) / span; }
    var H = TOP + jobs.length * LH + 6, s = [];
    s.push('<svg class="va-flow" width="' + W + '" height="' + H + '" viewBox="0 0 ' + W + ' ' + H + '" role="img" aria-label="Runs in the last 24 hours and scheduled runs in the next 24 hours, one lane per job">');
    var step = W < 640 ? 6 : 3, first = new Date(t0); first.setMinutes(0, 0, 0); first.setHours(first.getHours() + 1);
    for (var t = first.getTime(); t < t1; t += 36e5) {
      var d = new Date(t); if (d.getHours() % step) continue;
      var xx = X(t); s.push('<line class="va-grid" x1="' + xx + '" x2="' + xx + '" y1="' + (TOP - 4) + '" y2="' + H + '"/>');
      s.push(txt(xx, 14, d.getHours() === 0 ? d.toLocaleDateString([], { day: 'numeric', month: 'short' }) : hm(d), 'muted', ' text-anchor="middle" font-size="10"'));
    }
    jobs.forEach(function (j, i) {
      var y = TOP + i * LH;
      s.push('<rect class="va-lane" x="' + LW + '" y="' + (y + 2) + '" width="' + (W - LW - PR) + '" height="' + (LH - 4) + '" rx="4"/>');
      s.push('<a href="' + ZUK.ui + ZUK.ui + '/ScriptJobs/Edit/' + j.id + '">' + txt(4, y + LH / 2 + 4, trunc(j.name, Math.max(8, Math.floor(LW / 7))), '', ' font-size="12"' + (j.enabled ? '' : ' class="muted"')) + '<title>' + esc(j.name + ' · ' + j.schedule + (j.approved ? '' : ' · waiting for approval')) + '</title></a>');
      (data.timeline || []).filter(function (r) { return r.jobId === j.id; }).forEach(function (r) {
        var a = utc(r.start).getTime(), b = r.end ? utc(r.end).getTime() : now.getTime(), x1 = X(a), x2 = Math.max(X(b), x1 + (r.status === 'Skipped' ? 5 : 4));
        s.push('<a href="' + ZUK.ui + ZUK.ui + '/ScriptJobs/Run/' + r.id + '"><rect class="va-bar t-' + (r.status === 'Skipped' ? 'hollow' : VAFlow.tone(r.status)) + '" x="' + x1 + '" y="' + (y + 7) + '" width="' + (x2 - x1) + '" height="' + (LH - 14) + '" rx="2"><title>' + esc('Run #' + r.id + ' · ' + (RUN_TEXT[r.status] || r.status) + ' · ' + r.trigger + ' · ' + when(r.start) + (r.end ? ' → ' + hm(utc(r.end)) : '')) + '</title></rect></a>');
      });
      (j.upcoming || []).forEach(function (u) {
        var xx = X(utc(u).getTime()), cy = y + LH / 2;
        s.push('<path class="va-next" d="M' + xx + ',' + (cy - 5) + ' l5,5 l-5,5 l-5,-5 z"><title>' + esc('Scheduled: ' + when(u)) + '</title></path>');
      });
    });
    var nx = X(now.getTime());
    s.push('<line class="va-now" x1="' + nx + '" x2="' + nx + '" y1="' + (TOP - 8) + '" y2="' + H + '"/>' + txt(nx + 3, TOP - 9, 'now', '', ' font-size="10" font-weight="600"'));
    s.push('</svg>');
    el.innerHTML = s.join('');
  }

  // ================================================================ diagram: step timeline of one run (shared VAFlow)
  function gantt(el, steps) { VAFlow.gantt(el, steps); }

  function chain(steps, statusBySeq) {
    return '<div class="sj-chain">' + steps.map(function (s, i) {
      var st = statusBySeq && statusBySeq[s.seq];
      return (i ? '<span aria-hidden="true">→</span>' : '') + '<span class="sj-chip' + (st ? ' s-' + esc(st) : '') + '" title="' + esc(s.seq + '. ' + s.name + ' · ' + plat(s.platform)[1] + ' · ' + s.targetInstance + ' / ' + s.targetDb + (s.enabled === false ? ' (disabled)' : '')) + '">' + plat(s.platform)[0] + ' ' + esc(trunc(s.targetDb, 18)) + '</span>';
    }).join('') + '</div>';
  }

  function runsTable(runs, showJob) {
    if (!runs.length) return '<div class="text-muted small">No run yet.</div>';
    return '<div class="table-responsive"><table class="table table-sm align-middle mb-0"><thead><tr><th>#</th>' + (showJob ? '<th>Job</th>' : '') + '<th>Status</th><th>Steps</th><th>Started</th><th>Ran</th><th>Trigger</th></tr></thead><tbody>' + runs.map(function (r) {
      return '<tr><td><a href="' + ZUK.ui + ZUK.ui + '/ScriptJobs/Run/' + r.id + '">#' + r.id + '</a></td>' + (showJob ? '<td>' + esc(r.jobName) + '</td>' : '') + '<td>' + runBadge(r.status) + (r.status === 'Skipped' && r.error ? '<div class="small text-muted">' + esc(trunc(r.error, 90)) + '</div>' : '') + '</td>' +
        '<td class="small">' + (r.total ? r.ok + ' / ' + r.total + ' ok' + (r.failed ? ', <span class="text-danger">' + r.failed + ' failed</span>' : '') + (r.runningStep ? ', on step ' + r.runningStep : '') : '') + '</td>' +
        '<td class="small" data-sort="' + esc(r.startedUtc || r.createdUtc) + '">' + esc(when(r.startedUtc || r.createdUtc)) + '</td><td class="small">' + esc(r.execMs ? exact(r.execMs) : '') + '</td><td class="small">' + esc(r.trigger) + (r.createdBy && r.trigger !== 'Schedule' ? ' · ' + esc(r.createdBy) : '') + '</td></tr>';
    }).join('') + '</tbody></table></div>';
  }

  // ================================================================ overview
  if (mode === 'overview') {
    var last = null, filter = '';
    var loadRuns = function () {
      return api('GET', '/runs?take=60' + (filter ? '&jobId=' + q(filter) : '')).then(function (runs) { $('sj-runs').innerHTML = runsTable(runs, !filter); }).catch(function (e) { fail($('sj-runs'), e); });
    };
    $('sj-runs-filter').addEventListener('change', function () { filter = this.value; loadRuns(); });
    var render = function (d) {
      last = d; var c = d.counts;
      function kpi(v, l, cls) { return '<div class="sj-kpi ' + (cls || '') + '"><div class="v">' + v + '</div><div class="l">' + esc(l) + '</div></div>'; }
      $('sj-kpis').innerHTML = kpi(c.jobs, 'jobs') + kpi(c.scheduled, 'on a schedule') + kpi(c.running + (c.queued ? ' <small class="text-muted">+' + c.queued + ' queued</small>' : ''), 'running now', c.running ? 'run' : '') +
        kpi(c.waitingApproval, 'waiting for approval', c.waitingApproval ? 'warn' : '') + kpi(c.failed24, 'failed in 24 h', c.failed24 ? 'bad' : '') + kpi(c.succeeded24, 'succeeded in 24 h') +
        kpi(c.nextRun ? esc(hm(utc(c.nextRun.at))) : '–', c.nextRun ? 'next: ' + c.nextRun.name + ' (' + when(c.nextRun.at) + ')' : 'no run scheduled');
      $('sj-legend').innerHTML = [['ok', 'succeeded'], ['bad', 'failed'], ['warn', 'completed with errors'], ['run', 'running'], ['skip', 'stopped']].map(function (x) {
        return '<span><svg class="va-flow" width="12" height="12" aria-hidden="true"><rect class="va-bar t-' + x[0] + '" width="12" height="12" rx="2"/></svg>' + esc(x[1]) + '</span>'; }).join('') +
        '<span><svg class="va-flow" width="12" height="12" aria-hidden="true"><path class="va-next" d="M6,1 l5,5 l-5,5 l-5,-5 z"/></svg>scheduled</span>';
      timeline($('sj-timeline'), d);
      var act = d.active || [];
      $('sj-active-card').classList.toggle('d-none', !act.length);
      $('sj-active').innerHTML = act.map(function (r) {
        var cur = (r.steps || []).filter(function (s) { return s.status === 'Running'; })[0];
        var done = (r.steps || []).filter(function (s) { return /Succeeded|Skipped/.test(s.status); }).length, tot = (r.steps || []).length;
        return '<div class="d-flex flex-wrap align-items-center gap-2 mb-2"><a class="fw-semibold" href="' + ZUK.ui + ZUK.ui + '/ScriptJobs/Run/' + r.id + '">' + esc(r.jobName) + ' #' + r.id + '</a> ' + runBadge(r.status) +
          '<span class="small text-muted">' + (cur ? 'step ' + cur.seq + ' of ' + tot + ': ' + esc(cur.name) + ' on ' + esc(cur.targetInstance) + ' / ' + esc(cur.targetDb) : done + ' of ' + tot + ' done') + (r.startedUtc ? ' · since ' + esc(hm(utc(r.startedUtc))) : '') + '</span>' +
          '<div class="progress flex-grow-1" style="min-width:8rem;height:.5rem" role="progressbar" aria-valuenow="' + done + '" aria-valuemin="0" aria-valuemax="' + tot + '" aria-label="Steps done"><div class="progress-bar" style="width:' + (tot ? Math.round(done * 100 / tot) : 0) + '%"></div></div>' +
          (CAN_RUN ? '<button type="button" class="btn btn-sm btn-outline-danger" data-stop="' + r.id + '">■ Stop</button>' : '') + '</div>';
      }).join('');
      var sel = $('sj-runs-filter'), keep = sel.value;
      sel.innerHTML = '<option value="">All jobs</option>' + d.jobs.map(function (j) { return '<option value="' + j.id + '">' + esc(j.name) + '</option>'; }).join(''); sel.value = keep;
      if (!d.jobs.length) { $('sj-jobs').innerHTML = '<div class="text-muted small">No job yet. <a href="' + ZUK.ui + ZUK.ui + '/ScriptJobs/Edit">Create the first one</a>: for example a nightly step that runs <code>EXEC dbo.usp_Cleanup</code> on SQL Server followed by a step on Azure SQL Database.</div>'; return; }
      $('sj-jobs').innerHTML = '<div class="table-responsive"><table class="table table-sm align-middle mb-0" data-no-sort><thead><tr><th>Job</th><th>Schedule</th><th>Steps</th><th>Approval</th><th>Last run</th><th></th></tr></thead><tbody>' + d.jobs.map(function (j) {
        var lr = j.lastRun;
        return '<tr><td><a class="fw-semibold" href="' + ZUK.ui + ZUK.ui + '/ScriptJobs/Edit/' + j.id + '">' + esc(j.name) + '</a>' + (j.description ? '<div class="small text-muted">' + esc(trunc(j.description, 120)) + '</div>' : '') + '</td>' +
          '<td class="small"><div class="form-check form-switch mb-0"><input class="form-check-input" type="checkbox" role="switch" id="sj-en-' + j.id + '" data-enable="' + j.id + '"' + (j.enabled ? ' checked' : '') + (j.cron && CAN_EDIT ? '' : ' disabled') + '><label class="form-check-label" for="sj-en-' + j.id + '">' + esc(j.schedule) + '</label></div>' +
          (j.next ? '<div class="text-muted">next ' + esc(when(j.next)) + '</div>' : j.cron && j.enabled && !j.approved ? '<div class="text-warning-emphasis">paused until approved</div>' : '') + '</td>' +
          '<td>' + chain(j.steps) + '</td>' +
          '<td>' + (j.approved ? badge('success', 'Approved') : j.wasApproved ? badge('warning', 'Changed: approve again') : badge('warning', 'Not approved')) + '</td>' +
          '<td class="small">' + (lr ? '<a href="' + ZUK.ui + ZUK.ui + '/ScriptJobs/Run/' + lr.id + '">' + runBadge(lr.status) + '</a> <span class="text-muted">' + esc(when(lr.finishedUtc || lr.createdUtc)) + '</span>' : '<span class="text-muted">never</span>') + '</td>' +
          '<td class="text-end text-nowrap">' + (CAN_RUN ? '<button type="button" class="btn btn-sm btn-outline-primary" data-run="' + j.id + '"' + (j.approved ? '' : ' disabled title="An administrator must approve the job first"') + '>▶ Run now</button>' : '<a class="btn btn-sm btn-outline-secondary" href="' + ZUK.ui + ZUK.ui + '/ScriptJobs/Edit/' + j.id + '">Open</a>') + '</td></tr>';
      }).join('') + '</tbody></table></div>';
    };
    root.addEventListener('click', function (e) {
      var run = e.target.closest('[data-run]'), stop = e.target.closest('[data-stop]');
      if (run) {
        var j = last.jobs.filter(function (x) { return x.id === +run.getAttribute('data-run'); })[0];
        if (!confirm('Run "' + j.name + '" now? Its ' + j.steps.length + ' step(s) run one after another on their databases.')) return;
        run.disabled = true;
        api('POST', '/' + j.id + '/run').then(function (r) { location.href = ZUK.ui + '/ScriptJobs/Run/' + r.runId; }).catch(function (x) { run.disabled = false; alert(x.message); });
      } else if (stop) {
        if (!confirm('Stop this run? The running step is cancelled and rolled back when it runs in a transaction.')) return;
        api('POST', '/runs/' + stop.getAttribute('data-stop') + '/stop').then(refresh).catch(function (x) { alert(x.message); });
      }
    });
    root.addEventListener('change', function (e) {
      var t = e.target.closest('[data-enable]'); if (!t) return;
      api('POST', '/' + t.getAttribute('data-enable') + '/enabled', { enabled: t.checked }).then(refresh).catch(function (x) { t.checked = !t.checked; alert(x.message); });
    });
    var refresh = function () { return Promise.all([api('GET', '/overview').then(render), loadRuns()]).then(function () { return last && last.active && last.active.length ? 3000 : 15000; }).catch(function (e) { fail($('sj-jobs'), e); return 30000; }); };
    every(refresh, 15000);
    var rt; window.addEventListener('resize', function () { clearTimeout(rt); rt = setTimeout(function () { if (last) timeline($('sj-timeline'), last); }, 150); });
  }

  // ================================================================ editor
  if (mode === 'edit') {
    var jobId = root.getAttribute('data-job') || null, instances = [], dbCache = {}, steps = [], saved = '', detail = null, vt = null;
    var DAYS = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat'];
    $('sj-days').innerHTML = DAYS.map(function (d, i) { return '<div class="form-check form-check-inline me-0"><input class="form-check-input" type="checkbox" id="sj-day-' + i + '" data-day="' + i + '"' + (i >= 1 && i <= 5 ? ' checked' : '') + '><label class="form-check-label small" for="sj-day-' + i + '">' + d + '</label></div>'; }).join('');
    var browserTz = (Intl.DateTimeFormat().resolvedOptions().timeZone) || 'UTC';
    try { if (Intl.supportedValuesOf) $('sj-tz-list').innerHTML = ['UTC'].concat(Intl.supportedValuesOf('timeZone')).map(function (z) { return '<option value="' + esc(z) + '">'; }).join(''); } catch (x) { }
    $('sj-tz').value = browserTz;

    var pad = function (n) { return (n < 10 ? '0' : '') + n; };
    var num = function (id, lo, hi, def) { var v = parseInt($(id).value, 10); return isNaN(v) ? def : Math.min(hi, Math.max(lo, v)); };
    var cron = function () {
      var k = $('sj-kind').value, t = ($('sj-time').value || '02:00').split(':'), H = +t[0] || 0, M = +t[1] || 0;
      switch (k) {
        case 'minutes': return '*/' + num('sj-every', 1, 59, 15) + ' * * * *';
        case 'hourly': return num('sj-minute', 0, 59, 0) + ' * * * *';
        case 'hours': return num('sj-minute', 0, 59, 0) + ' */' + num('sj-every', 1, 23, 2) + ' * * *';
        case 'daily': return M + ' ' + H + ' * * *';
        case 'weekdays': return M + ' ' + H + ' * * 1-5';
        case 'weekly': var d = Array.prototype.filter.call(document.querySelectorAll('[data-day]'), function (c) { return c.checked; }).map(function (c) { return c.getAttribute('data-day'); }); return M + ' ' + H + ' * * ' + (d.length ? d.join(',') : '1');
        case 'monthly': return M + ' ' + H + ' ' + num('sj-dom', 1, 28, 1) + ' * *';
        case 'cron': return $('sj-cron').value.trim() || null;
        default: return null;
      }
    };
    var fromCron = function (c) {
      var k = 'none', m;
      if (!c) k = 'none';
      else if ((m = /^\*\/(\d+) \* \* \* \*$/.exec(c))) { k = 'minutes'; $('sj-every').value = m[1]; }
      else if ((m = /^(\d+) \* \* \* \*$/.exec(c))) { k = 'hourly'; $('sj-minute').value = m[1]; }
      else if ((m = /^(\d+) \*\/(\d+) \* \* \*$/.exec(c))) { k = 'hours'; $('sj-minute').value = m[1]; $('sj-every').value = m[2]; }
      else if ((m = /^(\d+) (\d+) \* \* \*$/.exec(c))) { k = 'daily'; $('sj-time').value = pad(+m[2]) + ':' + pad(+m[1]); }
      else if ((m = /^(\d+) (\d+) \* \* 1-5$/.exec(c))) { k = 'weekdays'; $('sj-time').value = pad(+m[2]) + ':' + pad(+m[1]); }
      else if ((m = /^(\d+) (\d+) \* \* ([0-6](,[0-6])*)$/.exec(c))) { k = 'weekly'; $('sj-time').value = pad(+m[2]) + ':' + pad(+m[1]); var ds = m[3].split(','); document.querySelectorAll('[data-day]').forEach(function (x) { x.checked = ds.indexOf(x.getAttribute('data-day')) >= 0; }); }
      else if ((m = /^(\d+) (\d+) (\d+) \* \*$/.exec(c)) && +m[3] <= 28) { k = 'monthly'; $('sj-time').value = pad(+m[2]) + ':' + pad(+m[1]); $('sj-dom').value = m[3]; }
      else { k = 'cron'; $('sj-cron').value = c; }
      $('sj-kind').value = k; showKind();
    };
    var showKind = function () { var k = $('sj-kind').value; document.querySelectorAll('.sj-k').forEach(function (el) { el.classList.toggle('d-none', !el.classList.contains('sj-k-' + k)); }); };

    var body = function () {
      return { name: $('sj-name').value.trim(), description: $('sj-desc').value.trim(), enabled: $('sj-enabled').checked, cron: cron(), timeZoneId: $('sj-tz').value.trim() || 'UTC',
        notifyOn: $('sj-notify').value, notifyEmails: $('sj-emails').value.trim(),
        steps: steps.map(function (s) { return { id: s.id || null, name: s.name, targetRef: s.targetRef, targetDb: s.targetDb, script: s.script, onFailure: s.onFailure, retryCount: +s.retryCount || 0, retryDelaySeconds: +s.retryDelaySeconds || 0, timeoutSeconds: +s.timeoutSeconds || 3600, enabled: s.enabled !== false, useTransaction: s.useTransaction !== false }; }) };
    };
    var instName = function (ref) { var i = instances.filter(function (x) { return x.ref === ref; })[0]; return i ? i.name : ''; };
    var drawFlow = function () {
      var last = detail && detail.lastRun;
      flow($('sj-flow'), steps.map(function (s, i) {
        return { seq: i + 1, name: s.name || 'Step ' + (i + 1), instance: instName(s.targetRef) || s.targetInstance, db: s.targetDb, platform: s.platform, enabled: s.enabled !== false, onFailure: s.onFailure,
          status: s.last && last ? s.last.status : null, durationMs: s.last && s.last.durationMs };
      }), { start: SchedText(), endStatus: last ? last.status : null, endText: last ? 'last run #' + last.id : 'end' });
    };
    var SchedText = function () { var o = $('sj-kind').options[$('sj-kind').selectedIndex]; return $('sj-kind').value === 'cron' ? 'cron ' + (cron() || '') : o.text; };
    var dirty = function () { var d = JSON.stringify(body()) !== saved; $('sj-dirty').textContent = d ? 'Unsaved changes' : (jobId ? 'Saved' : ''); return d; };
    var changed = function () { drawFlow(); dirty(); renderApproval(); clearTimeout(vt); vt = setTimeout(validate, 700); };
    var validate = function () {
      // people who may only read see the problems the server stored with the job (the live check is for editors)
      var ask = CAN_EDIT ? api('POST', '/validate', body()) : Promise.resolve({ issues: detail ? detail.issues : [], schedule: detail ? detail.job.schedule : '', next: detail ? detail.job.next : [] });
      return ask.then(function (r) {
        var issues = r.issues || [], bad = issues.filter(function (i) { return i.blocking; }), warn = issues.filter(function (i) { return !i.blocking; });
        $('sj-issues').innerHTML = (bad.length ? box('danger', '<b>Fix before approving:</b><ul class="mb-0 ps-3">' + bad.map(function (i) { return '<li>' + (i.step ? 'Step ' + i.step + ': ' : '') + esc(i.text) + '</li>'; }).join('') + '</ul>') : box('success', '✓ No blocking problem.')) +
          (warn.length ? box('warning', '<ul class="mb-0 ps-3">' + warn.map(function (i) { return '<li>' + (i.step ? 'Step ' + i.step + ': ' : '') + esc(i.text) + '</li>'; }).join('') + '</ul>') : '');
        $('sj-sched-preview').innerHTML = esc(r.schedule) + (r.next && r.next.length ? ' · next: ' + r.next.slice(0, 3).map(function (n) { return esc(when(n)); }).join(', ') : '');
      }).catch(function (e) { fail($('sj-issues'), e); });
    };

    var stepHtml = function (s, i) {
      var opts = '<option value="">Choose an instance…</option>', groups = {};
      instances.forEach(function (x) { (groups[x.group] = groups[x.group] || []).push(x); });
      Object.keys(groups).forEach(function (g) { opts += '<optgroup label="' + esc(g) + '">' + groups[g].map(function (x) { return '<option value="' + esc(x.ref) + '"' + (x.ref === s.targetRef ? ' selected' : '') + '>' + esc(x.name) + (x.host ? ' (' + esc(x.host) + ')' : '') + '</option>'; }).join('') + '</optgroup>'; });
      if (s.targetRef && !instances.some(function (x) { return x.ref === s.targetRef; })) opts += '<option value="' + esc(s.targetRef) + '" selected>' + esc(s.targetInstance || s.targetRef) + ' (not available)</option>';
      var id = 'sj-s' + i + '-';
      return '<div class="sj-step' + (s.enabled === false ? ' off' : '') + '" data-i="' + i + '">' +
        '<div class="d-flex align-items-center gap-1 mb-2"><span class="sj-num">' + (i + 1) + '</span><input class="form-control form-control-sm fw-semibold" data-k="name" maxlength="100" value="' + esc(s.name) + '" placeholder="What this step does" aria-label="Step ' + (i + 1) + ' name">' +
        '<button type="button" class="btn btn-sm btn-link px-1" data-act="up" aria-label="Move step ' + (i + 1) + ' up"' + (i ? '' : ' disabled') + '>▲</button><button type="button" class="btn btn-sm btn-link px-1" data-act="down" aria-label="Move step ' + (i + 1) + ' down"' + (i < steps.length - 1 ? '' : ' disabled') + '>▼</button>' +
        '<button type="button" class="btn btn-sm btn-link px-1" data-act="copy" title="Copy this step (for example to run the same script on another instance)" aria-label="Copy step ' + (i + 1) + '">⧉</button><button type="button" class="btn btn-sm btn-link px-1 text-danger" data-act="del" aria-label="Remove step ' + (i + 1) + '">🗑</button></div>' +
        '<div class="row g-2">' +
        '<div class="col-md-6"><label class="form-label small mb-0" for="' + id + 'ref">Instance</label><select id="' + id + 'ref" class="form-select form-select-sm" data-k="targetRef">' + opts + '</select></div>' +
        '<div class="col-md-6"><label class="form-label small mb-0" for="' + id + 'db">Database</label><div class="input-group input-group-sm"><input id="' + id + 'db" class="form-control" data-k="targetDb" list="' + id + 'dbl" value="' + esc(s.targetDb) + '" placeholder="Database name"><datalist id="' + id + 'dbl"></datalist>' +
        '<button type="button" class="btn btn-outline-secondary" data-act="test">Test</button></div></div>' +
        '<div class="col-12 small" data-out="test">' + (s.platform ? '<span class="text-muted">' + esc(platText(s.platform)) + '</span>' : '') + '</div>' +
        '<div class="col-12"><div class="d-flex align-items-end"><label class="form-label small mb-0 me-auto" for="' + id + 'sql">T-SQL (for example <code>EXEC dbo.usp_NightlyLoad;</code>; GO separates batches)</label>' +
        '<label class="btn btn-sm btn-link py-0">📂 Load .sql<input type="file" accept=".sql,.txt" class="d-none" data-act="file"></label></div>' +
        '<textarea id="' + id + 'sql" class="form-control sj-script" data-k="script" rows="8" spellcheck="false">' + esc(s.script) + '</textarea></div>' +
        '<div class="col-6 col-md-3"><label class="form-label small mb-0" for="' + id + 'of">If it fails</label><select id="' + id + 'of" class="form-select form-select-sm" data-k="onFailure"><option value="stop"' + (s.onFailure !== 'continue' ? ' selected' : '') + '>Stop the job</option><option value="continue"' + (s.onFailure === 'continue' ? ' selected' : '') + '>Continue with the next step</option></select></div>' +
        '<div class="col-6 col-md-2"><label class="form-label small mb-0" for="' + id + 'rc">Retries</label><input id="' + id + 'rc" type="number" min="0" max="10" class="form-control form-control-sm" data-k="retryCount" value="' + (+s.retryCount || 0) + '"></div>' +
        '<div class="col-6 col-md-2"><label class="form-label small mb-0" for="' + id + 'rd">Wait (s)</label><input id="' + id + 'rd" type="number" min="0" max="3600" class="form-control form-control-sm" data-k="retryDelaySeconds" value="' + (s.retryDelaySeconds == null ? 60 : +s.retryDelaySeconds) + '"></div>' +
        '<div class="col-6 col-md-3"><label class="form-label small mb-0" for="' + id + 'to">Timeout (s)</label><input id="' + id + 'to" type="number" min="10" max="86400" class="form-control form-control-sm" data-k="timeoutSeconds" value="' + (+s.timeoutSeconds || 3600) + '"></div>' +
        '<div class="col-12 col-md-2 d-flex align-items-end"><div class="form-check"><input id="' + id + 'en" type="checkbox" class="form-check-input" data-k="enabled"' + (s.enabled !== false ? ' checked' : '') + '><label class="form-check-label small" for="' + id + 'en">Enabled</label></div></div>' +
        '<div class="col-12"><div class="form-check"><input id="' + id + 'tx" type="checkbox" class="form-check-input" data-k="useTransaction"' + (s.useTransaction !== false ? ' checked' : '') + '><label class="form-check-label small" for="' + id + 'tx">One transaction (all or nothing)</label>' +
        '<div class="form-text mt-0">Turn off when the script or a procedure it calls writes through a <b>linked server</b> (for example to Azure SQL Database): inside a transaction that needs MSDTC, which Azure SQL Database does not support. Scripts that name a linked server directly already run without it.</div></div></div>' +
        '</div></div>';
    };
    var loadDbs = function (i) {
      var s = steps[i], dl = document.getElementById('sj-s' + i + '-dbl'); if (!s || !s.targetRef || !dl) return;
      var fill = function (list) { dl.innerHTML = list.map(function (d) { return '<option value="' + esc(d) + '">'; }).join(''); };
      if (dbCache[s.targetRef]) { fill(dbCache[s.targetRef]); return; }
      api('GET', '/databases?ref=' + q(s.targetRef)).then(function (list) { dbCache[s.targetRef] = list; fill(list); }).catch(function () { });
    };
    var renderSteps = function () {
      $('sj-steps').innerHTML = steps.length ? steps.map(stepHtml).join('') : '<div class="text-muted small">No step yet. Add one: choose the instance and database, then write the T-SQL to run there.</div>';
      steps.forEach(function (_, i) { loadDbs(i); });
      changed();
    };
    var newStep = function () { return { name: 'Step ' + (steps.length + 1), targetRef: steps.length ? steps[steps.length - 1].targetRef : '', targetDb: '', script: '', onFailure: 'stop', retryCount: 0, retryDelaySeconds: 60, timeoutSeconds: 3600, enabled: true, useTransaction: true }; };
    $('sj-add-step').addEventListener('click', function () { steps.push(newStep()); renderSteps(); var last = $('sj-steps').lastElementChild; if (last && last.scrollIntoView) last.scrollIntoView({ block: 'nearest' }); });
    $('sj-steps').addEventListener('input', function (e) {
      var k = e.target.getAttribute('data-k'), card = e.target.closest('[data-i]'); if (!k || !card) return;
      var s = steps[+card.getAttribute('data-i')];
      s[k] = e.target.type === 'checkbox' ? e.target.checked : e.target.value;
      if (k === 'enabled') card.classList.toggle('off', !e.target.checked);
      changed();
    });
    $('sj-steps').addEventListener('change', function (e) {
      var card = e.target.closest('[data-i]'); if (!card) return; var i = +card.getAttribute('data-i'), s = steps[i];
      if (e.target.getAttribute('data-k') === 'targetRef') { s.targetRef = e.target.value; s.platform = null; s.targetInstance = instName(s.targetRef); card.querySelector('[data-out="test"]').innerHTML = ''; loadDbs(i); changed(); }
      if (e.target.getAttribute('data-act') === 'file' && e.target.files && e.target.files[0]) {
        var f = e.target.files[0]; if (f.size > 2 * 1024 * 1024) { alert('The file is larger than 2 MB.'); return; }
        var rd = new FileReader(); rd.onload = function () { s.script = String(rd.result).replace(/^\uFEFF/, ''); card.querySelector('[data-k="script"]').value = s.script; if (/^Step \d+$/.test(s.name)) { s.name = f.name.replace(/\.(sql|txt)$/i, '').slice(0, 100); card.querySelector('[data-k="name"]').value = s.name; } changed(); }; rd.readAsText(f);
        e.target.value = '';
      }
    });
    $('sj-steps').addEventListener('click', function (e) {
      var b = e.target.closest('[data-act]'), card = e.target.closest('[data-i]'); if (!b || !card || b.tagName === 'INPUT') return;
      var i = +card.getAttribute('data-i'), act = b.getAttribute('data-act');
      if (act === 'up' && i > 0) { steps.splice(i - 1, 0, steps.splice(i, 1)[0]); renderSteps(); }
      else if (act === 'down' && i < steps.length - 1) { steps.splice(i + 1, 0, steps.splice(i, 1)[0]); renderSteps(); }
      else if (act === 'copy') { var c = JSON.parse(JSON.stringify(steps[i])); delete c.id; delete c.last; c.name = (c.name + ' (copy)').slice(0, 100); steps.splice(i + 1, 0, c); renderSteps(); }
      else if (act === 'del') { if (steps[i].script && !confirm('Remove step ' + (i + 1) + ' (' + steps[i].name + ')?')) return; steps.splice(i, 1); renderSteps(); }
      else if (act === 'test') {
        var out = card.querySelector('[data-out="test"]'), s = steps[i]; out.innerHTML = '<span class="text-muted">Connecting…</span>';
        api('POST', '/test', { targetRef: s.targetRef, targetDb: s.targetDb }).then(function (r) {
          s.platform = r.platform; drawFlow();
          out.innerHTML = '<span class="text-success">✓ Connected</span> · ' + esc(platText(r.platform)) + ' · ' + esc(r.server) + ' / ' + esc(r.database) + ' <span class="text-muted">' + esc(r.version) + '</span>' + (r.gate ? '<div class="text-danger">' + esc(r.gate) + '</div>' : '');
        }).catch(function (x) { out.innerHTML = '<span class="text-danger">' + esc(x.message) + '</span>'; });
      }
    });
    ['sj-name', 'sj-desc', 'sj-every', 'sj-minute', 'sj-time', 'sj-dom', 'sj-cron', 'sj-tz', 'sj-enabled', 'sj-notify', 'sj-emails'].forEach(function (id) { $(id).addEventListener('input', changed); $(id).addEventListener('change', changed); });
    $('sj-kind').addEventListener('change', function () { showKind(); changed(); });
    $('sj-days').addEventListener('change', changed);
    window.addEventListener('beforeunload', function (e) { if (dirty()) { e.preventDefault(); e.returnValue = ''; } });
    var ft; window.addEventListener('resize', function () { clearTimeout(ft); ft = setTimeout(drawFlow, 150); });

    $('sj-save').addEventListener('click', function () {
      var b = $('sj-save'); b.disabled = true; msg();
      api(jobId ? 'PUT' : 'POST', jobId ? '/' + jobId : '', body()).then(function (r) {
        saved = JSON.stringify(body());
        if (!jobId) { location.href = ZUK.ui + '/ScriptJobs/Edit/' + r.id; return; }
        msg(r.approved ? 'success' : 'warning', r.approved ? 'Saved. The approval still covers the steps.' : 'Saved. The job waits for approval before it runs.');
        return load();
      }).catch(function (e) { msg('danger', e.message); }).then(function () { b.disabled = false; });
    });

    var renderApproval = function () {
      var el = $('sj-approval'); if (!jobId || !detail) { el.innerHTML = jobId ? '' : '<div class="small text-muted">Save the job, then approve it to let it run.</div>'; return; }
      var j = detail.job, d = dirty();
      if (d) { el.innerHTML = box('secondary', 'Save your changes first; changed steps need a new approval.'); return; }
      if (j.approved) {
        el.innerHTML = box('success', '✅ Approved by <b>' + esc(j.approvedBy) + '</b> on ' + esc(when(j.approvedUtc)) + '. ' + (j.cron ? (j.enabled ? 'Runs ' + esc(j.schedule) + (j.next && j.next.length ? '; next ' + esc(when(j.next[0])) : '') + '.' : 'The schedule is off.') : 'Runs on demand.')) +
          (CAN_RUN ? '<button type="button" class="btn btn-sm btn-success" id="sj-run-now">▶ Run now</button>' : '');
        if ($('sj-run-now')) $('sj-run-now').addEventListener('click', function () {
          if (!confirm('Run "' + j.name + '" now?')) return;
          this.disabled = true; api('POST', '/' + jobId + '/run').then(function (r) { location.href = ZUK.ui + '/ScriptJobs/Run/' + r.runId; }).catch(function (x) { msg('danger', x.message); });
        });
        return;
      }
      if (!CAN_APPROVE) { el.innerHTML = box('warning', (j.wasApproved ? 'The steps changed since they were approved.' : 'This job has not been approved yet.') + ' It runs once an administrator approves exactly these steps and targets: ask one to open this job.'); return; }
      el.innerHTML = box('warning', (j.wasApproved ? 'The steps changed since they were approved.' : 'This job has not been approved yet.') + ' Nothing runs, on the schedule or on demand, until an administrator approves exactly these steps and targets.') +
        '<label class="form-label small mb-0" for="sj-confirm">Type the job name <b>' + esc(j.name) + '</b> to approve</label><div class="input-group input-group-sm"><input id="sj-confirm" class="form-control" autocomplete="off"><button type="button" class="btn btn-warning" id="sj-approve">Approve</button></div>';
      $('sj-approve').addEventListener('click', function () {
        var b = this; b.disabled = true;
        api('POST', '/' + jobId + '/approve', { confirm: $('sj-confirm').value, hash: j.hash }).then(function () { msg('success', 'Approved.' + (j.cron && j.enabled ? ' The schedule is active.' : '')); return load(); }).catch(function (x) { msg('danger', x.message); b.disabled = false; });
      });
    };

    var load = function () {
      if (!jobId) { saved = ''; steps = [newStep()]; showKind(); renderSteps(); return Promise.resolve(); }
      return api('GET', '/' + jobId).then(function (d) {
        detail = d; var j = d.job;
        $('sj-title').textContent = '⏱️ ' + j.name; document.title = j.name + ' · Znode UpgradeKit';
        $('sj-name').value = j.name; $('sj-desc').value = j.description || ''; $('sj-enabled').checked = j.enabled; $('sj-tz').value = j.timeZoneId || 'UTC';
        $('sj-notify').value = j.notifyOn || 'failure'; $('sj-emails').value = j.notifyEmails || '';
        fromCron(j.cron);
        steps = d.steps.map(function (s) { return { id: s.id, name: s.name, targetRef: s.targetRef, targetInstance: s.targetInstance, targetDb: s.targetDb, platform: s.platform, script: s.script, onFailure: s.onFailure, retryCount: s.retryCount, retryDelaySeconds: s.retryDelaySeconds, timeoutSeconds: s.timeoutSeconds, enabled: s.enabled, useTransaction: s.useTransaction, last: s.last }; });
        saved = JSON.stringify(body());
        $('sj-top-actions').innerHTML = '<a class="btn btn-sm btn-outline-secondary" href="' + ZUK.ui + ZUK.ui + '/ScriptJobs#history">🗂️ History</a>' + (CAN_EDIT ? '<button type="button" class="btn btn-sm btn-outline-danger" id="sj-remove">Remove job</button>' : '');
        if ($('sj-remove')) $('sj-remove').addEventListener('click', function () {
          if (!confirm('Remove the job "' + j.name + '"? Its schedule stops; the history of its runs is kept.')) return;
          api('DELETE', '/' + jobId).then(function () { saved = JSON.stringify(body()); location.href = ZUK.ui + '/ScriptJobs'; }).catch(function (x) { msg('danger', x.message); });
        });
        renderSteps();
        return api('GET', '/runs?take=10&jobId=' + jobId).then(function (runs) { $('sj-job-runs-card').classList.remove('d-none'); $('sj-job-runs').innerHTML = runsTable(runs, false); });
      }).catch(function (e) { msg('danger', e.message); });
    };
    if (!CAN_EDIT) {
      ['sj-add-step', 'sj-save'].forEach(function (id) { var b = $(id); if (b) b.classList.add('d-none'); });
      root.querySelectorAll('.col-xl-7 input, .col-xl-7 select').forEach(function (x) { x.disabled = true; });
      new MutationObserver(function () { $('sj-steps').querySelectorAll('input, select, textarea, button').forEach(function (x) { if (x.tagName === 'TEXTAREA') x.readOnly = true; else x.disabled = true; }); }).observe($('sj-steps'), { childList: true });
    }
    api('GET', '/instances').then(function (list) { instances = list; }).catch(function (e) { msg('danger', 'The instance list could not be read: ' + e.message); }).then(load);
  }

  // ================================================================ run viewer
  if (mode === 'run') {
    var runId = root.getAttribute('data-run'), lastLog = 0, data = null;
    var draw = function () {
      if (!data) return;
      var r = data.run, st = data.steps;
      flow($('sj-flow'), st.map(function (s) { return { seq: s.seq, name: s.name, instance: s.targetInstance, db: s.targetDb, platform: s.platform, enabled: true, onFailure: s.onFailure, status: s.status, durationMs: s.durationMs, error: s.error || s.note }; }),
        { start: r.trigger + (r.startedUtc ? ' · ' + hm(utc(r.startedUtc)) : ''), endStatus: r.status, endText: RUN_TEXT[r.status] || r.status });
      gantt($('sj-gantt'), st, r.status === 'Running');
    };
    var render = function (d) {
      data = d; var r = d.run;
      $('sj-run-job').innerHTML = r.jobExists ? '<a href="' + ZUK.ui + ZUK.ui + '/ScriptJobs/Edit/' + r.jobId + '">' + esc(r.jobName) + '</a>' : esc(r.jobName);
      $('sj-run-title').innerHTML = esc(r.jobName) + ' · run #' + r.id + ' ' + runBadge(r.status);
      $('sj-run-sub').textContent = r.trigger + (r.createdBy && r.trigger !== 'Schedule' ? ' by ' + r.createdBy : '') + (r.retryOfRunId ? ' (retry of #' + r.retryOfRunId + ')' : '') + ' · queued ' + when(r.createdUtc) +
        (r.startedUtc ? ' · started ' + when(r.startedUtc) : '') + (r.finishedUtc ? ' · finished ' + when(r.finishedUtc) : '') + (r.execMs ? ' · ran ' + exact(r.execMs) : '');
      var acts = '';
      if (CAN_RUN && (r.status === 'Queued' || r.status === 'Running')) acts += '<button type="button" class="btn btn-sm btn-outline-danger" id="sj-stop"' + (r.stopRequested ? ' disabled' : '') + '>' + (r.stopRequested ? 'Stopping…' : '■ Stop') + '</button>';
      if (CAN_RUN && d.retry.can) acts += '<button type="button" class="btn btn-sm btn-warning" id="sj-retry">↻ Retry from step ' + d.retry.from + '</button>';
      $('sj-run-actions').innerHTML = acts;
      if ($('sj-stop')) $('sj-stop').addEventListener('click', function () { if (!confirm('Stop this run?')) return; api('POST', '/runs/' + runId + '/stop').then(poll).catch(function (x) { msg('danger', x.message); }); });
      if ($('sj-retry')) $('sj-retry').addEventListener('click', function () {
        if (!confirm('Start a new run from step ' + d.retry.from + '? Steps before it are not run again.')) return;
        api('POST', '/runs/' + runId + '/retry').then(function (x) { location.href = ZUK.ui + '/ScriptJobs/Run/' + x.runId; }).catch(function (x) { msg('danger', x.message); });
      });
      if (r.status !== 'Succeeded' && r.error && r.status !== 'Running') msg(r.status === 'Stopped' ? 'secondary' : 'danger', r.error); else msg();
      draw();
      $('sj-run-steps').innerHTML = '<div class="table-responsive"><table class="table table-sm align-middle mb-0" data-no-sort><thead><tr><th>#</th><th>Step</th><th>Where</th><th>Status</th><th>Attempts</th><th>Batches</th><th>Rows</th><th>Time</th><th></th></tr></thead><tbody>' + d.steps.map(function (s) {
        return '<tr><td>' + s.seq + '</td><td>' + esc(s.name) + '<div class="small text-muted">' + (s.onFailure === 'continue' ? 'continues on failure' : 'stops the job on failure') + (s.atomic ? ' · one transaction' : s.status !== 'Pending' && s.attempts ? ' · batch by batch' : '') + '</div></td>' +
          '<td class="small">' + esc(platText(s.platform)) + '<div>' + esc(s.targetInstance) + ' / ' + esc(s.targetDb) + (s.server ? ' <span class="text-muted">(' + esc(s.server) + ')</span>' : '') + '</div></td>' +
          '<td>' + stepBadge(s.status) + (s.error ? '<div class="sj-err text-danger-emphasis mt-1">' + esc(s.error) + '</div>' : '') + (s.note ? '<div class="small text-muted">' + esc(s.note) + '</div>' : '') + '</td>' +
          '<td>' + (s.attempts || '') + (s.retryCount ? ' <span class="small text-muted">/ ' + (s.retryCount + 1) + '</span>' : '') + '</td><td class="small">' + (s.batchesTotal ? s.batchesDone + ' / ' + s.batchesTotal : '') + '</td><td>' + (s.rowsAffected || '') + '</td>' +
          '<td class="small">' + esc(s.durationMs ? exact(s.durationMs) : '') + '</td><td><a class="small" href="' + ZUK.base + ZUK.base + '/api/script-jobs/runs/steps/' + s.id + '/script">script</a></td></tr>';
      }).join('') + '</tbody></table></div>';
      if (d.logs && d.logs.length) {
        var log = $('sj-log'), atEnd = log.scrollTop + log.clientHeight >= log.scrollHeight - 8;
        log.insertAdjacentHTML('beforeend', d.logs.map(function (l) { return '<div class="' + esc(l.level) + '">' + esc(new Date(utc(l.utc)).toLocaleTimeString()) + '  ' + esc(l.message) + '</div>'; }).join(''));
        lastLog = d.logs[d.logs.length - 1].id; if (atEnd) log.scrollTop = log.scrollHeight;
      }
    };
    var poll = function () {
      return api('GET', '/runs/' + runId + '?afterLog=' + lastLog).then(function (d) { render(d); return d.run.status === 'Queued' || d.run.status === 'Running' ? 2000 : false; })
        .catch(function (e) { msg('danger', e.message); return 10000; });
    };
    every(poll, 2000);
    var gt; window.addEventListener('resize', function () { clearTimeout(gt); gt = setTimeout(draw, 150); });
  }
})();
