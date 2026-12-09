// Copia il worker di MapLibre (e il modulo condiviso che importa) in public/, così funziona sia in dev sia in build.
import { copyFileSync, mkdirSync } from 'node:fs';
const src = 'node_modules/maplibre-gl/dist/';
mkdirSync('public/maplibre', { recursive: true });
for (const f of ['maplibre-gl-worker.mjs', 'maplibre-gl-shared.mjs']) copyFileSync(src + f, 'public/maplibre/' + f);
