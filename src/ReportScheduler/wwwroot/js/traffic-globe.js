/* VishAi Database traffic globe (Pages/Monitor/Traffic.cshtml): a 3D globe with NASA imagery that zooms down to street level.
 *
 * MapLibre GL (BSD-3, served from /lib, no CDN) in globe projection. Layers, bottom to top:
 *   - the built-in NASA Blue Marble tiles (zoom 0-3, wwwroot/data/globe): the Earth even without internet access;
 *   - live NASA GIBS imagery: Blue Marble by day, Black Marble city lights by night (public domain, no key);
 *   - OpenStreetMap streets, faded in from zoom 5 so the satellite view turns into a street map like a phone map;
 *   - countries shaded by traffic, routes (great circles, width = traffic), moving packets (requests to the server in blue,
 *     responses back in amber), sources, servers and suspicious addresses.
 * Labels are HTML markers: they keep their size at every zoom and never overlap (lower ones hide). Tile addresses come from the
 * server (Traffic:Map*Tiles) and only those hosts are allowed by the page's Content-Security-Policy.
 * This module only draws: traffic.js builds the model (every text already escaped) and handles clicks. window.VAGlobe.create(). */
import * as ml from '../lib/maplibre-gl-6.23.1/maplibre-gl.mjs?v=6.23.1';

const REQ = '#38bdf8', RESP = '#fbbf24', BAD = '#ef4444', SRC = '#22d3ee';
const reduceMotion = () => window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;

function webgl() {
  try { const c = document.createElement('canvas'); return !!(c.getContext('webgl2') || c.getContext('webgl')); } catch (e) { return false; }
}

/** Points along the great circle from a to b ([lon, lat]), longitudes unwrapped so the line never jumps across the map. */
function greatCircle(a, b, n) {
  const r = Math.PI / 180, lon1 = a[0] * r, lat1 = a[1] * r, lon2 = b[0] * r, lat2 = b[1] * r;
  const d = 2 * Math.asin(Math.sqrt(Math.sin((lat2 - lat1) / 2) ** 2 + Math.cos(lat1) * Math.cos(lat2) * Math.sin((lon2 - lon1) / 2) ** 2));
  if (!(d > 1e-6)) return [a, b];
  const pts = [];
  for (let i = 0; i <= n; i++) {
    const f = i / n, A = Math.sin((1 - f) * d) / Math.sin(d), B = Math.sin(f * d) / Math.sin(d);
    const x = A * Math.cos(lat1) * Math.cos(lon1) + B * Math.cos(lat2) * Math.cos(lon2);
    const y = A * Math.cos(lat1) * Math.sin(lon1) + B * Math.cos(lat2) * Math.sin(lon2);
    const z = A * Math.sin(lat1) + B * Math.sin(lat2);
    pts.push([Math.atan2(y, x) / r, Math.atan2(z, Math.sqrt(x * x + y * y)) / r]);
  }
  for (let i = 1; i < pts.length; i++) {
    while (pts[i][0] - pts[i - 1][0] > 180) pts[i][0] -= 360;
    while (pts[i][0] - pts[i - 1][0] < -180) pts[i][0] += 360;
  }
  return pts;
}

/** Cumulative lengths of a path (in degrees, good enough for spacing packets evenly). */
function measure(pts) {
  const c = [0];
  for (let i = 1; i < pts.length; i++) { const dx = pts[i][0] - pts[i - 1][0], dy = pts[i][1] - pts[i - 1][1]; c.push(c[i - 1] + Math.sqrt(dx * dx + dy * dy)); }
  return c;
}
function along(pts, cum, f) {
  const total = cum[cum.length - 1], target = f * total;
  let i = 1; while (i < cum.length - 1 && cum[i] < target) i++;
  const seg = cum[i] - cum[i - 1] || 1, t = (target - cum[i - 1]) / seg;
  return [pts[i - 1][0] + (pts[i][0] - pts[i - 1][0]) * t, pts[i - 1][1] + (pts[i][1] - pts[i - 1][1]) * t];
}

const FC = (features) => ({ type: 'FeatureCollection', features: features || [] });

