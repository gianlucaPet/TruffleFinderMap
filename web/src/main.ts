import * as maplibregl from 'maplibre-gl';
import type { GeoJSONSource, MapGeoJSONFeature } from 'maplibre-gl';
import 'maplibre-gl/dist/maplibre-gl.css';
import './style.css';
import { bindChartTips, rainChart } from './chart';
import { cellBounds, cellName, cellScore, cellsGeoJson, loadCellDetails, loadGrid, loadGridSpecies, type GridMeta, type GridSpecies, knownShare, usable, soilScore, treeFactor } from './grid';
import { fetchLiveRain } from './live';
import { MEASURED, rainGap, windowSource } from './source';
import { computeMicro, MICRO_WANTS } from './microhabitat';
import { curveStep, PART_LABEL, partOf, partRange, seasonStatus, withCurve, type Part, type SeasonStatus } from './season';
import { addFind, addReserved, deleteFind, deleteReserved, exportAll, findsGeoJson, importAll, loadFinds, loadReserved, parseReserved, reservedGeoJson } from './finds';
import type { ComuneDetail, ComuneProps, LegalPeriod, Meta, Reserved, ScoresFile, Species, SpeciesFile } from './types';
import { BASE, CLC_LABEL, esc, getJson, legalDate, monthLabel, monthName, RELIABILITY, SCALE, scoreColor, scoreInk, scoreWord, SOIL_LABEL } from './util';

interface State {
  species: string;
  monthIdx: number;
  /** Fascia del mese: 0 inizio (1–10), 1 metà (11–20), 2 fine (dal 21). */
  part: Part;
  region: string;
  minScore: number;
  knownOnly: boolean;
  /** total = habitat × meteo; meteo = solo quanto il meteo è stato favorevole */
  mode: 'total' | 'meteo';
  basemap: 'topo' | 'sat' | 'osm';
  showReserved: boolean;
  /** Classifica per comuni o per zone da ~1 km. */
  rankBy: 'comuni' | 'zone';
  selected: string | null;
}

const $ = <T extends HTMLElement>(sel: string) => document.querySelector<T>(sel)!;

let meta: Meta;
let species: Species[];
let legalSources: SpeciesFile['legalSources'];
let comuni: GeoJSON.FeatureCollection<GeoJSON.Geometry, ComuneProps>;
let comuneById = new Map<string, ComuneProps>();
let scores: ScoresFile | null = null;
let todayIdx = 0;
let todayPart: Part = 0;
/** Modalità "tocca la mappa per segnare": ritrovamento o tartufaia tabellata. */
let placing: null | 'find' | 'reserved' = null;
/** Zone riservate condivise, pubblicate in data/reserved.geojson. */
let sharedReserved: Reserved[] = [];
/** Griglia da ~1 km (caricata in background) e dati per specie. */
let grid: GridMeta | null = null;
const gridSpecies = new Map<string, GridSpecies>();
let selectedCell: number | null = null;
/** Da questo zoom in su la mappa mostra le zone da 1 km invece dei comuni. */
const CELL_ZOOM = 10;

const saved = JSON.parse(localStorage.getItem('tartufomap.state') ?? '{}') as Partial<State>;
const state: State = {
  species: saved.species ?? 'magnatum',
  monthIdx: 0,
  part: 0,
  region: saved.region ?? 'Tutte',
  minScore: saved.minScore ?? 0,
  knownOnly: saved.knownOnly ?? false,
  mode: saved.mode ?? 'total',
  basemap: saved.basemap ?? 'topo',
  showReserved: saved.showReserved ?? true,
  rankBy: saved.rankBy ?? 'comuni',
  selected: null,
};

maplibregl.setWorkerUrl(`${BASE}maplibre/maplibre-gl-worker.mjs`);

const map = new maplibregl.Map({
  container: 'map',
  center: [12.3, 43.3],
  zoom: 7,
  minZoom: 6,
  maxZoom: 18,
  hash: true,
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
      sat: {
        type: 'raster',
        tiles: ['https://server.arcgisonline.com/ArcGIS/rest/services/World_Imagery/MapServer/tile/{z}/{y}/{x}'],
        tileSize: 256,
        maxzoom: 19,
        attribution: 'Immagini © Esri, Maxar, Earthstar Geographics',
      },
      places: {
        type: 'raster',
        tiles: ['https://server.arcgisonline.com/ArcGIS/rest/services/Reference/World_Boundaries_and_Places/MapServer/tile/{z}/{y}/{x}'],
        tileSize: 256,
        maxzoom: 19,
      },
    },
    layers: [
      { id: 'osm', type: 'raster', source: 'osm', layout: { visibility: 'none' } },
      { id: 'sat', type: 'raster', source: 'sat', layout: { visibility: 'none' } },
      { id: 'topo', type: 'raster', source: 'topo', paint: { 'raster-saturation': -0.75, 'raster-contrast': -0.15, 'raster-brightness-min': 0.1 } },
    ],
  },
});
map.addControl(new maplibregl.NavigationControl({ showCompass: false }), 'top-right');
map.addControl(new maplibregl.GeolocateControl({ positionOptions: { enableHighAccuracy: true }, trackUserLocation: true }), 'top-right');
map.addControl(new maplibregl.ScaleControl({ unit: 'metric' }), 'bottom-left');

