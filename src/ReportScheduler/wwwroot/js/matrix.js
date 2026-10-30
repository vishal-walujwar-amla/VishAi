// "Digital rain" backdrop for the landing page. Pure canvas, no dependencies.
(function () {
  var canvas = document.getElementById('matrix');
  if (!canvas || !canvas.getContext) return;
  var ctx = canvas.getContext('2d');
  var reduce = window.matchMedia && matchMedia('(prefers-reduced-motion: reduce)').matches;
  var glyphs = 'ｱｲｳｴｵｶｷｸｹｺｻｼｽｾｿﾀﾁﾂﾃﾄﾅﾆﾇﾈﾉﾊﾋﾌﾍﾎﾏﾐﾑﾒﾓﾔﾕﾖﾗﾘﾙﾚﾛﾜﾝ01{}<>/=+*#$AI'.split('');
  var size = 16, cols = 0, drops = [], w = 0, h = 0, timer = null;

  function resize() {
    var dpr = Math.min(window.devicePixelRatio || 1, 2);
    w = canvas.clientWidth; h = canvas.clientHeight;
    canvas.width = w * dpr; canvas.height = h * dpr;
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    cols = Math.ceil(w / size);
    drops = [];
    for (var i = 0; i < cols; i++) drops.push(Math.random() * -h / size);
    ctx.fillStyle = '#05060f'; ctx.fillRect(0, 0, w, h);
  }

  function frame() {
    ctx.fillStyle = 'rgba(5, 6, 15, 0.06)';
    ctx.fillRect(0, 0, w, h);
    ctx.font = size + 'px "Cascadia Mono", Consolas, monospace';
    for (var i = 0; i < cols; i++) {
      var y = drops[i] * size;
      var ch = glyphs[(Math.random() * glyphs.length) | 0];
      // bright head, cyan/indigo trail
      ctx.fillStyle = '#e0fbff';
      ctx.fillText(ch, i * size, y);
      ctx.fillStyle = Math.random() > 0.5 ? 'rgba(34, 211, 238, 1)' : 'rgba(129, 140, 248, 0.95)';
      ctx.fillText(glyphs[(Math.random() * glyphs.length) | 0], i * size, y - size);
      if (y > h && Math.random() > 0.975) drops[i] = 0;
      drops[i] += 0.55 + (i % 5) * 0.08;
    }
  }

  function start() {
    if (timer) return;
    timer = setInterval(frame, 50);
  }
  function stop() { clearInterval(timer); timer = null; }

  resize();
  if (reduce) { for (var k = 0; k < 120; k++) frame(); return; }   // one static frame, no motion
  start();
  window.addEventListener('resize', resize);
  document.addEventListener('visibilitychange', function () { document.hidden ? stop() : start(); });
})();

