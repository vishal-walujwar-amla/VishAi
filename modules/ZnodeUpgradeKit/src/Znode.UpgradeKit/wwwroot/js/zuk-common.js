/* Znode UpgradeKit: shared helpers. window.ZUK.base (path base of the host, '' at the root) and ZUK.ui (the kit's pages) are set by the page frame. */
(function () {
  var z = window.ZUK = window.ZUK || {};
  if (z.base == null) z.base = '';
  if (z.ui == null) z.ui = z.base + '/ZnodeUpgrade';
  z.esc = function (s) { return String(s == null ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); };
  z.time = function (s) { if (!s) return ''; var d = new Date(s.endsWith && !/Z$|[+-]\d\d:\d\d$/.test(s) ? s + 'Z' : s); return d.toLocaleString(); };
  z.header = 'X-ZnodeUpgrade-Request';
})();
