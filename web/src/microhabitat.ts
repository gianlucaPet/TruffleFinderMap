/**
 * "Dove andare nella zona": idoneità della morfologia, pixel per pixel (circa 28 m), dentro una zona da 1 km.
 * Quote dai tile pubblici Terrarium (zoom 12). Per ogni pixel: pendenza ed esposizione (Horn) e posizione nel
 * rilievo (TPI: fondo di vallone, mezzacosta, crinale). Il tutto è combinato con pesi per specie.
 */

const Z = 12;
const WORLD = 256 * 2 ** Z;
const R_EARTH = 6378137;

const lonToPx = (lon: number) => ((lon + 180) / 360) * WORLD;
const latToPy = (lat: number) => {
  const r = (lat * Math.PI) / 180;
  return ((1 - Math.log(Math.tan(r) + 1 / Math.cos(r)) / Math.PI) / 2) * WORLD;
};
const pxToLon = (px: number) => (px / WORLD) * 360 - 180;
const pyToLat = (py: number) => (180 / Math.PI) * Math.atan(Math.sinh(Math.PI - (2 * Math.PI * py) / WORLD));

const tiles = new Map<string, Promise<Float32Array>>();

function loadTile(x: number, y: number): Promise<Float32Array> {
  const key = `${x}/${y}`;
  let p = tiles.get(key);
  if (!p) {
    p = (async () => {
      const res = await fetch(`https://s3.amazonaws.com/elevation-tiles-prod/terrarium/${Z}/${x}/${y}.png`);
      if (!res.ok) throw new Error(`DEM ${res.status}`);
      const bmp = await createImageBitmap(await res.blob());
      const cv = document.createElement('canvas');
      cv.width = 256;
      cv.height = 256;
      const ctx = cv.getContext('2d', { willReadFrequently: true })!;
      ctx.drawImage(bmp, 0, 0);
      const d = ctx.getImageData(0, 0, 256, 256).data;
      const e = new Float32Array(256 * 256);
      for (let i = 0; i < e.length; i++) e[i] = d[i * 4] * 256 + d[i * 4 + 1] + d[i * 4 + 2] / 256 - 32768;
      return e;
    })();
    tiles.set(key, p);
    p.catch(() => tiles.delete(key));
  }
  return p;
}

/** Caratteristiche di un pixel, tutte tra 0 e 1. */
interface Feat { valley: number; ridge: number; mid: number; north: number; south: number; flat: number; gentle: number; moderate: number }

/** Pesi per specie: idoneità = somma pesata delle caratteristiche (i pesi negativi penalizzano), tra 0 e 1. */
const MICRO: Record<string, Partial<Record<keyof Feat, number>>> = {
  magnatum: { valley: 0.45, north: 0.3, gentle: 0.25, ridge: -0.4 },
  macrosporum: { valley: 0.5, north: 0.2, gentle: 0.3, ridge: -0.4 },
  brumale: { valley: 0.4, north: 0.4, gentle: 0.2, ridge: -0.3 },
  melanosporum: { south: 0.45, moderate: 0.3, ridge: 0.15, mid: 0.1, valley: -0.5 },
  aestivum: { south: 0.35, moderate: 0.3, mid: 0.2, gentle: 0.15, valley: -0.2 },
  uncinatum: { north: 0.45, mid: 0.3, moderate: 0.25, valley: -0.1 },
  borchii: { flat: 0.5, gentle: 0.3, mid: 0.2, valley: -0.3 },
};

/** Testo di cosa cerca la specie, per la scheda. */
export const MICRO_WANTS: Record<string, string> = {
  magnatum: 'fondi dei valloni e impluvi freschi, meglio se esposti a nord',
  macrosporum: 'fondi dei valloni e impluvi umidi',
  brumale: 'fondi dei valloni e versanti esposti a nord',
  melanosporum: 'versanti al sole (sud, sud-ovest) ben drenati, a mezzacosta o sui dossi',
  aestivum: 'versanti al sole con pendenza moderata',
  uncinatum: 'versanti freschi esposti a nord, a mezzacosta',
  borchii: 'zone piane o dolci, non nei fondi più umidi',
};

const ramp = (v: number, a: number, b: number) => Math.min(1, Math.max(0, (v - a) / (b - a)));

export interface MicroResult {
  /** Immagine (canvas) e i suoi 4 angoli [lon, lat] (alto-sx, alto-dx, basso-dx, basso-sx). */
  canvas: HTMLCanvasElement;
  coordinates: [[number, number], [number, number], [number, number], [number, number]];
  best: { lon: number; lat: number; score: number } | null;
  /** Quota della zona con idoneità buona (≥ 0,6). */
  share: number;
  /** Descrizione dei punti buoni: tipo di posto e parte della zona. */
  where: string;
}

