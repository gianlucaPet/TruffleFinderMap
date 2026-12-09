import * as maplibregl from 'maplibre-gl';
import type { GeoJSONSource, MapGeoJSONFeature } from 'maplibre-gl';
import 'maplibre-gl/dist/maplibre-gl.css';
import './style.css';
import { bindChartTips, rainChart } from './chart';
import { addFind, deleteFind, exportFinds, findsGeoJson, loadFinds } from './finds';
import type { ComuneDetail, ComuneProps, Meta, ScoresFile, Species } from './types';
import { BASE, esc, getJson, monthLabel, monthName, RELIABILITY, SCALE, scoreColor, scoreInk, scoreWord, SOURCE_LABEL } from './util';

interface State {
  species: string;
  monthIdx: number;
  region: string;
  minScore: number;
  knownOnly: boolean;
  /** total = habitat × meteo; meteo = solo quanto il meteo è stato favorevole */
  mode: 'total' | 'meteo';
  selected: string | null;
}

const $ = <T extends HTMLElement>(sel: string) => document.querySelector<T>(sel)!;

let meta: Meta;
let species: Species[];
let comuni: GeoJSON.FeatureCollection<GeoJSON.Geometry, ComuneProps>;
let comuneById = new Map<string, ComuneProps>();
let scores: ScoresFile | null = null;
let todayIdx = 0;
let placingFind = false;

const saved = JSON.parse(localStorage.getItem('tartufomap.state') ?? '{}') as Partial<State>;
const state: State = {
  species: saved.species ?? 'magnatum',
  monthIdx: 0,
  region: saved.region ?? 'Tutte',
  minScore: saved.minScore ?? 0,
  knownOnly: saved.knownOnly ?? false,
  mode: saved.mode ?? 'total',
  selected: null,
};

maplibregl.setWorkerUrl(`${BASE}maplibre/maplibre-gl-worker.mjs`);

const map = new maplibregl.Map({
  container: 'map',
  center: [12.3, 43.3],
  zoom: 7,
  minZoom: 6,
  maxZoom: 16,
  attributionControl: { compact: true },
  style: {
    version: 8,
    sources: {
      topo: {
        type: 'raster',
        tiles: ['https://a.tile.opentopomap.org/{z}/{x}/{y}.png', 'https://b.tile.opentopomap.org/{z}/{x}/{y}.png', 'https://c.tile.opentopomap.org/{z}/{x}/{y}.png'],
        tileSize: 256,
        maxzoom: 17,
        attribution: '© OpenStreetMap contributors, SRTM | Stile © OpenTopoMap (CC-BY-SA)',
      },
      osm: {
        type: 'raster',
        tiles: ['https://tile.openstreetmap.org/{z}/{x}/{y}.png'],
        tileSize: 256,
        maxzoom: 19,
        attribution: '© OpenStreetMap contributors',
      },
    },
    layers: [
      { id: 'osm', type: 'raster', source: 'osm', layout: { visibility: 'none' } },
      { id: 'topo', type: 'raster', source: 'topo', paint: { 'raster-saturation': -0.75, 'raster-contrast': -0.15, 'raster-brightness-min': 0.1 } },
    ],
  },
});
map.addControl(new maplibregl.NavigationControl({ showCompass: false }), 'top-right');
map.addControl(new maplibregl.GeolocateControl({ positionOptions: { enableHighAccuracy: true }, trackUserLocation: true }), 'top-right');
map.addControl(new maplibregl.ScaleControl({ unit: 'metric' }), 'bottom-left');

async function init() {
  [meta, species, comuni] = await Promise.all([
    getJson<Meta>('data/meta.json'),
    getJson<{ species: Species[] }>('data/species.json').then(s => s.species),
    getJson<GeoJSON.FeatureCollection<GeoJSON.Geometry, ComuneProps>>('data/comuni.geojson'),
  ]);
  comuneById = new Map(comuni.features.map(f => [f.properties.id, f.properties]));
  if (!species.some(s => s.id === state.species)) state.species = species[0].id;
  todayIdx = Math.max(0, meta.months.indexOf(meta.today.slice(0, 7)));
  state.monthIdx = todayIdx;

  buildControls();
  if (!map.loaded()) await new Promise<void>(res => map.once('load', () => res()));
  addLayers();
  document.querySelector(".maplibregl-ctrl-attrib")?.classList.remove("maplibregl-compact-show");
  await refresh();
  renderInfo();
  renderFinds();
  $('#updated').textContent = `Dati aggiornati al ${new Date(meta.generatedAt).toLocaleString('it-IT', { dateStyle: 'medium', timeStyle: 'short' })}`;
}

