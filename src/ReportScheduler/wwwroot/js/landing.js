(function () {
  var reduce = window.matchMedia && matchMedia('(prefers-reduced-motion: reduce)').matches;

  // ---- Typewriter tagline ----
  var el = document.getElementById('typed');
  if (el && !reduce) {
    var phrases = [];
    try { phrases = JSON.parse(el.getAttribute('data-phrases')); } catch (e) {}
    if (phrases.length) {
      var p = 0, i = 0, del = false;
      (function tick() {
        var text = phrases[p];
        el.textContent = text.slice(0, i);
        if (!del && i === text.length) { del = true; return setTimeout(tick, 1600); }
        if (del && i === 0) { del = false; p = (p + 1) % phrases.length; }
        i += del ? -1 : 1;
        setTimeout(tick, del ? 28 : 55);
      })();
    }
  }

  // ---- Reveal on scroll + count-up ----
  var items = document.querySelectorAll('.lp-card, .lp-stat, .lp-head, .lp-tile');
  function countUp(n) {
    var num = n.querySelector('.lp-num');
    if (!num || num.dataset.done) return;
    num.dataset.done = '1';
    var target = parseInt(num.dataset.count, 10), suffix = num.dataset.suffix || '';
    if (reduce || isNaN(target)) { num.textContent = target + suffix; return; }
    var start = null;
    requestAnimationFrame(function step(ts) {
      if (start === null) start = ts;
      var k = Math.min((ts - start) / 1200, 1);
      num.textContent = Math.round(target * (1 - Math.pow(1 - k, 3))) + (k < 1 ? '' : suffix);
      if (k < 1) requestAnimationFrame(step);
    });
  }
  if (!('IntersectionObserver' in window) || reduce) {
    items.forEach(function (n) { n.classList.add('in'); countUp(n); });
    return;
  }
  var io = new IntersectionObserver(function (entries) {
    entries.forEach(function (e) {
      if (!e.isIntersecting) return;
      e.target.classList.add('in');
      countUp(e.target);
      io.unobserve(e.target);
    });
  }, { threshold: 0.15 });
  items.forEach(function (n) { io.observe(n); });
})();