function countriesGeoJson(world) {
  return FC((world && world.countries || []).filter((c) => c.g && c.g.length).map((c) => ({
    type: 'Feature', properties: { iso: c.i },
    geometry: { type: 'MultiPolygon', coordinates: c.g.map((ring) => { const r = []; for (let i = 0; i + 1 < ring.length; i += 2) r.push([ring[i], ring[i + 1]]); if (r.length) r.push(r[0]); return [r]; }) }
  })));
}

function el(tag, cls, text) { const e = document.createElement(tag); if (cls) e.className = cls; if (text !== undefined) e.textContent = text; return e; }

class Globe {
  constructor(container, opts) {
    this.opts = opts || {};
    this.container = container;
    this.model = null;
    this.markers = [];
    this.anim = { routes: [], raf: 0, last: 0, on: !reduceMotion() };
    this.base = 'day';
    this.liveFailed = false;
    const t = this.opts.tiles || {};
    const local = new URL('../data/globe/', import.meta.url).href + '{z}/{x}/{y}.jpg';
    const sources = {
      'nasa-local': { type: 'raster', tiles: [local], tileSize: 256, maxzoom: 3, attribution: 'Imagery: NASA Blue Marble (EOSDIS GIBS)' },
      countries: { type: 'geojson', data: countriesGeoJson(this.opts.world) },
      routes: { type: 'geojson', data: FC() },
      packets: { type: 'geojson', data: FC() },
      sources: { type: 'geojson', data: FC() }
    };
    if (t.day) sources['nasa-day'] = { type: 'raster', tiles: [t.day], tileSize: 256, maxzoom: 8, attribution: 'NASA EOSDIS GIBS' };
    if (t.night) sources['nasa-night'] = { type: 'raster', tiles: [t.night], tileSize: 256, maxzoom: 8, attribution: 'NASA Black Marble (EOSDIS GIBS)' };
    if (t.street) sources.street = { type: 'raster', tiles: [t.street], tileSize: 256, maxzoom: t.streetMaxZoom || 19, attribution: '© <a href="https://www.openstreetmap.org/copyright" target="_blank" rel="noopener noreferrer">OpenStreetMap</a> contributors' };

    const fade = (from, to) => ['interpolate', ['linear'], ['zoom'], from, 0, to, 1];
    // A source placed only by its country sits at the country's centre: past country zoom it would point at a random street, so it fades out.
    const near = (v) => ['interpolate', ['linear'], ['zoom'], 4.5, v, 6, ['case', ['get', 'approx'], 0, v]];
    const layers = [
      { id: 'space', type: 'background', paint: { 'background-color': '#0b1b33' } },
      { id: 'nasa-local', type: 'raster', source: 'nasa-local', paint: { 'raster-fade-duration': 0 } }
    ];
    if (t.day) layers.push({ id: 'nasa-day', type: 'raster', source: 'nasa-day', paint: { 'raster-fade-duration': 200 } });
    if (t.night) layers.push({ id: 'nasa-night', type: 'raster', source: 'nasa-night', layout: { visibility: 'none' }, paint: { 'raster-fade-duration': 200 } });
    if (t.street) layers.push({ id: 'street', type: 'raster', source: 'street', minzoom: 4, paint: { 'raster-opacity': fade(5, 7.5), 'raster-fade-duration': 150 } });
    layers.push(
      { id: 'country-fill', type: 'fill', source: 'countries', filter: ['in', ['get', 'iso'], ['literal', []]],
        paint: { 'fill-color': '#38bdf8', 'fill-opacity': ['interpolate', ['linear'], ['zoom'], 0, 0.3, 4, 0.16, 6, 0] } },
      { id: 'country-line', type: 'line', source: 'countries', paint: { 'line-color': '#e2e8f0', 'line-width': 0.6, 'line-opacity': ['interpolate', ['linear'], ['zoom'], 0, 0.32, 5, 0.22, 7, 0] } },
      { id: 'route-glow', type: 'line', source: 'routes', layout: { 'line-cap': 'round', 'line-join': 'round' },
        paint: { 'line-color': ['case', ['get', 'bad'], BAD, REQ], 'line-width': ['+', 4, ['*', 10, ['get', 'w']]], 'line-blur': 6, 'line-opacity': near(0.28) } },
      { id: 'route-line', type: 'line', source: 'routes', filter: ['!', ['get', 'threat']], layout: { 'line-cap': 'round', 'line-join': 'round' },
        paint: { 'line-color': ['case', ['get', 'bad'], BAD, '#7dd3fc'], 'line-width': ['+', 1.2, ['*', 4, ['get', 'w']]], 'line-opacity': near(0.9) } },
      { id: 'route-threat', type: 'line', source: 'routes', filter: ['get', 'threat'],
        paint: { 'line-color': BAD, 'line-width': 1.8, 'line-dasharray': [2, 1.5], 'line-opacity': 0.95 } },
      { id: 'route-hit', type: 'line', source: 'routes', paint: { 'line-color': '#000', 'line-width': 16, 'line-opacity': 0.001 } },
      { id: 'packets', type: 'circle', source: 'packets',
        paint: { 'circle-radius': ['case', ['==', ['get', 'k'], 'q'], 4, 3.4], 'circle-color': ['case', ['==', ['get', 'k'], 'q'], REQ, RESP],
          'circle-stroke-color': '#ffffff', 'circle-stroke-width': 1, 'circle-opacity': near(0.95), 'circle-stroke-opacity': near(1), 'circle-pitch-alignment': 'map' } },
      { id: 'source-halo', type: 'circle', source: 'sources',
        paint: { 'circle-radius': ['+', 7, ['*', 16, ['get', 'r']]], 'circle-color': ['case', ['get', 'bad'], BAD, SRC], 'circle-opacity': near(0.18), 'circle-blur': 0.6 } },
      { id: 'source-dot', type: 'circle', source: 'sources',
        paint: { 'circle-radius': ['+', 3.5, ['*', 9, ['get', 'r']]], 'circle-color': ['case', ['get', 'bad'], BAD, SRC], 'circle-opacity': near(0.92),
          'circle-stroke-color': '#ffffff', 'circle-stroke-width': 1.4, 'circle-stroke-opacity': near(1) } }
    );

    this.map = new ml.Map({
      container,
      style: {
        version: 8, projection: { type: 'globe' }, sources, layers,
        sky: { 'sky-color': '#020617', 'horizon-color': '#1e3a8a', 'fog-color': '#0b1b33', 'sky-horizon-blend': 0.6, 'horizon-fog-blend': 0.6, 'fog-ground-blend': 0.4,
          'atmosphere-blend': ['interpolate', ['linear'], ['zoom'], 0, 1, 5, 1, 7, 0] }
      },
      center: this.opts.center || [20, 25], zoom: 1.6, minZoom: 0.6, maxZoom: Math.max(17, (t.streetMaxZoom || 19) - 0.5), maxPitch: 60,
      attributionControl: { compact: true }, cooperativeGestures: true, renderWorldCopies: false, fadeDuration: 150
    });
    this.map.addControl(new ml.NavigationControl({ showZoom: false, showCompass: true, visualizePitch: true }), 'top-right');
    this.map.addControl(new ml.FullscreenControl({ container: this.opts.fullscreenEl || container.parentElement }), 'top-right');
    this.map.addControl(new ml.ScaleControl({ unit: 'metric' }), 'bottom-right');
    this.ready = new Promise((resolve) => this.map.on('load', resolve));
    this.ready.then(() => { this.loaded = true; if (this.model) this.draw(); });

    // A live layer that cannot load (no internet, a proxy) is reported once; the built-in globe stays.
    this.map.on('error', (e) => {
      const id = e && e.sourceId;
      if ((id === 'nasa-day' || id === 'nasa-night' || id === 'street') && !this.liveFailed) { this.liveFailed = true; if (this.opts.onLiveFailed) this.opts.onLiveFailed(id); }
    });
    // Fullscreen: no Ctrl needed to zoom with the wheel.
    document.addEventListener('fullscreenchange', () => {
      const full = !!document.fullscreenElement && document.fullscreenElement.contains(container);
      if (this.map.cooperativeGestures) { if (full) this.map.cooperativeGestures.disable(); else this.map.cooperativeGestures.enable(); }
      setTimeout(() => this.map.resize(), 50);
    });

    const tip = (layer, key) => {
      this.map.on('mousemove', layer, (e) => {
        const f = e.features && e.features[0]; if (!f) return;
        this.map.getCanvas().style.cursor = 'pointer';
        const m = this.lookup(key, f.properties.id); if (m && m.tip && this.opts.onTip) this.opts.onTip(m.tip, e.originalEvent);
      });
      this.map.on('mouseleave', layer, () => { this.map.getCanvas().style.cursor = ''; if (this.opts.onHideTip) this.opts.onHideTip(); });
      this.map.on('click', layer, (e) => {
        const f = e.features && e.features[0]; if (!f) return;
        const m = this.lookup(key, f.properties.id);
        if (m && key === 'routes' && this.opts.onRoute) this.opts.onRoute(m.id);
        if (m && key === 'sources' && this.opts.onSource) this.opts.onSource(m.key);
      });
    };
    tip('route-hit', 'routes'); tip('source-dot', 'sources');
    this.map.on('movestart', (e) => { if (e && e.originalEvent && this.opts.onMove) this.opts.onMove(); });   // only a move the person made
    this.map.on('moveend', () => this.declutter());
    const nearClass = () => container.classList.toggle('trf-near', this.map.getZoom() >= 5.5);
    this.map.on('zoom', () => { nearClass(); if (this.opts.onZoom) this.opts.onZoom(this.map.getZoom()); });

    this.visible = true;
    if ('IntersectionObserver' in window) new IntersectionObserver((es) => { this.visible = es[0].isIntersecting; this.animate(); }).observe(container);
    document.addEventListener('visibilitychange', () => this.animate());
  }

