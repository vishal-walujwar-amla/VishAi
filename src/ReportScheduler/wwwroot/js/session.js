/* Session expiry: when any call to this site's API answers 401 (the sign-in cookie ended or was revoked), go to the sign-in page
   instead of leaving a half-working screen. The server answers 401/403 to API calls rather than redirecting them (see Program.cs). */
(function () {
  'use strict';
  if (!window.fetch || window.__vaSession) return;
  window.__vaSession = true;
  var original = window.fetch, leaving = false;
  function sameOrigin(u) { try { return new URL(u, location.href).origin === location.origin; } catch (e) { return false; } }
  window.fetch = function (input, init) {
    var url = typeof input === 'string' ? input : (input && input.url) || '';
    return original.apply(this, arguments).then(function (res) {
      if (res.status === 401 && sameOrigin(url) && !leaving) {
        leaving = true;
        location.assign('/Login?expired=1&ReturnUrl=' + encodeURIComponent(location.pathname + location.search));   // the server only accepts it if it is a page of this site you may open
      }
      return res;
    });
  };
})();
