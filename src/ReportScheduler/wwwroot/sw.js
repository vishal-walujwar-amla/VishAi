/* VishAi service worker: makes the mobile app installable and fast. It caches only the app's static files (styles, scripts, icons).
 * Pages and every /api call always go to the server: nothing private is stored on the phone, and an action can never run from a stale copy. */
const VERSION = 'vishai-static-v3';
const OFFLINE = '/offline.html';

self.addEventListener('install', (e) => {
  e.waitUntil(caches.open(VERSION).then((c) => c.addAll([OFFLINE, '/img/vishai-logo.svg', '/img/icon-192.png'])).then(() => self.skipWaiting()));
});

self.addEventListener('activate', (e) => {
  e.waitUntil(caches.keys().then((keys) => Promise.all(keys.filter((k) => k !== VERSION).map((k) => caches.delete(k)))).then(() => self.clients.claim()));
});

self.addEventListener('fetch', (e) => {
  const req = e.request, url = new URL(req.url);
  if (req.method !== 'GET' || url.origin !== location.origin) return;
  if (url.pathname.startsWith('/api/') || url.pathname.startsWith('/hangfire')) return;                      // data and actions: network only

  if (req.mode === 'navigate') {                                                                            // pages: network first, the offline note if there is no network
    e.respondWith(fetch(req).catch(() => caches.match(OFFLINE)));
    return;
  }
  if (/\.(css|js|svg|png|ico|woff2?|webmanifest)$/.test(url.pathname)) {                                    // static files: serve fast, refresh in the background
    e.respondWith(caches.open(VERSION).then(async (cache) => {
      const hit = await cache.match(req);
      const net = fetch(req).then((res) => { if (res.ok) cache.put(req, res.clone()); return res; }).catch(() => hit);
      return hit || net;
    }));
  }
});
