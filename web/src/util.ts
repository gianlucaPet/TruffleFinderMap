const MONTHS = ['gen', 'feb', 'mar', 'apr', 'mag', 'giu', 'lug', 'ago', 'set', 'ott', 'nov', 'dic'];
const MONTHS_LONG = ['gennaio', 'febbraio', 'marzo', 'aprile', 'maggio', 'giugno', 'luglio', 'agosto', 'settembre', 'ottobre', 'novembre', 'dicembre'];

export const BASE = import.meta.env.BASE_URL;

/** "2026-12" → "dic 2026" */
export function monthLabel(key: string, long = false): string {
  const [y, m] = key.split('-').map(Number);
  return `${(long ? MONTHS_LONG : MONTHS)[m - 1]} ${y}`;
}

export function monthName(m: number, long = false): string {
  return (long ? MONTHS_LONG : MONTHS)[m - 1];
}

/** Data legale leggibile: "10-01" → "1 ott", "last-sun-09" → "ultima dom. di set". */
export function legalDate(d: string): string {
  if (d.startsWith('last-sun-')) return `ultima dom. di\u00a0${MONTHS[Number(d.slice(9)) - 1]}`;
  const [m, g] = d.split('-').map(Number);
  return `${g}\u00a0${MONTHS[m - 1]}`;
}

export function esc(s: string): string {
  return s.replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]!);
}

const cache = new Map<string, Promise<unknown>>();
export function getJson<T>(path: string): Promise<T> {
  if (!cache.has(path)) {
    const p = fetch(BASE + path).then(r => {
      if (!r.ok) throw new Error(`${path}: ${r.status}`);
      return r.json();
    });
    p.catch(() => cache.delete(path));
    cache.set(path, p);
  }
  return cache.get(path) as Promise<T>;
}

export const RELIABILITY: Record<string, { label: string; cls: string }> = {
  a: { label: 'alta', cls: 'rel-high' },
  m: { label: 'media', cls: 'rel-medium' },
  b: { label: 'bassa', cls: 'rel-low' },
  high: { label: 'alta', cls: 'rel-high' },
  medium: { label: 'media', cls: 'rel-medium' },
  low: { label: 'bassa', cls: 'rel-low' },
};

const SOURCE_LABEL: Record<string, string> = {
  oss: 'stima da modelli meteo',
  prev: 'previsione 16 gg',
  stag: 'previsione stagionale',
  clim: 'media storica',
};

/** Quota di giorni con pioggia misurata da cui un periodo si può dire "misurato". */
export const MEASURED = 0.8;

/** Da dove viene un dato meteo; measured = quota di giorni con la pioggia dei pluviometri (0 o assente = ricostruita dai modelli). */
export const sourceLabel = (src: string, measured = 0): string =>
  src !== 'oss' || measured < 0.05 ? SOURCE_LABEL[src] ?? '' : measured >= MEASURED ? 'pioggia misurata' : 'pioggia in parte misurata';

/** Scala sequenziale (una tinta, chiaro → scuro) per il punteggio 0–100. */
export const SCALE: [number, string][] = [
  [1, '#f3e6c4'],
  [25, '#e2c07f'],
  [50, '#c48a45'],
  [75, '#8e5426'],
  [100, '#4a2510'],
];

export function scoreColor(v: number): string {
  if (v <= 0) return 'transparent';
  for (let i = 1; i < SCALE.length; i++) {
    if (v <= SCALE[i][0]) {
      const [a, ca] = SCALE[i - 1];
      const [b, cb] = SCALE[i];
      return mix(ca, cb, (v - a) / (b - a));
    }
  }
  return SCALE[SCALE.length - 1][1];
}

function mix(c1: string, c2: string, t: number): string {
  const p = (c: string) => [1, 3, 5].map(i => parseInt(c.slice(i, i + 2), 16));
  const a = p(c1), b = p(c2);
  return '#' + a.map((x, i) => Math.round(x + (b[i] - x) * t).toString(16).padStart(2, '0')).join('');
}

export function scoreWord(v: number): string {
  if (v < 20) return 'molto bassa';
  if (v < 40) return 'bassa';
  if (v < 60) return 'discreta';
  if (v < 80) return 'buona';
  return 'ottima';
}

/** Colore del testo leggibile sopra scoreColor(v). */
export function scoreInk(v: number): string {
  return v >= 55 ? "#fff" : "#2b2118";
}

/** Classi CORINE (3° livello) in italiano breve. */
export const CLC_LABEL: Record<string, string> = {
  '210': 'seminativi', '211': 'seminativi', '212': 'seminativi irrigui',
  '221': 'vigneti', '222': 'frutteti', '223': 'oliveti', '224': 'arboricoltura/pioppeti',
  '231': 'prati stabili', '241': 'colture miste', '242': 'colture complesse', '243': 'colture con spazi naturali', '244': 'aree agroforestali',
  '311': 'latifoglie (querce, pioppi, carpini…)', '312': 'conifere (pinete)', '313': 'boschi misti',
  '321': 'pascoli', '322': 'brughiere', '323': 'macchia mediterranea', '324': 'boschi giovani e arbusteti',
};

export const SOIL_LABEL: Record<string, string> = {
  calcareo: 'calcareo', marnoso: 'marnoso', argilloso: 'argilloso', arenaceo: 'arenaceo/ghiaioso',
  sabbioso: 'sabbioso', alluvionale: 'alluvionale (fondovalle)', colluviale: 'detriti e accumuli di versante', acido: 'acido/siliceo',
};
