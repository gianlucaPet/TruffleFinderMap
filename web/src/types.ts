export interface Meta {
  generatedAt: string;
  today: string;
  months: string[];
  comuni: number;
  habitatEstimated: boolean;
  openMeteoUnits: number;
  sources: string[];
  /** Pluviometri ora non affidabili (nome senza spazi e punteggiatura). */
  badGauges?: string[];
}

export interface Range4 { min: number; optLo: number; optHi: number; max: number }

/** Periodo di raccolta consentito: MM-GG, oppure "last-sun-MM" = ultima domenica del mese. */
export interface LegalPeriod { from: string; to: string; note?: string }
export interface SpeciesFile { species: Species[]; legalSources?: Record<string, { law: string; url: string }> }

export interface Species {
  id: string;
  name: string;
  latin: string;
  color: string;
  seasonMonths: number[];
  seasonStart: number;
  seasonNote: string;
  /** Date legali di raccolta per regione. */
  legal?: Record<string, LegalPeriod[]>;
  /** Quanto rende la stagione, per fascia del mese. weak = fonti deboli: incide pochissimo. */
  curve?: { weak?: boolean; summary: string; steps: CurveStep[] };
  hosts: string;
  soil: string;
  exposure?: string;
  where?: string;
  look?: string;
  tips?: string;
  altitude: Range4;
  hostClasses: Record<string, number>;
  soilClasses?: Record<string, number>;
  /** Quanto va bene ogni classe di calcare e pH; manca dove le fonti sono deboli. */
  soilChem?: Record<string, number>;
  /** Quanto ogni gruppo di alberi ospita la specie (0–1). */
  trees?: Record<string, number>;
  topo?: Record<string, number>;
  /** Copertura di bosco simbionte che vale "piena" (default 0,35). */
  fullCover?: number;
  windows: { label: string; months?: number[] }[];
}

/** when = "10-inizio", "10-metà", "10-fine"; cut = riduzione del punteggio in %. */
export interface CurveStep { when: string[]; cut: number; note: string }

export interface ScoresFile {
  months: string[];
  scores: Record<string, number[]>;
  /** Solo componente meteo (0–100), senza habitat. */
  weather: Record<string, number[]>;
  rel: Record<string, string>;
  known: string[];
  /** Tra i known, quelli indicati solo da una carta di vocazione. */
  vocation?: string[];
  /** Finestra meteo decisiva della specie: pioggia (mm) per comune e mese, -1 fuori stagione. */
  key: { label: string; opt: number | null; labels?: (string | null)[]; opts?: (number | null)[]; periods: (string | null)[]; rain: Record<string, number[]> };
}

export interface WindowDetail { l: string; p: string; sc: number; t: string; src: Source; /** Quota di giorni con pioggia misurata (ms) e temperature misurate (mt). */ ms?: number; mt?: number }
export type Source = 'oss' | 'prev' | 'stag' | 'clim';
export type Reliability = 'high' | 'medium' | 'low';

export interface SpeciesDetail {
  /** Da dove viene la zona nota (assente se non lo è, o con dati vecchi in cache). */
  knownBy?: string[];
  /** Indicato solo da una carta di vocazione: terreno adatto, presenza non accertata. */
  vocation?: boolean;
  habitat: { score: number; altitude: number; cover: number; known: boolean; coverEstimated: boolean; soil: number; soilEstimated: boolean };
  months: Record<string, { s: number; w: number; rel: Reliability; win: WindowDetail[] }>;
}

export interface ComuneDetail {
  id: string;
  name: string;
  prov: string;
  region: string;
  lat: number;
  lon: number;
  elev: { min: number; mean: number; max: number };
  known: string[];
  cell: string;
  /** Pluviometri usati per la pioggia passata: numero, distanza del più vicino (km), rete. Assente = pioggia stimata da modelli. */
  rainStations?: { n: number; km: number; by: string } | null;
  /** Termometri vicini; year = quota di giorni dell'ultimo anno con temperature misurate. */
  tempStations?: { n: number; km: number; year: number } | null;
  landCover?: Record<string, number> | null;
  landCoverSource?: string | null;
  soil?: Record<string, number> | null;
  soilSource?: string | null;
  /** Quota di suolo per classe di calcare e pH (solo Toscana). */
  soilChem?: Record<string, number> | null;
  /** Composizione dei boschi per gruppo di alberi (somma 1). */
  trees?: Record<string, number> | null;
  weather: {
    months: string[];
    rain: number[];
    tmean: number[];
    src: Source[];
    /** Quota di giorni con pioggia misurata, mese per mese (assente se il comune non ha pluviometri vicini). */
    ms?: number[];
    normalRain: number[];
    normalT: number[];
  };
  species: Record<string, SpeciesDetail>;
}

export interface ComuneProps { id: string; name: string; prov: string; region: string }

export interface Find {
  id: string;
  lat: number;
  lon: number;
  date: string;
  species: string;
  note: string;
}

/** Tartufaia tabellata (raccolta riservata) segnata dall'utente: cerchio di raggio `radius` metri. */
export interface Reserved {
  id: string;
  lat: number;
  lon: number;
  radius: number;
  date: string;
  note: string;
}