const expr = (e: unknown) => e as maplibregl.ExpressionSpecification;

function addLayers() {
  map.addSource('comuni', { type: 'geojson', data: comuni, promoteId: 'id' });
  const score = ['coalesce', ['feature-state', 'score'], 0];
  map.addLayer({
    id: 'comuni-fill',
    type: 'fill',
    source: 'comuni',
    paint: {
      'fill-color': expr(['interpolate', ['linear'], score, 0, SCALE[0][1], ...SCALE.flat()]),
      'fill-opacity': expr(['case', ['>', score, 0], 0.78, 0]),
    },
  });
  map.addLayer({
    id: 'comuni-line',
    type: 'line',
    source: 'comuni',
    paint: { 'line-color': '#5b4a3a', 'line-width': expr(['interpolate', ['linear'], ['zoom'], 6, 0.2, 10, 0.8, 13, 1.4]), 'line-opacity': 0.55 },
  });
  map.addLayer({
    id: 'comuni-sel',
    type: 'line',
    source: 'comuni',
    filter: ['==', ['get', 'id'], ''],
    paint: { 'line-color': '#1f3d2b', 'line-width': 3 },
  });
  map.addSource('finds', { type: 'geojson', data: findsGeoJson() });
  map.addLayer({
    id: 'finds',
    type: 'circle',
    source: 'finds',
    paint: { 'circle-radius': 7, 'circle-color': '#1f3d2b', 'circle-stroke-color': '#fff', 'circle-stroke-width': 2 },
  });

  map.on('click', e => {
    if (placingFind) {
      placingFind = false;
      document.body.classList.remove('placing');
      openFindForm(e.lngLat.lat, e.lngLat.lng);
      return;
    }
    const f = map.queryRenderedFeatures(e.point, { layers: ['finds'] })[0];
    if (f) { showFindPopup(f, e.lngLat); return; }
    const c = map.queryRenderedFeatures(e.point, { layers: ['comuni-fill'] })[0];
    if (c) selectComune(String(c.properties.id));
  });
  map.on('mousemove', 'comuni-fill', e => {
    map.getCanvas().style.cursor = 'pointer';
    const p = e.features?.[0]?.properties as ComuneProps | undefined;
    const hover = $('#hover');
    if (p) { hover.textContent = p.name; hover.hidden = false; }
  });
  map.on('mouseleave', 'comuni-fill', () => { map.getCanvas().style.cursor = ''; $('#hover').hidden = true; });
}

function buildControls() {
  const chips = $('#species-chips');
  chips.innerHTML = species
    .map(s => `<button class="chip" data-id="${s.id}" style="--c:${s.color}"><i></i>${esc(s.name.replace('Tartufo ', ''))}</button>`)
    .join('');
  chips.addEventListener('click', e => {
    const b = (e.target as HTMLElement).closest<HTMLButtonElement>('.chip');
    if (b) { state.species = b.dataset.id!; refresh(); }
  });

  const slider = $<HTMLInputElement>('#month');
  slider.max = String(meta.months.length - 1);
  slider.value = String(state.monthIdx);
  slider.addEventListener('input', () => { state.monthIdx = Number(slider.value); refresh(); });
  $('#month-prev').addEventListener('click', () => stepMonth(-1));
  $('#month-next').addEventListener('click', () => stepMonth(1));
  $('#month-today').addEventListener('click', () => { state.monthIdx = todayIdx; refresh(); });

  const region = $<HTMLSelectElement>('#region');
  region.value = state.region;
  region.addEventListener('change', () => { state.region = region.value; refresh(); fitRegion(); });
  const known = $<HTMLInputElement>('#known-only');
  known.checked = state.knownOnly;
  known.addEventListener('change', () => { state.knownOnly = known.checked; refresh(); });
  const min = $<HTMLInputElement>('#min-score');
  min.value = String(state.minScore);
  min.addEventListener('input', () => { state.minScore = Number(min.value); $('#min-score-val').textContent = min.value; refresh(); });
  $('#min-score-val').textContent = min.value;
  document.querySelectorAll<HTMLButtonElement>('.mode-toggle button').forEach(b =>
    b.addEventListener('click', () => { state.mode = b.dataset.mode as State['mode']; refresh(); }));
  $('#filters-btn').addEventListener('click', () => $('#filters').classList.toggle('open'));
  $<HTMLSelectElement>('#basemap').addEventListener('change', e => {
    const v = (e.target as HTMLSelectElement).value;
    map.setLayoutProperty('topo', 'visibility', v === 'topo' ? 'visible' : 'none');
    map.setLayoutProperty('osm', 'visibility', v === 'osm' ? 'visible' : 'none');
  });

  document.querySelectorAll<HTMLButtonElement>('nav button').forEach(b =>
    b.addEventListener('click', () => showTab(b.dataset.tab!)));
  $('#sheet-close').addEventListener('click', closeSheet);
  $('#search').addEventListener('input', renderRanking);
  $('#find-here').addEventListener('click', addFindAtMyPosition);
  $('#find-map').addEventListener('click', () => {
    placingFind = true;
    document.body.classList.add('placing');
    showTab('map');
  });
  $('#find-export').addEventListener('click', exportFinds);
}

