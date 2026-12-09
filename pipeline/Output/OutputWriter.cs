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
        Dictionary<string, WeatherSeries> weatherByCell,
        DateOnly today,
        DateOnly chartStart,
        int monthsBack,
        int monthsAhead,
        double unitsUsed)
    {
        var current = new DateOnly(today.Year, today.Month, 1);
        var months = Enumerable.Range(-monthsBack, monthsBack + monthsAhead + 1).Select(i => current.AddMonths(i)).ToList();
        var monthKeys = months.Select(m => m.ToString("yyyy-MM")).ToList();
        var cellOf = comuni.ToDictionary(c => c.Id, c => WeatherStore.CellKey(c.Lat, c.Lon, WeatherStore.FineStep));

        // Punteggi per specie: una matrice comune × mese (0–100) + affidabilità.
        var details = comuni.ToDictionary(c => c.Id, _ => new Dictionary<string, object>());
        foreach (var s in species)
        {
            var scores = new Dictionary<string, int[]>();
            var weatherScores = new Dictionary<string, int[]>();
            var keyRain = new Dictionary<string, int[]>();
            var rel = new Dictionary<string, string>();
            // Finestra meteo decisiva (peso maggiore): la mostriamo in classifica "solo meteo".
            int keyIdx = Array.IndexOf(s.Windows, s.Windows.MaxBy(x => x.Weight));
            string?[] keyPeriods = new string?[months.Count];
            foreach (var c in comuni)
            {
                var w = weatherByCell[cellOf[c.Id]];
                var results = months.Select(m => ScoringEngine.Score(c, s, w, m.Year, m.Month)).ToList();
                scores[c.Id] = results.Select(r => (int)Math.Round(r.Score * 100)).ToArray();
                weatherScores[c.Id] = results.Select(r => (int)Math.Round(r.Weather * 100)).ToArray();
                keyRain[c.Id] = results.Select(r => r.InSeason ? (int)Math.Round(r.Windows[keyIdx].Rain) : -1).ToArray();
                for (int i = 0; i < results.Count; i++)
                    if (results[i].InSeason) keyPeriods[i] ??= results[i].Windows[keyIdx].Period;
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
                key = new { label = s.Windows[keyIdx].Label, opt = s.Windows[keyIdx].Rain?.Opt, periods = keyPeriods, rain = keyRain },
            });
        }

        // Dettaglio per comune: habitat, motivi e meteo mensile per il grafico.
        var chartMonths = new List<DateOnly>();
        for (var m = new DateOnly(chartStart.Year, chartStart.Month, 1); m <= months[^1]; m = m.AddMonths(1)) chartMonths.Add(m);
        foreach (var c in comuni)
        {
            var w = weatherByCell[cellOf[c.Id]];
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
                cell = cellOf[c.Id],
                landCover = c.LandCover?.OrderByDescending(x => x.Value).ToDictionary(x => x.Key, x => Math.Round(x.Value, 3)),
                landCoverSource = c.LandCoverSource,
                soil = c.Soil?.OrderByDescending(x => x.Value).ToDictionary(x => x.Key, x => x.Value),
                soilSource = c.SoilSource,
                weather = new
                {
                    months = chartMonths.Select(m => m.ToString("yyyy-MM")),
                    rain = monthly.Select(x => x.Rain),
                    tmean = monthly.Select(x => x.TMean),
                    src = monthly.Select(x => SourceCode(x.Source)),
                    normalRain = Enumerable.Range(1, 12).Select(m => w.Normal(m).Rain),
                    normalT = Enumerable.Range(1, 12).Select(m => w.Normal(m).TMean),
                },
                species = details[c.Id],
            });
        }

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
            sources = new[]
            {
                "Meteo: Open-Meteo (ERA5/ECMWF IFS, previsioni 16 gg, stagionale ECMWF SEAS5) – CC BY 4.0",
                "Confini comunali: ISTAT via openpolis/geojson-italy",
                "Quote: EU-DEM 25 m (Copernicus) via OpenTopoData",
                "Uso del suolo: Regione Toscana (Uso e Copertura del Suolo 2019, Geoscopio), Regione Umbria (CORINE Land Cover 2018), Regione Marche (Carta Uso del Suolo 2007) – CC BY 4.0 / Copernicus",
                "Terreno: Regione Toscana (DB Pedologico), Regione Umbria (Carta geologica), Regione Marche (Carta geologica 1:10.000) – CC BY 4.0",
                "Mappa satellitare: Esri World Imagery",
            },
        });
        log($"Scritti i dati per {comuni.Count} comuni, {species.Count} specie, {months.Count} mesi in {paths.WebDataDir}");
    }

    private static string SourceCode(DataSource s) => s switch
    {
        DataSource.Observed => "oss",
        DataSource.Forecast => "prev",
        DataSource.Seasonal => "stag",
        _ => "clim",
    };
}
