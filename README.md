# TartufoMap

Webapp (PWA, funziona anche dal telefono e offline) che stima, **per comune**, **per specie** e **per mese**, la probabilità di trovare tartufi in **Toscana, Umbria e Marche**. Il punteggio combina il meteo osservato e previsto con l'habitat.

## Come funziona

```
pipeline/ (.NET 10)  ── ogni notte ──►  web/public/data/*.json  ──►  web/ (Vite + TypeScript + MapLibre, PWA)
```

1. **Comuni** (`prepare`, da fare una volta): confini ISTAT da [openpolis/geojson-italy](https://github.com/openpolis/geojson-italy), punto interno, geometria semplificata e circa 20 quote per comune dal DEM EU-DEM 25 m ([OpenTopoData](https://www.opentopodata.org/)).
2. **Meteo** (`run`, ogni giorno) da [Open-Meteo](https://open-meteo.com/):
   - dati osservati da aprile dell'anno scorso in poi (archivio ERA5/IFS), più gli ultimi 14 giorni;
   - previsione a 16 giorni;
   - previsione stagionale ECMWF SEAS5, circa 6 mesi, come anomalie mensili;
   - climatologia 2017–2024, scaricata una sola volta.

   Il meteo è calcolato su celle da 0,25° (circa 25 km); la climatologia su celle da 0,5°. Tutto resta in cache in `pipeline/.cache`.
3. **Punteggio** (`pipeline/Scoring/ScoringEngine.cs`): `punteggio = habitat × meteo`.
   - **Habitat** = quota adatta × copertura boschiva (per ora un valore medio) × bonus se la zona tartufigena è nota (`known_areas.json`).
   - **Meteo**: per ogni "finestra critica" della specie (es. pioggia giu–ago per il bianco) si valutano pioggia, giorni secchi consecutivi, temperatura e gelate. Il fattore peggiore pesa di più.
   - **Affidabilità**: *alta* se i dati sono soprattutto osservati o previsti a breve, *bassa* se pesano le medie storiche.

Nell'app, la **classifica** ha due modalità, disponibili anche come colore della mappa nei Filtri:
- **Probabilità complessiva**: habitat × meteo.
- **Solo meteo favorevole**: ordina i comuni per quanto il meteo è stato adatto a quella specie e mostra i mm di pioggia della finestra decisiva (es. "💧 182 mm giu–ago ✓").

Requisiti e calendari delle specie sono in `pipeline/Data/Static/species.json`: sono modificabili senza toccare il codice. I calendari sono **indicativi**: verifica sempre quello ufficiale della tua Regione.

## Comandi

```bash
# pipeline
dotnet test                                     # test del calcolo dei punteggi
dotnet run --project pipeline -- prepare        # comuni e quote (una volta)
dotnet run --project pipeline -- run --wait     # meteo + punteggi → web/public/data

# webapp
cd web
npm install
npm run dev        # http://localhost:5173 (anche dal telefono sulla stessa rete: vedi "Network:")
npm run build      # versione da pubblicare in web/dist
```

Il primo `run` è lento (circa 30–60 minuti): scarica 20 mesi di storico e la climatologia, rispettando i limiti gratuiti di Open-Meteo (10.000 chiamate al giorno, uso non commerciale). `--wait` aspetta quando si supera il limite orario. Gli avvii successivi scaricano solo i giorni nuovi e richiedono pochi minuti.

## Pubblicazione (GitHub Pages)

`.github/workflows/daily.yml` gira ogni notte. Esegue i test, aggiorna meteo e punteggi, compila la webapp e la pubblica su GitHub Pages. La cache meteo viene conservata tra un'esecuzione e l'altra.

Per attivarlo: crea un repository GitHub, fai push, e in *Settings → Pages* scegli *Source: GitHub Actions*.

## Da fare (fase 2)

- **Uso del suolo CORINE** per comune: percentuale di querceti, pinete e boschi misti (`Comune.LandCover`, già usato dal punteggio quando presente).
- **pH del suolo** (SoilGrids/ESDAC).
- **Stazioni meteo regionali vere**: SIR Toscana, Servizio Idrografico Umbria (open data), SIRMIP/AMAP Marche, con un'interfaccia comune e Open-Meteo come riserva.
- Carte tartufigene regionali al posto della lista `known_areas.json`.
- Griglia più fine (1–2 km) dentro i comuni grandi.