function stepMonth(d: number) {
  state.monthIdx = Math.min(meta.months.length - 1, Math.max(0, state.monthIdx + d));
  refresh();
}

function fitRegion() {
  const b = new maplibregl.LngLatBounds();
  for (const f of comuni.features)
    if (state.region === 'Tutte' || f.properties.region === state.region) visitCoords(f.geometry, c => b.extend(c as [number, number]));
  if (!b.isEmpty()) map.fitBounds(b, { padding: 30, duration: 600 });
}

function visitCoords(g: GeoJSON.Geometry, fn: (c: number[]) => void) {
  if (g.type === 'Polygon') g.coordinates.forEach(r => r.forEach(fn));
  else if (g.type === 'MultiPolygon') g.coordinates.forEach(p => p.forEach(r => r.forEach(fn)));
}

const currentSpecies = () => species.find(s => s.id === state.species)!;
const currentMonth = () => meta.months[state.monthIdx];

function visible(id: string): boolean {
  const p = comuneById.get(id);
  if (!p) return false;
  if (state.region !== 'Tutte' && p.region !== state.region) return false;
  if (state.knownOnly && !scores?.known.includes(id)) return false;
  return true;
}

async function refresh() {
  localStorage.setItem('tartufomap.state', JSON.stringify({ ...state, selected: undefined }));
  const sp = currentSpecies();
  document.querySelectorAll<HTMLElement>('.chip').forEach(c => c.classList.toggle('on', c.dataset.id === sp.id));
  const mKey = currentMonth();
  const future = state.monthIdx > todayIdx;
  $<HTMLInputElement>('#month').value = String(state.monthIdx);
  $('#month-label').innerHTML = `${monthLabel(mKey, true)}${state.monthIdx === todayIdx ? ' <small>oggi</small>' : future ? ' <small class="est">stima</small>' : ''}`;
  $('#filters-btn').classList.toggle('active', state.region !== 'Tutte' || state.knownOnly || state.minScore > 0);

  scores = await getJson<ScoresFile>(`data/scores/${sp.id}.json`);
  const idx = scores.months.indexOf(mKey);
  const inSeason = sp.seasonMonths.includes(Number(mKey.slice(5)));
  for (const f of comuni.features) {
    const id = f.properties.id;
    const v = idx >= 0 ? valueOf(id, idx) : 0;
    const show = visible(id) && v >= Math.max(1, state.minScore);
    map.setFeatureState({ source: 'comuni', id }, { score: show ? v : 0 });
  }
  map.setFilter('comuni-line', state.region === 'Tutte' ? null : ['==', ['get', 'region'], state.region]);

  const banner = $('#banner');
  if (!inSeason) {
    banner.innerHTML = `<b>${esc(sp.name)}</b>: fuori stagione a ${monthName(Number(mKey.slice(5)), true)}. Stagione: ${sp.seasonMonths.map(m => monthName(m)).join(', ')}.`;
    banner.hidden = false;
  } else if (future) {
    banner.innerHTML = 'Mese futuro: punteggio <b>stimato</b> da previsioni e medie storiche.';
    banner.hidden = false;
  } else banner.hidden = true;

  document.querySelectorAll<HTMLButtonElement>('.mode-toggle button').forEach(b => b.classList.toggle('on', b.dataset.mode === state.mode));
  renderLegend();
  renderRanking();
  if (state.selected) renderSheet(state.selected);
}

function valueOf(id: string, idx: number): number {
  if (!scores) return 0;
  return (state.mode === 'meteo' ? scores.weather[id] : scores.scores[id])?.[idx] ?? 0;
}