  lookup(key, id) { const list = (this.model && this.model[key]) || []; return list.find((x) => String(key === 'sources' ? x.key : x.id) === String(id)); }

  /** Replaces what is drawn. model = { servers, routes, sources, threats, countries: { ISO: 1..6 } }. */
  setData(model) { this.model = model; if (this.loaded) this.draw(); }

  draw() {
    const m = this.model, map = this.map;
    // Countries with traffic: six steps of one ramp.
    const iso = Object.keys(m.countries || {});
    const ramp = ['#bae6fd', '#7dd3fc', '#38bdf8', '#0ea5e9', '#0284c7', '#0369a1'];
    map.setFilter('country-fill', ['in', ['get', 'iso'], ['literal', iso]]);
    map.setPaintProperty('country-fill', 'fill-color', iso.length ? ['match', ['get', 'iso'], ...iso.flatMap((k) => [k, ramp[Math.max(0, Math.min(5, m.countries[k] - 1))]]), '#38bdf8'] : '#38bdf8');

    // Routes as great circles; each keeps its path for the packets.
    this.anim.routes = [];
    const routeFeatures = (m.routes || []).map((r) => {
      const pts = greatCircle(r.from, r.to, 64);
      if (!r.threat) this.anim.routes.push({ pts, cum: measure(pts), q: r.q || 0, p: r.p || 0, bad: r.bad, approx: !!r.approx, seed: (r.seed || 0) % 1 });
      return { type: 'Feature', properties: { id: r.id, w: r.w || 0, bad: !!r.bad, threat: !!r.threat, approx: !!r.approx }, geometry: { type: 'LineString', coordinates: pts } };
    });
    map.getSource('routes').setData(FC(routeFeatures));
    map.getSource('sources').setData(FC((m.sources || []).map((s) => ({ type: 'Feature', properties: { id: s.key, r: s.r || 0, bad: !!s.bad, approx: !!s.approx }, geometry: { type: 'Point', coordinates: [s.lon, s.lat] } }))));

    // Markers: servers, suspicious addresses, labels of the biggest sources and countries.
    this.markers.forEach((mk) => mk.remove()); this.markers = [];
    const add = (lngLat, node, anchor, offset, prio) => {
      node.dataset.prio = String(prio);
      // MapLibre fires its layer clicks from the whole container: without this, a click on a label also selected the route under it.
      node.addEventListener('click', (e) => e.stopPropagation());
      node.addEventListener('dblclick', (e) => e.stopPropagation());
      const mk = new ml.Marker({ element: node, anchor: anchor || 'center', offset: offset || [0, 0], subpixelPositioning: true, opacityWhenCovered: '0' }).setLngLat(lngLat).addTo(map);
      this.markers.push(mk); return mk;
    };
    (m.countryLabels || []).forEach((c) => {
      const n = el('div', 'trf-g-clbl'); n.append(el('b', null, c.label), el('small', null, c.sub));
      add([c.lon, c.lat], n, 'center', [0, 0], c.prio);
    });
    (m.sources || []).forEach((s) => {
      if (!s.label) return;
      const n = el('div', 'trf-g-lbl' + (s.bad ? ' bad' : '') + (s.approx ? ' approx' : '')); n.append(el('b', null, s.label)); if (s.sub) n.append(el('small', null, s.sub));
      n.addEventListener('click', () => this.opts.onSource && this.opts.onSource(s.key));
      add([s.lon, s.lat], n, 'left', [12, 0], s.prio);
    });
    (m.threats || []).forEach((t) => {
      const n = el('div', 'trf-g-threat sev-' + t.sev); n.setAttribute('role', 'button'); n.tabIndex = 0; n.setAttribute('aria-label', t.label);
      n.append(el('i')); const l = el('span', 'trf-g-tlbl', t.label); n.append(l);
      n.addEventListener('mouseenter', (e) => this.opts.onTip && this.opts.onTip(t.tip, e)); n.addEventListener('mousemove', (e) => this.opts.onTip && this.opts.onTip(t.tip, e));
      n.addEventListener('mouseleave', () => this.opts.onHideTip && this.opts.onHideTip());
      const open = () => this.opts.onThreat && this.opts.onThreat(t.addr);
      n.addEventListener('click', open); n.addEventListener('keydown', (e) => { if (e.key === 'Enter') open(); });
      add([t.lon, t.lat], n, 'center', [0, 0], 300 + (t.rank || 0));
    });
    (m.servers || []).forEach((s) => {
      const n = el('div', 'trf-g-srv' + (s.bad ? ' bad sev-' + s.bad : '') + (s.dim ? ' dim' : '') + (s.quiet ? ' quiet' : ''));   // quiet: dot only, name in the tooltip
      n.setAttribute('role', 'button'); n.tabIndex = 0; n.setAttribute('aria-label', s.name + ', ' + (s.sub || ''));
      n.dataset.srv = String(s.id);
      const pin = el('span', 'pin'); if (s.halo) { pin.style.setProperty('--halo', (14 + 22 * s.halo).toFixed(0) + 'px'); pin.classList.add('halo'); }
      const lbl = el('span', 'lbl'); lbl.append(el('b', null, s.name)); if (s.sub) lbl.append(el('small', null, s.sub));
      n.append(pin, lbl);
      n.addEventListener('mouseenter', (e) => this.opts.onTip && this.opts.onTip(s.tip, e)); n.addEventListener('mousemove', (e) => this.opts.onTip && this.opts.onTip(s.tip, e));
      n.addEventListener('mouseleave', () => this.opts.onHideTip && this.opts.onHideTip());
      const open = () => this.opts.onServer && this.opts.onServer(s.id);
      n.addEventListener('click', open); n.addEventListener('keydown', (e) => { if (e.key === 'Enter') open(); });
      add([s.lon, s.lat], n, 'left', [-9, 0], 1000 + (s.prio || 0));   // the pin (18 px wide) sits on the point, the label to its right
    });
    this.declutter();
    this.animate();
  }

