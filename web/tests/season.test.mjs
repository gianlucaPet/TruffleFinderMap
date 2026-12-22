import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { PART_LABEL, partOf, partRange, seasonStatus } from '../src/season.ts';

const { species } = JSON.parse(readFileSync(new URL('../../pipeline/Data/Static/species.json', import.meta.url), 'utf8'));
const REGIONS = ['Toscana', 'Umbria', 'Marche'];
const byId = id => species.find(s => s.id === id);
const fake = (...periods) => ({ seasonMonths: [], legal: { X: periods.map(([from, to]) => ({ from, to })) } });

/** Controlla le tre fasce di un mese: testo atteso, con "chiuso: " davanti se la raccolta è chiusa. */
function month(sp, region, key, expected) {
  const got = [0, 1, 2].map(p => {
    const s = seasonStatus(sp, region, key, p);
    return (s.open ? '' : 'chiuso: ') + s.text;
  });
  assert.deepEqual(got, expected, `${sp.id ?? 'finta'} ${region} ${key}`);
}

test('fasce del mese', () => {
  assert.deepEqual(PART_LABEL, ['inizio', 'metà', 'fine']);
  assert.deepEqual([1, 10, 11, 20, 21, 31].map(partOf), [0, 0, 1, 1, 2, 2]);
  assert.deepEqual(partRange(2026, 1, 0), [1, 10]);
  assert.deepEqual(partRange(2026, 1, 1), [11, 20]);
  assert.deepEqual(partRange(2026, 12, 2), [21, 31]);
  assert.deepEqual(partRange(2026, 4, 2), [21, 30]);
});

test('febbraio bisestile', () => {
  assert.deepEqual([2027, 2028, 2100, 2000].map(y => partRange(y, 2, 2)[1]), [28, 29, 28, 29]);
  // Il 28 è l'ultimo del mese solo negli anni non bisestili.
  month(fake(['02-01', '02-28']), 'X', '2027-02', ['', '', '']);
  month(fake(['02-01', '02-28']), 'X', '2028-02', Array(3).fill('fino al 28 febbraio'));
});

test("periodo a cavallo d'anno", () => {
  const bianco = byId('magnatum');
  month(bianco, 'Toscana', '2026-09', Array(3).fill('chiuso: riapre il 1° ottobre'));
  month(bianco, 'Toscana', '2026-10', ['', '', '']);
  month(bianco, 'Toscana', '2026-12', ['', '', '']);
  month(bianco, 'Toscana', '2027-01', ['fino al 15 gennaio', 'fino al 15 gennaio', 'chiuso: riapre il 1° ottobre']);
  month(byId('melanosporum'), 'Toscana', '2026-11', ['chiuso: riapre il 15 novembre', 'dal 15 novembre', '']);
});

test("riapertura nell'anno dopo: si scrive l'anno", () => {
  month(byId('borchii'), 'Marche', '2026-12', Array(3).fill('chiuso: riapre il 15 gennaio 2027'));
  month(byId('aestivum'), 'Umbria', '2026-09', Array(3).fill('chiuso: riapre il 30 maggio 2027'));
});

test('doppio periodo dello scorzone', () => {
  const scorzone = byId('aestivum');
  month(scorzone, 'Toscana', '2026-05', Array(3).fill('chiuso: riapre il 1° giugno'));
  month(scorzone, 'Toscana', '2026-08', ['', '', '']);
  month(scorzone, 'Toscana', '2026-09', Array(3).fill('chiuso: riapre il 1° ottobre'));
  month(scorzone, 'Toscana', '2026-11', ['', '', '']);
  month(scorzone, 'Toscana', '2026-12', Array(3).fill('chiuso: riapre il 1° giugno 2027'));
});

test('ultima domenica', () => {
  const lastSunday = { 2025: [25, 28], 2026: [31, 27], 2027: [30, 26], 2028: [28, 24], 2029: [27, 30], 2030: [26, 29] };
  for (const [y, [may, sep]] of Object.entries(lastSunday)) {
    month(byId('aestivum'), 'Umbria', `${y}-05`, [`chiuso: riapre il ${may} maggio`, `chiuso: riapre il ${may} maggio`, `dal ${may} maggio`]);
    month(byId('magnatum'), 'Umbria', `${y}-09`, [`chiuso: riapre il ${sep} settembre`, `chiuso: riapre il ${sep} settembre`, `dal ${sep} settembre`]);
  }
  month(byId('magnatum'), 'Umbria', '2027-01', Array(3).fill('chiuso: riapre il 26 settembre'));
});

