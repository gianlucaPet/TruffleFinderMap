/** Pioggia di oggi in diretta: le stazioni di Umbria e Marche su Meteo-Hub (Agenzia ItaliaMeteo), aggiornate ogni pochi minuti. */
export interface LiveRain { today: number; last24: number; at: Date; n: number; km: number; name: string }

interface HubStation {
  stat: { lat: number; lon: number; details?: { var: string; val: string }[] };
  prod: { trange: string; val: { val: number | null; ref: string }[] }[];
}

const API = 'https://meteohub.agenziaitaliameteo.it/api/observations';
/** Mezzo lato del riquadro richiesto, in gradi: circa 25 km come nella pipeline. */
const BOX = 0.23;

/** Come RainArchiveNetwork.Norm nella pipeline. */
const norm = (s: string) => s.normalize('NFD').replace(/[^a-z0-9]/gi, '').toUpperCase();

const km = (lat1: number, lon1: number, lat2: number, lon2: number) =>
  Math.hypot((lat1 - lat2) * 111.2, (lon1 - lon2) * 111.2 * Math.cos((lat1 + lat2) * Math.PI / 360));

/**
 * Media pesata delle 5 stazioni più vicine (stessa regola della pipeline). Conta solo chi trasmette da meno di 3 ore e copre
 * almeno l'80% delle ultime 24, e non è tra i pluviometri guasti trovati dalla pipeline; null se la più vicina è oltre 12 km.
 */
export function liveRain(data: HubStation[], lat: number, lon: number, now: Date, bad: string[] = []): LiveRain | null {
  const midnight = new Date(now); midnight.setHours(0, 0, 0, 0);
  const list = data.map(s => {
    const seen = new Set<string>();
    let today = 0, last24 = 0, seconds = 0, at = 0;
    for (const p of s.prod) {
      // "1,0,900" = accumulo su 900 secondi; ref è la fine dell'intervallo, in UTC
      const [kind, , len] = p.trange.split(',').map(Number);
      if (kind !== 1 || !(len >= 60 && len <= 3600)) continue;
      for (const v of p.val) {
        const t = Date.parse(`${v.ref}Z`);
        if (v.val === null || v.val < 0 || v.val > 80 || t > now.getTime() || seen.has(v.ref)) continue;
        seen.add(v.ref);
        at = Math.max(at, t);
        if (t > midnight.getTime()) today += v.val;
        if (t > now.getTime() - 864e5) { last24 += v.val; seconds += len; }
      }
    }
    return { today, last24, seconds, at, km: km(lat, lon, s.stat.lat, s.stat.lon), name: s.stat.details?.find(d => d.var === 'B01019')?.val ?? '' };
  }).filter(s => s.km <= 25 && !bad.includes(norm(s.name)) && now.getTime() - s.at < 3 * 36e5 && s.seconds >= 0.8 * 86400).sort((a, b) => a.km - b.km).slice(0, 5);
  if (!list.length || list[0].km > 12) return null;
  const w = list.map(s => 1 / (s.km * s.km + 4)), tot = w.reduce((a, b) => a + b, 0);
  const mean = (f: (s: typeof list[0]) => number) => list.reduce((t, s, i) => t + w[i] * f(s), 0) / tot;
  return { today: mean(s => s.today), last24: mean(s => s.last24), at: new Date(Math.min(...list.map(s => s.at))), n: list.length, km: list[0].km, name: list[0].name };
}

const cache = new Map<string, { t: number; r: Promise<LiveRain | null> }>();

/** Legge le stazioni intorno a un comune; si tiene la risposta per 10 minuti. */
export function fetchLiveRain(id: string, lat: number, lon: number, bad: string[] = []): Promise<LiveRain | null> {
  const old = cache.get(id);
  if (old && Date.now() - old.t < 6e5) return old.r;
  const now = new Date(), day = (t: number) => new Date(t).toISOString().slice(0, 10);
  const q = `reftime: >=${day(now.getTime() - 864e5)} 00:00,<=${day(now.getTime())} 23:59;product:B13011;license:CCBY_COMPLIANT`;
  const box = `&latmin=${(lat - BOX).toFixed(2)}&latmax=${(lat + BOX).toFixed(2)}&lonmin=${(lon - BOX * 1.37).toFixed(2)}&lonmax=${(lon + BOX * 1.37).toFixed(2)}`;
  const r = fetch(`${API}?networks=${encodeURIComponent('dpcn-umbria or dpcn-marche')}&q=${encodeURIComponent(q)}${box}`, { signal: AbortSignal.timeout(15000) })
    .then(x => { if (!x.ok) throw new Error(`Meteo-Hub: ${x.status}`); return x.json(); })
    .then((j: { data: HubStation[] }) => liveRain(j.data, lat, lon, now, bad));
  cache.set(id, { t: Date.now(), r });
  r.catch(() => cache.delete(id));
  return r;
}
