import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { curveStep, PART_LABEL, seasonStatus, withCurve } from '../src/season.ts';

const { species } = JSON.parse(readFileSync(new URL('../../pipeline/Data/Static/species.json', import.meta.url), 'utf8'));
const sp = id => species.find(s => s.id === id);

test('riduzioni entro i limiti: 20%, 5% con fonti deboli', () => {
  for (const s of species) {
    assert.ok(s.curve?.summary, s.id);
    for (const { cut, note } of s.curve.steps) {
      assert.ok(Number.isInteger(cut) && cut >= 0 && cut <= (s.curve.weak ? 5 : 20), `${s.id} ${cut}`);
      assert.ok(note.trim(), s.id);
    }
  }
});

test('fasce scritte bene, senza doppioni e aperte in almeno una regione', () => {
  for (const s of species) {
    const all = s.curve.steps.flatMap(x => x.when);
    assert.equal(new Set(all).size, all.length, s.id);
    for (const w of all) {
      const [m, label] = w.split('-'), part = PART_LABEL.indexOf(label);
      assert.ok(Number(m) >= 1 && Number(m) <= 12 && part >= 0, `${s.id} ${w}`);
      const open = [2026, 2027, 2028, 2029].some(y => Object.keys(s.legal).some(r => seasonStatus(s, r, `${y}-${m.padStart(2, '0')}`, part).open));
      assert.ok(open, `${s.id} ${w}: nota mai visibile`);
    }
  }
});

test('passo giusto per specie, mese e fascia', () => {
  assert.equal(curveStep(sp('magnatum'), '2026-10', 0).cut, 15);
  assert.equal(curveStep(sp('magnatum'), '2026-11', 1).cut, 0);
  assert.equal(curveStep(sp('magnatum'), '2027-01', 0).cut, 0);
  assert.equal(curveStep(sp('borchii'), '2027-02', 0), undefined);
  assert.equal(curveStep({}, '2026-10', 0), undefined); // dati vecchi in cache
});

test('punteggio ridotto e arrotondato, mai a zero', () => {
  assert.equal(withCurve(80, { cut: 15 }), 68);
  assert.equal(withCurve(1, { cut: 20 }), 1);
  assert.equal(withCurve(0, { cut: 20 }), 0);
  assert.equal(withCurve(73, { cut: 0 }), 73);
  assert.equal(withCurve(73, undefined), 73);
});