function renderLegend() {
  const grad = SCALE.map(([v, c]) => `${c} ${v}%`).join(',');
  $('#legend').innerHTML = `<div class="grad" style="background:linear-gradient(90deg,${grad})"></div>
    <div class="grad-labels"><span>bassa</span><span>${state.mode === 'meteo' ? 'meteo favorevole' : 'probabilità'}</span><span>alta</span></div>`;
}

function renderRanking() {
  if (!scores) return;
  const q = $<HTMLInputElement>('#search').value.trim().toLowerCase();
  const idx = scores.months.indexOf(currentMonth());
  const rows = comuni.features
    .map(f => f.properties)
    .filter(p => visible(p.id) && (!q || p.name.toLowerCase().includes(q)))
    .map(p => ({ p, v: valueOf(p.id, idx), rain: scores!.key.rain[p.id]?.[idx] ?? -1, rel: scores!.rel[p.id]?.[idx] ?? '-' }))
    .sort((a, b) => b.v - a.v || (state.mode === 'meteo' ? b.rain - a.rain : 0) || a.p.name.localeCompare(b.p.name))
    .slice(0, q ? 100 : 40);
  const sp = currentSpecies();
  $('#ranking-title').textContent = `${sp.name} · ${monthLabel(currentMonth(), true)}`;
  const period = scores.key.periods[idx];
  $('#ranking-sub').innerHTML = state.mode === 'meteo'
    ? (period ? `Ordinati per meteo favorevole. Pioggia decisiva: <b>${esc(scores.key.label)}</b> (${esc(period)})${scores.key.opt ? `, ottimale ≥ ${scores.key.opt} mm` : ''}.` : 'Fuori stagione in questo mese.')
    : 'Ordinati per probabilità complessiva (habitat × meteo).';
  $('#ranking').innerHTML = rows.length
    ? rows.map((r, i) => `<li data-id="${r.p.id}" tabindex="0">
        <span class="rank">${i + 1}</span>
        <span class="name">${esc(r.p.name)} <small>${r.p.prov} · ${r.p.region}${scores!.known.includes(r.p.id) ? ' · <b class="known">zona nota</b>' : ''}</small>
          ${r.rain >= 0 ? `<small class="rain ${scores!.key.opt && r.rain >= scores!.key.opt ? 'good' : ''}">💧 ${r.rain} mm ${esc(period ?? '')}${scores!.key.opt ? (r.rain >= scores!.key.opt ? ' ✓' : '') : ''}</small>` : ''}</span>
        <span class="score" style="--c:${scoreColor(r.v)};color:${scoreInk(r.v)}">${r.v > 0 ? r.v : '–'}</span>
        ${r.rel !== '-' ? `<span class="rel ${RELIABILITY[r.rel].cls}" title="affidabilità ${RELIABILITY[r.rel].label}">${RELIABILITY[r.rel].label}</span>` : ''}
      </li>`).join('')
    : '<li class="empty">Nessun comune con questi filtri.</li>';
  $('#ranking').querySelectorAll<HTMLLIElement>('li[data-id]').forEach(li =>
    li.addEventListener('click', () => { showTab('map'); selectComune(li.dataset.id!, true); }));
}

async function selectComune(id: string, fly = false) {
  state.selected = id;
  map.setFilter('comuni-sel', ['==', ['get', 'id'], id]);
  await renderSheet(id);
  if (fly) {
    const d = await getJson<ComuneDetail>(`data/detail/${id}.json`);
    map.flyTo({ center: [d.lon, d.lat], zoom: Math.max(map.getZoom(), 10) });
  }
}

function closeSheet() {
  state.selected = null;
  map.setFilter('comuni-sel', ['==', ['get', 'id'], '']);
  $('#sheet').classList.remove('open');
}

const cls = (v: number, ok: number, mid: number) => (v >= ok ? 'ok' : v >= mid ? 'mid' : 'ko');
const ico = (c: string) => ({ ok: '✓', mid: '~', ko: '✗' })[c];

