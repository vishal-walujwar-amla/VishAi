// Builds src/ReportScheduler/wwwroot/data/world-countries.json for the Database traffic map.
//
// Input: Natural Earth admin-0 countries (public domain), https://github.com/nvkelso/natural-earth-vector/tree/master/geojson
//   node scripts/build-world-map.mjs <ne_110m_admin_0_countries.geojson> <ne_50m_admin_0_countries.geojson>
//
// Shapes come from the 110m file (small enough to draw); names, regions and label points come from the 50m file, so small
// countries the 110m file leaves out (Singapore, Hong Kong, Bahrain, Malta...) still get a point on the map.
// Coordinates stay longitude/latitude (2 decimals); the page projects them itself (Equal Earth).
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const [f110, f50] = process.argv.slice(2);
if (!f110 || !f50) { console.error('usage: node scripts/build-world-map.mjs <110m.geojson> <50m.geojson>'); process.exit(2); }
const read = f => JSON.parse(fs.readFileSync(f, 'utf8'));
const iso = p => /^[A-Z]{2}$/.test(p.ISO_A2_EH || '') ? p.ISO_A2_EH : /^[A-Z]{2}$/.test(p.ISO_A2 || '') ? p.ISO_A2 : null;
const r2 = v => Math.round(v * 100) / 100;

// One entry per ISO code; where Natural Earth has several features with one code (Australia's small territories), keep the most populous.
const meta = new Map();
for (const f of read(f50).features) {
  const p = f.properties, k = iso(p);
  if (!k) continue;
  const prev = meta.get(k);
  if (prev && (prev.POP_EST || 0) >= (p.POP_EST || 0)) continue;
  meta.set(k, p);
}

function rings(geom) {
  const polys = geom.type === 'Polygon' ? [geom.coordinates] : geom.type === 'MultiPolygon' ? geom.coordinates : [];
  const out = [];
  for (const poly of polys) {
    for (const ring of poly) {
      const flat = [];
      let lx = null, ly = null;
      for (const [x, y] of ring) {
        const a = r2(x), b = r2(y);
        if (a === lx && b === ly) continue;
        flat.push(a, b); lx = a; ly = b;
      }
      if (flat.length >= 6) out.push(flat);
    }
  }
  return out;
}

const shapes = new Map();
for (const f of read(f110).features) {
  const k = iso(f.properties);
  if (!k || k === 'AQ') continue;            // Antarctica: no database traffic, lots of points
  shapes.set(k, (shapes.get(k) || []).concat(rings(f.geometry)));
}

const countries = [...meta.entries()].filter(([k]) => k !== 'AQ').sort(([a], [b]) => a.localeCompare(b)).map(([k, p]) => {
  const c = { i: k, n: p.NAME || p.ADMIN, c: p.CONTINENT, s: p.SUBREGION, x: r2(p.LABEL_X), y: r2(p.LABEL_Y) };
  if (shapes.has(k)) c.g = shapes.get(k);
  return c;
});

const out = {
  source: 'Natural Earth admin-0 countries (public domain), naturalearthdata.com. Shapes 1:110m, names and label points 1:50m.',
  countries,
};
const here = path.dirname(fileURLToPath(import.meta.url));
const target = path.join(here, '..', 'src', 'ReportScheduler', 'wwwroot', 'data', 'world-countries.json');
fs.mkdirSync(path.dirname(target), { recursive: true });
fs.writeFileSync(target, JSON.stringify(out));
console.log(`${countries.length} countries (${countries.filter(c => c.g).length} with shapes), ${fs.statSync(target).size} bytes -> ${target}`);
