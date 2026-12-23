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

/** Come sourceLabel, per una finestra del Perché che può usare pioggia, temperature o entrambe. */
export function windowSource(w: { t: string; src: string; ms?: number; mt?: number }): string {
  if (w.src !== 'oss') return SOURCE_LABEL[w.src] ?? '';
  const level = (v = 0) => (v < 0.05 ? 0 : v < MEASURED ? 1 : 2);
  // l'acqua nel terreno si calcola da pioggia e temperature
  const water = /acqua nel terreno/.test(w.t);
  const rain = water || /pioggia/.test(w.t) ? level(w.ms) : null, temp = water || /temp\.|minima/.test(w.t) ? level(w.mt) : null;
  const word = (v: number, one: string) => `${one} ${['stimata', 'in parte misurata', 'misurata'][v]}`;
  if (rain !== null && temp !== null)
    return rain !== temp ? `${word(rain, 'pioggia')}, ${word(temp, 'temperatura')}` : rain ? `pioggia e temperatura ${rain === 2 ? 'misurate' : 'in parte misurate'}` : SOURCE_LABEL.oss;
  const one = rain ?? temp;
  return one ? word(one, rain !== null ? 'pioggia' : 'temperatura') : SOURCE_LABEL.oss;
}
