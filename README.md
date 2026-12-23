# TartufoMap

Webapp (PWA, funziona anche dal telefono e offline) che stima, **per comune**, **per specie** e **per mese**, la probabilità di trovare tartufi in **Toscana, Umbria e Marche**. Il punteggio combina il meteo osservato e previsto con l'habitat.

## Come funziona

```
pipeline/ (.NET 10)  ── ogni notte ──►  web/public/data/*.json  ──►  web/ (Vite + TypeScript + MapLibre, PWA)
```

1. **Comuni** (`prepare`, da fare una volta): confini ISTAT da [openpolis/geojson-italy](https://github.com/openpolis/geojson-italy), punto interno, geometria semplificata e circa 20 quote per comune dal DEM EU-DEM 25 m ([OpenTopoData](https://www.opentopodata.org/)).
2. **Bosco** (`landcover`, una volta): percentuale di superficie per classe CORINE di 3° livello in ogni comune, da una carta ufficiale per regione:
   - Toscana: Uso e Copertura del Suolo 2019 (Geoscopio, WFS; i poligoni sono già divisi per comune, con l'area);
   - Umbria: CORINE Land Cover 2018 (FeatureServer regionale);
   - Marche: Carta Uso del Suolo 2007 (shapefile) per dove c'è bosco, CORINE Land Cover 2018 per il tipo (vedi passo 8).
3. **Terreno** (`soil`, una volta): classi calcareo, marnoso, argilloso, arenaceo, sabbioso, alluvionale, colluviale e acido, ricavate dalla litologia:
   - Toscana: DB Pedologico 1:10.000;
   - Umbria: Carta geologica regionale;
   - Marche: Carta geologica 1:10.000.

   La classificazione usa le parole chiave di `pipeline/Data/Static/lithology_map.json`; il comando elenca le unità non riconosciute. I dati grezzi restano in `pipeline/.cache/landcover` e `pipeline/.cache/soil`; i risultati vanno in `comuni.json`, che è versionato, quindi la CI non li riscarica.
4. **Zone da circa 1 km** (`grid`, una volta): circa 40.000 celle (0,0125° × 0,009°) dentro i comuni. Per ogni cella si calcolano:
   - quota (10°, 50° e 90° percentile), pendenza media, esposizione (quota al sole S, a nord, pianeggiante) e vicinanza ai corsi d'acqua. Vengono dal DEM Terrarium z10 (circa 110 m); il reticolo idrografico è ricavato dal deflusso (priority-flood + D8, bacino ≥ 2 km², fascia di circa 110 m), più la quota di fossi e vallecole minori (bacino ≥ 0,25 km²);
   - uso del suolo e terreno, da raster a 100 m ottenuti dalle stesse carte regionali. Per la Toscana servono anche le geometrie: il WFS viene riscaricato a pagine, circa 15 minuti;
   - la località abitata più vicina (GeoNames);
   - la quota dei punti meteo (`weatherElev`), per correggere la temperatura di ogni cella con la sua quota.

   Il risultato è `pipeline/Data/Static/grid.json`. Il punteggio di una cella è habitat della cella × meteo, con il fattore `topo` di `species.json` (es. bianco: vicino all'acqua; nero: versanti al sole). L'app mostra le celle da zoom 10 in su, nella classifica "Zone di 1 km" e come "zone migliori" nella scheda del comune.
5. **Meteo** (`run`, ogni giorno) da [Open-Meteo](https://open-meteo.com/):
   - mesi passati da aprile dell'anno scorso in poi (archivio ERA5/IFS: una ricostruzione dei modelli, non misure), più gli ultimi 14 giorni;
   - previsione a 16 giorni: temperature del modello scelto da Open-Meteo, pioggia di ECMWF IFS a 9 km (vedi passo 23);
   - previsione stagionale ECMWF SEAS5, circa 6 mesi, come anomalie mensili;
   - climatologia 2017–2024, scaricata una sola volta.

   La **pioggia passata** è quella misurata dai pluviometri regionali (vedi passi 10 e 11); Open-Meteo resta dove mancano misure valide.

   Il meteo è calcolato su celle da 0,25° (circa 25 km); la climatologia su celle da 0,5°, poi allineata al punto della cella fine con i mesi osservati (temperatura per intero, pioggia per metà): i due punti possono stare a quote molto diverse. Le temperature di ogni comune e di ogni zona da 1 km vengono poi riportate alla loro quota (−0,55 °C ogni 100 m la media, −0,45 la minima, fasce da 100 m). Tutto resta in cache in `pipeline/.cache`.
6. **Punteggio** (`pipeline/Scoring/ScoringEngine.cs`): `punteggio = habitat × meteo`, poi ridotto dall'app secondo il periodo (vedi sotto).
   - **Habitat** = quota adatta × (0,25 × terreno utilizzabile + 0,75 × bosco simbionte) × (0,4 + 0,6 × terreno adatto) × (0,90 + 0,10 × zona nota). Zona nota vale 1 dove il tartufo è presente, 0,5 dove una carta dice solo "terreno adatto".
     - Terreno utilizzabile = tutto tranne aree urbane, acque, spiagge, rocce nude e ghiacciai: lì l'habitat va a zero.
     - Il bosco viene poi moltiplicato per il tipo di alberi: media dei pesi `trees` in `species.json` sulla composizione dei boschi (vedi passo 16).
     - Il bosco è pieno quando le piante simbionti pesate coprono almeno il 35% della superficie (`hostClasses` in `species.json`; per bianco e nero liscio `fullCover` 20%, perché vivono in strisce di bosco lungo fossi e golene). "Colture con spazi naturali" (243) conta in parte: nella CORINE dell'Umbria lì dentro finiscono i boschetti.
     - Nelle zone da 1 km "zona nota" è la quota di celle in comuni noti entro circa 2 km, così il confine comunale non crea un gradino.
     - Acqua (fattore `topo`): piena con il 30% della cella vicino a torrenti; fossi e vallecole minori valgono fino a 0,7.
     - Il terreno è pieno quando l'idoneità media pesata è almeno 0,75 (`soilClasses`).
     - 100 = quota giusta, bosco e terreno ideali, zona nota e meteo perfetto.
   - **Meteo**: per ogni "finestra critica" della specie (es. pioggia giu–ago per il bianco) si valutano pioggia, giorni secchi consecutivi, temperatura e gelate. Il fattore peggiore pesa di più.
   - **Periodo** (`curve` in `species.json`, applicato in `web/src/season.ts`): riduzione per fascia del mese, al massimo del 20%; con fonti deboli (`weak`) al massimo del 5%. La scheda mostra la nota che lo spiega.
   - **Affidabilità**: *alta* se i dati sono soprattutto osservati o previsti a breve, *bassa* se pesano le medie storiche.

Nell'app, la **classifica** ha due modalità, disponibili anche come colore della mappa nei Filtri:
- **Probabilità complessiva**: habitat × meteo × periodo.
- **Solo meteo favorevole**: ordina i comuni per quanto il meteo è stato adatto a quella specie e mostra i mm di pioggia della finestra decisiva (es. "💧 182 mm giu–ago ✓").

Requisiti e calendari delle specie sono in `pipeline/Data/Static/species.json`: sono modificabili senza toccare il codice. I calendari sono **indicativi**: verifica sempre quello ufficiale della tua Regione.

## Comandi

```bash
# pipeline
dotnet test                                     # test del calcolo dei punteggi
dotnet run --project pipeline -- prepare        # comuni e quote (una volta)
dotnet run --project pipeline -- landcover      # bosco per comune (una volta, scarica circa 400 MB)
dotnet run --project pipeline -- grid           # zone da 1 km (una volta, dopo landcover e soil)
dotnet run --project pipeline -- soil           # terreno per comune (una volta, servono gli archivi in .cache/soil)
dotnet run --project pipeline -- chimica        # calcare e pH in Toscana (una volta, dopo grid)
dotnet run --project pipeline -- alberi         # tipi di alberi dei boschi (una volta, dopo grid, scarica circa 200 MB compressi)
dotnet run --project pipeline -- run --wait     # meteo + punteggi → web/public/data

# webapp
cd web
npm install
npm run dev        # http://localhost:5173 (anche dal telefono sulla stessa rete: vedi "Network:")
npm test           # test delle date di raccolta per regione
npm run build      # versione da pubblicare in web/dist
```

Il primo `run` è lento (circa 30–60 minuti): scarica quasi 2 anni di storico e la climatologia, rispettando i limiti gratuiti di Open-Meteo (10.000 chiamate al giorno, uso non commerciale). `--wait` aspetta quando si supera il limite orario. Gli avvii successivi scaricano solo i giorni nuovi e richiedono pochi minuti.

## Pubblicazione (GitHub Pages)

`.github/workflows/daily.yml` gira ogni notte. Esegue i test, aggiorna meteo e punteggi, compila la webapp e la pubblica su GitHub Pages. La cache meteo viene conservata tra un'esecuzione e l'altra.

Per attivarlo: crea un repository GitHub, fai push, e in *Settings → Pages* scegli *Source: GitHub Actions*.

## Fase 2: micro-step, dal più semplice al più difficile

Un passo alla volta: si sviluppa, si prova, poi si passa al successivo.

**Solo interfaccia**

- [x] **1. Scheda della zona a tendine**: sezioni apribili con la freccia (Dove andare, Zona, Meteo, Comune, Altre specie). Le sezioni aperte vengono ricordate.
- [x] **2. Scheda del comune a tendine**: Zone migliori, Territorio, Meteo, Altre specie, con lo stesso stile. L'avviso sulle tartufaie tabellate resta sempre visibile.

**Calendario e periodi** (dettagli e fonti sotto)

- [x] **3. Date legali verificate**: prese dai testi di legge delle tre regioni, in `species.json` (`legal`), e mostrate nella pagina Info.
- [x] **4. Raccolta chiusa per regione**: dove la raccolta è chiusa, comuni e zone non sono colorati e non entrano in classifica; la scheda dice quando riapre.
- [x] **5. Inizio, metà e fine mese**: tre pulsanti sotto il cursore del mese (1–10, 11–20, 21–ultimo giorno). Una fascia aperta solo in parte resta in stagione, con la data ("fino al 15 gennaio"). Il punteggio è lo stesso nelle tre fasce: cambia dal passo 6.
- [x] **6. Curva stagionale per specie**: riduzione del punteggio per fascia del mese (massimo 20%, 5% con fonti deboli) e una nota nella scheda. Nessuna riduzione dove non ci sono fonti sul picco. Lo scorzone d'autunno ha regole meteo sue, uguali a quelle dell'uncinato.

**Dati nuovi**

- [x] **7. Zone tartufigene da fonti ufficiali**: elenchi e carte regionali aggiunti alla lista a mano in `known_areas.json` (`official`), con la fonte nella scheda. Fuori elenco la riduzione scende dal 25% al 10%, perché le fonti sono parziali.
- [x] **8. Tipo di bosco nelle Marche**: la carta del 2007 dice dove c'è bosco, CORINE Land Cover 2018 dice se è di latifoglie, conifere o misto. Prima il tipo era presunto uguale ovunque.
- [ ] **9. Meteo a circa 9 km**: rimandato, vedi punto 23.
- [x] **10. Pioggia misurata, Toscana**: 387 pluviometri del Servizio Idrologico regionale al posto della pioggia stimata; temperature e previsioni restano di Open-Meteo, che fa anche da riserva.
- [x] **11. Pioggia misurata, Umbria e Marche**: circa 260 pluviometri, storico ufficiale nel repo, raccolta automatica ogni notte e pioggia di oggi in diretta nella scheda.
- [x] **12. Temperature misurate**: circa 460 termometri delle tre regioni, riportati alla quota; medie storiche e previsione stagionale corrette con le misure.
- [x] **13. Acqua nel terreno**: bilancio giornaliero di pioggia ed evaporazione al posto dei giorni di fila senza pioggia, finestra estiva del nero pregiato giugno–agosto, e il caldo estivo non azzera più bianco e scorzone.

### Da fare, in ordine

L'obiettivo è evidenziare i posti dove ci sono le condizioni di cui ogni tartufo ha bisogno per crescere: viene prima ciò che dice **dove**, poi ciò che affina **quando**.

**Il posto giusto**

- [x] **14. Terreno vero in Toscana**: calcare e pH dalla carta dei suoli, accanto al tipo di roccia. Per Umbria e Marche non abbiamo trovato dati scaricabili: resta la roccia.
- [x] **15. Acqua trattenuta secondo il terreno**: misurata, non serve. I suoli toscani trattengono quasi tutti la stessa acqua (vedi sotto).
- [x] **16. Tipi di alberi**: roverella, cerro, leccio, castagno, pioppi… dalla Carta della Natura di ISPRA, nelle tre regioni. Prima ogni bosco di latifoglie valeva uguale.
- [x] **17. Zone note**: dove una carta dice solo "terreno adatto" la riduzione è del 5%, a metà tra nota (0%) e fuori elenco (10%).

**Capire se la mappa ci prende**

- [ ] **18. Confronto con ritrovamenti veri**: fatto per il nero pregiato in Umbria (vedi sotto). Mancano le altre specie, il meteo e le uscite a vuoto.
- [ ] **19. Rivedere le soglie** di pioggia, caldo e gelo (dopo il 18).

**Meteo più preciso**

- [x] **20. Pioggia per zona**: a oltre circa 4 km dal centro del comune (45% delle zone, in 401 comuni) vale la pioggia delle stazioni vicine alla zona, a riquadri di 8 km.
- [x] **21. Gelo ripetuto**: media delle 3 notti più fredde al posto di una sola, perché il tartufo è protetto dal suolo. Restano conche e fondovalle.
- [x] **22. Stazioni**: doppioni tra reti uniti; posizioni umbre verificate sui documenti ufficiali; tolto il doppio conteggio della pioggia in 9 stazioni umbre e la neve non misurata in montagna.
- [x] **23. Meteo a circa 9 km**: il passato è tutto misurato, quindi serve solo per la pioggia prevista, che ora viene da ECMWF a 9 km.

**Nel tempo**

- [x] **24. Raccolta dati**: ogni avvio tiene attivi quelli notturni (da controllare a marzo 2027).
- [x] **25. App**: il punteggio minimo vale anche per le classifiche. La pioggia in diretta in Toscana non serve: al tartufo bastano i dati fino a ieri.

### Da migliorare

Cose che funzionano ma non convincono del tutto, messe da parte per dopo.

| Passo | Cosa non convince | Idea |
|---|---|---|
| tutti | I punteggi non sono mai stati confrontati con ritrovamenti veri | usare i ritrovamenti salvati nell'app, quando saranno abbastanza |
| 4 | Nero pregiato nelle Marche: la deroga al confine con l'Abruzzo è solo una nota | serve l'elenco ufficiale dei comuni |
| 6 | Le percentuali della curva sono una nostra stima; fonti deboli per bianchetto e nero liscio, incerta la fine di dicembre per il bianco | cercare dati di raccolta per settimana |
| 7 | La carta delle Marche è del 2000 e la soglia di un terzo del territorio è una nostra scelta | chiedere ad AMAP la nuova carta del bianco, presentata a novembre 2025 |
| 17 | La carta del bianco delle Marche è un'immagine allineata su 18 città (circa 0,6 km di errore, fino a 1,5 sulla costa sud): 20 comuni vicini alla soglia cambiano se la carta si sposta di 1 km. Stesso metodo sul nero: 54 comuni su 57 | il file originale della Regione |
| 7 | Nessuna fonte ufficiale per scorzone, uncinato, brumale e nero liscio; per l'Umbria solo 15 comuni | chiedere le carte ad AFOR o alla Regione Umbria |
| 8 | Nelle Marche la posizione dei boschi resta quella del 2007 | una carta regionale più recente, se esce |
| 8 | Circa un terzo del bosco 2007 non è bosco in CORINE (boschi piccoli, arbusteti, zone miste): il tipo è stimato dal resto del comune | inventario forestale regionale |
| 8 | Arbusteti, prati, vigneti e uliveti delle Marche hanno ancora una ripartizione tipica | stesso metodo del bosco |
| 16 | I pesi degli alberi vengono dalla letteratura sulle piante ospiti, non da misure di raccolta. Per brumale e nero liscio le fonti sono deboli | confronto con i ritrovamenti |
| 16 | In Umbria la carta ISPRA sembra segnare troppo cerro e poca roverella; nelle Marche i boschi di fiume sono circa il doppio dell'inventario forestale; il nocciolo quasi non compare | Carta Forestale d'Italia 2020 (CREA), solo su richiesta |
| 16 | In Toscana la carta è 1:50.000 e del 2019, in Umbria e Marche 1:25.000: i boschetti piccoli mancano | la stessa |
| 8 | Due fonti scaricate anni fa non rispondono più senza accesso: CORINE della Regione Umbria e, a volte, CLC 2018 dell'EEA. I dati già calcolati sono nel repo | servono solo per rifare `landcover` da zero |
| 12 | La media vera del giorno è stimata: semisomma di minima e massima meno uno scarto medio del mese | usare la media vera dove c'è (Marche) |
| 20 | Tra due riquadri di pioggia vicini il punteggio può fare un gradino: di solito 3–5 punti di meteo, oltre 20 in un caso su 16 | interpolare tra i riquadri |
| 21 | Gelate: le soglie (−5 e −12 °C, media delle 3 notti più fredde) sono una nostra stima; la temperatura è dell'aria, non del suolo | studi sul gelo nel terreno |
| 13 | Oltre 26 °C di media estiva non ci sono dati sul bianco: il minimo di 0,4 a 28 °C è una nostra stima | confronto con i ritrovamenti |
| 13 | Nero pregiato: molta pioggia tra ottobre e novembre potrebbe ridurre il raccolto ([Büntgen 2019](https://iopscience.iop.org/article/10.1088/1748-9326/ab1880)). Per ora non cambia nulla: l'effetto è debole (circa −0,3), i dati italiani sono dell'Emilia e della Pianura Padana e altri studi non lo confermano | rivedere con dati dell'Italia centrale |
| 13 | L'acqua nel terreno è uguale per tutti i suoli (riserva 75 mm) e non conosce ombra e falda | usare la carta dei suoli |
| 13 | Il bilancio è provato su due soli anni e solo nelle Marche. Su un'intera estate segue le sonde come la pioggia, con cui è molto legato (0,93 tra i comuni): aggiunge poca informazione nuova | ripetere con più anni |
| 13 | Nella media di una finestra una condizione in più attenua il peso della pioggia: vale per tutte le finestre con più condizioni | rivedere la formula insieme alle soglie di pioggia |
| 13 | Scorzone: conterebbe lo scarto di temperatura dalla norma del posto, ma è misurato solo in Germania e Svizzera ([Steidinger 2022](https://pmc.ncbi.nlm.nih.gov/articles/PMC9828532)) | dati italiani |
| 12 | La notte più fredda del mese ha ancora 1,4 °C di errore | tenere conto di conche e fondovalle |
| 11 | Le stazioni delle Marche che non sono su Meteo-Hub (circa 50 su 163) si fermano al 21/12/2026 | aggiungere ogni anno il nuovo annale o un'estrazione da SIRMIP |
| 24 | GitHub sospende gli avvii notturni dopo 60 giorni senza modifiche al repo: ora ogni avvio li riattiva da solo, ma che questo azzeri il conteggio lo dicono solo [altri utenti](https://github.com/PhrozenByte/gh-workflow-immortality), non GitHub | controllare a marzo 2027 |
| 14 | Calcare e pH valgono per tipo di suolo, non per punto; uncinato e nero liscio restano sulla sola roccia; al confine tra Toscana e Umbria/Marche il metodo cambia | dati dei suoli di Umbria e Marche |
| 18 | Le 46 tartufaie umbre del bianco non bastano a giudicare la mappa: 14 su 38 zone hanno una quota incompatibile con le coordinate, le altre danno un segnale debole (60 su 100) | ritrovamenti propri |
| 11 | Umbria: mancano i giorni 1–13 dicembre 2026, e a gennaio il file ufficiale riparte dall'anno nuovo | a inizio anno aggiornare `umbria.json` dallo storico regionale |
| 11 | La LPRM delle Marche e la CC BY-SA della Toscana potrebbero non essere compatibili nei 17 comuni che usano entrambe | chiedere alla Protezione Civile delle Marche |
| 11 | Alcuni comuni dipendono quasi da un solo pluviometro (es. Attigliano, 93%) | dare meno peso alla singola stazione |
| 22 | Sellano ha tre posizioni ufficiali diverse, fino a 1,4 km tra loro. La pioggia in diretta usa ancora le posizioni di Meteo-Hub, sbagliate fino a 1,7 km per 23 stazioni umbre (non tocca il punteggio) | chiedere al Servizio Idrografico |
| 22 | Tresa segna sempre un po' meno delle vicine da luglio 2025 (0,73–0,80) | ricontrollare tra qualche mese |
| 23 | Anche ECMWF prevede meno pioggia di quella che cade nelle Marche (73%) e d'estate (70%). Prova su soli 6 mesi: non basta per correggerla | ripetere con un anno intero |
| 11 | Marche: medie storiche ancora da Open-Meteo, lo storico misurato parte dal 2024 | convertire anche gli annali 2017–2023 |
| 10 | Le soglie di pioggia delle specie non sono state riviste con i dati misurati | confronto con i ritrovamenti |

### Pioggia misurata (passo 10)

- **Fonte:** [Stazioni meteo-idrologiche](https://www.sir.toscana.it/archivio/dati.php?D=json_stations), Settore Idrologico e Geologico Regionale (SIR) – Regione Toscana, [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/deed.it). Pioggia dalle 0 alle 24, aggiornata a ieri. La licenza chiede di citare la fonte, dire che i dati sono stati rielaborati e distribuire i risultati con la stessa licenza: vale per i file in `web/public/data` che ne derivano.
- **Metodo** (`RainStations.cs`): la pioggia di ogni giorno in un comune è la media delle 5 stazioni più vicine al suo centro (entro 25 km), pesata con 1/(distanza² + 4). Serve almeno una stazione entro 12 km, altrimenti resta Open-Meteo. Anche le medie storiche di pioggia (2017–2024) vengono dalle stazioni.
- **Strumenti guasti:** ogni stazione è confrontata con le 6 più vicine e con il suo rapporto abituale con loro; i giorni e i mesi incompatibili si scartano. Un controllo a parte sugli ultimi 10 e 30 giorni esclude subito chi si è fermato nel mese in corso.
- **Etichette:** la scheda scrive "pioggia misurata" solo se le stazioni coprono almeno l'80% dei giorni del periodo, "in parte misurata" sotto, altrimenti "stima da modelli meteo".
- **Scaricamento:** una richiesta al secondo. Tutte le stazioni una volta al giorno (15–30 minuti), al massimo 45 minuti per avvio. Se il servizio non risponde si usa la cache, e in mancanza Open-Meteo.

Prova su 386 stazioni, aprile 2025 – novembre 2026: ognuna stimata senza usare i suoi dati.

| Scarto dalla pioggia misurata | Open-Meteo, 25 km | Stazioni vicine |
|---|---|---|
| Pioggia del mese | 36% | 16% |
| Giorni di fila senza pioggia | 3,1 | 1,2 |

### Umbria e Marche: raccolta giornaliera (passo 11)

Queste reti non offrono lo storico a ogni richiesta, quindi l'app se lo costruisce (`RainArchive.cs`):

1. **Storico ufficiale** nel repo, `pipeline/Data/Static/pioggia/`: Umbria dal 2017 (open data regionali), Marche dal 2024 (annali idrologici 2024–2025 e SIRMIP on-line 2026).
2. **Ogni notte** si leggono da [Meteo-Hub](https://meteohub.agenziaitaliameteo.it) gli ultimi 8 giorni. Senza registrazione se ne vedono solo 10: se la raccolta si ferma più a lungo resta un buco.
3. Per l'Umbria si legge anche il file ufficiale dell'anno in corso, che corregge i valori di Meteo-Hub.
4. L'archivio completo si pubblica con il sito, in `data/misure/`: se la cache di GitHub va persa si riparte da lì. Se quella copia non si legge la pubblicazione si ferma, per non sovrascriverla con una più povera.

Meteo-Hub dà la pioggia a intervalli di 1–15 minuti, con l'ora UTC di fine intervallo; il giorno degli annali è 0–24 in ora solare. Con questa conversione i totali coincidono con SIRMIP (scarto medio 0,003 mm su 364 giorni).

**In diretta:** quando la sezione Meteo della scheda è aperta l'app chiede a Meteo-Hub la pioggia di oggi e delle ultime 24 ore delle stazioni vicine, saltando quelle guaste (`web/src/live.ts`). È solo informativa, non cambia il punteggio.

**Licenze:** Umbria e Meteo-Hub CC BY 4.0. Marche: [LPRM](http://app.protezionecivile.marche.it/volowebplus/lprm.php), che chiede di citare la Protezione Civile, di comunicarle l'uso dei dati, e di distribuire le opere derivate con una licenza compatibile.

Prova da aprile 2025 a novembre 2026, ogni stazione stimata senza usare i suoi dati:

| Scarto dalla pioggia misurata | Umbria | Marche |
|---|---|---|
| Pioggia del mese: Open-Meteo → stazioni vicine | 39% → 17% | 32% → 18% |
| Giorni di fila senza pioggia: Open-Meteo → stazioni vicine | 3,2 → 1,7 | 2,8 → 1,1 |

### Stazioni umbre verificate (passo 22)

- **Pioggia contata due volte.** Negli open data regionali nove stazioni hanno ogni giorno due righe, con due tipologie di sensore, e in entrambe il doppio della pioggia vera: Ficulle, Sellano, Arrone, Calvi dell'Umbria, Attigliano, Corciano, Monte del Lago, Castelluccio di Norcia, Prodo. Le [tabelle ufficiali del 2025](https://www.regione.umbria.it/documents/18/26072319/2025+12+-+Pioggia+-+Gennaio+-+Dicembre+%281%29.pdf/1484af2f-4af2-48f1-8e4e-520f1c0e3873) danno esattamente la metà; le altre stazioni coincidono. Ora si dimezzano, nello storico e nel file dell'anno in corso. Il controllo è automatico, mese per mese: se compare un valore sotto 0,4 mm (lo scatto dello strumento è 0,2) il raddoppio non c'è più. L'errore sulla pioggia del mese in Umbria scende dal 25% al 17%.
- **Neve non misurata.** Tre pluviometri di crinale (Forca Canapine, Croce Arcana, Foce a Giovo) d'inverno segnano meno del 60% delle vicine, d'estate no: da novembre ad aprile non si usano, neanche per la pioggia in diretta. Servono almeno tre inverni di dati per deciderlo: Monte Bove Sud ne ha solo due e per ora resta.
- **Posizioni.** Le 23 coordinate dubbie sono giuste negli open data e sbagliate su Meteo-Hub, secondo le [monografie ufficiali delle stazioni](https://www.regione.umbria.it/documents/18/13515150/F+-+Monografie.pdf/07870bb2-93c7-4e2b-9fbb-3120f3899224). Quattro stazioni sono state spostate (`posizioni_stazioni.json`).

### Pioggia prevista (passo 23)

Prova su 51 stazioni, giugno–dicembre 2026: somma dei 7 giorni dopo l'emissione, contro la pioggia misurata.

| | Modello automatico (prima) | ECMWF IFS 9 km (ora) |
|---|---|---|
| Pioggia prevista rispetto a quella caduta | 63% | 90% |
| Errore medio sulla settimana | 10,9 mm | 10,3 mm |

Prendere la previsione in ogni comune invece che ogni 25 km non cambia l'errore (−0,03 mm a settimana). Per le temperature dei primi giorni il modello automatico resta un po' migliore (1,2 contro 1,4 °C).

Se Open-Meteo non risponde si riprova per qualche minuto, poi si usano le previsioni dell'ultimo avvio riuscito (al massimo 3 giorni prima): una notte senza servizio non ferma più l'aggiornamento, e i giorni passati restano quelli misurati dalle stazioni. Se manca anche una previsione recente, o lo storico, l'aggiornamento si ferma e sul sito resta la mappa del giorno prima.

### Temperature misurate (passo 12)

- **Periodo:** dal 2025. Il punteggio guarda al massimo 23 mesi indietro, prima non serve.
- **Fonti:** Toscana, minime e massime giornaliere del SIR (circa 250 stazioni). Umbria, open data regionali. Marche, annale 2025 e SIRMIP on-line 2026. Per Umbria e Marche i giorni nuovi arrivano da Meteo-Hub, con la stessa raccolta notturna della pioggia. Licenze come per la pioggia.
- **Metodo** (`TempStations.cs`): in ogni comune, media delle 8 stazioni più adatte entro 30 km, pesata con 1/(distanza² + 16 + (dislivello/10 m)²) e riportata alla quota (−0,55 °C ogni 100 m la media, −0,45 la minima). Servono almeno 3 stazioni entro 20 km.
- **Media del giorno:** le reti danno minima e massima. La semisomma supera la media vera di 0–0,6 °C secondo il mese (70 stazioni umbre nel 2015 e 147 marchigiane nel 2026), che si tolgono.
- **Strumenti guasti:** si scartano i giorni lontani dallo scarto abituale tra la stazione e le vicine; una conca sempre fredda resta.
- **Dove mancano misure, nelle medie storiche e nella previsione stagionale** vale il modello, corretto con il suo scarto medio dalle misure nello stesso mese dell'anno. Le previsioni a 16 giorni non si correggono: vengono da un altro modello, e in prova la correzione le peggiorava (da 0,40 a 0,53 °C).

Prova da aprile 2025 a novembre 2026, ogni stazione stimata senza usare i suoi dati:

| Errore medio | Toscana | Umbria | Marche |
|---|---|---|---|
| Media del mese: Open-Meteo → stazioni vicine | 1,10 → 0,64 °C | 0,93 → 0,64 °C | 1,04 → 0,69 °C |
| Minima assoluta del mese: Open-Meteo → stazioni vicine | 2,2 → 1,3 °C | 2,1 → 1,4 °C | 2,3 → 1,3 °C |

Dove mancano misure (prova da aprile a novembre 2026): il modello da solo sbaglia la media del mese di 1,05 °C, corretto con il 2025 di 0,87.

### Acqua nel terreno (passo 13)

- **Metodo** (`WeatherSeries.cs`): ogni giorno la pioggia riempie una riserva di 75 mm e l'evaporazione la svuota, più piano quando è sotto la metà. L'evaporazione viene da minima e media del giorno (Hargreaves–Samani, [FAO-56](https://www.fao.org/4/X0490e/x0490e07.htm)). Nei mesi futuri si usano le stime del mese, con la pioggia in 5 giorni.
- **Nel punteggio** prende il posto dei giorni di fila senza pioggia. La pioggia totale resta.

Prova contro 17 sonde di umidità del suolo delle Marche (SIRMIP on-line, 10–30 cm, 2025–2026). Altre 4 sono escluse: 3 guaste o con salti, una con il pluviometro quasi sempre vuoto. Correlazione mediana con l'umidità misurata, da giugno a settembre:

| Misura | Giorno per giorno |
|---|---|
| Bilancio dell'acqua, 75 mm (100 mm è equivalente) | 0,81 (da −0,15 a 0,88 secondo la sonda) |
| Pioggia degli ultimi 30 giorni | 0,65 |
| Pioggia degli ultimi 90 giorni | 0,40 |

Differenza tra 2026 e 2025 su un'intera finestra, 15–16 sonde con meno di 60 giorni vuoti. Qui il bilancio vale più o meno quanto la pioggia (includendo tutte le sonde sono pari), mentre i giorni senza pioggia non dicono quasi nulla:

| Finestra | Pioggia totale | Giorni senza pioggia | Acqua nel terreno |
|---|---|---|---|
| Giugno–agosto | 0,42 | −0,21 | 0,47 |
| Luglio–agosto | 0,61 | 0,12 | 0,63 |
| Settembre–ottobre | 0,76 | −0,01 | 0,80 |

Quanto pesa, secondo le prove:

| Specie | Quanto toglie al massimo un terreno secco | Prove |
|---|---|---|
| Nero pregiato | 37% | buone: il bilancio idrico estivo è il fattore principale nei mercati francesi ([Le Tacon 2014](https://doi.org/10.1007/s00572-014-0568-5), [Baragatti 2019](https://doi.org/10.1007/s00572-018-0877-1), solo riassunti); pioggia di giugno–agosto legata al raccolto in Spagna, Francia e Italia ([Büntgen 2012](https://doi.org/10.1038/nclimate1733), [2019](https://iopscience.iop.org/article/10.1088/1748-9326/ab1880); in Italia più debole) |
| Bianco, scorzone, uncinato | 5% | deboli: il micelio del bianco cresce meglio in suolo umido ([Iotti 2018](https://cris.unibo.it/bitstream/11585/640762/10/640762_POSTPRINT.pdf)), ma nessuna serie di raccolti lo quantifica |
| Nero liscio | niente | nessuna |

La condizione è piena dal 15% nelle finestre estive e dal 25% in quelle che arrivano a settembre, minima al 5%. Sono soglie nostre, scelte guardando i 590 comuni nel 2025 e nel 2026: d'estate la mediana è 15% e 12%.

**Caldo estivo:** il vecchio zero a 27 °C di media non aveva fonti. Le zone europee del bianco stanno quasi tutte sotto 24,3 °C di media giugno–agosto ([Čejka 2023](https://pmc.ncbi.nlm.nih.gov/articles/PMC10752849)), ma nel 2003, estate caldissima, un'azienda di San Miniato dichiara un'annata eccellente ([Salerni 2026](https://doi.org/10.3390/su18115543)). Ora il bianco è pieno fino a 24 °C e scende a 0,4 a 28; lo scorzone è pieno fino a 22 e scende a 0,35 a 28.

### Calcare e pH in Toscana (passo 14)

- **Fonte:** Regione Toscana, DB Pedologico (CC BY 4.0), 615 unità di suolo, 98% del territorio. Per 132 tipi di suolo la mediana dei campioni (almeno 3), per gli altri 344 la descrizione della legenda ufficiale, che concorda con i campioni al 92% su calcareo sì o no, al 71% sulla classe esatta (97% entro una classe) e ha 0,3 di errore medio sul pH. Dieci tipi letti male in automatico sono corretti a mano sul testo.
- **Classi:** calcareo (CaCO₃ da 5%, pH da 7,2), poco calcareo (1–5%), senza calcare (pH da 7), leggermente acido (6–7), acido (sotto 6). I pesi per specie sono in `species.json` (`soilChem`), dai suoli misurati nelle tartufaie naturali italiane ([Raglione e Owczarek 2005](https://www.mycobiota.com/mycobalcan_pdf/0222_Raglione.pdf)).
- **Punteggio:** terreno = √(tipo di roccia × calcare e pH).
- **Prova:** quanto spesso un comune dell'elenco ufficiale del bianco ha un terreno migliore di uno fuori elenco: dal 73% all'83% (50% = caso). Con le zone note (elenchi più tradizione): bianchetto dal 66 al 77%, scorzone dal 52 al 64%. Sui soli 8 comuni ufficiali del bianchetto invece scende dal 66 al 63%: sono troppo pochi per dire se è un peggioramento.
- **Rifare i dati:** `dotnet run --project pipeline -- chimica` aggiorna `grid.json` e `comuni.json` da `suoli_toscana.json`.

### Acqua trattenuta secondo il terreno (passo 15)

Calcolata da argilla, sabbia e sostanza organica di 138 tipi di suolo toscani (formule di Saxton e Rawls 2006): in 50 cm di terra 73 mm di mediana, da 45 a 87 nel 90% dei casi. Il calcolo usa 75 mm per tutti. Con il valore vero di ogni suolo, nell'estate 2026 il fattore dell'acqua andrebbe da 0,69 a 0,75 per il nero pregiato (ora 0,73) e da 0,93 a 0,94 per il bianco: troppo poco per complicare il calcolo. I sassi non sono contati: nei terreni molto sassosi l'acqua è meno.

### La mappa riconosce le tartufaie vere? (passo 18)

50 tartufaie naturali di nero pregiato rilevate in Umbria nel 1985–88 (atti del congresso di Spoleto 1988). Le loro zone hanno in media un habitat migliore di 80 zone umbre su 100, e nessuna cade tra le 25 peggiori. Pesano soprattutto terreno (81) e bosco (72). I punti non sono nel repo: il sito che li pubblica ammette solo l'uso personale.

### Tipi di alberi (passo 16)

Ogni tartufo vive attaccato alle radici di certe piante. Finora la mappa sapeva solo "latifoglie" o "conifere": un castagneto valeva come un querceto.

- **Fonte:** ISPRA, [Carta della Natura](https://www.isprambiente.gov.it/it/servizi/sistema-carta-della-natura), carte degli habitat, CC BY 4.0, dati rielaborati. Marche (1:25.000): Papallo O., Bagnaia R., Bianco P.M., Ceralli D., 2022. Umbria (1:25.000): Papallo O., Bianco P.M., Cardillo A., 2025. Toscana (1:50.000): Casella L., Angelini P., Bianco P.M., Papallo O., 2019.
- **Metodo** (`TreePreparer.cs`, gruppi in `alberi.json`): la composizione dei boschi di ogni zona, su 100 punti. Dove c'è bosco e quanto lo dicono ancora le carte regionali. Con meno del 2% di bosco nella carta ISPRA vale la composizione del comune.
- **Pesi**, fissati dalle fonti prima di fare le prove e mai ritoccati per farle venire meglio, tranne quello di robinia e olmi (0 all'inizio; con 0,35 le prove danno lo stesso risultato, e in quei boschi qualche quercia c'è). 1 = pianta ospite principale, 0,9 secondaria, 0,8 occasionale, 0,7 nessuna prova nei boschi del Centro Italia. L'effetto è dimezzato per scelta (il minimo delle fonti sarebbe 0,4), e per brumale e nero liscio, che hanno fonti deboli, gli alberi ospiti tolgono al massimo circa il 5% del punteggio.

| | bianco pregiato | nero pregiato | Bianchetto (marzuolo) | Scorzone (tartufo estivo) | uncinato (scorzone autunnale) | nero invernale (brumale) | nero liscio |
|---|---|---|---|---|---|---|---|
| Roverella | 1 | 1 | 0,9 | 1 | 0,9 | 1 | 0,97 |
| Cerro, farnetto, rovere | 1 | 0,85 | 0,8 | 0,9 | 0,95 | 0,97 | 0,99 |
| Leccio | 0,8 | 0,95 | 0,85 | 0,9 | 0,8 | 0,97 | 0,94 |
| Carpini, orniello, aceri | 0,95 | 0,9 | 0,8 | 0,9 | 1 | 0,98 | 0,98 |
| Castagno | 0,7 | 0,75 | 0,7 | 0,7 | 0,7 | 0,94 | 0,94 |
| Faggio | 0,8 | 0,7 | 0,7 | 0,8 | 0,95 | 0,96 | 0,94 |
| Pioppi, salici, ontani | 1 | 0,7 | 0,8 | 0,75 | 0,75 | 0,96 | 1 |
| Pini mediterranei | 0,7 | 0,8 | 1 | 0,8 | 0,7 | 0,96 | 0,94 |
| Altre conifere | 0,7 | 0,8 | 0,9 | 0,9 | 0,9 | 0,96 | 0,96 |
| Sughera | 0,7 | 0,7 | 0,7 | 0,7 | 0,7 | 0,94 | 0,94 |
| Piantagioni | 0,75 | 0,7 | 0,7 | 0,7 | 0,7 | 0,94 | 0,94 |
| Boschi misti di forra | 0,8 | 0,8 | 0,75 | 0,8 | 0,8 | 0,96 | 0,96 |
| Robinia, ailanto, olmi | 0,35 | 0,35 | 0,35 | 0,35 | 0,35 | 0,35 | 0,35 |

- **Fonti dei pesi:** [Emilia-Romagna 2020](https://italianmycology.unibo.it/article/view/10832), [revisione sul bianco 2023](https://link.springer.com/article/10.1007/s00572-023-01120-w), [Italian Journal of Mycology 2022](https://italianmycology.unibo.it/article/download/15348/14851), [Appennino 2017](https://doi.org/10.6092/issn.2531-7342/7287), [Taburno 2024](https://doi.org/10.3390/jof10040275), [guida della Regione Abruzzo](https://trasparenza.regione.abruzzo.it/system/files/servizi-erogati/1095/guida-esame-tesserino-tartufi.pdf). Sotto castagno non abbiamo trovato nessuna tartufaia naturale documentata nel Centro Italia: possibile, non provato.
- **Prova:** quanto spesso un comune in zona nota ha un habitat migliore di uno fuori elenco (50% = caso). In media, su 13 coppie specie–regione, dall'80,0% all'81,9%: 12 salgono, una resta quasi uguale.

| | Toscana | Umbria | Marche |
|---|---|---|---|
| Bianco | 75 → 77 | 81 → 82 | 80 → 83 |
| Nero pregiato | – | 73 → 73 | 90 → 90 |
| Bianchetto | 70 → 75 | – | 79 → 81 |
| Scorzone | 71 → 73 | 72 → 77 | 90 → 91 |
| Uncinato | 89 → 91 | 81 → 84 | 90 → 90 |

- **È un caso?** Mescolando i pesi a caso tra gli alberi 60 volte, la media peggiora e nessuna combinazione fa meglio di quella delle fonti. Le tartufaie umbre del nero passano da 78,4 a 79,0 su 100, quelle del bianco da 55,4 a 55,9.
- **Effetto:** i punteggi scendono in media di 1–5 punti, fino a 17 nei comuni dei castagneti (Garfagnana, Lunigiana) e fino a circa 40 nelle singole zone di robinia e olmi. Nessuno sale.

### Tipo di bosco nelle Marche (passo 8)

- **Fonte:** [CORINE Land Cover 2018](https://image.discomap.eea.europa.eu/arcgis/rest/services/Corine/CLC2018_WM/MapServer/0) dell'Agenzia europea dell'ambiente (Copernicus). Il servizio ISPRA previsto all'inizio non risponde.
- **Perché non sostituire la carta del 2007:** CORINE registra solo aree da 25 ettari in su. Usandola da sola il bosco medio per comune scende dal 23% al 15%, e 51 comuni che ne avevano più del 2% lo perdono del tutto.
- **Metodo** (`MarcheForest.cs`, uguale per comuni e zone di 1 km): ogni punto di bosco della carta 2007 prende il tipo di CORINE in quel punto. Dove CORINE non ha bosco, prende la composizione dei boschi noti del comune, a cui si aggiungono 100 ettari con la ripartizione tipica (85% latifoglie, 8% conifere, 7% misti), così pochi ettari non decidono per tutto il comune.

### Zone tartufigene (passo 7)

Ricerca del 22/12/2026. Fonti usate:

| Regione | Fonte | Specie | Comuni |
|---|---|---|---|
| Toscana | [L.R. 36/2023, allegato A](https://raccoltanormativa.consiglio.regione.toscana.it/class/download_doc.php?file_path=legge/2023/legge_2023_36_a1/legge_2023_36_a1_v1.pdf) | bianco | 81 |
| Toscana | stesso allegato, litorale grossetano | bianchetto | 8 |
| Umbria | [scheda regionale dei prodotti tradizionali](https://www.regione.umbria.it/documents/18/9035346/tartufon.pdf/561c1a71-1877-48e5-aa29-add3c2bcbe44) | nero pregiato | 15 |
| Marche | [IPLA – Regione Marche, 2000](https://static.regione.marche.it/Portals/0/Agricoltura/foreste/cartografia/relazinventariomarche.doc), carta dell'attitudine, 1:250.000 | nero pregiato | 57 |
| Marche | stessa carta, riprodotta in uno [studio sul metanodotto Recanati–Foligno](https://va.mite.gov.it/File/Documento/985810) (pag. 7) | bianco | 79 |

- **Marche:** la carta è un'immagine senza coordinate dentro il documento. È stata allineata ai confini regionali (EPSG:32633, 114 m per pixel, scarto mediano circa 60 m) e sono stati presi i comuni con almeno un terzo del territorio in classe "buona" o "discreta". È vocazione del terreno, non presenza accertata: nel file ha `vocation`, e l'app scrive "terreno adatto" invece di "zona nota". Il documento non indica una licenza: nel progetto ci sono solo i nomi dei comuni ricavati.
- **Lista a mano:** resta, perché copre zone che le fonti ufficiali non citano (es. bianchetto a San Miniato).
- **Altre specie:** per scorzone, uncinato, brumale e nero liscio non abbiamo trovato elenchi o carte ufficiali.

Carte che esistono ma non si possono usare:

- Toscana: la mappatura regionale è riservata per legge (L.R. 36/2023, art. 2);
- Umbria: le carte 1:25.000 delle ex comunità montane non sono più online; si possono chiedere ad AFOR o alla Regione;
- Marche: della carta gemella del bianco si trova solo una figura piccola; l'originale si può chiedere ad AMAP.

### Periodi migliori per specie (passo 6)

Riduzioni applicate:

| Specie | Riduzione del punteggio | Fonti |
|---|---|---|
| Bianco | −15% fine settembre e inizio ottobre, −10% metà ottobre, −5% fine ottobre | discrete |
| Nero pregiato | −20% da metà novembre, −15% metà marzo | buone |
| Scorzone | −15% fine maggio e inizio giugno, −10% metà giugno, −5% fine giugno | buone |
| Bianchetto | −5% gennaio e aprile | deboli: parlano di qualità, non di quantità |
| Nero liscio | −3% inizio ottobre | deboli: una sola |
| Uncinato, brumale | nessuna, solo una nota a fine stagione | nessun picco chiaro |

Le percentuali sono una nostra stima prudente: le fonti dicono quando rende di più, non di quanto.

- bianco: inizio ottobre debole, picco di solito a novembre ([guida Toscana](https://tvoi-concierge.com/it/guides/truffle-season-tuscany/), [Carlino 2023](https://www.ilrestodelcarlino.it/pesaro/cronaca/tartufo-bianco-pregiato-prezzo-2a7c3abf)). Il calo a fine dicembre è incerto: in Umbria è stata segnalata una raccolta più proficua dalla seconda metà di dicembre ([Regione Umbria, gennaio 2023](https://consiglio.regione.umbria.it/node/74402/printable/pdf));
- scorzone: prima produzione a maggio–giugno, la più abbondante e migliore da luglio a settembre ([Regione Marche 2024](https://www.regione.marche.it/Portals/0/Agricoltura/Tartuficoltura/Schede%20sul%20tartufo%20delle%20Marche%20rev2024.pdf)). In Ungheria il picco è metà giugno–metà agosto ([Büntgen 2017](https://journals.plos.org/plosone/article?id=10.1371/journal.pone.0170375)). Quindi giugno un po' ridotto, luglio e agosto pieni;
- bianchetto: matura da dicembre ad aprile, periodo migliore febbraio–marzo ([Regione Marche 2024](https://www.regione.marche.it/Portals/0/Agricoltura/Tartuficoltura/Schede%20sul%20tartufo%20delle%20Marche%20rev2024.pdf)). Quindi gennaio e aprile ridotti. È un giudizio di qualità, non di quantità;
- nero pregiato: matura da inizio dicembre a inizio marzo ([Regione Marche 2024](https://www.regione.marche.it/Portals/0/Agricoltura/Tartuficoltura/Schede%20sul%20tartufo%20delle%20Marche%20rev2024.pdf)). Riduzione solo prima e dopo (seconda metà di novembre, metà marzo): nessun picco affidabile all'interno;
- nero liscio: fruttifica da settembre a dicembre ([Regione Marche 2024](https://www.regione.marche.it/Portals/0/Agricoltura/Tartuficoltura/Schede%20sul%20tartufo%20delle%20Marche%20rev2024.pdf)) e matura circa 20 giorni prima del bianco ([Antropocene](https://antropocene.it/en/2019/06/15/tuber-macrosporum/)). Indizio debole: al massimo la curva del bianco anticipata di due fasce;
- uncinato: produzione migliore da ottobre a dicembre, cioè tutta la stagione ([Regione Marche 2024](https://www.regione.marche.it/Portals/0/Agricoltura/Tartuficoltura/Schede%20sul%20tartufo%20delle%20Marche%20rev2024.pdf)). Una sola fonte indica novembre–dicembre ([GIFT 2026](https://www.greatitalianfoodtrade.it/funghi-e-tartufi/tartufo-estivo-italiano-scorzone/)). Nessuna riduzione;
- brumale: più frequente da gennaio a marzo, cioè tutta la stagione ([Agrituber](https://www.agrituber.it/tartufi/tartufo-invernale.php)). Nessuna riduzione;
- non abbiamo trovato conteggi per settimana o per mese in Italia, quindi niente valori per singolo giorno.

### Date legali di raccolta (passi 3 e 4)

Verificate sui testi di legge il 22/12/2026. I dati sono in `species.json`, campo `legal`.

| Specie | Toscana | Umbria | Marche |
|---|---|---|---|
| Bianco | 1/10–15/1 | ultima dom. di settembre–31/12 | 1/10–15/1 |
| Nero pregiato | 15/11–15/3 | 1/12–15/3 | 1/12–15/3 (dal 15/11 nei comuni al confine con l'Abruzzo) |
| Bianchetto | 15/1–15/4 | 15/1–15/4 | 15/1–15/4 |
| Scorzone | 1/6–31/8 e 1/10–30/11 | ultima dom. di maggio–31/8 | 1/6–31/8 e 1/10–31/12 |
| Uncinato | 1/10–15/1 | 1/10–31/1 | 1/10–31/12 |
| Brumale | 15/1–15/4 | 1/1–15/3 | 1/1–15/3 |
| Nero liscio | 1/10–31/12 | 1/10–31/12 | 1/10–31/12 |

- Toscana: [L.R. 36/2023](https://www.comune.pontassieve.fi.it/system/files/2026-08/legge_2023_36_v9-1.pdf), art. 8 (testo aggiornato all'11/07/2024). Maggio e settembre sono chiusi per tutte le specie.
- Umbria: [L.R. 12/2015](https://leggi.alumbria.it/mostra_atto.php?id=81446&v=FI%2CTE%2CIS%2CVE%2CSA&m=5), art. 110 (versione vigente dal 14/11/2024). La Giunta può variare le date in base al clima.
- Marche: [allegato A della L.R. 5/2013](https://www.consiglio.marche.it/banche_dati_e_documentazione/iter_degli_atti/pdl/pdf/d_leg274_11.pdf), sostituito dalla legge approvata il 6/8/2024 (L.R. 17/2024).

Come le usa l'app:

- `seasonMonths` in `species.json` contiene i mesi in cui almeno una regione è aperta: per quelli la pipeline calcola il punteggio. Un test controlla che coincida con `legal`.
- La chiusura regione per regione la applica la webapp (`web/src/season.ts`), per fascia del mese.
- I mesi subito prima di `seasonStart` (es. scorzone a maggio) usano le piogge della stagione che sta per iniziare, non quelle dell'anno prima.
- Nero pregiato nelle Marche: la deroga dal 15 novembre nei comuni al confine con l'Abruzzo è scritta nella pagina Info, ma sulla mappa quei comuni restano chiusi fino al 1° dicembre, perché manca un elenco ufficiale.