async function renderSheet(id: string) {
  $('#sheet').classList.add('open');
  const body = $('#sheet-body');
  body.innerHTML = '<p class="muted">Carico…</p>';
  const d = await getJson<ComuneDetail>(`data/detail/${id}.json`);
  if (state.selected !== id) return;
  const sp = currentSpecies();
  const mKey = currentMonth();
  const sd = d.species[sp.id];
  const m = sd?.months[mKey];
  const h = sd.habitat;

  const others = species.map(s => {
    const v = d.species[s.id]?.months[mKey]?.s;
    return `<button class="mini${s.id === sp.id ? ' on' : ''}" data-sp="${s.id}" style="--c:${s.color}"><i></i><span>${esc(s.name.replace('Tartufo ', ''))}</span>
      <b style="--b:${scoreColor(v ?? 0)};color:${scoreInk(v ?? 0)}">${v ?? '–'}</b></button>`;
  }).join('');

  const hc = cls(h.score, 0.5, 0.25);
  const windows = m
    ? m.win.map(w => {
        const c = cls(w.sc, 0.6, 0.3);
        return `<li class="${c}"><span class="ico" aria-hidden="true">${ico(c)}</span>
          <div><b>${esc(w.l)}</b> <small>${esc(w.p)}</small><br>${esc(w.t)}
          <small class="src src-${w.src}">${SOURCE_LABEL[w.src]}</small></div>
          <span class="pct">${Math.round(w.sc * 100)}%</span></li>`;
      }).join('')
    : '';

  body.innerHTML = `
    <header class="sheet-head">
      <h2>${esc(d.name)}</h2>
      <p class="muted">${d.prov} · ${d.region} · quota ${d.elev.min}–${d.elev.max} m (media ${d.elev.mean})</p>
    </header>
    <section class="score-box">
      <div class="big" style="--c:${scoreColor(m?.s ?? 0)};color:${scoreInk(m?.s ?? 0)}">${m ? m.s : '–'}</div>
      <div>
        <b>${esc(sp.name)}</b> · ${monthLabel(mKey, true)}<br>
        Probabilità <b>${scoreWord(m?.s ?? 0)}</b>
        ${m ? `<br><span class="rel-badge ${RELIABILITY[m.rel].cls}">affidabilità ${RELIABILITY[m.rel].label}</span>` : ''}
      </div>
    </section>
    ${m ? `<h3>Perché</h3>
    <ul class="why">
      <li class="${hc}"><span class="ico">${ico(hc)}</span>
        <div><b>Habitat</b><br>quota adatta sul ${Math.round(h.altitude * 100)}% del territorio (ideale ${sp.altitude.optLo}–${sp.altitude.optHi} m)
        · ${h.known ? '<b class="known">zona tartufigena nota</b>' : 'zona non censita come tartufigena'}
        ${h.coverEstimated ? '<br><small class="muted">copertura boschiva non ancora calcolata: uso un valore medio</small>' : ` · simbionti ${Math.round(h.cover * 100)}%`}</div>
        <span class="pct">${Math.round(h.score * 100)}%</span></li>
      ${windows}
    </ul>` : `<p class="muted">Fuori stagione in questo mese (stagione: ${sp.seasonMonths.map(x => monthName(x)).join(', ')}).</p>`}
    <h3>Questo mese, per specie</h3>
    <div class="minis">${others}</div>
    <h3>Pioggia mensile <small class="muted">(cella meteo di circa 25 km)</small></h3>
    ${rainChart(d, mKey)}
    <p class="muted small"><b>Habitat ${esc(sp.name.toLowerCase())}:</b> ${esc(sp.hosts)}. Suolo: ${esc(sp.soil)}.</p>`;

  body.querySelectorAll<HTMLButtonElement>('.mini').forEach(b =>
    b.addEventListener('click', () => { state.species = b.dataset.sp!; refresh(); }));
  bindChartTips(body);
}

function showTab(tab: string) {
  document.querySelectorAll<HTMLButtonElement>('nav button').forEach(b => b.classList.toggle('on', b.dataset.tab === tab));
  document.querySelectorAll<HTMLElement>('.panel').forEach(p => (p.hidden = p.id !== `panel-${tab}`));
  if (tab === 'map') map.resize();
}

