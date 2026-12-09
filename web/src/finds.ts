import type { Find } from './types';

const KEY = 'tartufomap.finds';

export function loadFinds(): Find[] {
  try {
    return JSON.parse(localStorage.getItem(KEY) ?? '[]') as Find[];
  } catch {
    return [];
  }
}

function save(list: Find[]) {
  localStorage.setItem(KEY, JSON.stringify(list));
}

export function addFind(f: Omit<Find, 'id'>) {
  const list = loadFinds();
  list.unshift({ ...f, id: crypto.randomUUID() });
  save(list);
}

export function deleteFind(id: string) {
  save(loadFinds().filter(f => f.id !== id));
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

export function exportFinds() {
  const blob = new Blob([JSON.stringify(findsGeoJson(), null, 2)], { type: 'application/geo+json' });
  const a = document.createElement('a');
  a.href = URL.createObjectURL(blob);
  a.download = `ritrovamenti-${new Date().toISOString().slice(0, 10)}.geojson`;
  a.click();
  URL.revokeObjectURL(a.href);
}
