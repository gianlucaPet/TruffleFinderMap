import test from 'node:test';
import assert from 'node:assert/strict';
import { rainGap, windowSource } from '../src/source.ts';

test('etichetta della fonte: pioggia, temperatura o entrambe', () => {
  const both = 'pioggia 100 mm · temp. media 20,0 °C';
  const w = (t, ms, mt, src = 'oss') => windowSource({ t, src, ms, mt });
  assert.equal(w(both, 1, 1), 'pioggia e temperatura misurate');
  assert.equal(w(both, 1, 0), 'pioggia misurata, temperatura stimata');
  assert.equal(w(both, 1, 0.4), 'pioggia misurata, temperatura in parte misurata');
  assert.equal(w(both, 0, 0), 'stima da modelli meteo');
  assert.equal(w('pioggia 100 mm', 0.9, 0), 'pioggia misurata');
  assert.equal(w('minima -4,0 °C (danni sotto -5)', 1, 1), 'temperatura misurata');
  assert.equal(w('pioggia 100 mm · acqua nel terreno 18%', 1, 0.4), 'pioggia misurata, temperatura in parte misurata');
  assert.equal(w('3 notti più fredde -4,0 °C (danni sotto -5)', 1, 1), 'temperatura misurata');
  assert.equal(w(both, 1, 1, 'prev'), 'previsione 16 gg');
});

test('pioggia della zona: 12 mesi interi prima di oggi, mese in corso escluso', () => {
  const months = Array.from({ length: 24 }, (_, i) => `${2025 + Math.floor(i / 12)}-${String(i % 12 + 1).padStart(2, '0')}`);
  const town = months.map((_, i) => (i < 11 ? 0 : 100)), zone = months.map((_, i) => (i < 11 ? 900 : i < 23 ? 120 : 900));
  assert.equal(rainGap(months, town, zone, '2026-12'), 20);
  assert.equal(rainGap(months, town, zone, '2030-01'), 0);
});
