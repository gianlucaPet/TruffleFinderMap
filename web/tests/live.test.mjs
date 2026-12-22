import test from 'node:test';
import assert from 'node:assert/strict';
import { liveRain } from '../src/live.ts';

const now = new Date(2026, 11, 22, 16, 0, 0);
/** Stazione con un valore ogni 15 minuti nelle ultime 40 ore. */
const station = (name, dLat, mm, { stop = 0, trange = '1,0,900' } = {}) => ({
  stat: { lat: 43 + dLat, lon: 13, details: [{ var: 'B01019', val: name }] },
  prod: [{ trange, val: Array.from({ length: 160 }, (_, i) => new Date(now - i * 9e5)).filter(t => now - t >= stop * 36e5).map(t => ({ val: mm(t), ref: t.toISOString().slice(0, 19) })) }],
});

test('oggi da mezzanotte, ultime 24 ore da ieri alla stessa ora', () => {
  const r = liveRain([station('A', 0.01, () => 0.1)], 43, 13, now);
  assert.equal(r.today.toFixed(1), '6.4'); // 64 quarti d'ora
  assert.equal(r.last24.toFixed(1), '9.6'); // 96
  assert.deepEqual([r.n, r.name, r.at.getTime()], [1, 'A', now.getTime()]);
});

test('le stazioni vicine pesano di più, ferme e lontane non contano', () => {
  const r = liveRain([station('lontana', 0.15, () => 1), station('vicina', 0, () => 0), station('ferma', 0.01, () => 9, { stop: 5 }), station('fuori', 0.4, () => 9)], 43, 13, now);
  assert.equal(r.n, 2);
  assert.equal(r.name, 'vicina');
  assert.ok(r.last24 > 0 && r.last24 < 5);
  assert.equal(liveRain([station('a 17 km', 0.15, () => 1)], 43, 13, now), null);
  assert.equal(liveRain([], 43, 13, now), null);
});

test('valori doppi, impossibili o istantanei non si sommano', () => {
  const s = station('A', 0, () => 0.1);
  s.prod.push(structuredClone(s.prod[0]), { trange: '254,0,0', val: [{ val: 50, ref: '2026-12-22T10:01:00' }] });
  s.prod[0].val.push({ val: 999, ref: '2026-12-22T10:02:00' });
  assert.equal(liveRain([s], 43, 13, now).last24.toFixed(1), '9.6');
});

test('i pluviometri guasti si saltano', () => {
  const r = liveRain([station('Ponte S.Maria', 0, () => 0), station('Fabro', 0.03, () => 0.1)], 43, 13, now, ['PONTESMARIA']);
  assert.deepEqual([r.n, r.name, r.last24.toFixed(1)], [1, 'Fabro', '9.6']);
});