  /** Labels never overlap: the most important first, any later label that would cover one already shown is hidden (its dot stays). */
  declutter() {
    const placed = [];
    const nodes = this.markers.map((mk) => mk.getElement()).sort((a, b) => Number(b.dataset.prio) - Number(a.dataset.prio));
    nodes.forEach((n) => {
      const lbl = n.querySelector('.lbl, .trf-g-tlbl') || n;
      lbl.style.visibility = '';
      if (n.style.opacity === '0') return;   // on the far side of the globe
      const r = lbl.getBoundingClientRect();
      if (!r.width) return;
      const hit = placed.some((o) => r.left < o.right - 2 && r.right > o.left + 2 && r.top < o.bottom - 1 && r.bottom > o.top + 1);
      if (hit) lbl.style.visibility = 'hidden'; else placed.push(r);
    });
  }

  /** Moving packets: requests from the source to the server, responses back; more packets on busier routes. */
  animate() {
    const run = this.anim.on && this.visible && !document.hidden && this.anim.routes.length > 0 && this.loaded;
    if (!run) {
      if (this.anim.raf) { cancelAnimationFrame(this.anim.raf); this.anim.raf = 0; }
      if (this.loaded) this.map.getSource('packets').setData(FC());
      return;
    }
    if (this.anim.raf) return;
    const step = (now) => {
      this.anim.raf = requestAnimationFrame(step);
      if (now - this.anim.last < 33) return;   // about 30 frames a second is smooth enough and spares the CPU
      this.anim.last = now;
      const out = [];
      this.anim.routes.forEach((r) => {
        const len = r.cum[r.cum.length - 1], dur = 2600 + Math.min(5200, len * 45);   // longer routes take a little longer
        for (let i = 0; i < r.q; i++) out.push({ type: 'Feature', properties: { k: 'q', approx: r.approx }, geometry: { type: 'Point', coordinates: along(r.pts, r.cum, ((now / dur) + i / r.q + r.seed) % 1) } });
        for (let i = 0; i < r.p; i++) out.push({ type: 'Feature', properties: { k: 'p', approx: r.approx }, geometry: { type: 'Point', coordinates: along(r.pts, r.cum, 1 - (((now / dur) + i / r.p + r.seed + 0.5 / Math.max(1, r.p)) % 1)) } });
      });
      this.map.getSource('packets').setData(FC(out));
    };
    this.anim.raf = requestAnimationFrame(step);
  }

