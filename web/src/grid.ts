import { getJson } from './util';

export interface GridMeta {
  lon0: number; lat0: number; dlon: number; dlat: number; n: number;
  i: Int16Array; j: Int16Array; c: Uint16Array; w: Uint16Array; loc: Uint16Array;
  comuni: string[]; names: string[];
  /** Versione delle combinazioni meteo: gli indici w valgono solo con un GridSpecies della stessa versione. */
  v?: string;
}

export interface GridSpecies { h: Uint8Array; weather: Record<string, number[]>; wcells: string[]; v?: string }

export interface CellDetail { k: number; e: number[]; sl: number; su: number; no: number; fl: number; wa: number; im?: number; ea?: number; we?: number; lc: Record<string, number> | null; so: Record<string, number> | null;
  /** Quota di suolo per classe di calcare e pH (solo Toscana). */
  ch?: Record<string, number>;
  /** Composizione dei boschi per gruppo di alberi (somma 1). */
  tr?: Record<string, number>;
  /** Pioggia della zona se è lontana dal centro del comune (altrimenti vale quella del comune): mesi da from in poi e 12 medie storiche. */
  r?: { from: string; mm: number[]; normal: number[] } }

function bytes(b64: string): Uint8Array {
  const s = atob(b64);
  const a = new Uint8Array(s.length);
  for (let i = 0; i < s.length; i++) a[i] = s.charCodeAt(i);
  return a;
}

/** version: chiede proprio quella versione, saltando la copia in cache (indirizzo diverso). */
const q = (version?: string) => (version ? `?v=${version}` : '');

export async function loadGrid(version?: string): Promise<GridMeta> {
  const r = await getJson<{ lon0: number; lat0: number; dlon: number; dlat: number; n: number; i: string; j: string; c: string; w: string; loc: string; comuni: string[]; names: string[]; v?: string }>(`data/grid/cells.json${q(version)}`);
  return {
    ...r,
    i: new Int16Array(bytes(r.i).buffer), j: new Int16Array(bytes(r.j).buffer),
    c: new Uint16Array(bytes(r.c).buffer), w: new Uint16Array(bytes(r.w).buffer), loc: new Uint16Array(bytes(r.loc).buffer),
  };
}

export async function loadGridSpecies(id: string, version?: string): Promise<GridSpecies> {
  const r = await getJson<{ h: string; weather: Record<string, number[]>; wcells: string[]; v?: string }>(`data/grid/${id}.json${q(version)}`);
  return { h: bytes(r.h), weather: r.weather, wcells: r.wcells, v: r.v };
}

/** Rettangolo della cella k (lon/lat). */
export function cellBounds(g: GridMeta, k: number): [number, number, number, number] {
  const w = g.lon0 + g.i[k] * g.dlon, s = g.lat0 + g.j[k] * g.dlat;
  return [w, s, w + g.dlon, s + g.dlat];
}

export function cellsGeoJson(g: GridMeta): GeoJSON.FeatureCollection {
  const features: GeoJSON.Feature[] = new Array(g.n);
  for (let k = 0; k < g.n; k++) {
    const [w, s, e, n] = cellBounds(g, k);
    features[k] = { type: 'Feature', id: k, properties: { k }, geometry: { type: 'Polygon', coordinates: [[[w, s], [e, s], [e, n], [w, n], [w, s]]] } };
  }
  return { type: 'FeatureCollection', features };
}

/** Punteggio 0–100 della cella k nel mese idx: habitat × meteo della sua cella meteo (alla quota della cella). */
export function cellScore(g: GridMeta, sp: GridSpecies, k: number, idx: number): number {
  const wk = sp.wcells[g.w[k]];
  const w = sp.weather[wk]?.[idx] ?? 0;
  return Math.round((sp.h[k] * w) / 100);
}

export function cellName(g: GridMeta, k: number, comuneName: string): string {
  const l = g.loc[k];
  const loc = l !== 65535 ? g.names[l] : null;
  return loc && loc.toLowerCase() !== comuneName.toLowerCase() ? `${loc} (${comuneName})` : comuneName;
}

/** Quota 0–1 di celle in comuni con presenza nota entro 2 celle (~2 km): come nella pipeline, sfuma il confine comunale. */
let cellIndex: Map<number, number> | null = null;
export function knownShare(g: GridMeta, k: number, known: Set<string>, vocation: Set<string> = new Set()): number {
  if (!cellIndex) {
    cellIndex = new Map();
    for (let q = 0; q < g.n; q++) cellIndex.set(g.i[q] * 100000 + g.j[q], q);
  }
  let n = 0, yes = 0;
  for (let di = -2; di <= 2; di++)
    for (let dj = -2; dj <= 2; dj++) {
      const q = cellIndex.get((g.i[k] + di) * 100000 + g.j[k] + dj);
      if (q === undefined) continue;
      n++;
      const id = g.comuni[g.c[q]];
      if (known.has(id)) yes += vocation.has(id) ? 0.5 : 1;
    }
  return n ? yes / n : 0;
}

/** Terreno 0–1 come nella pipeline (ScoringEngine.Soil): tipo di terreno e, dove sono noti, calcare e pH (media geometrica). */
export function soilScore(classes: Record<string, number> | null, chem: Record<string, number> | null | undefined, sp: { soilClasses?: Record<string, number>; soilChem?: Record<string, number> }): number {
  if (!classes || !sp.soilClasses) return 0.7;
  const sum = (d: Record<string, number>, w: Record<string, number>) => Object.entries(d).reduce((a, [c, f]) => a + f * (w[c] ?? 0), 0);
  const rock = Math.min(1, sum(classes, sp.soilClasses) / 0.75);
  return chem && sp.soilChem ? Math.sqrt(rock * Math.min(1, sum(chem, sp.soilChem))) : rock;
}

/** Quanto gli alberi del bosco ospitano la specie, 0–1, come nella pipeline (ScoringEngine.TreeFactor); 1 se non si sa. */
export function treeFactor(trees: Record<string, number> | null | undefined, sp: { trees?: Record<string, number> }): number {
  const all = Object.values(trees ?? {}).reduce((a, f) => a + f, 0);
  if (!trees || !sp.trees || !all) return 1;
  return Math.min(1, Object.entries(trees).reduce((a, [t, f]) => a + f * (sp.trees![t] ?? 0), 0) / all);
}

/** Quota di superficie dove un tartufo può crescere (esclusi urbano/artificiale 1xx, acque 5xx, spiagge, rocce, ghiacciai). */
export function usable(lc: Record<string, number> | null): number {
  if (!lc) return 1;
  const off = Object.entries(lc).filter(([c]) => c[0] === '1' || c[0] === '5' || c === '331' || c === '332' || c === '335').reduce((a, [, f]) => a + f, 0);
  return Math.max(0, Math.min(1, 1 - off));
}

export const loadCellDetails = (istat: string) => getJson<CellDetail[]>(`data/grid/detail/${istat}.json`);