function renderInfo() {
  const head = Array.from({ length: 12 }, (_, i) => `<th>${monthName(i + 1).slice(0, 1).toUpperCase()}</th>`).join('');
  const rows = species.map(s => `<tr><th><i class="dot" style="--c:${s.color}"></i>${esc(s.name)}</th>
    ${Array.from({ length: 12 }, (_, i) => `<td class="${s.seasonMonths.includes(i + 1) ? 'in' : ''}" style="--c:${s.color}" title="${monthName(i + 1, true)}">${s.seasonMonths.includes(i + 1) ? '●' : ''}</td>`).join('')}</tr>`).join('');
  $('#calendar').innerHTML = `<table class="cal"><thead><tr><th></th>${head}</tr></thead><tbody>${rows}</tbody></table>`;
  $('#species-info').innerHTML = species.map(s => `<details><summary><i class="dot" style="--c:${s.color}"></i>${esc(s.name)} <small><i>${esc(s.latin)}</i></small></summary>
    <p><b>Stagione:</b> ${esc(s.seasonNote)}</p><p><b>Piante simbionti:</b> ${esc(s.hosts)}</p>
    <p><b>Suolo:</b> ${esc(s.soil)}</p><p><b>Quota ideale:</b> ${s.altitude.optLo}–${s.altitude.optHi} m</p>
    <p><b>Cosa guarda il punteggio:</b></p><ul>${s.windows.map(w => `<li>${esc(w.label)}</li>`).join('')}</ul></details>`).join('');
  $('#sources').innerHTML = meta.sources.map(s => `<li>${esc(s)}</li>`).join('');
}

// --- ritrovamenti ---
function renderFinds() {
  (map.getSource('finds') as GeoJSONSource | undefined)?.setData(findsGeoJson());
  const list = loadFinds();
  $('#finds').innerHTML = list.length
    ? list.map(f => {
        const s = species.find(x => x.id === f.species);
        return `<li><i class="dot" style="--c:${s?.color ?? '#333'}"></i><div><b>${esc(s?.name ?? f.species)}</b> · ${new Date(f.date).toLocaleDateString('it-IT')}
          <br><small>${f.lat.toFixed(5)}, ${f.lon.toFixed(5)}${f.note ? ' · ' + esc(f.note) : ''}</small></div>
          <button class="link" data-go="${f.id}">mappa</button><button class="link danger" data-del="${f.id}">elimina</button></li>`;
      }).join('')
    : '<li class="empty">Nessun ritrovamento salvato. I dati restano solo su questo dispositivo.</li>';
  $('#finds').querySelectorAll<HTMLButtonElement>('[data-del]').forEach(b => b.addEventListener('click', () => {
    if (confirm('Eliminare questo ritrovamento?')) { deleteFind(b.dataset.del!); renderFinds(); }
  }));
  $('#finds').querySelectorAll<HTMLButtonElement>('[data-go]').forEach(b => b.addEventListener('click', () => {
    const f = loadFinds().find(x => x.id === b.dataset.go)!;
    showTab('map');
    map.flyTo({ center: [f.lon, f.lat], zoom: 14 });
  }));
}

function addFindAtMyPosition() {
  if (!navigator.geolocation) { alert('Geolocalizzazione non disponibile'); return; }
  navigator.geolocation.getCurrentPosition(
    p => openFindForm(p.coords.latitude, p.coords.longitude),
    err => alert('Posizione non disponibile: ' + err.message),
    { enableHighAccuracy: true, timeout: 15000 },
  );
}

function openFindForm(lat: number, lon: number) {
  const dlg = $<HTMLDialogElement>('#find-dialog');
  $('#find-coords').textContent = `${lat.toFixed(5)}, ${lon.toFixed(5)}`;
  $<HTMLSelectElement>('#find-species').innerHTML = species.map(s => `<option value="${s.id}" ${s.id === state.species ? 'selected' : ''}>${esc(s.name)}</option>`).join('');
  $<HTMLInputElement>('#find-date').value = new Date().toISOString().slice(0, 10);
  $<HTMLInputElement>('#find-note').value = '';
  dlg.returnValue = '';
  dlg.showModal();
  dlg.onclose = () => {
    if (dlg.returnValue !== 'save') return;
    addFind({
      lat, lon,
      species: $<HTMLSelectElement>('#find-species').value,
      date: $<HTMLInputElement>('#find-date').value,
      note: $<HTMLInputElement>('#find-note').value.trim(),
    });
    renderFinds();
  };
}

function showFindPopup(f: MapGeoJSONFeature, at: maplibregl.LngLat) {
  const s = species.find(x => x.id === f.properties.species);
  new maplibregl.Popup({ offset: 10 })
    .setLngLat(at)
    .setHTML(`<b>${esc(s?.name ?? '')}</b><br>${new Date(f.properties.date).toLocaleDateString('it-IT')}${f.properties.note ? '<br>' + esc(String(f.properties.note)) : ''}`)
    .addTo(map);
}

init().catch(err => {
  console.error(err);
  const b = $('#banner');
  b.hidden = false;
  b.textContent = 'Errore nel caricamento dei dati: ' + (err as Error).message;
});
