import type { CurveStep, LegalPeriod, Species } from './types';

// Non importa util.ts: usa import.meta.env, che nei test con node non esiste.
const MONTHS = ['gennaio', 'febbraio', 'marzo', 'aprile', 'maggio', 'giugno', 'luglio', 'agosto', 'settembre', 'ottobre', 'novembre', 'dicembre'];

/** Fascia del mese: 0 = giorni 1–10, 1 = 11–20, 2 = 21–fine mese. */
export type Part = 0 | 1 | 2;
export const PART_LABEL: readonly string[] = ['inizio', 'metà', 'fine'];

export function partOf(day: number): Part {
  return day <= 10 ? 0 : day <= 20 ? 1 : 2;
}

/** Primo e ultimo giorno della fascia (month 1–12). */
export function partRange(year: number, month: number, part: Part): [number, number] {
  return [part * 10 + 1, part < 2 ? part * 10 + 10 : new Date(Date.UTC(year, month, 0)).getUTCDate()];
}

export interface SeasonStatus { open: boolean; text: string }

/** Raccolta aperta o chiusa nella fascia, con la data utile: "fino al 15 gennaio", "dal 15 novembre", "riapre il 1° ottobre". */
export function seasonStatus(sp: Pick<Species, 'seasonMonths' | 'legal'>, region: string, monthKey: string, part: Part): SeasonStatus {
  const [year, month] = monthKey.split('-').map(Number);
  const periods = sp.legal?.[region];
  if (!periods) return { open: sp.seasonMonths.includes(month), text: '' };

  // I giorni si contano dal primo del mese e possono superarne la fine: Date.UTC passa da sé al mese dopo.
  const date = (day: number) => new Date(Date.UTC(year, month - 1, day));
  const openOn = (day: number) => periods.some(p => inPeriod(p, date(day)));
  const [first, last] = partRange(year, month, part);
  const monthEnd = partRange(year, month, 2)[1];

  let start = first;
  while (!openOn(start)) if (++start > first + 400) return { open: false, text: '' };
  if (start > last) {
    const d = date(start), y = d.getUTCFullYear();
    return { open: false, text: `riapre ${withDay('il', d.getUTCDate())} ${MONTHS[d.getUTCMonth()]}${y === year ? '' : ` ${y}`}` };
  }

  let end = start;
  while (end < monthEnd && openOn(end + 1)) end++;
  const from = start > first ? withDay('dal', start) : '';
  const to = end < monthEnd ? withDay('al', end) : '';
  const days = from && to ? `${from} ${to}` : from || (to && `fino ${to}`);
  return { open: true, text: days && `${days} ${MONTHS[month - 1]}` };
}

/** Passo della curva stagionale per la fascia, se la specie ne ha uno. */
export function curveStep(sp: Pick<Species, 'curve'>, monthKey: string, part: Part): CurveStep | undefined {
  const when = `${Number(monthKey.slice(5))}-${PART_LABEL[part]}`;
  return sp.curve?.steps.find(s => s.when.includes(when));
}

/** Punteggio ridotto secondo la curva stagionale; chi era sopra zero ci resta. */
export function withCurve(score: number, step: CurveStep | undefined): number {
  return step?.cut && score > 0 ? Math.max(1, Math.round(score * (100 - step.cut) / 100)) : score;
}

/** Confronta mese e giorno come numero MMGG; se la fine precede l'inizio il periodo passa l'anno. */
function inPeriod(p: LegalPeriod, date: Date): boolean {
  const year = date.getUTCFullYear();
  const day = (date.getUTCMonth() + 1) * 100 + date.getUTCDate();
  const from = monthDay(p.from, year), to = monthDay(p.to, year);
  return from <= to ? day >= from && day <= to : day >= from || day <= to;
}

/** "10-01" → 1001; "last-sun-09" → ultima domenica di settembre di quell'anno (2027 → 926). */
function monthDay(d: string, year: number): number {
  if (!d.startsWith('last-sun-')) return Number(d.replace('-', ''));
  const month = Number(d.slice(9));
  const end = new Date(Date.UTC(year, month, 0));
  return month * 100 + end.getUTCDate() - end.getUTCDay();
}

/** Preposizione e giorno con elisione: "dal 15", "dall'8", "il 1°", "l'11". */
function withDay(prep: 'il' | 'dal' | 'al', day: number): string {
  if (day === 8 || day === 11) return `${prep === 'il' ? 'l' : `${prep}l`}'${day}`;
  return `${prep} ${day === 1 ? '1°' : day}`;
}