async function init() {
  [meta, species, comuni, sharedReserved] = await Promise.all([
    getJson<Meta>('data/meta.json'),
    getJson<SpeciesFile>('data/species.json').then(s => { legalSources = s.legalSources; return s.species; }),
    getJson<GeoJSON.FeatureCollection<GeoJSON.Geometry, ComuneProps>>('data/comuni.geojson'),
    getJson<GeoJSON.FeatureCollection>('data/reserved.geojson').then(parseReserved).catch(() => [] as Reserved[]),
  ]);
  comuneById = new Map(comuni.features.map(f => [f.properties.id, f.properties]));
  if (!species.some(s => s.id === state.species)) state.species = species[0].id;
  // Oggi è la data del dispositivo: i dati possono essere di qualche giorno fa (app senza rete).
  const now = new Date();
  const nowKey = `${now.getFullYear()}-${String(now.getMonth() + 1).padStart(2, '0')}`;
  const current = meta.months.includes(nowKey);
  todayIdx = Math.max(0, meta.months.indexOf(current ? nowKey : meta.today.slice(0, 7)));
  todayPart = partOf(current ? now.getDate() : Number(meta.today.slice(8)));
  state.monthIdx = todayIdx;
  state.part = todayPart;

  buildControls();
  if (!map.loaded()) await new Promise<void>(res => map.once('load', () => res()));
  addLayers();
  document.querySelector(".maplibregl-ctrl-attrib")?.classList.remove("maplibregl-compact-show");
  await refresh();
  initGrid();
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
  // nomi di luogo sopra il colore dei comuni (solo con il satellite)
  map.addLayer({ id: 'places', type: 'raster', source: 'places', layout: { visibility: 'none' } });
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
  map.addSource('reserved', { type: 'geojson', data: reservedGeoJson(sharedReserved) });
  map.addLayer({
    id: 'reserved-fill',
    type: 'fill',
    source: 'reserved',
    paint: { 'fill-color': '#d7301f', 'fill-opacity': 0.22 },
  });
  map.addLayer({
    id: 'reserved-line',
    type: 'line',
    source: 'reserved',
    paint: { 'line-color': '#b2182b', 'line-width': 2.5, 'line-dasharray': [2, 1.5] },
  });
  map.addSource('finds', { type: 'geojson', data: findsGeoJson() });
  map.addLayer({
    id: 'finds',
    type: 'circle',
    source: 'finds',
    paint: { 'circle-radius': 7, 'circle-color': '#1f3d2b', 'circle-stroke-color': '#fff', 'circle-stroke-width': 2 },
  });

  map.on('click', e => {
    if (placing) {
      const what = placing;
      stopPlacing();
      if (what === 'find') openFindForm(e.lngLat.lat, e.lngLat.lng);
      else openReservedForm(e.lngLat.lat, e.lngLat.lng);
      return;
    }
    const f = map.queryRenderedFeatures(e.point, { layers: ['finds'] })[0];
    if (f) { showFindPopup(f, e.lngLat); return; }
    const r = map.queryRenderedFeatures(e.point, { layers: ['reserved-fill'] })[0];
    if (r) { showReservedPopup(r, e.lngLat); return; }
    if (grid && map.getLayer('cells-fill') && map.getZoom() >= CELL_ZOOM - 0.3) {
      const cell = map.queryRenderedFeatures(e.point, { layers: ['cells-fill'] })[0];
      if (cell) { selectCell(Number(cell.properties.k)); return; }
    }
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

  // tocco lungo (telefono) o tasto destro (PC): scegli cosa segnare in quel punto
  map.on('contextmenu', e => chooseMark(e.lngLat.lat, e.lngLat.lng));
  let pressTimer = 0;
  map.on('touchstart', e => {
    if (e.originalEvent.touches.length !== 1) return;
    const ll = e.lngLat;
    pressTimer = window.setTimeout(() => chooseMark(ll.lat, ll.lng), 650);
  });
  const cancelPress = () => window.clearTimeout(pressTimer);
  map.on('touchend', cancelPress);
  map.on('touchmove', cancelPress);
  map.on('touchcancel', cancelPress);
  map.on('movestart', cancelPress);

  applyBasemap();
  applyReservedVisibility();
}

function applyBasemap() {
  const v = state.basemap;
  map.setLayoutProperty('topo', 'visibility', v === 'topo' ? 'visible' : 'none');
  map.setLayoutProperty('osm', 'visibility', v === 'osm' ? 'visible' : 'none');
  map.setLayoutProperty('sat', 'visibility', v === 'sat' ? 'visible' : 'none');
  map.setLayoutProperty('places', 'visibility', v === 'sat' ? 'visible' : 'none');
  const score = ['coalesce', ['feature-state', 'score'], 0];
  // sul satellite il colore è più trasparente per vedere i boschi sotto
  const op = v === 'sat' ? 0.5 : 0.78;
  const base = ['case', ['>', score, 0], op, 0];
  // con la griglia caricata, avvicinandosi i comuni lasciano il posto alle zone da 1 km (che in "solo meteo" non ci sono).
  // La formula resta sempre un 'interpolate': MapLibre va in errore se cambia tipo mentre la mappa è attiva
  map.setPaintProperty('comuni-fill', 'fill-opacity', expr(['interpolate', ['linear'], ['zoom'], CELL_ZOOM - 1, base, CELL_ZOOM, grid && state.mode !== 'meteo' ? 0 : base]));
  if (map.getLayer('cells-fill')) {
    const cs = ['coalesce', ['feature-state', 'score'], 0];
    map.setPaintProperty('cells-fill', 'fill-opacity', expr(['interpolate', ['linear'], ['zoom'], CELL_ZOOM - 1, 0, CELL_ZOOM, ['case', ['>', cs, 0], v === 'sat' ? 0.5 : 0.62, 0]]));
  }
  map.setPaintProperty('comuni-line', 'line-color', v === 'sat' ? '#fff3d6' : '#5b4a3a');
  map.setPaintProperty('comuni-line', 'line-opacity', v === 'sat' ? 0.8 : 0.55);
  map.setPaintProperty('comuni-sel', 'line-color', v === 'sat' ? '#ffd23f' : '#1f3d2b');
}

function applyReservedVisibility() {
  const vis = state.showReserved ? 'visible' : 'none';
  map.setLayoutProperty('reserved-fill', 'visibility', vis);
  map.setLayoutProperty('reserved-line', 'visibility', vis);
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
  $('#month-today').addEventListener('click', () => { state.monthIdx = todayIdx; state.part = todayPart; refresh(); });
  document.querySelectorAll<HTMLButtonElement>('#parts button').forEach(b =>
    b.addEventListener('click', () => { state.part = Number(b.dataset.part) as Part; refresh(); }));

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
  document.querySelectorAll<HTMLButtonElement>('.mode-toggle button[data-mode]').forEach(b =>
    b.addEventListener('click', () => { state.mode = b.dataset.mode as State['mode']; applyBasemap(); refresh(); }));
  $('#filters-btn').addEventListener('click', () => $('#filters').classList.toggle('open'));
  const basemap = $<HTMLSelectElement>('#basemap');
  basemap.value = state.basemap;
  basemap.addEventListener('change', () => { state.basemap = basemap.value as State['basemap']; applyBasemap(); saveState(); });
  const showRes = $<HTMLInputElement>('#show-reserved');
  showRes.checked = state.showReserved;
  showRes.addEventListener('change', () => { state.showReserved = showRes.checked; applyReservedVisibility(); saveState(); });

  document.querySelectorAll<HTMLButtonElement>('nav button').forEach(b =>
    b.addEventListener('click', () => showTab(b.dataset.tab!)));
  $('#sheet-close').addEventListener('click', closeSheet);
  bindSheetDrag();
  $('#search').addEventListener('input', renderRanking);
  document.querySelectorAll<HTMLButtonElement>('.rank-toggle button').forEach(b =>
    b.addEventListener('click', () => { state.rankBy = b.dataset.rank as State['rankBy']; saveState(); renderRanking(); }));
  $('#find-here').addEventListener('click', addFindAtMyPosition);
  $('#find-map').addEventListener('click', () => startPlacing('find'));
  $('#res-here').addEventListener('click', () => atMyPosition(openReservedForm));
  $('#res-map').addEventListener('click', () => startPlacing('reserved'));
  $('#find-export').addEventListener('click', exportAll);
  $<HTMLInputElement>('#find-import').addEventListener('change', async e => {
    const input = e.target as HTMLInputElement;
    const file = input.files?.[0];
    input.value = '';
    if (!file) return;
    try {
      const n = importAll(JSON.parse(await file.text()) as GeoJSON.FeatureCollection);
      renderFinds();
      alert(n ? `Importati ${n} elementi.` : 'Nessun elemento nuovo da importare.');
    } catch {
      alert('File non valido: serve un GeoJSON esportato da TartufoMap.');
    }
  });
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
/** "metà gennaio 2027" */
const periodLabel = () => `${PART_LABEL[state.part]} ${monthLabel(currentMonth(), true)}`;

/** Raccolta aperta o chiusa in una regione nella fascia scelta: da qui passano mappa, classifiche e schede. */
const seasonCache = new Map<string, SeasonStatus>();
function seasonOf(region: string, sp = currentSpecies()): SeasonStatus {
  const key = `${sp.id}|${region}|${currentMonth()}|${state.part}`;
  let st = seasonCache.get(key);
  if (!st) seasonCache.set(key, st = seasonStatus(sp, region, currentMonth(), state.part));
  return st;
}
const isOpen = (istat: string) => seasonOf(comuneById.get(istat)?.region ?? '').open;

const anyOpen = () => (state.region === 'Tutte' ? REGIONS : [state.region]).some(r => seasonOf(r).open);

/** Punteggio delle zone nel mese scelto, 0 dove la raccolta è chiusa. Aperto o chiuso si calcola una volta per comune. */
function cellValues(gs: GridSpecies, idx: number): (k: number) => number {
  const g = grid!, open = g.comuni.map(isOpen), step = stepOf();
  return k => (idx >= 0 && open[g.c[k]] ? withCurve(cellScore(g, gs, k, idx), step) : 0);
}

/** Curva stagionale della specie nella fascia scelta. */
const stepOf = (sp = currentSpecies()) => curveStep(sp, currentMonth(), state.part);

/** Riga della scheda sul periodo: perché di solito rende di più o di meno, e quanto incide. */
function curveNote(sp: Species): string {
  const step = stepOf(sp);
  if (!step) return '';
  const effect = step.cut ? `${sp.curve!.weak ? 'Fonti deboli: punteggio' : 'Punteggio'} ridotto ${sp.curve!.weak ? 'solo ' : ''}del ${step.cut}%.` : '';
  return `<p class="curve-note">📆 <b>Periodo:</b> ${esc(step.note)} ${effect}</p>`;
}

const NO_DATA = 'Dati di questo mese non ancora scaricati: apri l\'app con la rete.';

/** Avviso con le regioni chiuse e le date di apertura o chiusura vicine; vuoto se è aperto ovunque senza scadenze. */
function seasonBanner(): string {
  const groups = new Map<string, { st: SeasonStatus; regions: string[] }>();
  for (const r of state.region === 'Tutte' ? REGIONS : [state.region]) {
    const st = seasonOf(r), key = `${st.open}|${st.text}`;
    if (!groups.has(key)) groups.set(key, { st, regions: [] });
    groups.get(key)!.regions.push(r);
  }
  const all = [...groups.values()];
  if (all.every(g => g.st.open && !g.st.text)) return '';
  return `<b>${esc(currentSpecies().name)}</b>, ${periodLabel()}: ` + all.map(({ st, regions }) => {
    const names = regions.length > 1 ? `${regions.slice(0, -1).join(', ')} e ${regions[regions.length - 1]}` : regions[0];
    const plural = regions.length > 1 || regions[0] === 'Marche';
    return `${names} ${st.open ? (plural ? 'aperte' : 'aperta') : `<b>${plural ? 'chiuse' : 'chiusa'}</b>`}${st.text ? (st.open ? ' ' : ', ') + (plural ? st.text.replace(/^riapre/, 'riaprono') : st.text) : ''}`;
  }).join('; ') + '.';
}

/** Riquadro della scheda quando la raccolta è chiusa: quando riapre e le date della regione. */
function closedNote(region: string, sp: Species): string {
  const st = seasonOf(region, sp);
  return `<p class="closed-note">🔒 <b>Raccolta chiusa</b> ${region === 'Marche' ? 'nelle' : 'in'} ${esc(region)}${st.text ? `: ${st.text}` : ''}.${sp.legal?.[region] ? ` Date: ${legalText(sp.legal[region], ' e ')}.` : ''}</p>`;
}

function visible(id: string): boolean {
  const p = comuneById.get(id);
  if (!p) return false;
  if (state.region !== 'Tutte' && p.region !== state.region) return false;
  if (state.knownOnly && !scores?.known.includes(id)) return false;
  return true;
}

function saveState() {
  localStorage.setItem('tartufomap.state', JSON.stringify({ ...state, selected: undefined }));
}

async function refresh() {
  saveState();
  const sp = currentSpecies();
  document.querySelectorAll<HTMLElement>('.chip').forEach(c => c.classList.toggle('on', c.dataset.id === sp.id));
  const mKey = currentMonth();
  const future = state.monthIdx > todayIdx;
  $<HTMLInputElement>('#month').value = String(state.monthIdx);
  const [y, mo] = mKey.split('-').map(Number);
  document.querySelectorAll<HTMLButtonElement>('#parts button').forEach(b => {
    const p = Number(b.dataset.part) as Part;
    b.classList.toggle('on', p === state.part);
    b.setAttribute('aria-pressed', String(p === state.part));
    b.querySelector('small')!.textContent = partRange(y, mo, p).join('–');
  });
  $('#month-label').innerHTML = `${monthLabel(mKey, true)}${state.monthIdx === todayIdx && state.part === todayPart ? ' <small>oggi</small>' : future ? ' <small class="est">stima</small>' : ''}`;
  $('#filters-btn').classList.toggle('active', state.region !== 'Tutte' || state.knownOnly || state.minScore > 0);

  const loaded = await getJson<ScoresFile>(`data/scores/${sp.id}.json`);
  if (sp.id !== state.species) return; // nel frattempo è stata scelta un'altra specie
  scores = loaded;
  const idx = scores.months.indexOf(mKey);
  for (const f of comuni.features) {
    const id = f.properties.id;
    const v = idx >= 0 ? valueOf(id, idx) : 0;
    const show = visible(id) && v >= Math.max(1, state.minScore);
    map.setFeatureState({ source: 'comuni', id }, { score: show ? v : 0 });
  }
  map.setFilter('comuni-line', state.region === 'Tutte' ? null : ['==', ['get', 'region'], state.region]);

  const banner = $('#banner');
  const open = anyOpen(), missing = scores.key.periods[idx] == null;
  const notes = [seasonBanner(), open && missing ? NO_DATA : future && open ? 'Mese futuro: punteggio <b>stimato</b> da previsioni e medie storiche.' : ''].filter(Boolean);
  banner.innerHTML = notes.join('<br>');
  banner.hidden = !notes.length;

  document.querySelectorAll<HTMLButtonElement>('.mode-toggle button[data-mode]').forEach(b => b.classList.toggle('on', b.dataset.mode === state.mode));
  renderLegend();
  await refreshCells();
  renderRanking();
  if (selectedCell !== null) renderCellSheet(selectedCell);
  else if (state.selected) renderSheet(state.selected);
}

// --- griglia da ~1 km ---
async function initGrid() {
  try {
    grid = await loadGrid();
  } catch {
    return; // griglia non ancora pubblicata
  }
  const before = 'comuni-line';
  map.addSource('cells', { type: 'geojson', data: cellsGeoJson(grid) });
  const cs = ['coalesce', ['feature-state', 'score'], 0];
  map.addLayer({
    id: 'cells-fill', type: 'fill', source: 'cells', minzoom: CELL_ZOOM - 1,
    paint: { 'fill-color': expr(['interpolate', ['linear'], cs, 0, SCALE[0][1], ...SCALE.flat()]), 'fill-opacity': 0 },
  }, before);
  map.addLayer({
    id: 'cells-line', type: 'line', source: 'cells', minzoom: 11.5,
    paint: { 'line-color': '#5b4a3a', 'line-width': 0.4, 'line-opacity': 0.35 },
  }, before);
  map.addLayer({
    id: 'cells-sel', type: 'line', source: 'cells', filter: ['==', ['get', 'k'], -1],
    paint: { 'line-color': '#1f3d2b', 'line-width': 3 },
  });
  applyBasemap();
  await refreshCells();
  renderRanking();
}

async function currentGridSpecies(): Promise<GridSpecies | null> {
  if (!grid) return null;
  const id = state.species;
  if (gridSpecies.get(id)?.v !== grid.v || !gridSpecies.has(id)) {
    gridSpecies.delete(id);
    try {
      let gs = await loadGridSpecies(id);
      // Dopo un aggiornamento dei dati uno dei due file può arrivare dalla cache: insieme darebbero il meteo di un'altra zona.
      if (gs.v !== grid.v && grid.v) gs = await loadGridSpecies(id, grid.v);
      if (gs.v !== grid.v) {
        const fresh = await loadGrid(gs.v);
        if (fresh.v !== gs.v || fresh.n !== grid.n) return null;
        grid = fresh;
        gridSpecies.clear();
      }
      gridSpecies.set(id, gs);
    } catch { return null; }
  }
  return gridSpecies.get(id)!;
}

function cellVisible(k: number): boolean {
  return visible(grid!.comuni[grid!.c[k]]);
}

async function refreshCells() {
  const gs = await currentGridSpecies();
  // l'ultimo controllo: nel frattempo può essere stata scelta un'altra specie
  if (!grid || !gs || !scores || !map.getSource('cells') || gs !== gridSpecies.get(state.species)) return;
  const value = cellValues(gs, scores.months.indexOf(currentMonth()));
  for (let k = 0; k < grid.n; k++) {
    // in modalità "solo meteo" le zone non aggiungono informazioni: si vedono i comuni
    const v = state.mode === 'meteo' ? 0 : value(k);
    map.setFeatureState({ source: 'cells', id: k }, { score: cellVisible(k) && v >= Math.max(1, state.minScore) ? v : 0 });
  }
}

async function selectCell(k: number, fly = false) {
  if (!grid) return;
  selectedCell = k;
  state.selected = grid.comuni[grid.c[k]];
  map.setFilter('comuni-sel', ['==', ['get', 'id'], '']);
  map.setFilter('cells-sel', ['==', ['get', 'k'], k]);
  if (fly) {
    const [w, s, e, n] = cellBounds(grid, k);
    map.flyTo({ center: [(w + e) / 2, (s + n) / 2], zoom: Math.max(map.getZoom(), 13) });
  }
  await renderCellSheet(k);
}

/** Ripartizione dell'esposizione della zona, con il versante prevalente in grassetto. */
function aspectTxt(d: { su: number; no: number; fl: number; ea?: number; we?: number }): string {
  const parts: [string, number][] = [
    ['sud (al sole)', d.su], ['est', d.ea ?? 0], ['ovest', d.we ?? 0], ['nord (fresco)', d.no], ['pianeggiante', d.fl],
  ];
  const rest = Math.max(0, 1 - parts.reduce((a, [, v]) => a + v, 0));
  if (rest >= 0.05) parts.push(['pendenza lieve', rest]);
  const top = parts.reduce((a, b) => (b[1] > a[1] ? b : a));
  return parts.filter(([, v]) => v >= 0.05).sort((a, b) => b[1] - a[1])
    .map(([l, v]) => (l === top[0] ? `<b>${l} ${Math.round(v * 100)}%</b>` : `${l} ${Math.round(v * 100)}%`)).join(', ');
}

/** Fattore esposizione/acqua della specie, come nella pipeline. */
/** Come ScoringEngine.Topo: acqua piena dal 30% vicino a torrenti; fossi minori (im) valgono al massimo 0,7. */
function topoFactor(sp: Species, d: { su: number; no: number; fl: number; wa: number; im?: number }): number {
  const v: Record<string, number> = {
    water: Math.min(1, Math.max(d.wa / 0.3, 0.7 * Math.min(1, (d.im ?? 0) / 0.1))),
    sunny: Math.min(1, d.su / 0.5), north: Math.min(1, d.no / 0.5), flat: Math.min(1, d.fl / 0.5),
  };
  let f = 1;
  for (const [k, w] of Object.entries(sp.topo ?? {})) f *= 1 - w + w * (v[k] ?? 1);
  return f;
}

/** Come ScoringEngine.Trapezoid. */
function trapezoid(v: number, r: Species['altitude']): number {
  if (v < r.min || v > r.max) return 0;
  if (v < r.optLo) return r.optLo === r.min ? 1 : (v - r.min) / (r.optLo - r.min);
  if (v > r.optHi) return r.max === r.optHi ? 1 : (r.max - v) / (r.max - r.optHi);
  return 1;
}

/** Sezioni a tendina della scheda: quali sono aperte, ricordate tra una zona e l'altra. */
const openSections: Record<string, boolean> = { dove: true, migliori: true, ...JSON.parse(localStorage.getItem('tartufomap.sections') ?? '{}') };

/** Sezione a tendina: titolo sempre visibile con freccia, contenuto apribile. `info` = riassunto accanto al titolo. */
function section(id: string, icon: string, title: string, info: string, html: string): string {
  return `<details class="sec" data-sec="${id}"${openSections[id] ? ' open' : ''}>
    <summary><span aria-hidden="true">${icon}</span><h3>${title}</h3>${info ? `<small>${info}</small>` : ''}</summary>
    <div class="sec-body">${html}</div></details>`;
}

/** Scadenza vicina, sotto il punteggio: "raccolta fino al 15 gennaio". */
const openNote = (st: SeasonStatus) => (st.open && st.text ? `<br><span class="season-note">📅 raccolta ${st.text}</span>` : '');

function goBtn(lat: number, lon: number, label: string): string {
  return `<div class="btn-row"><a class="btn primary" href="https://www.google.com/maps/dir/?api=1&destination=${lat.toFixed(5)},${lon.toFixed(5)}" target="_blank" rel="noopener">${label}</a></div>`;
}

/** Senza un punto migliore si va al centro della zona. */
function centerBtn(k: number): string {
  const [w, s, e, n] = cellBounds(grid!, k);
  return goBtn((s + n) / 2, (w + e) / 2, '🧭 Portami al punto') + '<p class="muted small">Porta al centro della zona.</p>';
}

async function renderCellSheet(k: number) {
  if (!grid) return;
  $('#sheet').classList.add('open');
  const body = $('#sheet-body');
  body.innerHTML = '<p class="muted">Carico…</p>';
  const istat = grid.comuni[grid.c[k]];
  const [details, d, gs] = await Promise.all([loadCellDetails(istat), getJson<ComuneDetail>(`data/detail/${istat}.json`), currentGridSpecies()]);
  if (selectedCell !== k || !gs || !scores) return;
  const cd = details.find(x => x.k === k)!;
  const sp = currentSpecies();
  const mKey = currentMonth();
  const idx = scores.months.indexOf(mKey);
  const v = cellValues(gs, idx)(k);
  const w = gs.weather[gs.wcells[grid.w[k]]]?.[idx] ?? 0;
  const st = seasonOf(d.region, sp);
  const m = st.open && scores.key.periods[idx] != null ? d.species[sp.id]?.months[mKey] : undefined;
  const inSeason = !!m;
  const [cw, cs2, ce, cn] = cellBounds(grid, k);
  const lat = (cs2 + cn) / 2, lon = (cw + ce) / 2;
  const pct = (x: number) => `${Math.round(x * 100)}%`;

  const alt = cd.e.reduce((a, e) => a + trapezoid(e, sp.altitude), 0) / cd.e.length;
  const lc = cd.lc ?? d.landCover ?? null;
  const cover = lc ? Math.min(1, Object.entries(sp.hostClasses).reduce((a, [c, wt]) => a + (lc[c] ?? 0) * wt, 0) / (sp.fullCover ?? 0.35)) * treeFactor(cd.tr ?? d.trees, sp) : 0.6 * treeFactor(cd.tr ?? d.trees, sp);
  const free = usable(lc);
  const so = cd.so ?? d.soil ?? null;
  const chem = cd.ch ?? d.soilChem ?? null;
  const soil = soilScore(so, chem, sp);
  const topo = topoFactor(sp, cd);
  const known = scores.known.includes(istat);
  const kShare = knownShare(grid, k, new Set(scores.known), new Set(scores.vocation));
  const kFactor = 0.9 + 0.1 * kShare;
  // temperature: la scheda del comune è alla sua quota media, la zona alla sua (−0,55 °C ogni 100 m)
  const dT = Math.round((cd.e[1] - d.elev.mean) / 100) * -0.55;
  // comuni grandi: la zona ha la pioggia delle stazioni vicine a lei; ultimi 12 mesi interi
  const zoneRain = cd.r?.from === d.weather.months[0] && cd.r.mm.length === d.weather.months.length ? cd.r : undefined;
  const dR = zoneRain ? rainGap(d.weather.months, d.weather.rain, zoneRain.mm, meta.months[todayIdx]) : 0;
  const zoneWeather = zoneRain ? { ...d, weather: { ...d.weather, rain: zoneRain.mm, normalRain: zoneRain.normal } } : d;
  const hosts = lc ? Object.entries(sp.hostClasses).map(([c]) => [c, lc[c] ?? 0] as const).filter(([, f]) => f >= 0.02).sort((a, b) => b[1] - a[1]) : [];
  const row = (c: string, title: string, txt: string, val: number) => `<li class="${c}"><span class="ico">${ico(c)}</span><div><b>${title}</b><br>${txt}</div><span class="pct">${pct(val)}</span></li>`;
  const topoWanted = Object.keys(sp.topo ?? {}).map(t => ({ water: 'vicino a fossi e torrenti', sunny: 'versanti al sole', north: 'versanti freschi a nord', flat: 'zone pianeggianti' })[t]).filter(Boolean).join(', ');

  body.innerHTML = `
    <header class="sheet-head">
      <h2>Zona ${esc(cellName(grid, k, d.name))}</h2>
      <p class="muted">cella di circa 1 km · comune di ${esc(d.name)} (${d.prov}) · quota ${cd.e[0]}–${cd.e[2]} m</p>
    </header>
    <section class="score-box">
      <div class="big" style="--c:${scoreColor(v)};color:${scoreInk(v)}">${inSeason ? v : '–'}</div>
      <div><b>${esc(sp.name)}</b> · ${periodLabel()}<br>${inSeason ? `Probabilità <b>${scoreWord(v)}</b>` : st.open ? NO_DATA : '<b>Raccolta chiusa</b>'}${openNote(st)}
        ${m ? `<br><span class="rel-badge ${RELIABILITY[m.rel].cls}">affidabilità ${RELIABILITY[m.rel].label}</span>` : ''}</div>
    </section>
    ${st.open ? (m ? curveNote(sp) : '') : closedNote(d.region, sp)}
    ${section('dove', '📍', 'Dove andare', '', inSeason ? '<div id="micro-box"><p class="muted">Calcolo versanti e valloni…</p></div>' : centerBtn(k))}
    ${inSeason ? section('zona', '⛰️', 'Zona', 'quota, bosco, terreno, esposizione', `<ul class="why">
      ${row(cls(alt, 0.6, 0.3), 'Quota', `quota adatta sul ${pct(alt)} della zona (ideale ${sp.altitude.optLo}–${sp.altitude.optHi} m)`, alt)}
      ${row(cls(cover, 0.6, 0.3), 'Bosco', (hosts.length ? 'adatti alla specie: ' + hosts.map(([c, f]) => `${CLC_LABEL[c] ?? c} ${pct(f)}`).join(', ') : 'nessun bosco adatto alla specie in questa zona') + (hosts.length ? treeText(cd.tr ?? d.trees, sp, !cd.tr) : '') + (free < 0.9 ? `<br><small class="muted">${pct(1 - free)} della zona è città, acqua o roccia: lì niente tartufi</small>` : ''), cover)}
      ${row(cls(soil, 0.6, 0.3), 'Terreno', so ? Object.entries(so).filter(([, f]) => f >= 0.05).map(([c, f]) => { const wt = sp.soilClasses?.[c] ?? 0; return `<span class="soil-${wt >= 0.7 ? 'ok' : wt >= 0.4 ? 'mid' : 'ko'}">${SOIL_LABEL[c] ?? c} ${pct(f)}</span>`; }).join(', ') + chemText(chem, sp) : 'non disponibile', soil)}
      ${row(cls(topo, 0.85, 0.7), 'Esposizione e acqua', `esposizione: ${aspectTxt(cd)} · pendenza media ${cd.sl}° · vicino a corsi d'acqua ${pct(cd.wa)}${cd.im ? ` · fossi e vallecole ${pct(cd.im)}` : ''}${topoWanted ? `<br><small class="muted">la specie preferisce: ${topoWanted}</small>` : ''}`, topo)}
    </ul>
    <p class="muted small"><b>Habitat ${esc(sp.name.toLowerCase())}:</b> ${esc(sp.hosts)}. Suolo: ${esc(sp.soil)}.</p>
    <p class="muted small">Coordinate centro zona: ${lat.toFixed(5)}, ${lon.toFixed(5)}</p>`) : ''}
    ${section('meteo', '🌧️', 'Meteo', inSeason ? `favorevole al ${w}%` : 'pioggia mensile', `${liveLine(istat, d)}${weatherOrigin(d)}${inSeason ? `
    ${Math.abs(dT) >= 0.6 ? `<p class="muted small">Le temperature qui sotto sono alla quota media del comune (${d.elev.mean} m); questa zona (${cd.e[1]} m) è circa ${Math.abs(dT).toFixed(1).replace('.', ',')} °C più ${dT < 0 ? 'fresca' : 'calda'}, e il punteggio meteo ne tiene conto.</p>` : ''}
    ${zoneRain ? `<p class="muted small"><b>Questa zona ha la sua pioggia</b>, dai pluviometri più vicini a lei${Math.abs(dR) >= 5 ? ` (${dR > 0 ? '+' : '−'}${Math.abs(dR)}% negli ultimi 12 mesi rispetto al centro del comune)` : ''}: qui il meteo è favorevole al <b>${w}%</b>, per il comune al ${Math.round(m!.w * 100)}%. Le condizioni qui sotto sono quelle del comune.</p>` : ''}
    <ul class="why">${weatherRows(m)}</ul>` : ''}
    <h3>Pioggia mensile${zoneRain ? ' in questa zona' : ''}</h3>
    ${rainChart(zoneWeather, mKey)}`)}
    ${section('comune', '🏘️', `Comune di ${esc(d.name)}`, known ? knownBadge(istat) : '', `<p class="muted small">${d.prov} · ${d.region} · quota ${d.elev.min}–${d.elev.max} m</p>
    <ul class="why">${row(kFactor >= 0.99 ? 'ok' : 'mid', 'Zona tartufigena', knownText(known, d.species[sp.id], true) + (kFactor >= 0.99 ? '' : kShare > 0 ? `. ${known ? d.species[sp.id]?.vocation ? 'La carta non dice se il tartufo c\'è' : 'Vicino ci sono comuni fuori dagli elenchi, o dove è noto solo il terreno adatto' : 'È al confine con comuni che ci sono'}: punteggio della zona ridotto ${of(Math.max(1, Math.round((1 - kFactor) * 100)))}%` : '. Punteggio ridotto del 10%'), kFactor)}</ul>
    ${reservedNote(istat)}
    ${bestZonesHtml(istat, d.name, k)}`)}
    ${section('specie', '🍄', 'Altre specie', periodLabel(), `<p class="muted small">Punteggio del comune in questo periodo. Tocca una specie per vederla sulla mappa.</p>
    <div class="minis">${speciesMinis(d, sp, mKey)}</div>`)}`;
  bindSheet(body);
  if (inSeason) showMicro(k, sp);
  else clearMicro();
}

let microMarker: maplibregl.Marker | null = null;

function clearMicro() {
  microMarker?.remove();
  microMarker = null;
  if (map.getLayer('micro')) map.removeLayer('micro');
  if (map.getSource('micro')) map.removeSource('micro');
}

/** Colora i punti della zona adatti alla specie per morfologia e indica il punto migliore. */
async function showMicro(k: number, sp: Species) {
  if (!grid) return;
  let r;
  try {
    r = await computeMicro(cellBounds(grid, k), sp.id);
  } catch {
    const box = document.querySelector('#micro-box');
    if (selectedCell === k && box) box.innerHTML = `<p class="muted">Forma del terreno non disponibile: il punto migliore non si può calcolare.</p>${centerBtn(k)}`;
    return;
  }
  if (selectedCell !== k || state.species !== sp.id || !isOpen(grid.comuni[grid.c[k]])) return;
  clearMicro();
  map.addSource('micro', { type: 'image', url: r.canvas.toDataURL(), coordinates: r.coordinates });
  map.addLayer({ id: 'micro', type: 'raster', source: 'micro', paint: { 'raster-opacity': 0.85, 'raster-resampling': 'linear', 'raster-fade-duration': 0 } },
    map.getLayer('cells-sel') ? 'cells-sel' : undefined);
  if (r.best) {
    const el = document.createElement('div');
    el.className = 'micro-pin';
    el.textContent = '📍';
    el.title = 'Punto migliore della zona';
    microMarker = new maplibregl.Marker({ element: el, anchor: 'bottom' }).setLngLat([r.best.lon, r.best.lat]).addTo(map);
  }
  const box = document.querySelector('#micro-box');
  if (!box) return;
  const pct = Math.round(r.share * 100);
  box.innerHTML = r.where
    ? `<p>Per il <b>${esc(sp.name.toLowerCase().replace('tartufo ', ''))}</b> i punti più adatti sono <b>${esc(r.where)}</b>
        (<span class="micro-swatch"></span> in verde sulla mappa, ${pct}% della zona).</p>
       ${r.best ? goBtn(r.best.lat, r.best.lon, '📍 Portami al punto migliore') : centerBtn(k)}
       <p class="muted small">La specie preferisce: ${esc(MICRO_WANTS[sp.id] ?? '')}. Calcolo sulla forma del terreno (pixel di circa 30 m): controlla sul satellite che lì ci sia il bosco adatto.</p>`
    : `<p class="muted">In questa zona la forma del terreno non ha punti particolarmente adatti alla specie (${esc(MICRO_WANTS[sp.id] ?? '')}).</p>${centerBtn(k)}`;
}

/** Le zone migliori di un comune (per la scheda del comune). */
function bestCellsOf(istat: string, n: number): { k: number; v: number }[] {
  const gs = gridSpecies.get(state.species);
  if (!grid || !gs || !scores) return [];
  const idx = scores.months.indexOf(currentMonth());
  const value = cellValues(gs, idx);
  const ci = grid.comuni.indexOf(istat);
  const out: { k: number; v: number }[] = [];
  for (let k = 0; k < grid.n; k++) if (grid.c[k] === ci) out.push({ k, v: value(k) });
  return out.sort((a, b) => b.v - a.v).slice(0, n).filter(x => x.v > 0);
}

function valueOf(id: string, idx: number): number {
  if (!scores || !isOpen(id)) return 0;
  return state.mode === 'meteo' ? scores.weather[id]?.[idx] ?? 0 : withCurve(scores.scores[id]?.[idx] ?? 0, stepOf());
}

function renderLegend() {
  const grad = SCALE.map(([v, c]) => `${c} ${v}%`).join(',');
  $('#legend').innerHTML = `<div class="grad" style="background:linear-gradient(90deg,${grad})"></div>
    <div class="grad-labels"><span>bassa</span><span>${state.mode === 'meteo' ? 'meteo favorevole' : 'probabilità'}</span><span>alta</span></div>`;
}

function renderRanking() {
  if (!scores) return;
  document.querySelectorAll<HTMLButtonElement>('.rank-toggle button').forEach(b => b.classList.toggle('on', b.dataset.rank === state.rankBy));
  (document.querySelector('.rank-toggle') as HTMLElement | null)?.toggleAttribute('hidden', !grid || state.mode === 'meteo');
  if (state.rankBy === 'zone' && grid && state.mode !== 'meteo' && gridSpecies.has(state.species)) { renderZoneRanking(); return; }
  const q = $<HTMLInputElement>('#search').value.trim().toLowerCase();
  const idx = scores.months.indexOf(currentMonth());
  const rows = comuni.features
    .map(f => f.properties)
    .filter(p => visible(p.id) && (q ? p.name.toLowerCase().includes(q) : isOpen(p.id) && valueOf(p.id, idx) >= state.minScore))
    .map(p => isOpen(p.id)
      ? { p, v: valueOf(p.id, idx), rain: scores!.key.rain[p.id]?.[idx] ?? -1, rel: scores!.rel[p.id]?.[idx] ?? '-' }
      : { p, v: 0, rain: -1, rel: '-' })
    .sort((a, b) => b.v - a.v || (state.mode === 'meteo' ? b.rain - a.rain : 0) || a.p.name.localeCompare(b.p.name))
    .slice(0, q ? 100 : 40);
  const sp = currentSpecies();
  $('#ranking-title').textContent = `${sp.name} · ${periodLabel()}`;
  const period = scores.key.periods[idx];
  const keyLabel = scores.key.labels?.[idx] ?? scores.key.label;
  const keyOpt = scores.key.labels ? scores.key.opts?.[idx] ?? null : scores.key.opt;
  const season = seasonBanner();
  $('#ranking-sub').innerHTML = (season ? season + '<br>' : '') + (state.mode === 'meteo'
    ? (period ? `Ordinati per meteo favorevole. Pioggia decisiva: <b>${esc(keyLabel)}</b> (${esc(period)})${keyOpt ? `, ottimale ≥ ${keyOpt} mm` : ''}.` : 'Fuori stagione in questo mese.')
    : 'Ordinati per probabilità complessiva (habitat × meteo × periodo).');
  $('#ranking').innerHTML = rows.length
    ? rows.map((r, i) => `<li data-id="${r.p.id}" tabindex="0">
        <span class="rank">${i + 1}</span>
        <span class="name">${esc(r.p.name)} <small>${r.p.prov} · ${r.p.region}${scores!.known.includes(r.p.id) ? ` · <b class="known">${knownBadge(r.p.id)}</b>` : ''}</small>
          ${r.rain >= 0 ? `<small class="rain ${keyOpt && r.rain >= keyOpt ? 'good' : ''}">💧 ${r.rain} mm ${esc(period ?? '')}${keyOpt && r.rain >= keyOpt ? ' ✓' : ''}</small>` : ''}</span>
        <span class="score" style="--c:${scoreColor(r.v)};color:${scoreInk(r.v)}">${r.v > 0 ? r.v : '–'}</span>
        ${r.rel !== '-' ? `<span class="rel ${RELIABILITY[r.rel].cls}" title="affidabilità ${RELIABILITY[r.rel].label}">${RELIABILITY[r.rel].label}</span>` : ''}
      </li>`).join('')
    : `<li class="empty">${!anyOpen() && !q ? 'Raccolta chiusa in questo periodo.' : 'Nessun comune con questi filtri.'}</li>`;
  $('#ranking').querySelectorAll<HTMLLIElement>('li[data-id]').forEach(li =>
    li.addEventListener('click', () => { showTab('map'); selectComune(li.dataset.id!, true); }));
}

function renderZoneRanking() {
  const gs = gridSpecies.get(state.species)!;
  const g = grid!;
  const q = $<HTMLInputElement>('#search').value.trim().toLowerCase();
  const idx = scores!.months.indexOf(currentMonth());
  const value = cellValues(gs, idx);
  const nameOf = (k: number) => comuneById.get(g.comuni[g.c[k]])?.name ?? '';
  const rows: { k: number; v: number }[] = [];
  for (let k = 0; k < g.n; k++) {
    if (!cellVisible(k)) continue;
    if (q && !nameOf(k).toLowerCase().includes(q) && !(g.loc[k] !== 65535 && g.names[g.loc[k]].toLowerCase().includes(q))) continue;
    const v = value(k);
    if (v > 0 && (q || v >= state.minScore)) rows.push({ k, v });
  }
  rows.sort((a, b) => b.v - a.v);
  const top = rows.slice(0, q ? 100 : 50);
  const sp = currentSpecies();
  $('#ranking-title').textContent = `${sp.name} · ${periodLabel()}`;
  const season = seasonBanner();
  $('#ranking-sub').innerHTML = (season ? season + '<br>' : '') + 'Le zone di circa 1 km con la probabilità più alta (quota, bosco, terreno, esposizione e acqua della zona × meteo × periodo).';
  $('#ranking').innerHTML = top.length
    ? top.map((r, i) => {
        const p = comuneById.get(g.comuni[g.c[r.k]])!;
        return `<li data-k="${r.k}" tabindex="0"><span class="rank">${i + 1}</span>
          <span class="name">${esc(cellName(g, r.k, p.name))} <small>${p.prov} · ${p.region}</small></span>
          <span class="score" style="--c:${scoreColor(r.v)};color:${scoreInk(r.v)}">${r.v}</span></li>`;
      }).join('')
    : '<li class="empty">Nessuna zona con questi filtri, o raccolta chiusa.</li>';
  $('#ranking').querySelectorAll<HTMLLIElement>('li[data-k]').forEach(li =>
    li.addEventListener('click', () => { showTab('map'); selectCell(Number(li.dataset.k), true); }));
}

async function selectComune(id: string, fly = false) {
  selectedCell = null;
  clearMicro();
  if (map.getLayer('cells-sel')) map.setFilter('cells-sel', ['==', ['get', 'k'], -1]);
  state.selected = id;
  map.setFilter('comuni-sel', ['==', ['get', 'id'], id]);
  await renderSheet(id);
  if (fly) {
    const d = await getJson<ComuneDetail>(`data/detail/${id}.json`);
    map.flyTo({ center: [d.lon, d.lat], zoom: Math.max(map.getZoom(), 10) });
  }
}

/** Altezza della scheda abbassata che resta visibile (maniglia e titolo). */
const SHEET_PEEK = 92;

function setSheetCollapsed(c: boolean) {
  const sh = $('#sheet');
  sh.classList.toggle('collapsed', c);
  $('#sheet-min').setAttribute('aria-label', c ? 'Alza la scheda' : 'Abbassa la scheda');
  if (c) sh.scrollTop = 0;
}

/** Scheda trascinabile: giù col dito per vedere la mappa (resta un bordino col titolo), su per rialzarla. */
function bindSheetDrag() {
  const sh = $('#sheet');
  let y0 = 0, dy = 0, dragging = false, fromCollapsed = false;
  $('#sheet-min').addEventListener('click', e => { e.stopPropagation(); setSheetCollapsed(!sh.classList.contains('collapsed')); });
  sh.addEventListener('touchstart', e => {
    if (window.innerWidth >= 900 || (e.target as HTMLElement).closest('button, a, input, select, summary')) { dragging = false; return; }
    y0 = e.touches[0].clientY;
    dy = 0;
    fromCollapsed = sh.classList.contains('collapsed');
    dragging = fromCollapsed || sh.scrollTop <= 0;
  }, { passive: true });
  sh.addEventListener('touchmove', e => {
    if (!dragging) return;
    dy = e.touches[0].clientY - y0;
    // scheda aperta e dito verso l'alto: è il normale scorrimento del contenuto
    if (!fromCollapsed && dy < 0) { dragging = false; sh.style.transition = ''; sh.style.transform = ''; return; }
    if (e.cancelable) e.preventDefault();
    sh.style.transition = 'none';
    const base = fromCollapsed ? sh.offsetHeight - SHEET_PEEK : 0;
    sh.style.transform = `translateY(${Math.min(sh.offsetHeight - SHEET_PEEK, Math.max(0, base + dy))}px)`;
  }, { passive: false });
  const end = () => {
    if (!dragging) return;
    dragging = false;
    sh.style.transition = '';
    sh.style.transform = '';
    if (!fromCollapsed && dy > 60) setSheetCollapsed(true);
    else if (fromCollapsed && dy < -30) setSheetCollapsed(false);
  };
  sh.addEventListener('touchend', end);
  sh.addEventListener('touchcancel', end);
  // un tocco sul bordino della scheda abbassata la rialza
  sh.addEventListener('click', e => {
    if (sh.classList.contains('collapsed') && !(e.target as HTMLElement).closest('#sheet-close, #sheet-min')) {
      e.preventDefault();
      setSheetCollapsed(false);
    }
  }, true);
}

function closeSheet() {
  setSheetCollapsed(false);
  state.selected = null;
  selectedCell = null;
  clearMicro();
  if (map.getLayer('cells-sel')) map.setFilter('cells-sel', ['==', ['get', 'k'], -1]);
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
  const st = seasonOf(d.region, sp);
  const m = st.open ? sd?.months[mKey] : undefined;
  const v = withCurve(m?.s ?? 0, stepOf(sp));
  const h = sd.habitat;

  const others = speciesMinis(d, sp, mKey);
  const hc = cls(h.score, 0.5, 0.25);
  const windows = weatherRows(m);
  const best = bestZonesList(id, d.name);

  body.innerHTML = `
    <header class="sheet-head">
      <h2>${esc(d.name)}</h2>
      <p class="muted">${d.prov} · ${d.region} · quota ${d.elev.min}–${d.elev.max} m (media ${d.elev.mean})</p>
    </header>
    <section class="score-box">
      <div class="big" style="--c:${scoreColor(v)};color:${scoreInk(v)}">${m ? v : '–'}</div>
      <div>
        <b>${esc(sp.name)}</b> · ${periodLabel()}<br>
        ${m ? `Probabilità <b>${scoreWord(v)}</b>` : st.open ? NO_DATA : '<b>Raccolta chiusa</b>'}${openNote(st)}
        ${m ? `<br><span class="rel-badge ${RELIABILITY[m.rel].cls}">affidabilità ${RELIABILITY[m.rel].label}</span>` : ''}
      </div>
    </section>
    ${st.open ? (m ? curveNote(sp) : '') : closedNote(d.region, sp)}
    ${reservedNote(id)}
    ${best ? section('migliori', '📍', 'Zone migliori', 'quadrati da circa 1 km', best) : ''}
    ${m ? section('zona', '⛰️', 'Territorio', 'quota, bosco, terreno', `<ul class="why">
      <li class="${hc}"><span class="ico">${ico(hc)}</span>
        <div><b>Habitat complessivo</b><br>quota adatta sul ${Math.round(h.altitude * 100)}% del territorio (ideale ${sp.altitude.optLo}–${sp.altitude.optHi} m)
        · ${knownText(h.known, sd)}</div>
        <span class="pct">${Math.round(h.score * 100)}%</span></li>
      ${habitatRows(d, sp, h)}
    </ul>
    <p class="muted small"><b>Habitat ${esc(sp.name.toLowerCase())}:</b> ${esc(sp.hosts)}. Suolo: ${esc(sp.soil)}.</p>`) : ''}
    ${section('meteo', '🌧️', 'Meteo', m ? `favorevole al ${Math.round(m.w * 100)}%` : 'pioggia mensile', `${liveLine(id, d)}${weatherOrigin(d)}
    ${m ? `<ul class="why">${windows}</ul>` : ''}
    <h3>Pioggia mensile</h3>
    ${rainChart(d, mKey)}`)}
    ${section('specie', '🍄', 'Altre specie', periodLabel(), `<p class="muted small">Punteggio del comune in questo periodo. Tocca una specie per vederla sulla mappa.</p>
    <div class="minis">${others}</div>`)}`;
  bindSheet(body);
}

const TREE_LABEL: Record<string, string> = {
  roverella: 'roverella', cerro: 'cerro', leccio: 'leccio', sughera: 'sughera', carpini: 'carpini, orniello e aceri', castagno: 'castagno', faggio: 'faggio',
  ripariale: 'pioppi, salici e ontani', pini: 'pini mediterranei', conifere: 'altre conifere', esotiche: 'robinia, ailanto e olmi', piantagioni: 'piantagioni', misti: 'boschi misti di forra',
};

/** Quali alberi ci sono nei boschi, colorati secondo la specie. fromComune = la zona ha pochissimo bosco, vale la media del comune. */
function treeText(trees: Record<string, number> | null | undefined, sp: Species, fromComune = false): string {
  if (!trees || !sp.trees) return '';
  return `<br>alberi${fromComune ? ' (media dei boschi del comune)' : ''}: ${Object.entries(trees).filter(([, f]) => f >= 0.05).map(([t, f]) => {
    const w = sp.trees![t] ?? 0;
    return `<span class="soil-${w >= 0.9 ? 'ok' : w >= 0.5 ? 'mid' : 'ko'}">${TREE_LABEL[t] ?? t} ${Math.round(f * 100)}%</span>`;
  }).join(', ')}`;
}

const CHEM_LABEL: Record<string, string> = { calcareo: 'calcareo', pococalcare: 'poco calcareo', neutro: 'senza calcare', subacido: 'leggermente acido', acido: 'acido' };

/** Calcare e pH del suolo (Toscana), colorati secondo la specie; niente per le specie senza fonti. */
function chemText(chem: Record<string, number> | null | undefined, sp: Species): string {
  if (!chem || !sp.soilChem) return '';
  return `<br>calcare e pH: ${Object.entries(chem).filter(([, f]) => f >= 0.05).map(([c, f]) => {
    const w = sp.soilChem![c] ?? 0;
    return `<span class="soil-${w >= 0.7 ? 'ok' : w >= 0.4 ? 'mid' : 'ko'}">${CHEM_LABEL[c] ?? c} ${Math.round(f * 100)}%</span>`;
  }).join(', ')}`;
}

const knownBadge = (istat: string) => (scores?.vocation?.includes(istat) ? 'terreno adatto' : 'zona nota');

/** del 5, dell'8. */
const of = (n: number) => (n === 1 || n === 8 || n === 11 || (n >= 80 && n < 90) ? `dell'${n}` : `del ${n}`);

/** Zona tartufigena sì o no, con la fonte. */
function knownText(known: boolean, s?: ComuneDetail['species'][string], zone = false): string {
  const by = s?.knownBy?.length ? `, fonte: ${s.knownBy.map(esc).join('; ')}` : '';
  return known
    ? s?.vocation ? `<b class="known">terreno adatto</b> a questa specie, presenza non accertata${zone ? '' : ' (−5%)'}${by}` : `<b class="known">zona tartufigena nota</b>${by}`
    : 'non è negli elenchi delle zone tartufigene, che però sono parziali';
}

type MonthDetail = ComuneDetail['species'][string]['months'][string];

/** Riga della pioggia di oggi: si riempie dopo, dalle stazioni in diretta (Umbria, Marche e comuni toscani vicini). */
function liveLine(istat: string, d: ComuneDetail): string {
  return /Umbria|Marche/.test(d.rainStations?.by ?? '') ? `<p class="live" data-live="${istat}" data-lat="${d.lat}" data-lon="${d.lon}">Leggo le stazioni in diretta…</p>` : '';
}

const mm = (v: number) => `${v.toFixed(1).replace('.', ',')} mm`;

async function fillLive(p: HTMLElement) {
  p.dataset.asked = '1';
  try {
    const r = await fetchLiveRain(p.dataset.live!, Number(p.dataset.lat), Number(p.dataset.lon), meta.badGauges);
    if (!r) { p.textContent = 'Pioggia in diretta: nessuna stazione attiva entro 12 km.'; return; }
    const old = r.at.toDateString() !== new Date().toDateString();
    p.innerHTML = `<span class="live-dot" aria-hidden="true"></span><b>In diretta</b> · oggi <b>${mm(r.today)}</b> · ultime 24 ore <b>${mm(r.last24)}</b>
      <small>fino alle ${r.at.toLocaleTimeString('it-IT', { hour: '2-digit', minute: '2-digit' })}${old ? ' di ieri' : ''}, ${r.n > 1 ? `${r.n} stazioni, la più vicina` : 'stazione'} ${esc(r.name)} a ${r.km.toFixed(1).replace('.', ',')} km</small>`;
  } catch {
    p.textContent = 'Pioggia in diretta non disponibile ora.';
  }
}

/** Seconda parte di weatherOrigin: temperature e previsioni. */
function tempOrigin(d: ComuneDetail): string {
  const t = d.tempStations;
  if (!t || t.year < 0.05) return ` Temperature e previsioni: modelli meteo, celle di circa 25 km${t ? '; il passato è corretto con lo scarto dai termometri vicini' : ''}.`;
  return ` Temperature passate ${t.year >= MEASURED ? '<b>misurate</b>' : 'in parte <b>misurate</b>'} ${t.n === 8 ? 'dagli' : 'dai'} ${t.n} termometri più adatti (il più vicino a ${String(t.km).replace('.', ',')} km), riportate alla quota.${t.year >= MEASURED ? '' : ' Giorni senza misure: modelli meteo corretti con lo scarto da questi termometri.'} Previsioni: modelli meteo.`;
}

/** Una riga che dice se la pioggia passata è misurata o stimata. */
function weatherOrigin(d: ComuneDetail): string {
  const r = d.rainStations;
  // mesi passati in cui le stazioni vicine non avevano dati validi
  const gaps = r && d.weather.ms ? d.weather.months.filter((m, i) => m < meta.today.slice(0, 7) && d.weather.ms![i] < MEASURED) : [];
  return `<p class="muted small">${r
    ? `Pioggia passata <b>misurata</b> ${r.n > 1 ? `dai ${r.n} pluviometri più vicini` : 'da un pluviometro'} (${r.n > 1 ? 'il primo ' : ''}a ${String(r.km).replace('.', ',')} km dal centro del comune), ${esc(r.by)}.${gaps.length ? ` In ${gaps.length === 1 ? 'un mese' : `${gaps.length} mesi`} mancano misure valide e la pioggia è in tutto o in parte stimata.` : ''}${tempOrigin(d)}`
    : 'Pioggia e temperature <b>stimate</b> da modelli meteo, su celle di circa 25 km.'}</p>`;
}

/** Righe del Perché con le finestre meteo decisive del mese. */
function weatherRows(m: MonthDetail | undefined): string {
  return m
    ? m.win.map(w => {
        const c = cls(w.sc, 0.6, 0.3);
        return `<li class="${c}"><span class="ico" aria-hidden="true">${ico(c)}</span>
          <div><b>${esc(w.l)}</b> <small>${esc(w.p)}</small><br>${esc(w.t)}
          <small class="src src-${w.src}">${windowSource(w)}</small></div>
          <span class="pct">${Math.round(w.sc * 100)}%</span></li>`;
      }).join('')
    : '';
}

/** Pulsanti delle specie con il punteggio del comune nel mese. */
function speciesMinis(d: ComuneDetail, sp: Species, mKey: string): string {
  return species.map(s => {
    const raw = seasonOf(d.region, s).open ? d.species[s.id]?.months[mKey]?.s : undefined;
    const v = raw === undefined ? undefined : withCurve(raw, stepOf(s));
    return `<button class="mini${s.id === sp.id ? ' on' : ''}" data-sp="${s.id}" style="--c:${s.color}"><i></i><span>${esc(s.name.replace('Tartufo ', ''))}</span>
      <b style="--b:${scoreColor(v ?? 0)};color:${scoreInk(v ?? 0)}">${v ?? '–'}</b></button>`;
  }).join('');
}

function bindSheet(body: HTMLElement) {
  // la pioggia in diretta si scarica solo se la sezione è aperta
  const loadLive = () => body.querySelectorAll<HTMLElement>('details[open] [data-live]:not([data-asked])').forEach(fillLive);
  body.querySelectorAll<HTMLDetailsElement>('details.sec').forEach(s => s.addEventListener('toggle', () => {
    openSections[s.dataset.sec!] = s.open;
    loadLive();
    localStorage.setItem('tartufomap.sections', JSON.stringify(openSections));
  }));
  body.querySelectorAll<HTMLButtonElement>('.zone-btn').forEach(b =>
    b.addEventListener('click', () => selectCell(Number(b.dataset.k), true)));
  body.querySelectorAll<HTMLButtonElement>('.mini').forEach(b =>
    b.addEventListener('click', () => { state.species = b.dataset.sp!; refresh(); }));
  bindChartTips(body);
  loadLive();
}

/** Righe "Bosco" e "Terreno" del Perché, con le percentuali reali del comune. */
function habitatRows(d: ComuneDetail, sp: Species, h: ComuneDetail['species'][string]['habitat']): string {
  const pct = (v: number) => `${Math.round(v * 100)}%`;
  let cover: string;
  if (h.coverEstimated || !d.landCover) cover = '<small class="muted">copertura del suolo non disponibile: uso un valore medio</small>';
  else {
    const hosts = Object.entries(sp.hostClasses)
      .map(([k]) => [k, d.landCover![k] ?? 0] as const)
      .filter(([, v]) => v >= 0.005)
      .sort((a, b) => b[1] - a[1]);
    const woods = ['311', '312', '313', '324'].reduce((a, k) => a + (d.landCover![k] ?? 0), 0);
    cover = (hosts.length ? 'adatti alla specie: ' + hosts.map(([k, v]) => `${CLC_LABEL[k] ?? k} ${pct(v)}`).join(', ') : 'nessun bosco adatto alla specie') + (hosts.length ? treeText(d.trees, sp) : '')
      + `<br><small class="muted">boschi e arbusteti in tutto: ${pct(woods)} del comune${d.landCoverSource ? ' · ' + esc(d.landCoverSource) : ''}</small>`;
  }
  const cc = cls(h.cover, 0.6, 0.3);
  let soil: string;
  if (h.soilEstimated || !d.soil) soil = '<small class="muted">carta dei terreni non disponibile: uso un valore medio</small>';
  else {
    const parts = Object.entries(d.soil).filter(([, v]) => v >= 0.03)
      .map(([k, v]) => {
        const w = sp.soilClasses?.[k] ?? 0;
        return `<span class="soil-${w >= 0.7 ? 'ok' : w >= 0.4 ? 'mid' : 'ko'}">${SOIL_LABEL[k] ?? k} ${pct(v)}</span>`;
      });
    soil = parts.join(', ') + chemText(d.soilChem, sp) + `<br><small class="muted">verde = adatto, rosso = poco adatto a questa specie${d.soilSource ? ' · ' + esc(d.soilSource) : ''}</small>`;
  }
  const sc = cls(h.soil, 0.6, 0.3);
  return `<li class="${cc}"><span class="ico">${ico(cc)}</span><div><b>Bosco</b><br>${cover}</div><span class="pct">${pct(h.cover)}</span></li>
    <li class="${sc}"><span class="ico">${ico(sc)}</span><div><b>Terreno</b><br>${soil}</div><span class="pct">${pct(h.soil)}</span></li>`;
}

/** Elenco cliccabile delle 5 zone migliori del comune (vuoto fuori stagione o senza griglia). */
function bestZonesList(istat: string, name: string, current: number | null = null): string {
  const best = bestCellsOf(istat, 5);
  if (!best.length || !grid) return '';
  return `<ul class="zones">${best.map(b => `<li><button class="zone-btn${b.k === current ? ' current' : ''}" data-k="${b.k}">
    <span>${esc(cellName(grid!, b.k, name))}</span><b style="--b:${scoreColor(b.v)};color:${scoreInk(b.v)}">${b.v}</b></button></li>`).join('')}</ul>`;
}

function bestZonesHtml(istat: string, name: string, current: number): string {
  const list = bestZonesList(istat, name, current);
  return list && `<h3>Le zone migliori del comune</h3>${list}`;
}

function showTab(tab: string) {
  document.querySelectorAll<HTMLButtonElement>('nav button').forEach(b => b.classList.toggle('on', b.dataset.tab === tab));
  document.querySelectorAll<HTMLElement>('.panel').forEach(p => (p.hidden = p.id !== `panel-${tab}`));
  if (tab === 'map') map.resize();
}

const REGIONS = ['Toscana', 'Umbria', 'Marche'];

function legalText(periods: LegalPeriod[] | undefined, sep: string): string {
  return (periods ?? []).map(p => `${legalDate(p.from)} – ${legalDate(p.to)}${p.note ? ` <small>(${esc(p.note)})</small>` : ''}`).join(sep) || '–';
}

/** Tabella delle date legali di raccolta per specie e regione, con le leggi di riferimento. */
function renderLegal() {
  if (!legalSources || !species.every(s => s.legal)) return;
  $('#legal').innerHTML = `<h2>Quando si può raccogliere</h2>
    <table class="legal"><thead><tr><th>Specie</th>${REGIONS.map(r => `<th>${r}</th>`).join('')}</tr></thead><tbody>
    ${species.map(s => `<tr><th><i class="dot" style="--c:${s.color}"></i>${esc(s.name)}</th>${REGIONS.map(r => `<td>${legalText(s.legal![r], '<br>')}</td>`).join('')}</tr>`).join('')}</tbody></table>
    <p class="muted small">Date dai testi di legge, controllate il 22 dicembre 2026: ${REGIONS.map(r => `<a href="${esc(legalSources![r].url)}" target="_blank" rel="noopener">${r}, ${esc(legalSources![r].law)}</a>`).join('; ')}. In Toscana maggio e settembre sono sempre chiusi. Le Regioni possono cambiare le date in base al clima: prima di uscire controlla gli avvisi della tua.</p>`;
}

function renderInfo() {
  renderLegal();
  const head = Array.from({ length: 12 }, (_, i) => `<th>${monthName(i + 1).slice(0, 1).toUpperCase()}</th>`).join('');
  const rows = species.map(s => `<tr><th><i class="dot" style="--c:${s.color}"></i>${esc(s.name)}</th>
    ${Array.from({ length: 12 }, (_, i) => `<td class="${s.seasonMonths.includes(i + 1) ? 'in' : ''}" style="--c:${s.color}" title="${monthName(i + 1, true)}">${s.seasonMonths.includes(i + 1) ? '●' : ''}</td>`).join('')}</tr>`).join('');
  $('#calendar').innerHTML = `<table class="cal"><thead><tr><th></th>${head}</tr></thead><tbody>${rows}</tbody></table>`;
  $('#species-info').innerHTML = species.map(s => `<details><summary><i class="dot" style="--c:${s.color}"></i>${esc(s.name)} <small><i>${esc(s.latin)}</i></small></summary>
    ${s.legal ? `<p><b>Raccolta consentita:</b> ${REGIONS.map(r => `${r} ${legalText(s.legal![r], ' e ')}`).join('; ')}.</p>` : `<p><b>Stagione:</b> ${esc(s.seasonNote)}</p>`}${s.curve ? `<p><b>📆 Periodo migliore:</b> ${esc(s.curve.summary)}</p>` : ''}<p><b>Piante simbionti:</b> ${esc(s.hosts)}</p>
    <p><b>Suolo:</b> ${esc(s.soil)}</p><p><b>Quota ideale:</b> ${s.altitude.optLo}–${s.altitude.optHi} m</p>
    ${s.exposure ? `<p><b>☀️ Esposizione e ambiente:</b> ${esc(s.exposure)}</p>` : ''}
    ${s.where ? `<p><b>🔎 Dove cercarlo:</b> ${esc(s.where)}</p>` : ''}
    ${s.look ? `<p><b>👃 Come riconoscerlo:</b> ${esc(s.look)}</p>` : ''}
    ${s.tips ? `<p><b>💡 Consigli:</b> ${esc(s.tips)}</p>` : ''}
    <p><b>Cosa guarda il punteggio:</b></p><ul>${s.windows.map(w => `<li>${esc(w.label)}${w.months ? ` <small class="muted">per la raccolta ${monthName(w.months[0])}–${monthName(w.months[w.months.length - 1])}</small>` : ''}</li>`).join('')}</ul></details>`).join('');
  $('#sources').innerHTML = meta.sources.map(s => `<li>${esc(s).replace(/https?:\/\/[^\s),]+/g, u => `<a href="${u}" target="_blank" rel="noopener">licenza</a>`)}</li>`).join('');
}

/** Avviso nella scheda se nel comune ci sono tartufaie tabellate segnate. */
function reservedNote(id: string): string {
  const f = comuni.features.find(x => x.properties.id === id);
  if (!f) return '';
  const all = [...loadReserved(), ...sharedReserved];
  const n = all.filter(r => inGeometry(f.geometry, r.lon, r.lat)).length;
  return n ? `<p class="reserved-note">🚫 ${n === 1 ? '1 tartufaia tabellata segnata' : `${n} tartufaie tabellate segnate`} in questo comune: lì la raccolta è riservata.</p>` : '';
}

function inRing(ring: number[][], x: number, y: number): boolean {
  let inside = false;
  for (let i = 0, j = ring.length - 1; i < ring.length; j = i++) {
    const [xi, yi] = ring[i], [xj, yj] = ring[j];
    if ((yi > y) !== (yj > y) && x < ((xj - xi) * (y - yi)) / (yj - yi) + xi) inside = !inside;
  }
  return inside;
}

function inGeometry(g: GeoJSON.Geometry, x: number, y: number): boolean {
  const poly = (p: number[][][]) => inRing(p[0], x, y) && !p.slice(1).some(h => inRing(h, x, y));
  if (g.type === 'Polygon') return poly(g.coordinates);
  if (g.type === 'MultiPolygon') return g.coordinates.some(poly);
  return false;
}

// --- segnare punti sulla mappa ---
function startPlacing(what: 'find' | 'reserved') {
  placing = what;
  $('#place-hint').textContent = what === 'find' ? 'Tocca la mappa nel punto del ritrovamento' : 'Tocca la mappa dove hai visto i cartelli della tartufaia';
  document.body.classList.add('placing');
  document.body.classList.toggle('placing-reserved', what === 'reserved');
  showTab('map');
}

function stopPlacing() {
  placing = null;
  document.body.classList.remove('placing', 'placing-reserved');
}

function chooseMark(lat: number, lon: number) {
  const dlg = $<HTMLDialogElement>('#choose-dialog');
  if (dlg.open) return;
  $('#choose-coords').textContent = `${lat.toFixed(5)}, ${lon.toFixed(5)}`;
  dlg.returnValue = '';
  dlg.showModal();
  dlg.onclose = () => {
    if (dlg.returnValue === 'find') openFindForm(lat, lon);
    else if (dlg.returnValue === 'reserved') openReservedForm(lat, lon);
  };
}

function atMyPosition(fn: (lat: number, lon: number) => void) {
  if (!navigator.geolocation) { alert('Geolocalizzazione non disponibile'); return; }
  navigator.geolocation.getCurrentPosition(
    p => fn(p.coords.latitude, p.coords.longitude),
    err => alert('Posizione non disponibile: ' + err.message),
    { enableHighAccuracy: true, timeout: 15000 },
  );
}

function openReservedForm(lat: number, lon: number) {
  const dlg = $<HTMLDialogElement>('#res-dialog');
  $('#res-coords').textContent = `${lat.toFixed(5)}, ${lon.toFixed(5)}`;
  $<HTMLInputElement>('#res-note').value = '';
  dlg.returnValue = '';
  dlg.showModal();
  dlg.onclose = () => {
    if (dlg.returnValue !== 'save') return;
    addReserved({
      lat, lon,
      radius: Number($<HTMLSelectElement>('#res-radius').value),
      date: new Date().toISOString().slice(0, 10),
      note: $<HTMLInputElement>('#res-note').value.trim(),
    });
    if (!state.showReserved) { state.showReserved = true; $<HTMLInputElement>('#show-reserved').checked = true; applyReservedVisibility(); saveState(); }
    renderFinds();
    if (state.selected) renderSheet(state.selected);
  };
}

function showReservedPopup(f: MapGeoJSONFeature, at: maplibregl.LngLat) {
  const p = f.properties;
  const el = document.createElement('div');
  el.innerHTML = `<b>🚫 Tartufaia tabellata</b><br>raccolta riservata · circa ${p.radius} m${p.note ? '<br>' + esc(String(p.note)) : ''}
    ${p.date ? `<br><small>segnata il ${new Date(String(p.date)).toLocaleDateString('it-IT')}</small>` : ''}
    ${p.shared ? '<br><small>zona condivisa</small>' : '<br><button class="link danger">elimina</button>'}`;
  const popup = new maplibregl.Popup({ offset: 6 }).setLngLat(at).setDOMContent(el).addTo(map);
  el.querySelector('button')?.addEventListener('click', () => {
    if (!confirm('Eliminare questa tartufaia tabellata?')) return;
    deleteReserved(String(p.id));
    popup.remove();
    renderFinds();
  });
}

// --- ritrovamenti ---
function renderFinds() {
  (map.getSource('finds') as GeoJSONSource | undefined)?.setData(findsGeoJson());
  (map.getSource('reserved') as GeoJSONSource | undefined)?.setData(reservedGeoJson(sharedReserved));
  const res = loadReserved();
  $('#reserved').innerHTML = res.length
    ? res.map(r => `<li><span class="res-ico" aria-hidden="true">🚫</span><div><b>Tartufaia tabellata</b> · circa ${r.radius} m${r.date ? ' · ' + new Date(r.date).toLocaleDateString('it-IT') : ''}
        <br><small>${r.lat.toFixed(5)}, ${r.lon.toFixed(5)}${r.note ? ' · ' + esc(r.note) : ''}</small></div>
        <button class="link" data-rgo="${r.id}">mappa</button><button class="link danger" data-rdel="${r.id}">elimina</button></li>`).join('')
    : '<li class="empty">Nessuna tartufaia tabellata segnata.</li>';
  $('#reserved').querySelectorAll<HTMLButtonElement>('[data-rdel]').forEach(b => b.addEventListener('click', () => {
    if (confirm('Eliminare questa tartufaia tabellata?')) { deleteReserved(b.dataset.rdel!); renderFinds(); }
  }));
  $('#reserved').querySelectorAll<HTMLButtonElement>('[data-rgo]').forEach(b => b.addEventListener('click', () => {
    const r = loadReserved().find(x => x.id === b.dataset.rgo)!;
    showTab('map');
    map.flyTo({ center: [r.lon, r.lat], zoom: 15 });
  }));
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
  atMyPosition(openFindForm);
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