test('elisioni, primo del mese, inizio e fine nello stesso mese', () => {
  month(fake(['03-08', '05-11']), 'X', '2026-03', ["dall'8 marzo", '', '']);
  month(fake(['03-08', '05-11']), 'X', '2026-05', ["fino all'11 maggio", "fino all'11 maggio", "chiuso: riapre l'8 marzo 2027"]);
  month(fake(['03-11', '05-08']), 'X', '2026-03', ["chiuso: riapre l'11 marzo", '', '']);
  month(fake(['03-11', '05-08']), 'X', '2026-05', ["fino all'8 maggio", "chiuso: riapre l'11 marzo 2027", "chiuso: riapre l'11 marzo 2027"]);
  month(fake(['03-08', '03-11']), 'X', '2026-03', ["dall'8 all'11 marzo", "fino all'11 marzo", "chiuso: riapre l'8 marzo 2027"]);
  month(fake(['03-05', '03-25']), 'X', '2026-03', ['dal 5 al 25 marzo', 'fino al 25 marzo', 'fino al 25 marzo']);
  month(fake(['02-10', '03-01']), 'X', '2026-03', ['fino al 1° marzo', ...Array(2).fill('chiuso: riapre il 10 febbraio 2027')]);
});

test('periodi attaccati valgono come uno solo', () => {
  month(fake(['03-01', '03-15'], ['03-16', '04-30']), 'X', '2026-03', ['', '', '']);
  month(fake(['01-01', '12-31']), 'X', '2026-12', ['', '', '']);
});

test('senza date legali decide seasonMonths', () => {
  const old = { seasonMonths: [10, 11, 12] };
  for (const sp of [old, { ...old, legal: {} }, { ...old, legal: { Umbria: [{ from: '01-01', to: '01-31' }] } }]) {
    month(sp, 'Toscana', '2026-10', ['', '', '']);
    month(sp, 'Toscana', '2026-01', Array(3).fill('chiuso: '));
  }
  month(fake(), 'X', '2026-10', Array(3).fill('chiuso: '));
});

// Calcolo indipendente: i periodi diventano intervalli di date vere "AAAA-MM-GG", anno per anno, e si ragiona sugli estremi.
const iso = (y, m, d) => new Date(Date.UTC(y, m - 1, d)).toISOString().slice(0, 10);
function realDate(d, y) {
  const m = Number(d.slice(-2));
  if (!d.startsWith('last-sun-')) return `${y}-${d}`;
  const sundays = Array.from({ length: 31 }, (_, i) => iso(y, m, i + 1))
    .filter(x => Number(x.slice(5, 7)) === m && new Date(x).toUTCString().startsWith('Sun'));
  return sundays.at(-1);
}
function intervals(periods) {
  const years = Array.from({ length: 10 }, (_, i) => 2023 + i);
  return years.flatMap(y => periods.map(p => {
    const from = realDate(p.from, y), to = realDate(p.to, y);
    return [from, to < from ? realDate(p.to, y + 1) : to];
  })).sort();
}
const longDate = (d, year) => {
  const text = new Intl.DateTimeFormat('it-IT', { day: 'numeric', month: 'long', timeZone: 'UTC', ...(year && { year: 'numeric' }) }).format(new Date(d));
  return text.replace(/^1°? /, '1° ');
};
const elide = s => s.replace(/\b(da|a)l (8|11) /g, "$1ll'$2 ").replace(/\bil (8|11) /g, "l'$1 ");

test('dati veri, giorno per giorno: 7 specie × 3 regioni × 2025-2030', () => {
  assert.equal(species.length, 7);
  let days = 0, parts = 0;
  for (const sp of species) for (const region of REGIONS) {
    const spans = intervals(sp.legal[region]);
    for (let y = 2025; y <= 2030; y++) for (let m = 1; m <= 12; m++) {
      const key = iso(y, m, 1).slice(0, 7);
      const inMonth = Array.from({ length: 31 }, (_, i) => iso(y, m, i + 1)).filter(d => d.startsWith(key));
      for (const part of [0, 1, 2]) {
        const mine = inMonth.filter(d => partOf(Number(d.slice(8))) === part);
        const open = mine.some(d => spans.some(([a, b]) => a <= d && d <= b));
        const [a, b] = spans.find(([, end]) => end >= mine[0]);
        const starts = open && a > mine[0], ends = open && b < inMonth.at(-1);
        assert.ok(!(starts && ends), 'nei dati veri non succede');
        const text = !open ? `riapre il ${longDate(a, a.slice(0, 4) !== String(y))}`
          : starts ? `dal ${longDate(a)}` : ends ? `fino al ${longDate(b)}` : '';
        assert.deepEqual(seasonStatus(sp, region, key, part), { open, text: elide(text) }, `${sp.id} ${region} ${key} fascia ${part}`);
        assert.deepEqual(partRange(y, m, part), [mine[0], mine.at(-1)].map(d => Number(d.slice(8))));
        days += mine.length;
        parts++;
      }
    }
  }
  assert.equal(parts, 7 * 3 * 6 * 12 * 3);
  assert.equal(days, 7 * 3 * 2191);
});