  setMotion(on) { this.anim.on = !!on; this.animate(); }
  get motion() { return this.anim.on; }

  /** 'day' (NASA Blue Marble), 'night' (NASA Black Marble city lights) or 'street' (OpenStreetMap at every zoom). */
  setBase(mode) {
    this.base = mode;
    const vis = (id, on) => { if (this.map.getLayer(id)) this.map.setLayoutProperty(id, 'visibility', on ? 'visible' : 'none'); };
    const apply = () => {
      vis('nasa-day', mode === 'day'); vis('nasa-night', mode === 'night');
      if (this.map.getLayer('street')) {
        this.map.setLayerZoomRange('street', mode === 'street' ? 0 : 4, 24);
        this.map.setPaintProperty('street', 'raster-opacity', mode === 'street' ? 1 : ['interpolate', ['linear'], ['zoom'], 5, 0, 7.5, 1]);
      }
    };
    if (this.loaded) apply(); else this.ready.then(apply);
  }

  /** The zoom at which the whole globe fills about 85% of the map's height. */
  worldZoom() { const h = Math.max(300, this.container.clientHeight || 500); return Math.max(0.6, Math.min(3, Math.log2(0.85 * h * Math.PI / 512))); }

  /** Shows every point given ([lon, lat] pairs); when they span most of the planet, the whole globe turned to the focus point (the servers). */
  fit(points, animate, focus, maxZoom) {
    const go = () => {
      if (!points || !points.length) { this.world(); return; }
      if (points.length === 1) { this.map.flyTo({ center: points[0], zoom: Math.min(4.5, maxZoom || 4.5), duration: animate ? 1600 : 0, essential: true }); return; }
      const b = new ml.LngLatBounds(points[0], points[0]);
      points.forEach((p) => b.extend(p));
      const span = b.getEast() - b.getWest();
      const tall = b.getNorth() - b.getSouth();
      if (span > 100 || tall > 70) { this.map.flyTo({ center: focus || b.getCenter(), zoom: this.worldZoom(), pitch: 0, duration: animate ? 1600 : 0, essential: true }); return; }
      this.map.fitBounds(b, { padding: { top: 70, bottom: 60, left: Math.min(360, this.container.clientWidth * 0.3), right: 70 }, maxZoom: maxZoom || 9, duration: animate ? 1600 : 0, essential: true });
    };
    if (this.loaded) go(); else this.ready.then(go);
  }
  /** 'globe' or 'flat' (the same map in the web-map projection). */
  setProjection(kind) { const go = () => this.map.setProjection({ type: kind === 'flat' ? 'mercator' : 'globe' }); if (this.loaded) go(); else this.ready.then(go); }

  world() { this.map.flyTo({ zoom: this.worldZoom(), pitch: 0, bearing: 0, duration: 1200, essential: true }); }
  zoomIn() { this.map.zoomIn(); }
  zoomOut() { this.map.zoomOut(); }
  flyTo(lonLat, zoom) { this.map.flyTo({ center: lonLat, zoom: zoom || Math.max(this.map.getZoom(), 5), duration: 1400, essential: true }); }
  get zoom() { return this.map.getZoom(); }
  resize() { this.map.resize(); }
}

window.VAGlobe = {
  supported: webgl(),
  create(container, opts) { if (!this.supported) throw new Error('WebGL is not available'); return new Globe(container, opts); }
};
window.dispatchEvent(new Event('va-globe-ready'));