const GOOD = 0.6;

export async function computeMicro(bounds: [number, number, number, number], speciesId: string): Promise<MicroResult> {
  const [w, s, e, n] = bounds;
  const weights = MICRO[speciesId] ?? {};
  const midLat = (s + n) / 2;
  const pxM = (2 * Math.PI * R_EARTH * Math.cos((midLat * Math.PI) / 180)) / WORLD;
  const margin = Math.ceil(300 / pxM);

  // pixel della zona (centri dentro il rettangolo) e area di calcolo con margine
  const cx0 = Math.floor(lonToPx(w)), cx1 = Math.ceil(lonToPx(e)) - 1;
  const cy0 = Math.floor(latToPy(n)), cy1 = Math.ceil(latToPy(s)) - 1;
  const ax0 = cx0 - margin, ay0 = cy0 - margin, aw = cx1 - cx0 + 1 + 2 * margin, ah = cy1 - cy0 + 1 + 2 * margin;

  // mosaico delle quote
  const elev = new Float32Array(aw * ah);
  const tx0 = Math.floor(ax0 / 256), tx1 = Math.floor((ax0 + aw - 1) / 256);
  const ty0 = Math.floor(ay0 / 256), ty1 = Math.floor((ay0 + ah - 1) / 256);
  const jobs: Promise<void>[] = [];
  for (let ty = ty0; ty <= ty1; ty++)
    for (let tx = tx0; tx <= tx1; tx++)
      jobs.push(loadTile(tx, ty).then(t => {
        for (let y = 0; y < ah; y++) {
          const gy = ay0 + y - ty * 256;
          if (gy < 0 || gy >= 256) continue;
          for (let x = 0; x < aw; x++) {
            const gx = ax0 + x - tx * 256;
            if (gx >= 0 && gx < 256) elev[y * aw + x] = t[gy * 256 + gx];
          }
        }
      }));
  await Promise.all(jobs);

  // immagine integrale per la quota media intorno (TPI, raggio ~150 m)
  const R = Math.max(2, Math.round(150 / pxM));
  const integ = new Float64Array((aw + 1) * (ah + 1));
  for (let y = 0; y < ah; y++) {
    let row = 0;
    for (let x = 0; x < aw; x++) {
      row += elev[y * aw + x];
      integ[(y + 1) * (aw + 1) + x + 1] = integ[y * (aw + 1) + x + 1] + row;
    }
  }
  const boxMean = (x: number, y: number, r: number) => {
    const x0 = Math.max(0, x - r), y0 = Math.max(0, y - r), x1 = Math.min(aw - 1, x + r), y1 = Math.min(ah - 1, y + r);
    const sum = integ[(y1 + 1) * (aw + 1) + x1 + 1] - integ[y0 * (aw + 1) + x1 + 1] - integ[(y1 + 1) * (aw + 1) + x0] + integ[y0 * (aw + 1) + x0];
    return sum / ((x1 - x0 + 1) * (y1 - y0 + 1));
  };

  // idoneità di ogni pixel della zona
  const cw = cx1 - cx0 + 1, ch = cy1 - cy0 + 1;
  const score = new Float32Array(cw * ch).fill(-1);
  const kind = new Uint8Array(cw * ch); // 0 versante, 1 vallone, 2 crinale, 3 piano
  const aspectOf = new Float32Array(cw * ch).fill(-1);
  for (let y = 0; y < ch; y++) {
    const py = cy0 + y + 0.5;
    const lat = pyToLat(py);
    if (lat < s || lat > n) continue;
    for (let x = 0; x < cw; x++) {
      const lon = pxToLon(cx0 + x + 0.5);
      if (lon < w || lon > e) continue;
      const ax = x + margin, ay = y + margin, i = ay * aw + ax;
      const a = elev[i - aw - 1], b = elev[i - aw], c = elev[i - aw + 1];
      const d = elev[i - 1], f = elev[i + 1];
      const g = elev[i + aw - 1], h = elev[i + aw], k = elev[i + aw + 1];
      const gx = (c + 2 * f + k - (a + 2 * d + g)) / (8 * pxM);
      const gyDown = (g + 2 * h + k - (a + 2 * b + c)) / (8 * pxM);
      const grad = Math.hypot(gx, gyDown);
      const slope = (Math.atan(grad) * 180) / Math.PI;
      const aspect = grad < 1e-4 ? 0 : Math.atan2(-gx, gyDown); // radianti da nord, verso valle
      const tpi = elev[i] - boxMean(ax, ay, R);
      const ns = Math.cos(aspect) * ramp(slope, 2, 10); // +1 nord, -1 sud (solo se c'è pendenza)
      const ft: Feat = {
        valley: ramp(-tpi, 1, 8),
        ridge: ramp(tpi, 1, 8),
        mid: 0,
        north: (1 + ns) / 2,
        south: (1 - ns) / 2,
        flat: 1 - ramp(slope, 3, 8),
        gentle: 1 - ramp(slope, 12, 25),
        moderate: ramp(slope, 4, 8) * (1 - ramp(slope, 25, 35)),
      };
      ft.mid = 1 - Math.max(ft.valley, ft.ridge);
      let v = 0;
      for (const [key, wt] of Object.entries(weights)) v += wt! * ft[key as keyof Feat];
      const j = y * cw + x;
      score[j] = Math.min(1, Math.max(0, v));
      kind[j] = slope < 3 ? 3 : ft.valley > 0.5 ? 1 : ft.ridge > 0.5 ? 2 : 0;
      if (slope >= 5) aspectOf[j] = ((aspect * 180) / Math.PI + 360) % 360;
    }
  }

  // immagine: verde con intensità crescente oltre la soglia
  const canvas = document.createElement('canvas');
  canvas.width = cw;
  canvas.height = ch;
  const ctx = canvas.getContext('2d')!;
  const img = ctx.createImageData(cw, ch);
  for (let j = 0; j < score.length; j++) {
    const v = score[j];
    if (v < 0.45) continue;
    const t = ramp(v, 0.45, 0.9);
    img.data[j * 4] = 20; img.data[j * 4 + 1] = 140 - 40 * t; img.data[j * 4 + 2] = 60;
    img.data[j * 4 + 3] = Math.round(60 + 170 * t);
  }
  ctx.putImageData(img, 0, 0);

  // punto migliore (idoneità smussata su circa 140 m) e descrizione dei punti buoni
  let best: MicroResult['best'] = null;
  let good = 0, tot = 0, sx = 0, sy = 0;
  const kinds = [0, 0, 0, 0];
  const asp = [0, 0, 0, 0]; // N E S O
  for (let y = 0; y < ch; y++)
    for (let x = 0; x < cw; x++) {
      const j = y * cw + x;
      if (score[j] < 0) continue;
      tot++;
      if (score[j] >= GOOD) {
        good++; sx += x; sy += y; kinds[kind[j]]++;
        if (aspectOf[j] >= 0) asp[Math.round(aspectOf[j] / 90) % 4]++;
      }
      let sum = 0, cnt = 0;
      for (let dy = -2; dy <= 2; dy++)
        for (let dx = -2; dx <= 2; dx++) {
          const xx = x + dx, yy = y + dy;
          if (xx < 0 || yy < 0 || xx >= cw || yy >= ch || score[yy * cw + xx] < 0) continue;
          sum += score[yy * cw + xx]; cnt++;
        }
      if (cnt < 15) continue; // lontano dai bordi della zona
      const m = sum / cnt;
      if (!best || m > best.score) best = { lon: pxToLon(cx0 + x + 0.5), lat: pyToLat(cy0 + y + 0.5), score: m };
    }

  let where = '';
  if (good > 0) {
    const kindTxt = ['a mezzacosta', 'nei fondi dei valloni', 'sui crinali e i dossi', 'nelle zone piane'];
    const k = kinds.indexOf(Math.max(...kinds));
    const aspTxt = ['nord', 'est', 'sud', 'ovest'];
    const totAsp = asp.reduce((a2, b2) => a2 + b2, 0);
    const ai = asp.indexOf(Math.max(...asp));
    const aspPart = k !== 3 && totAsp > good * 0.4 && asp[ai] > totAsp * 0.45 ? `, esposti a ${aspTxt[ai]}` : '';
    // parte della zona: baricentro dei pixel buoni rispetto al centro
    const dx = (sx / good - (cw - 1) / 2) * pxM, dy = -(sy / good - (ch - 1) / 2) * pxM;
    let part = 'sparsi in tutta la zona';
    if (Math.hypot(dx, dy) > 120) {
      const dirs = ['nord', 'nord-est', 'est', 'sud-est', 'sud', 'sud-ovest', 'ovest', 'nord-ovest'];
      const ang = ((Math.atan2(dx, dy) * 180) / Math.PI + 360) % 360;
      part = `soprattutto nella parte ${dirs[Math.round(ang / 45) % 8]} della zona`;
    }
    where = `${kindTxt[k]}${aspPart}, ${part}`;
  }

  const L = pxToLon(cx0), Rr = pxToLon(cx1 + 1), T = pyToLat(cy0), B = pyToLat(cy1 + 1);
  return {
    canvas,
    coordinates: [[L, T], [Rr, T], [Rr, B], [L, B]],
    best: best && best.score >= 0.45 ? best : null,
    share: tot ? good / tot : 0,
    where,
  };
}
