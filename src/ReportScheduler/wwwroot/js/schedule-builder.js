// Friendly schedule builder: turns "every day at 02:00" style choices into a cron expression (and back).
(function () {
  function pad(n) { return (n < 10 ? '0' : '') + n; }
  function esc(s) { var d = document.createElement('div'); d.textContent = s; return d.innerHTML; }
  var DAYS = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat'];

  document.querySelectorAll('[data-schedule-builder]').forEach(function (root) {
    var cron = document.querySelector(root.dataset.cron);
    var tz = document.querySelector(root.dataset.tz);
    if (!cron) return;
    var freq = root.querySelector('.sb-freq');
    var summary = root.querySelector('.sb-summary');
    var preview = root.querySelector('.sb-preview');
    var timer = null;

    function groups() { return root.querySelectorAll('.sb-group'); }
    function group(name) { return root.querySelector('.sb-group[data-for="' + name + '"]'); }
    function val(g, sel) { var e = g.querySelector(sel); return e ? e.value : ''; }
    function time(g) { var t = (val(g, '.sb-time') || '02:00').split(':'); return { h: parseInt(t[0], 10) || 0, m: parseInt(t[1], 10) || 0 }; }
    function clampInt(v, lo, hi, d) { var n = parseInt(v, 10); return isNaN(n) ? d : Math.min(hi, Math.max(lo, n)); }

    function show() {
      groups().forEach(function (g) { g.classList.toggle('d-none', g.dataset.for !== freq.value); });
    }

    function build() {
      var f = freq.value, g = group(f), t;
      if (f === 'custom') return cron.value;
      if (f === 'minutes') return '*/' + clampInt(val(g, '.sb-n'), 1, 59, 15) + ' * * * *';
      if (f === 'hourly') return clampInt(val(g, '.sb-min'), 0, 59, 0) + ' */' + clampInt(val(g, '.sb-n'), 1, 23, 6) + ' * * *';
      t = time(g);
      if (f === 'daily') return t.m + ' ' + t.h + ' * * *';
      if (f === 'weekly') {
        var days = Array.prototype.map.call(g.querySelectorAll('.sb-day input:checked'), function (c) { return c.value; });
        return t.m + ' ' + t.h + ' * * ' + (days.length ? days.join(',') : '*');
      }
      if (f === 'monthly') return t.m + ' ' + t.h + ' ' + val(g, '.sb-dom') + ' * *';
      return cron.value;
    }

    function describe() {
      var f = freq.value, g = group(f), t;
      if (f === 'custom') return 'Custom schedule: ' + cron.value;
      if (f === 'minutes') return 'Runs every ' + clampInt(val(g, '.sb-n'), 1, 59, 15) + ' minute(s).';
      if (f === 'hourly') return 'Runs every ' + clampInt(val(g, '.sb-n'), 1, 23, 6) + ' hour(s) at minute ' + clampInt(val(g, '.sb-min'), 0, 59, 0) + '.';
      t = time(g);
      var at = pad(t.h) + ':' + pad(t.m);
      if (f === 'daily') return 'Runs every day at ' + at + '.';
      if (f === 'weekly') {
        var d = Array.prototype.map.call(g.querySelectorAll('.sb-day input:checked'), function (c) { return DAYS[parseInt(c.value, 10)]; });
        return d.length ? 'Runs every ' + d.join(', ') + ' at ' + at + '.' : 'Pick at least one weekday (otherwise it runs every day).';
      }
      if (f === 'monthly') return 'Runs on ' + (val(g, '.sb-dom') === 'L' ? 'the last day' : 'day ' + val(g, '.sb-dom')) + ' of every month at ' + at + '.';
      return '';
    }

    function refreshPreview() {
      clearTimeout(timer);
      timer = setTimeout(function () {
        var url = '/api/schedule/preview?cron=' + encodeURIComponent(cron.value) + '&tz=' + encodeURIComponent(tz ? tz.value : 'UTC') + '&count=5';
        fetch(url, { credentials: 'same-origin', headers: { 'Accept': 'application/json' } })
          .then(function (r) { return r.json(); })
          .then(function (j) {
            if (!j.ok) { preview.innerHTML = '<span class="text-danger">' + esc(j.error || 'Invalid schedule') + '</span>'; return; }
            preview.innerHTML = '<span class="text-muted">Next runs:</span> ' + j.runs.map(esc).join(' &nbsp;·&nbsp; ');
          })
          .catch(function () { preview.textContent = ''; });
      }, 250);
    }

    function apply() {
      if (freq.value !== 'custom') cron.value = build();
      summary.textContent = describe();
      refreshPreview();
    }

    // ---- read an existing cron expression back into the builder ----
    function load() {
      var p = (cron.value || '').trim().split(/\s+/), m;
      var set = function (f) { freq.value = f; return group(f); };
      if (p.length === 5) {
        if ((m = /^\*\/(\d+)$/.exec(p[0])) && p[1] === '*' && p[2] === '*' && p[3] === '*' && p[4] === '*') { set('minutes').querySelector('.sb-n').value = m[1]; return; }
        if (/^\d+$/.test(p[0]) && (m = /^\*\/(\d+)$/.exec(p[1])) && p[2] === '*' && p[3] === '*' && p[4] === '*') { var g = set('hourly'); g.querySelector('.sb-n').value = m[1]; g.querySelector('.sb-min').value = p[0]; return; }
        if (/^\d+$/.test(p[0]) && /^\d+$/.test(p[1]) && p[3] === '*') {
          var tv = pad(+p[1]) + ':' + pad(+p[0]);
          if (p[2] === '*' && p[4] === '*') { set('daily').querySelector('.sb-time').value = tv; return; }
          if (p[2] === '*' && /^[0-6](,[0-6])*$/.test(p[4])) {
            var wg = set('weekly'); wg.querySelector('.sb-time').value = tv;
            p[4].split(',').forEach(function (d) { var c = wg.querySelector('.sb-day input[value="' + d + '"]'); if (c) { c.checked = true; c.parentNode.classList.add('active'); } });
            return;
          }
          if (p[4] === '*' && (/^\d+$/.test(p[2]) || p[2] === 'L')) { var mg = set('monthly'); mg.querySelector('.sb-time').value = tv; mg.querySelector('.sb-dom').value = p[2]; return; }
        }
      }
      set('custom');
    }

    // ---- wiring ----
    root.addEventListener('input', function (e) { if (e.target !== cron) apply(); });
    root.addEventListener('change', function (e) {
      if (e.target.matches('.sb-day input')) e.target.parentNode.classList.toggle('active', e.target.checked);
      if (e.target === freq) { show(); if (freq.value === 'custom') { summary.textContent = describe(); refreshPreview(); } else apply(); }
      else apply();
    });
    cron.addEventListener('input', function () {
      // Typing in the cron box edits the schedule directly: switch the builder to "custom".
      if (freq.value !== 'custom') { freq.value = 'custom'; show(); }
      summary.textContent = describe(); refreshPreview();
    });
    if (tz) tz.addEventListener('change', refreshPreview);

    load(); show();
    summary.textContent = describe();
    refreshPreview();
  });
})();
