import type { Find, Reserved } from './types';

const KEY = 'tartufomap.finds';
const RKEY = 'tartufomap.reserved';

function read<T>(key: string): T[] {
  try {
    return JSON.parse(localStorage.getItem(key) ?? '[]') as T[];
  } catch {
    return [];
  }
}

export const loadFinds = () => read<Find>(KEY);
export const loadReserved = () => read<Reserved>(RKEY);

export function addFind(f: Omit<Find, 'id'>) {
  const list = loadFinds();
  list.unshift({ ...f, id: crypto.randomUUID() });
  localStorage.setItem(KEY, JSON.stringify(list));
}

export function deleteFind(id: string) {
  localStorage.setItem(KEY, JSON.stringify(loadFinds().filter(f => f.id !== id)));
}

export function addReserved(r: Omit<Reserved, 'id'>) {
  const list = loadReserved();
  list.unshift({ ...r, id: crypto.randomUUID() });
  localStorage.setItem(RKEY, JSON.stringify(list));
}

export function deleteReserved(id: string) {
  localStorage.setItem(RKEY, JSON.stringify(loadReserved().filter(r => r.id !== id)));
}

export function findsGeoJson(): GeoJSON.FeatureCollection {
  return {
    type: 'FeatureCollection',
    features: loadFinds().map(f => ({
      type: 'Feature',
      geometry: { type: 'Point', coordinates: [f.lon, f.lat] },
      properties: { id: f.id, species: f.species, date: f.date, note: f.note },
    })),
  };
}

/** Cerchio approssimato (poligono a 48 lati) di raggio r metri. */
export function circle(lon: number, lat: number, r: number): GeoJSON.Polygon {
  const pts: number[][] = [];
  const dLat = r / 111_320;
  const dLon = r / (111_320 * Math.cos((lat * Math.PI) / 180));
  for (let i = 0; i <= 48; i++) {
    const a = (i / 48) * 2 * Math.PI;
    pts.push([lon + dLon * Math.cos(a), lat + dLat * Math.sin(a)]);
  }
  return { type: 'Polygon', coordinates: [pts] };
}

/** Zone riservate come cerchi; `shared` sono quelle pubblicate in data/reserved.geojson (non eliminabili). */
export function reservedGeoJson(shared: Reserved[]): GeoJSON.FeatureCollection {
  const all = [...loadReserved().map(r => ({ ...r, shared: false })), ...shared.map(r => ({ ...r, shared: true }))];
  return {
    type: 'FeatureCollection',
    features: all.map(r => ({
      type: 'Feature',
      geometry: circle(r.lon, r.lat, r.radius),
      properties: { id: r.id, note: r.note, date: r.date, radius: r.radius, shared: r.shared },
    })),
  };
}

/** Export di ritrovamenti e zone riservate come punti (le zone con kind=reserved e radius). */
export function exportAll() {
  const fc: GeoJSON.FeatureCollection = {
    type: 'FeatureCollection',
    features: [
      ...loadFinds().map(f => ({
        type: 'Feature' as const,
        geometry: { type: 'Point' as const, coordinates: [f.lon, f.lat] },
        properties: { kind: 'find', species: f.species, date: f.date, note: f.note },
      })),
      ...loadReserved().map(r => ({
        type: 'Feature' as const,
        geometry: { type: 'Point' as const, coordinates: [r.lon, r.lat] },
        properties: { kind: 'reserved', radius: r.radius, date: r.date, note: r.note },
      })),
    ],
  };
  const blob = new Blob([JSON.stringify(fc, null, 2)], { type: 'application/geo+json' });
  const a = document.createElement('a');
  a.href = URL.createObjectURL(blob);
  a.download = `tartufomap-${new Date().toISOString().slice(0, 10)}.geojson`;
  a.click();
  URL.revokeObjectURL(a.href);
}

/** Legge punti GeoJSON come zone riservate (kind=reserved o radius presente). */
export function parseReserved(fc: GeoJSON.FeatureCollection): Reserved[] {
  return fc.features
    .filter(f => f.geometry?.type === 'Point' && (f.properties?.kind === 'reserved' || f.properties?.radius))
    .map((f, i) => {
      const [lon, lat] = (f.geometry as GeoJSON.Point).coordinates;
      const p = f.properties ?? {};
      return { id: String(p.id ?? `s${i}`), lat, lon, radius: Number(p.radius) || 100, note: String(p.note ?? ''), date: String(p.date ?? '') };
    });
}

/** Importa un file esportato: aggiunge ritrovamenti e zone non già presenti. Restituisce quanti elementi ha aggiunto. */
export function importAll(fc: GeoJSON.FeatureCollection): number {
  const finds = loadFinds();
  const res = loadReserved();
  const same = (a: { lat: number; lon: number }, lat: number, lon: number) => Math.abs(a.lat - lat) < 1e-6 && Math.abs(a.lon - lon) < 1e-6;
  let n = 0;
  for (const f of fc.features) {
    if (f.geometry?.type !== 'Point') continue;
    const [lon, lat] = (f.geometry as GeoJSON.Point).coordinates;
    const p = f.properties ?? {};
    if (p.kind === 'reserved' || p.radius) {
      if (res.some(r => same(r, lat, lon))) continue;
      res.push({ id: crypto.randomUUID(), lat, lon, radius: Number(p.radius) || 100, note: String(p.note ?? ''), date: String(p.date ?? '') });
    } else {
      if (!p.species || finds.some(x => same(x, lat, lon) && x.date === p.date)) continue;
      finds.push({ id: crypto.randomUUID(), lat, lon, species: String(p.species), date: String(p.date ?? ''), note: String(p.note ?? '') });
    }
    n++;
  }
  localStorage.setItem(KEY, JSON.stringify(finds));
  localStorage.setItem(RKEY, JSON.stringify(res));
  return n;
}
