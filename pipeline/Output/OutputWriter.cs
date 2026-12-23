using TartufoMap.Pipeline.Model;
using TartufoMap.Pipeline.Scoring;
using TartufoMap.Pipeline.Sources;

namespace TartufoMap.Pipeline.Output;

/// <summary>Scrive i JSON statici letti dalla webapp (web/public/data).</summary>
public sealed class OutputWriter(Paths paths, Action<string> log)
{
    public void Write(
        List<Comune> comuni,
        List<Species> species,
        WeatherSet weather,
        GridFile? grid,
        IEnumerable<string> weatherCredits,
        DateOnly today,
        DateOnly chartStart,
        int monthsBack,
        int monthsAhead,
        double unitsUsed)
    {
        var current = new DateOnly(today.Year, today.Month, 1);
        var months = Enumerable.Range(-monthsBack, monthsBack + monthsAhead + 1).Select(i => current.AddMonths(i)).ToList();
        var monthKeys = months.Select(m => m.ToString("yyyy-MM")).ToList();
        var cellOf = weather.KeyOf;

        // Meteo corretto per la quota: media spostata di -0,55 °C e minima di -0,45 °C ogni 100 m sopra il punto meteo (fasce da 100 m).
        var shifted = new Dictionary<(string Key, int Band), WeatherSeries>();
        int BandOf(string key, double elev) =>
            grid?.WeatherElev?.TryGetValue(WeatherStore.CellOf(key), out var refElev) == true ? WeatherStore.Band(elev, refElev) : 0;
        WeatherSeries SeriesAt(string key, int band)
        {
            if (!shifted.TryGetValue((key, band), out var ws))
                shifted[(key, band)] = ws = weather.Series[key].Shifted(WeatherStore.BandShift(band));
            return ws;
        }
        WeatherSeries ComuneSeries(Comune c) =>
            SeriesAt(cellOf[c.Id], c.Elevations.Length == 0 ? 0 : BandOf(cellOf[c.Id], c.Elevations.Average()));

        // Punteggi per specie: una matrice comune × mese (0–100) + affidabilità.
        var details = comuni.ToDictionary(c => c.Id, _ => new Dictionary<string, object>());
        foreach (var s in species)
        {
            var scores = new Dictionary<string, int[]>();
            var weatherScores = new Dictionary<string, int[]>();
            var keyRain = new Dictionary<string, int[]>();
            var rel = new Dictionary<string, string>();
            // Finestra meteo decisiva del mese (peso maggiore): la mostriamo in classifica "solo meteo".
            var keyIdx = months.Select(m =>
            {
                var win = ScoringEngine.WindowsFor(s, m.Month);
                return Array.IndexOf(win, win.MaxBy(x => x.Weight));
            }).ToArray();
            var keyWin = months.Select((m, i) => s.SeasonMonths.Contains(m.Month) ? ScoringEngine.WindowsFor(s, m.Month)[keyIdx[i]] : null).ToArray();
            var mainWin = s.Windows.MaxBy(x => x.Weight)!;
            string?[] keyPeriods = new string?[months.Count];
            foreach (var c in comuni)
            {
                var w = ComuneSeries(c);
                var results = months.Select(m => ScoringEngine.Score(c, s, w, m.Year, m.Month)).ToList();
                scores[c.Id] = results.Select(r => (int)Math.Round(r.Score * 100)).ToArray();
                weatherScores[c.Id] = results.Select(r => (int)Math.Round(r.Weather * 100)).ToArray();
                keyRain[c.Id] = results.Select((r, i) => r.InSeason ? (int)Math.Round(r.Windows[keyIdx[i]].Rain) : -1).ToArray();
                for (int i = 0; i < results.Count; i++)
                    if (results[i].InSeason) keyPeriods[i] ??= results[i].Windows[keyIdx[i]].Period;
                rel[c.Id] = new string(results.Select(r => !r.InSeason ? '-' : r.Reliability switch
                {
                    Reliability.High => 'a',
                    Reliability.Medium => 'm',
                    _ => 'b',
                }).ToArray());

                var hab = ScoringEngine.Habitat(c, s);
                details[c.Id][s.Id] = new
                {
                    habitat = hab,
                    knownBy = c.KnownBy.GetValueOrDefault(s.Id)?.Select(x => x.Label),
                    vocation = c.IsVocationOnly(s.Id) ? true : (bool?)null,
                    months = results
                        .Select((r, i) => (r, key: monthKeys[i]))
                        .Where(x => x.r.InSeason)
                        .ToDictionary(x => x.key, x => new
                        {
                            s = (int)Math.Round(x.r.Score * 100),
                            w = x.r.Weather,
                            rel = x.r.Reliability.ToString().ToLowerInvariant(),
                            win = x.r.Windows.Select(wr => new
                            {
                                l = wr.Label,
                                p = wr.Period,
                                sc = wr.Score,
                                t = wr.Text,
                                src = SourceCode(wr.Source),
                                ms = wr.RainMeasured > 0 ? wr.RainMeasured : (double?)null,
                                mt = wr.TempMeasured > 0 ? wr.TempMeasured : (double?)null,
                            }),
                        }),
                };
            }
            var known = comuni.Where(c => c.IsKnownFor(s.Id)).Select(c => c.Id).ToList();
            Json.Write(Path.Combine(paths.WebDataDir, "scores", s.Id + ".json"), new
            {
                months = monthKeys,
                scores,
                weather = weatherScores,
                rel,
                known,
                vocation = comuni.Where(c => c.IsVocationOnly(s.Id)).Select(c => c.Id),
                key = new
                {
                    label = mainWin.Label,
                    opt = mainWin.Rain?.Opt,
                    labels = keyWin.Select(x => x?.Label),
                    opts = keyWin.Select(x => x?.Rain?.Opt),
                    periods = keyPeriods,
                    rain = keyRain,
                },
            });
        }

        // Dettaglio per comune: habitat, motivi e meteo mensile per il grafico.
        var chartMonths = new List<DateOnly>();
        for (var m = new DateOnly(chartStart.Year, chartStart.Month, 1); m <= months[^1]; m = m.AddMonths(1)) chartMonths.Add(m);
        foreach (var c in comuni)
        {
            var w = ComuneSeries(c);
            var monthly = chartMonths.Select(m => w.Month(m.Year, m.Month)).ToList();
            var elev = c.Elevations.Length > 0 ? c.Elevations : [0];
            Json.Write(Path.Combine(paths.WebDataDir, "detail", c.Id + ".json"), new
            {
                id = c.Id,
                name = c.Name,
                prov = c.Prov,
                region = c.Region,
                lat = c.Lat,
                lon = c.Lon,
                elev = new { min = elev.Min(), mean = Math.Round(elev.Average()), max = elev.Max() },
                known = c.KnownSpecies,
                cell = WeatherStore.CellOf(cellOf[c.Id]),
                rainStations = weather.Measured.TryGetValue(c.Id, out var mr) ? new { n = mr.Stations, km = mr.NearestKm, by = mr.Label } : null,
                tempStations = weather.Temps?.TryGetValue(c.Id, out var mt) == true ? new { n = mt.Stations, km = mt.NearestKm, year = w.Aggregate(today.AddDays(-365), today.AddDays(-1)).TempMeasured } : null,
                landCover = c.LandCover?.OrderByDescending(x => x.Value).ToDictionary(x => x.Key, x => Math.Round(x.Value, 3)),
                landCoverSource = c.LandCoverSource,
                soil = c.Soil?.OrderByDescending(x => x.Value).ToDictionary(x => x.Key, x => x.Value),
                soilSource = c.SoilSource,
                soilChem = c.SoilChem,
                trees = c.Trees,
                weather = new
                {
                    months = chartMonths.Select(m => m.ToString("yyyy-MM")),
                    rain = monthly.Select(x => x.Rain),
                    tmean = monthly.Select(x => x.TMean),
                    src = monthly.Select(x => SourceCode(x.Source)),
                    ms = weather.Measured.ContainsKey(c.Id) ? monthly.Select(x => x.RainMeasured) : null,
                    normalRain = Enumerable.Range(1, 12).Select(m => w.Normal(m).Rain),
                    normalT = Enumerable.Range(1, 12).Select(m => w.Normal(m).TMean),
                },
                species = details[c.Id],
            });
        }

        if (grid is null) log("grid.json assente: niente griglia da 1 km (esegui 'grid').");
        else WriteGrid(grid, comuni, species, months, chartMonths, weather, BandOf, SeriesAt);

        File.Copy(paths.SpeciesFile, Path.Combine(paths.WebDataDir, "species.json"), overwrite: true);
        Json.Write(Path.Combine(paths.WebDataDir, "meta.json"), new
        {
            generatedAt = DateTime.UtcNow,
            today = today.ToString("yyyy-MM-dd"),
            months = monthKeys,
            comuni = comuni.Count,
            habitatEstimated = comuni.All(c => c.LandCover is null),
            soilEstimated = comuni.All(c => c.Soil is null),
            openMeteoUnits = Math.Round(unitsUsed),
            // pluviometri che ora non sono affidabili: la pioggia in diretta li salta
            badGauges = weather.BadGauges,
            sources = (string[])
            [
                "Meteo: Open-Meteo (ERA5/ECMWF IFS, previsioni 16 gg, stagionale ECMWF SEAS5) – CC BY 4.0",
                .. weatherCredits,
                "Confini comunali: ISTAT via openpolis/geojson-italy",
                "Quote: EU-DEM 25 m (Copernicus) via OpenTopoData",
                "Uso del suolo: Regione Toscana (Uso e Copertura del Suolo 2019, Geoscopio), Regione Umbria (CORINE Land Cover 2018), Regione Marche (Carta Uso del Suolo 2007, con il tipo di bosco da CORINE Land Cover 2018, Agenzia europea dell'ambiente) – CC BY 4.0 / Copernicus",
                "Terreno: Regione Toscana (DB Pedologico, anche calcare e pH; dati rielaborati), Regione Umbria (Carta geologica), Regione Marche (Carta geologica 1:10.000) – CC BY 4.0",
                "Tipi di alberi: ISPRA, Carta della Natura, carte degli habitat di Marche (Papallo, Bagnaia, Bianco, Ceralli 2022), Umbria (Papallo, Bianco, Cardillo 2025) e Toscana (Casella, Angelini, Bianco, Papallo 2019) – CC BY 4.0, dati rielaborati",
                "Zone tartufigene: Regione Toscana (L.R. 36/2023, allegato A), Regione Umbria (scheda dei prodotti tradizionali), IPLA – Regione Marche (carte del bianco e del nero pregiato, 2000), più una lista di zone tradizionali compilata a mano",
                "Mappa satellitare: Esri World Imagery",
            ],
        });
        log($"Scritti i dati per {comuni.Count} comuni, {species.Count} specie, {months.Count} mesi in {paths.WebDataDir}");
    }

