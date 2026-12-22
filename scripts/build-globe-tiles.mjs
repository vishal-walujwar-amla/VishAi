// Builds src/ReportScheduler/wwwroot/data/globe/{z}/{x}/{y}.jpg: the built-in NASA globe of the Database traffic map.
//
// The page draws NASA GIBS imagery live when the browser can reach gibs.earthdata.nasa.gov. These few tiles (zoom 0-3, 85 images)
// ship with the app so the globe still shows the Earth without internet access, or while the live tiles load.
// Source: NASA Blue Marble Shaded Relief + Bathymetry via GIBS (NASA imagery is public domain; credit "NASA EOSDIS GIBS").
//   node scripts/build-globe-tiles.mjs
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const out = path.join(here, '..', 'src', 'ReportScheduler', 'wwwroot', 'data', 'globe');
const url = (z, x, y) => `https://gibs.earthdata.nasa.gov/wmts/epsg3857/best/BlueMarble_ShadedRelief_Bathymetry/default/2004-08-01/GoogleMapsCompatible_Level8/${z}/${y}/${x}.jpeg`;
const MAX_Z = 3;

let n = 0, bytes = 0;
for (let z = 0; z <= MAX_Z; z++) {
  const side = 2 ** z;
  for (let x = 0; x < side; x++) {
    for (let y = 0; y < side; y++) {
      const res = await fetch(url(z, x, y), { headers: { 'User-Agent': 'VishAi build-globe-tiles' } });
      if (!res.ok) throw new Error(`HTTP ${res.status} for ${z}/${x}/${y}`);
      const type = res.headers.get('content-type') || '';
      if (!type.startsWith('image/jpeg')) throw new Error(`unexpected ${type} for ${z}/${x}/${y}`);
      const buf = Buffer.from(await res.arrayBuffer());
      const dir = path.join(out, String(z), String(x));
      fs.mkdirSync(dir, { recursive: true });
      fs.writeFileSync(path.join(dir, `${y}.jpg`), buf);
      n++; bytes += buf.length;
    }
  }
}
console.log(`${n} tiles, ${(bytes / 1048576).toFixed(1)} MB in ${out}`);
