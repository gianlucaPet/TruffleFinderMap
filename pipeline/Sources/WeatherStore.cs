using System.Globalization;
using System.Text.Json;
using TartufoMap.Pipeline.Model;
using TartufoMap.Pipeline.Scoring;

namespace TartufoMap.Pipeline.Sources;

public sealed record Cell(string Key, GeoPoint Point, List<string> ComuneIds);

/// <summary>Serie meteo pronte: KeyOf dice quale serie usa ogni comune, Measured e Temps i comuni con pioggia e temperature misurate da stazioni vicine.</summary>
public sealed record WeatherSet(Dictionary<string, WeatherSeries> Series, Dictionary<string, string> KeyOf, Dictionary<string, MeasuredRain> Measured, IReadOnlyList<string>? BadGauges = null,
    Dictionary<string, MeasuredTemp>? Temps = null);

/// <summary>
/// Costruisce le serie meteo per cella. Celle "fini" (0,25°, circa 25 km) per osservato, previsione e stagionale;
/// celle "larghe" (0,5°) per la climatologia, che costa molte chiamate e si scarica una sola volta.
/// </summary>
public sealed class WeatherStore(OpenMeteoClient client, Paths paths, Action<string> log, RainStations? stations = null,
    TempStations? thermometers = null, GridFile? grid = null)
{
    public const double FineStep = 0.25;
    public const double CoarseStep = 0.5;
    public const int ClimFirstYear = 2017;
    public const int ClimLastYear = 2024;
    private const int ArchiveLagDays = 7;
    /// <summary>Di quanti giorni può essere indietro lo storico se Open-Meteo non risponde: quelli recenti li danno le stazioni.</summary>
    private const int MaxArchiveGapDays = 30;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private sealed record DailyCache(DateOnly Start, List<double?> Rain, List<double?> TMean, List<double?> TMin)
    {
        public DateOnly End => Start.AddDays(Rain.Count - 1);
    }

    public static List<Cell> BuildCells(IEnumerable<Comune> comuni, double step) =>
        comuni.GroupBy(c => CellKey(c.Lat, c.Lon, step))
            .Select(g => new Cell(g.Key, new GeoPoint(Math.Round(g.Average(c => c.Lat), 4), Math.Round(g.Average(c => c.Lon), 4)), g.Select(c => c.Id).ToList()))
            .OrderBy(c => c.Key)
            .ToList();

    public static string CellKey(double lat, double lon, double step) =>
        string.Create(Inv, $"{Math.Round(lat / step) * step:0.00}_{Math.Round(lon / step) * step:0.00}");

    /// <summary>Chiave della serie di un comune con pioggia misurata: cella meteo + comune.</summary>
    public static string ComuneKey(string cell, string comuneId) => $"{cell}#{comuneId}";

    /// <summary>Lato (km) dei riquadri con una pioggia propria dentro un comune.</summary>
    private const double RainTileKm = 8;

    /// <summary>
    /// Chiave della serie di una zona: quella del comune entro circa 4 km dal suo centro, altrimenti quella del riquadro
    /// di 8 km in cui cade. comuneKey = chiave della serie del comune.
    /// </summary>
    public static string ZoneKey(string comuneKey, Comune c, GridFile grid, GridCell g)
    {
        var (lat, lon) = grid.Center(g);
        int a = (int)Math.Round((lat - c.Lat) * 111.2 / RainTileKm), b = (int)Math.Round((lon - c.Lon) * 81 / RainTileKm);
        return (a, b) == (0, 0) || !comuneKey.Contains('#') ? comuneKey : $"{comuneKey}.{a},{b}";
    }

    /// <summary>Cella meteo di una serie (la parte prima di "#").</summary>
    public static string CellOf(string key) => key.Split('#')[0];

    /// <summary>Fascia di quota (100 m) di un punto rispetto al punto meteo della cella, e spostamento di temperatura che le corrisponde.</summary>
    public static int Band(double elev, double refElev) => (int)Math.Round((elev - refElev) / 100);
    public static (double Mean, double Min) BandShift(int band) => (band * 100 * WeatherSeries.MeanLapse, band * 100 * WeatherSeries.MinLapse);

    /// <summary>
    /// Una serie per ogni cella fine e, dove ci sono pluviometri vicini, una per comune: pioggia e temperature
    /// passate delle stazioni, il resto dal modello corretto con lo scarto misurato in quel comune.
    /// </summary>
    public async Task<WeatherSet> BuildAsync(List<Comune> comuni, DateOnly today, DateOnly obsStart)
    {
        var fine = BuildCells(comuni, FineStep);
        var coarse = BuildCells(comuni, CoarseStep);
        log($"Celle meteo: {fine.Count} fini ({FineStep}°), {coarse.Count} larghe ({CoarseStep}°)");

        var daily = await UpdateArchiveAsync(fine, today, obsStart);
        var climByCoarse = await LoadClimatologyAsync(coarse);

        log("Previsioni 16 giorni…");
        var forecast = await OrLastAsync("forecast", fine, today, p => client.ForecastAsync(p, 14, 16), required: true) ?? fine.Select(_ => new List<DailyRow>()).ToList();

        log("Previsioni stagionali (anomalie mensili)…");
        var seasonal = await OrLastAsync("seasonal", fine, today, client.SeasonalAsync);

        var comuneCoarse = comuni.ToDictionary(c => c.Id, c => CellKey(c.Lat, c.Lon, CoarseStep));
        if (stations is not null) await stations.LoadAsync(today);
        if (thermometers is not null) await thermometers.LoadAsync(today, stations?.Archives ?? []);

        var cellsOf = grid?.Cells.ToLookup(g => g.C);
        var result = new Dictionary<string, WeatherSeries>();
        var keyOf = new Dictionary<string, string>();
        var measured = new Dictionary<string, MeasuredRain>();
        var temps = new Dictionary<string, MeasuredTemp>();
        var biases = new List<double>();
        var byId = comuni.ToDictionary(c => c.Id);
        var shifts = new List<double>();
        for (int i = 0; i < fine.Count; i++)
        {
            var cell = fine[i];
            var cache = daily[cell.Key];
            var coarseNormals = NormalsFor(cell, comuneCoarse, climByCoarse);
            var normals = coarseNormals is null ? NormalsFromDaily(cache) : Calibrate(coarseNormals, cache);
            if (coarseNormals is not null) shifts.Add(normals[6].TMean - coarseNormals[6].TMean);
            result[cell.Key] = Series(i, normals, null, null, TempBias.None);
            foreach (var id in cell.ComuneIds)
            {
                keyOf[id] = cell.Key;
                var c = byId[id];
                var rain = stations?.At(c.Lat, c.Lon);
                var temp = TempAt(c, cell.Key);
                if (rain is null && temp is null) continue;
                if (rain is not null) measured[id] = rain;
                var bias = TempBias.None;
                if (temp is not null)
                {
                    temps[id] = temp;
                    bias = TempBias.From(Enumerable.Range(0, cache.Rain.Count).Where(d => cache.TMean[d] is not null && cache.TMin[d] is not null)
                        .Select(d => (cache.Start.AddDays(d), cache.TMean[d]!.Value, cache.TMin[d]!.Value)), temp);
                    biases.Add(bias.Mean.Average());
                }
                keyOf[id] = ComuneKey(cell.Key, id);
                result[keyOf[id]] = Series(i, bias.Apply(rain is null ? normals : WithMeasuredRain(normals, rain)), rain, temp, bias);

                // comuni grandi: le zone lontane dal centro hanno la pioggia delle stazioni vicine a loro
                if (rain is null || stations is null || cellsOf is null) continue;
                foreach (var tile in cellsOf[id].GroupBy(g => ZoneKey(keyOf[id], c, grid!, g)).Where(t => t.Key != keyOf[id]))
                {
                    var points = tile.Select(grid!.Center).ToList();
                    if (stations.At(points.Average(p => p.Lat), points.Average(p => p.Lon)) is { } near)
                        result[tile.Key] = Series(i, bias.Apply(WithMeasuredRain(normals, near)), near, temp, bias);
                }
            }
        }
        if (shifts.Count > 0)
            log($"Normali allineate ai punti meteo: {shifts.Count} celle, scarto di temperatura medio {shifts.Average(Math.Abs):0.0} °C, massimo {shifts.Max(Math.Abs):0.0} °C");
        if (stations is not null) log($"Pioggia misurata da stazioni vicine: {measured.Count} comuni su {comuni.Count}");
        log($"Pioggia per zona nei comuni grandi: {result.Keys.Count(k => k.Split('#') is [_, var z] && z.Contains('.'))} riquadri in più");
        if (thermometers is not null && biases.Count > 0)
            log($"Temperature misurate da stazioni vicine: {temps.Count} comuni su {comuni.Count}, modello corretto in media di {biases.Average():+0.0;-0.0} °C (da {biases.Min():+0.0;-0.0} a {biases.Max():+0.0;-0.0})");
        return new WeatherSet(result, keyOf, measured, stations?.Suspects, temps);

        // stimate alla quota media del comune, poi riportate al punto meteo: chi legge la serie la sposta di nuovo alla sua fascia di quota
        MeasuredTemp? TempAt(Comune c, string cell)
        {
            if (thermometers is null || c.Elevations.Length == 0 || grid?.WeatherElev?.TryGetValue(cell, out var refElev) != true) return null;
            double elev = c.Elevations.Average();
            var back = BandShift(Band(elev, refElev));
            return thermometers.At(c.Lat, c.Lon, elev) is { } t
                ? t with { Mean = t.Mean.Select(v => v - back.Mean).ToArray(), Min = t.Min.Select(v => v - back.Min).ToArray() } : null;
        }

        WeatherSeries Series(int i, MonthlyWeather[] normals, MeasuredRain? rain, MeasuredTemp? temp, TempBias bias)
        {
            var cache = daily[fine[i].Key];
            var series = new WeatherSeries(normals);

            for (int d = 0; d < cache.Rain.Count; d++)
                if (cache.Rain[d] is { } r && cache.TMean[d] is { } tm && cache.TMin[d] is { } tn)
                {
                    // lo scarto vale per l'archivio: il modello delle previsioni sbaglia diversamente e corretto così peggiora
                    var date = cache.Start.AddDays(d);
                    SetDay(date, r, tm + bias.Mean[date.Month - 1], tn + bias.Min[date.Month - 1], DataSource.Observed);
                }

            foreach (var row in forecast[i])
            {
                if (row.Rain is not { } r || row.TMean is not { } tm || row.TMin is not { } tn) continue;
                bool past = row.Date < today;
                if (past && series.Daily.ContainsKey(row.Date)) continue; // l'archivio vince sul passato
                SetDay(row.Date, r, tm, tn, past ? DataSource.Observed : DataSource.Forecast);
            }

            // giorni passati che il modello non dà ma le stazioni sì (es. previsioni non aggiornate)
            for (var d = cache.Start; d < today; d = d.AddDays(1))
                if (!series.Daily.ContainsKey(d) && rain?.On(d) is { } mm && temp?.On(d) is { } t)
                    series.SetDay(d, new DailyWeather(mm, t.Mean, t.Min, DataSource.Observed, true, true));

            if (seasonal is not null)
                foreach (var a in seasonal[i])
                {
                    var n = normals[a.Month - 1];
                    double mm = Math.Max(n.Rain * 0.2, n.Rain + (a.RainAnomaly ?? 0));
                    double dt = a.TempAnomaly ?? 0;
                    int dry = (int)Math.Round(n.MaxDry * Math.Clamp(n.Rain / Math.Max(mm, 1), 0.5, 2.0));
                    series.SetSeasonal(a.Year, a.Month, new MonthlyWeather(Math.Round(mm, 1), Math.Round(n.TMean + dt, 1), Math.Round(n.TMinAbs + dt, 1), dry));
                }

            return series;

            // passato: misura se c'è, altrimenti il modello
            void SetDay(DateOnly date, double r, double tm, double tn, DataSource source)
            {
                bool past = source == DataSource.Observed;
                var mm = past ? rain?.On(date) : null;
                var t = past ? temp?.On(date) : null;
                series.SetDay(date, new DailyWeather(mm ?? r, t?.Mean ?? tm, t?.Min ?? tn, source, mm is not null, t is not null));
            }
        }
    }

    /// <summary>
    /// Normali con pioggia e siccità delle stazioni (stessi anni della climatologia), dove ci sono almeno 5 anni del mese;
    /// temperature invariate.
    /// </summary>
    public static MonthlyWeather[] WithMeasuredRain(MonthlyWeather[] normals, MeasuredRain rain)
    {
        var end = new DateOnly(ClimLastYear, 12, 31);
        var rows = new List<DailyRow>();
        for (int i = 0; i < rain.Rain.Length && rain.Start.AddDays(i) <= end; i++)
            if (rain.Rain[i] is { } mm) rows.Add(new DailyRow(rain.Start.AddDays(i), mm, 0, 0));
        var years = rows.GroupBy(r => (r.Date.Year, r.Date.Month)).Where(g => g.Count() >= 25).ToLookup(g => g.Key.Month);
        var clim = Normals(rows);
        return normals.Select((n, m) => years[m + 1].Count() < 5 ? n : n with { Rain = clim[m].Rain, MaxDry = clim[m].MaxDry }).ToArray();
    }

    private sealed record LastGood<T>(DateOnly Date, List<string> Keys, List<List<T>> Rows);

    /// <summary>Quanti giorni può avere una previsione salvata prima di preferirle le medie del mese.</summary>
    private const int LastGoodDays = 3;

    /// <summary>
    /// Scarica le previsioni dei punti; se il servizio non risponde o risponde male usa quelle dell'ultimo avvio riuscito, altrimenti null.
    /// Il passato è misurato dalle stazioni: una notte senza Open-Meteo non deve fermare l'aggiornamento.
    /// required: senza una previsione recente l'avvio si ferma con l'errore, così sul sito resta la mappa di ieri (tranne che per i limiti di chiamate).
    /// </summary>
    public async Task<List<List<T>>?> OrLastAsync<T>(string name, List<Cell> cells, DateOnly today, Func<IReadOnlyList<GeoPoint>, Task<List<List<T>>>> load, bool required = false)
    {
        var file = Path.Combine(paths.CacheDir, name + ".json");
        var keys = cells.Select(c => c.Key).ToList();
        try
        {
            var rows = await load(cells.Select(c => c.Point).ToList());
            Json.Write(file, new LastGood<T>(today, keys, rows));
            return rows;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LastGood<T>? last = null;
            try { if (File.Exists(file)) last = Json.Read<LastGood<T>>(file); } catch (JsonException) { }
            bool ok = last is not null && last.Keys.SequenceEqual(keys) && today.DayNumber - last.Date.DayNumber is >= 0 and <= LastGoodDays;
            log($"  {ex.Message}. " + (ok ? $"Uso le previsioni del {last!.Date:dd/MM/yyyy}." : "Nessuna previsione recente salvata."));
            if (!ok && required && ex is not QuotaExceededException) throw;
            return ok ? last!.Rows : null;
        }
    }

    private async Task<Dictionary<string, DailyCache>> UpdateArchiveAsync(List<Cell> cells, DateOnly today, DateOnly obsStart)
    {
        var archiveEnd = today.AddDays(-ArchiveLagDays);
        var caches = new Dictionary<string, DailyCache>();
        var toFetch = new List<(Cell Cell, DateOnly From)>();

        foreach (var cell in cells)
        {
            var file = Path.Combine(paths.CacheDir, "daily", cell.Key + ".json");
            DailyCache? cache = File.Exists(file) ? Json.Read<DailyCache>(file) : null;
            // uno storico un po' più corto si tiene: riscaricarlo tutto costa quasi il limite giornaliero di Open-Meteo
            if (cache is null || cache.Start > obsStart.AddMonths(3))
                cache = new DailyCache(obsStart, [], [], []);
            caches[cell.Key] = cache;
            var from = cache.Rain.Count == 0 ? cache.Start : cache.End.AddDays(1);
            if (from <= archiveEnd) toFetch.Add((cell, from));
        }

        try
        {
            await FetchArchiveGroupsAsync(toFetch, caches, archiveEnd);
        }
        catch (Exception ex) when (ex is QuotaExceededException || (ex is HttpRequestException or JsonException && caches.Values.All(c => c.Rain.Count > 0 && c.End >= today.AddDays(-MaxArchiveGapDays))))
        {
            // con lo storico vuoto o vecchio un servizio fermo blocca l'avvio: meglio la mappa di ieri di una con le medie al posto del meteo
            log($"  {ex.Message}. Continuo con i dati già in cache; il resto al prossimo avvio (o usa --wait).");
        }
        return caches;
    }

    private async Task FetchArchiveGroupsAsync(List<(Cell Cell, DateOnly From)> toFetch, Dictionary<string, DailyCache> caches, DateOnly archiveEnd)
    {
        foreach (var group in toFetch.GroupBy(t => t.From))
        {
            var list = group.ToList();
            int days = archiveEnd.DayNumber - group.Key.DayNumber + 1;
            log($"Archivio storico: {list.Count} celle, {group.Key:yyyy-MM-dd} → {archiveEnd:yyyy-MM-dd} ({days} giorni)…");
            foreach (var chunk in list.Chunk(Math.Max(1, (int)(400 / Math.Max(1.0, days / 14.0)))))
            {
                var rows = await client.ArchiveAsync(chunk.Select(c => c.Cell.Point).ToList(), group.Key, archiveEnd);
                for (int i = 0; i < chunk.Length; i++)
                {
                    var cache = caches[chunk[i].Cell.Key];
                    var valid = rows[i];
                    // Gli ultimi giorni possono essere ancora vuoti: non li salvo, li riprendo domani.
                    int last = valid.FindLastIndex(r => r.Rain is not null && r.TMean is not null);
                    foreach (var r in valid.Take(last + 1))
                    {
                        cache.Rain.Add(r.Rain); cache.TMean.Add(r.TMean); cache.TMin.Add(r.TMin);
                    }
                    Json.Write(Path.Combine(paths.CacheDir, "daily", chunk[i].Cell.Key + ".json"), cache);
                }
            }
        }
    }

    private async Task<Dictionary<string, MonthlyWeather[]>> LoadClimatologyAsync(List<Cell> coarse)
    {
        var result = new Dictionary<string, MonthlyWeather[]>();
        var missing = new List<Cell>();
        foreach (var cell in coarse)
        {
            var file = Path.Combine(paths.CacheDir, "clim", cell.Key + ".json");
            if (File.Exists(file)) result[cell.Key] = Json.Read<MonthlyWeather[]>(file);
            else missing.Add(cell);
        }
        if (missing.Count == 0) return result;

        var start = new DateOnly(ClimFirstYear, 1, 1);
        var end = new DateOnly(ClimLastYear, 12, 31);
        log($"Climatologia {ClimFirstYear}–{ClimLastYear}: mancano {missing.Count} celle (scaricate una volta sola)…");
        foreach (var cell in missing)
        {
            try
            {
                var rows = (await client.ArchiveAsync([cell.Point], start, end))[0];
                var normals = Normals(rows);
                Json.Write(Path.Combine(paths.CacheDir, "clim", cell.Key + ".json"), normals);
                result[cell.Key] = normals;
                log($"  climatologia {cell.Key} ok");
            }
            catch (QuotaExceededException ex)
            {
                log($"  {ex.Message}. Le celle mancanti useranno le medie dei dati recenti; riprovo al prossimo avvio.");
                break;
            }
        }
        return result;
    }

    /// <summary>
    /// Le normali vengono da una cella larga (altro punto, spesso a un'altra quota: fino a 5–6 °C di scarto).
    /// Le allinea alla cella fine con i mesi completi dell'archivio giornaliero: temperatura spostata dello scarto medio,
    /// pioggia corretta per metà del rapporto (20 mesi risentono delle annate secche o piovose).
    /// </summary>
    public static MonthlyWeather[] Calibrate(MonthlyWeather[] normals, IReadOnlyList<(DateOnly Date, double Rain, double TMean)> days)
    {
        double dT = 0, rain = 0, nRain = 0;
        int months = 0;
        foreach (var g in days.GroupBy(d => (d.Date.Year, d.Date.Month)))
        {
            int dim = DateTime.DaysInMonth(g.Key.Year, g.Key.Month);
            int n = g.Count();
            if (n < dim - 2) continue;
            var norm = normals[g.Key.Month - 1];
            dT += g.Average(d => d.TMean) - norm.TMean;
            rain += g.Sum(d => d.Rain) * dim / n;
            nRain += norm.Rain;
            months++;
        }
        if (months < 12) return normals;
        dT /= months;
        double k = nRain > 0 ? Math.Clamp(1 + 0.5 * (rain / nRain - 1), 0.75, 1.3) : 1;
        return normals.Select(m => m with
        {
            Rain = Math.Round(m.Rain * k, 1),
            TMean = Math.Round(m.TMean + dT, 1),
            TMinAbs = Math.Round(m.TMinAbs + dT, 1),
        }).ToArray();
    }

    private static MonthlyWeather[] Calibrate(MonthlyWeather[] normals, DailyCache cache) =>
        Calibrate(normals, Enumerable.Range(0, cache.Rain.Count)
            .Where(i => cache.Rain[i] is not null && cache.TMean[i] is not null)
            .Select(i => (cache.Start.AddDays(i), cache.Rain[i]!.Value, cache.TMean[i]!.Value))
            .ToList());

    private static MonthlyWeather[]? NormalsFor(Cell fine, Dictionary<string, string> comuneCoarse, Dictionary<string, MonthlyWeather[]> clim)
    {
        var key = fine.ComuneIds.Select(id => comuneCoarse[id]).GroupBy(k => k).OrderByDescending(g => g.Count()).First().Key;
        if (clim.TryGetValue(key, out var n)) return n;
        // ripiego: la cella larga disponibile più vicina
        var near = clim.Keys
            .Select(k => (k, d: Dist(k, fine.Point)))
            .Where(x => x.d < 0.8)
            .OrderBy(x => x.d)
            .Select(x => x.k)
            .FirstOrDefault();
        return near is null ? null : clim[near];
    }

    private static double Dist(string key, GeoPoint p)
    {
        var parts = key.Split('_');
        double lat = double.Parse(parts[0], Inv), lon = double.Parse(parts[1], Inv);
        return Math.Sqrt(Math.Pow(lat - p.Lat, 2) + Math.Pow(lon - p.Lon, 2));
    }

    private static MonthlyWeather[] NormalsFromDaily(DailyCache cache) =>
        Normals(cache.Rain.Select((r, i) => new DailyRow(cache.Start.AddDays(i), r, cache.TMean[i], cache.TMin[i])).ToList());

    /// <summary>Normali mensili: media dei totali di pioggia, media temperature, minima assoluta media, siccità mediana.</summary>
    public static MonthlyWeather[] Normals(List<DailyRow> rows)
    {
        var byMonth = rows.Where(r => r.Rain is not null && r.TMean is not null && r.TMin is not null)
            .GroupBy(r => (r.Date.Year, r.Date.Month))
            .Where(g => g.Count() >= 25)
            .Select(g =>
            {
                int streak = 0, maxDry = 0;
                foreach (var d in g.OrderBy(d => d.Date))
                {
                    streak = d.Rain!.Value < 1.0 ? streak + 1 : 0;
                    maxDry = Math.Max(maxDry, streak);
                }
                return (g.Key.Month, Rain: g.Sum(d => d.Rain!.Value), TMean: g.Average(d => d.TMean!.Value), TMin: g.Min(d => d.TMin!.Value), Dry: maxDry);
            })
            .ToLookup(x => x.Month);

        var normals = new MonthlyWeather[12];
        for (int m = 1; m <= 12; m++)
        {
            var list = byMonth[m].ToList();
            normals[m - 1] = list.Count == 0
                ? FallbackNormal(m)
                : new MonthlyWeather(
                    Math.Round(list.Average(x => x.Rain), 1),
                    Math.Round(list.Average(x => x.TMean), 1),
                    Math.Round(list.Average(x => x.TMin), 1),
                    list.Select(x => x.Dry).Order().ElementAt(list.Count / 2));
        }
        return normals;
    }

    /// <summary>Valori tipici dell'Italia centrale collinare, se non c'è nessun dato.</summary>
    private static MonthlyWeather FallbackNormal(int month)
    {
        double[] rain = [70, 65, 65, 75, 65, 50, 35, 50, 80, 100, 110, 85];
        double[] t = [5, 6, 9, 12, 17, 21, 24, 24, 19, 15, 10, 6];
        int[] dry = [10, 10, 9, 8, 9, 12, 18, 15, 10, 9, 8, 10];
        return new MonthlyWeather(rain[month - 1], t[month - 1], t[month - 1] - 9, dry[month - 1]);
    }
}