    /// <summary>
    /// Griglia da ~1 km (se grid.json esiste): celle, habitat per specie (0–100), punteggio meteo per cella meteo e mese,
    /// dettaglio delle celle per comune. Il punteggio di una cella = habitat × meteo / 100, calcolato nell'app.
    /// </summary>
    private void WriteGrid(GridFile grid, List<Comune> comuni, List<Species> species, List<DateOnly> months, List<DateOnly> chartMonths,
        WeatherSet weather, Func<string, double, int> bandOf, Func<string, int, WeatherSeries> seriesAt)
    {
        var dir = Path.Combine(paths.WebDataDir, "grid");
        Directory.CreateDirectory(Path.Combine(dir, "detail"));
        var byId = comuni.ToDictionary(c => c.Id);
        var comuneIds = comuni.Select(c => c.Id).ToList();
        var comuneIdx = comuneIds.Select((id, k) => (id, k)).ToDictionary(x => x.id, x => x.k);
        var cells = grid.Cells.Where(g => byId.ContainsKey(g.C)).ToList();

        // meteo di ogni cella della griglia: quello del suo comune (nei comuni grandi con la pioggia del suo riquadro), alla fascia di quota (100 m) della cella
        string KeyOf(GridCell g)
        {
            var own = weather.KeyOf[g.C];
            var zone = WeatherStore.ZoneKey(own, byId[g.C], grid, g);
            return weather.Series.ContainsKey(zone) ? zone : own;
        }
        var rainOf = new Dictionary<string, object>();
        // stessi mesi del grafico del comune (from = il primo), con le 12 medie storiche della zona
        object? OwnRain(GridCell g)
        {
            var key = KeyOf(g);
            if (key == weather.KeyOf[g.C]) return null;
            if (rainOf.TryGetValue(key, out var own)) return own;
            var ws = weather.Series[key];
            return rainOf[key] = new
            {
                from = chartMonths[0].ToString("yyyy-MM"),
                mm = chartMonths.Select(m => Math.Round(ws.Month(m.Year, m.Month).Rain)).ToArray(),
                normal = Enumerable.Range(1, 12).Select(m => Math.Round(ws.Normal(m).Rain)).ToArray(),
            };
        }
        var wKeys = new List<(string Key, int Band)>();
        var wIdx = new Dictionary<(string, int), int>();
        int WeatherOf(GridCell g)
        {
            var own = KeyOf(g);
            var key = (own, g.E.Length == 0 ? 0 : bandOf(own, g.E[1]));
            if (!wIdx.TryGetValue(key, out var k)) { k = wKeys.Count; wKeys.Add(key); wIdx[key] = k; }
            return k;
        }
        var w = cells.Select(WeatherOf).ToArray();
        static string WName((string Key, int Band) x) => $"{x.Key}@{x.Band}";
        // versione delle combinazioni: cells.json e i file delle specie vanno usati insieme solo se coincide
        var version = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('|', wKeys.Select(WName)))))[..12];

        // "zona nota" sfumata: quota di celle in comuni noti entro 2 celle (~2 km), così il confine comunale non fa un gradino
        var at = new Dictionary<(int, int), int>();
        for (int k = 0; k < cells.Count; k++) at[(cells[k].I, cells[k].J)] = k;
        double[] KnownShare(Species s)
        {
            var kn = cells.Select(g => byId[g.C].KnownLevel(s.Id)).ToArray();
            var r = new double[cells.Count];
            for (int k = 0; k < cells.Count; k++)
            {
                int n = 0;
                double yes = 0;
                for (int di = -2; di <= 2; di++)
                    for (int dj = -2; dj <= 2; dj++)
                        if (at.TryGetValue((cells[k].I + di, cells[k].J + dj), out var q)) { n++; yes += kn[q]; }
                r[k] = yes / n;
            }
            return r;
        }

        static string B64<T>(T[] a) where T : struct => Convert.ToBase64String(System.Runtime.InteropServices.MemoryMarshal.AsBytes(a.AsSpan()));
        Json.Write(Path.Combine(dir, "cells.json"), new
        {
            lon0 = grid.Lon0, lat0 = grid.Lat0, dlon = grid.Dlon, dlat = grid.Dlat,
            n = cells.Count,
            i = B64(cells.Select(g => (short)g.I).ToArray()),
            j = B64(cells.Select(g => (short)g.J).ToArray()),
            c = B64(cells.Select(g => (ushort)comuneIdx[g.C]).ToArray()),
            w = B64(w.Select(x => (ushort)x).ToArray()),
            loc = B64(cells.Select(g => (ushort)(g.Loc < 0 ? ushort.MaxValue : g.Loc)).ToArray()),
            v = version,
            comuni = comuneIds,
            names = grid.Localities,
        });

        var any = comuni[0];
        foreach (var s in species)
        {
            var known = KnownShare(s);
            var hab = cells.Select((g, k) => (byte)Math.Round(100 * ScoringEngine.CellHabitat(g, byId[g.C], s, known[k]))).ToArray();
            var weatherScores = wKeys.ToDictionary(WName, k => months
                .Select(m => (int)Math.Round(100 * ScoringEngine.Score(any, s, seriesAt(k.Key, k.Band), m.Year, m.Month).Weather)).ToArray());
            Json.Write(Path.Combine(dir, $"{s.Id}.json"), new { h = B64(hab), v = version, weather = weatherScores, wcells = wKeys.Select(WName) });
        }

        foreach (var grp in cells.Select((g, k) => (g, k)).GroupBy(x => x.g.C))
            Json.Write(Path.Combine(dir, "detail", $"{grp.Key}.json"), grp.Select(x => new
            {
                k = x.k, e = x.g.E, sl = x.g.Sl, su = x.g.Su, no = x.g.No, fl = x.g.Fl, wa = x.g.Wa, im = x.g.Im, ea = x.g.Ea, we = x.g.We, lc = x.g.Lc, so = x.g.So, ch = x.g.Ch, tr = x.g.Tr, r = OwnRain(x.g),
            }));
        log($"Griglia: {cells.Count} celle, {wKeys.Count} combinazioni cella meteo × fascia di quota");
    }

    private static string SourceCode(DataSource s) => s switch
    {
        DataSource.Observed => "oss",
        DataSource.Forecast => "prev",
        DataSource.Seasonal => "stag",
        _ => "clim",
    };
}
