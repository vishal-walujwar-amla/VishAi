/* Upgrade Center: the ZnodeUpgrade hub. Reads the three modules' own APIs (each checks the person's rights), draws the journey with VAFlow
   and lists the latest runs. Text from the server is escaped. */
(function () {
  var ZUK = window.ZUK;
  var root = document.getElementById('uc-root'); if (!root || !window.VAFlow) return;
  var CAN = { z: root.getAttribute('data-z') === '1', p: root.getAttribute('data-p') === '1', s: root.getAttribute('data-s') === '1' };
  var esc = VAFlow.esc, utc = VAFlow.utc;
  function $(id) { return document.getElementById(id); }
  function get(url) {
    return fetch(url, { credentials: 'same-origin', headers: { 'X-ZnodeUpgrade-Request': '1' } }).then(function (r) {
      return r.json().catch(function () { return {}; }).then(function (j) { if (!r.ok) throw new Error(j.error || ('Request failed (' + r.status + ')')); return j; });
    });
  }
  function when(u) { var d = utc(u); return d ? d.toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' }) : ''; }
  function ago(u) {
    var d = utc(u); if (!d) return ''; var m = Math.round((Date.now() - d.getTime()) / 60000);
    return m < 1 ? 'just now' : m < 60 ? m + ' min ago' : m < 1440 ? Math.round(m / 60) + ' h ago' : when(u);
  }
  var BADGE = { ok: 'success', warn: 'warning', bad: 'danger', run: 'primary', wait: 'secondary', skip: 'dark', none: 'light border' };
  var WORD = { CompletedWithExclusions: 'Completed with exclusions', CompletedWithErrors: 'Completed with errors', Paused: 'Waiting for a decision', Failed: 'Failed' };
  function badge(status) { return '<span class="badge text-bg-' + BADGE[VAFlow.tone(status)] + '">' + esc(WORD[status] || status) + '</span>'; }
  function kpi(v, l, cls, href) { return (href ? '<a class="uc-kpi ' + (cls || '') + '" href="' + href + '">' : '<div class="uc-kpi ' + (cls || '') + '">') + '<div class="v">' + v + '</div><div class="l">' + esc(l) + '</div>' + (href ? '</a>' : '</div>'); }

  var data = { z: null, p: null, s: null, sRuns: null };

  function load() {
    var jobs = [];
    if (CAN.z) jobs.push(get(ZUK.base + '/api/znode-upgrade/runs').then(function (x) { data.z = x; }).catch(function (e) { data.z = { error: e.message }; }));
    if (CAN.p) jobs.push(get(ZUK.base + '/api/post-migration/runs').then(function (x) { data.p = x; }).catch(function (e) { data.p = { error: e.message }; }));
    if (CAN.s) jobs.push(get(ZUK.base + '/api/script-jobs/overview').then(function (x) { data.s = x; }).catch(function (e) { data.s = { error: e.message }; }));
    if (CAN.s) jobs.push(get(ZUK.base + '/api/script-jobs/runs?take=30').then(function (x) { data.sRuns = x; }).catch(function () { data.sRuns = []; }));
    return Promise.all(jobs).then(render);
  }

  function list(a) { return Array.isArray(a) ? a : []; }
  function active(s) { return s === 'Queued' || s === 'Running'; }

  function render() {
    var z = list(data.z), p = list(data.p), s = data.s && !data.s.error ? data.s : null, sr = list(data.sRuns);
    var day = Date.now() - 864e5;
    var zLive = z.filter(function (r) { return active(r.status); }), zWait = z.filter(function (r) { return r.status === 'Paused'; });
    var pLive = p.filter(function (r) { return active(r.status); }), pBad = p.filter(function (r) { return r.status === 'Failed'; });
    var running = zLive.length + pLive.length + (s ? s.counts.running : 0);
    var attention = zWait.length + pBad.filter(function (r) { return utc(r.createdUtc) > day; }).length + (s ? s.counts.failed24 + s.counts.waitingApproval : 0);
    var done24 = z.filter(function (r) { return /^Completed/.test(r.status) && utc(r.finishedUtc || r.createdUtc) > day; }).length +
      p.filter(function (r) { return r.status === 'Completed' && utc(r.finishedUtc || r.createdUtc) > day; }).length + (s ? s.counts.succeeded24 : 0);
    var k = kpi(running, 'running now', running ? 'run' : '') + kpi(attention, 'need attention (24 h)', attention ? 'bad' : '') + kpi(done24, 'finished OK in 24 h');
    if (CAN.z) k += kpi(z.length ? esc(z[0].finalVersion || z[0].startVersion || '–') : '–', z.length ? 'version after the last upgrade (' + z[0].databaseName + ')' : 'no upgrade yet', '', ZUK.ui + '/Upgrade/History');
    if (s) k += kpi(s.counts.nextRun ? esc(utc(s.counts.nextRun.at).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })) : '–', s.counts.nextRun ? 'next job: ' + s.counts.nextRun.name : 'no job scheduled', '', ZUK.ui + '/ScriptJobs');
    $('uc-kpis').innerHTML = k;

    // ---- the journey: one node per stage, coloured by its latest run
    function stage(seq, name, sub, detail, last, live, href, allowed) {
      return { seq: seq, name: name, sub: sub, detail: allowed ? detail : 'no access', status: !allowed ? null : live ? 'Running' : last ? last.status : null,
        statusText: !allowed ? '' : live ? 'running now' : last ? (WORD[last.status] || last.status) + ' · ' + ago(last.finishedUtc || last.createdUtc) : 'not run yet',
        disabled: !allowed, tip: name + (allowed ? '\n' + detail : '\nYour role cannot open this module.'), href: href };
    }
    var sLast = sr.filter(function (r) { return r.status !== 'Skipped'; })[0];
    VAFlow.flow($('uc-journey'), [
      stage(1, 'Upgrade 9x → 10x', '⏫ in-place, script by script', zLive.length + ' running · ' + zWait.length + ' waiting', z[0], zLive.length > 0, ZUK.ui + '/Upgrade', CAN.z),
      stage(2, 'Post-migration scripts', '🧩 menus per activity', pLive.length + ' running · ' + p.length + ' runs kept', p[0], pLive.length > 0, ZUK.ui + '/PostMigration', CAN.p),
      stage(3, 'Scheduled sync jobs', '⏱️ on-prem ⇄ Azure', s ? s.counts.jobs + (s.counts.jobs === 1 ? ' job · ' : ' jobs · ') + s.counts.scheduled + ' scheduled' : '', sLast, s && s.counts.running > 0, ZUK.ui + '/ScriptJobs', CAN.s)
    ], { start: '9x database', startTip: 'A Znode 9x database', endText: '10x live', endStatus: null, label: 'The upgrade journey: upgrade, post-migration scripts, scheduled sync jobs' });

    // ---- per module
    if (CAN.z) $('uc-z').innerHTML = data.z && data.z.error ? '<span class="text-danger">' + esc(data.z.error) + '</span>' : items(z.slice(0, 4).map(function (r) {
      return { ico: '⏫', html: '<a href="' + ZUK.ui + '/Upgrade?run=' + r.id + '"><b>' + esc(r.databaseName) + '</b></a> ' + badge(r.status) + ' <span class="text-muted">' + esc((r.startVersion || '?') + ' → ' + (r.finalVersion || '…')) + ' · ' + r.completedSteps + '/' + r.totalSteps + ' scripts · ' + esc(ago(r.finishedUtc || r.createdUtc)) + '</span>' };
    }), 'No upgrade has run yet.');
    if (CAN.p) $('uc-p').innerHTML = data.p && data.p.error ? '<span class="text-danger">' + esc(data.p.error) + '</span>' : items(p.slice(0, 4).map(function (r) {
      return { ico: '🧩', html: '<a href="' + ZUK.ui + ZUK.ui + '/PostMigration/' + r.menuId + '?run=' + r.id + '"><b>' + esc(r.menuName) + '</b></a> ' + badge(r.status) + ' <span class="text-muted">' + esc(r.targetDb) + ' · ' + r.done + '/' + r.total + ' scripts · ' + esc(ago(r.finishedUtc || r.createdUtc)) + '</span>' };
    }), 'No post-migration run yet.');
    if (CAN.s) $('uc-s').innerHTML = data.s && data.s.error ? '<span class="text-danger">' + esc(data.s.error) + '</span>' : !s ? '' :
      '<div class="mb-1">' + s.counts.jobs + ' job(s) · ' + s.counts.scheduled + ' on a schedule' + (s.counts.waitingApproval ? ' · <span class="text-warning-emphasis">' + s.counts.waitingApproval + ' waiting for approval</span>' : '') + '</div>' +
      items(s.jobs.slice(0, 4).map(function (j) {
        return { ico: '⏱️', html: '<a href="' + ZUK.ui + ZUK.ui + '/ScriptJobs/Edit/' + j.id + '"><b>' + esc(j.name) + '</b></a> ' + (j.lastRun ? badge(j.lastRun.status) : '<span class="badge text-bg-light border">never run</span>') + ' <span class="text-muted">' + esc(j.schedule) + (j.next ? ' · next ' + esc(when(j.next)) : '') + '</span>' };
      }), 'No job yet.');

    // ---- one activity list across the modules
    var all = [];
    z.forEach(function (r) { all.push({ t: utc(r.startedUtc || r.createdUtc), ico: '⏫', what: 'Upgrade of ' + r.databaseName, sub: (r.instanceName || '') + ' · ' + (r.startVersion || '?') + ' → ' + (r.finalVersion || '…'), status: r.status, by: r.createdBy, href: ZUK.ui + '/Upgrade?run=' + r.id }); });
    p.forEach(function (r) { all.push({ t: utc(r.createdUtc), ico: '🧩', what: r.menuName + ' on ' + r.targetDb, sub: (r.targetInstance || '') + ' · ' + r.done + '/' + r.total + ' scripts', status: r.status, by: r.createdBy, href: ZUK.ui + '/PostMigration/' + r.menuId + '?run=' + r.id }); });
    sr.forEach(function (r) { all.push({ t: utc(r.startedUtc || r.createdUtc), ico: '⏱️', what: r.jobName, sub: r.trigger + (r.total ? ' · ' + r.ok + '/' + r.total + ' steps' : '') + (r.status === 'Skipped' && r.error ? ' · ' + r.error : ''), status: r.status, by: r.trigger === 'Schedule' ? 'schedule' : r.createdBy, href: ZUK.ui + '/ScriptJobs/Run/' + r.id }); });
    all.sort(function (a, b) { return b.t - a.t; });
    $('uc-activity').innerHTML = !all.length ? '<div class="text-muted small">Nothing has run yet. Start with step 1, the upgrade.</div>' :
      '<ul class="uc-list small">' + all.slice(0, 15).map(function (a) {
        return '<li><span class="uc-ico" aria-hidden="true">' + a.ico + '</span><a class="fw-semibold" href="' + a.href + '">' + esc(a.what) + '</a>' + badge(a.status) +
          '<span class="text-muted">' + esc(VAFlow.trunc(a.sub, 110)) + '</span><span class="ms-auto text-muted text-nowrap">' + esc(a.by || '') + ' · ' + esc(when(a.t && a.t.toISOString())) + '</span></li>';
      }).join('') + '</ul>';
    return running > 0 ? 5000 : 20000;
  }

  function items(rows, empty) {
    return rows.length ? '<ul class="uc-list">' + rows.map(function (r) { return '<li><span class="uc-ico" aria-hidden="true">' + r.ico + '</span>' + r.html + '</li>'; }).join('') + '</ul>' : '<span class="text-muted">' + esc(empty) + '</span>';
  }

  var timer;
  function tick() { clearTimeout(timer); if (document.hidden) { timer = setTimeout(tick, 20000); return; } load().then(function (next) { timer = setTimeout(tick, next || 20000); }, function () { timer = setTimeout(tick, 30000); }); }
  document.addEventListener('visibilitychange', function () { if (!document.hidden) tick(); });
  VAFlow.onResize(function () { render(); });
  tick();
})();
