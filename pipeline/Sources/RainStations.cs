using System.Globalization;
using System.Text.Json;
using TartufoMap.Pipeline.Model;

namespace TartufoMap.Pipeline.Sources;

public sealed record RainStation(string Id, string Name, double Lat, double Lon);

/// <summary>Una rete regionale di pluviometri: elenco delle stazioni attive e pioggia giornaliera (ore 0-24).</summary>
public interface IRainStationSource
{
    /// <summary>Nome breve, usato anche come cartella della cache.</summary>
    string Key { get; }
    /// <summary>Nome mostrato nella scheda.</summary>
    string Label { get; }
    Task<List<RainStation>> StationsAsync(int year);
    Task<Dictionary<DateOnly, double>> RainAsync(RainStation station);
}

/// <summary>
/// Servizio Idrologico della Regione Toscana, dataset "Stazioni meteo-idrologiche" su dati.toscana.it (CC BY-SA 4.0).
/// Ogni richiesta restituisce l'intera serie storica della stazione, fino al giorno prima.
/// </summary>
public sealed class SirToscanaSource(HttpClient http) : IRainStationSource
{
    private const string Series = "PLUVIOMETRIA - Aggregazione a 24 ore (0-24)";
    private const string Url = "https://www.sir.toscana.it/archivio/dati.php?D=json";

    public string Key => "sir";
    public string Label => "Servizio Idrologico della Regione Toscana";

    public async Task<List<RainStation>> StationsAsync(int year) => ParseStations(await http.GetByteArrayAsync(Url + "_stations"), year);

    public async Task<Dictionary<DateOnly, double>> RainAsync(RainStation s) =>
        ParseRain(await http.GetByteArrayAsync($"{Url}&IDST=pluvio0_24&IDS={Uri.EscapeDataString(s.Id)}"));

    /// <summary>Stazioni con dati di pioggia nell'anno indicato o nel precedente (a gennaio l'anno nuovo può mancare).</summary>
    public static List<RainStation> ParseStations(byte[] json, int year)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<RainStation>();
        foreach (var f in doc.RootElement.GetProperty("features").EnumerateArray())
        {
            var p = f.GetProperty("properties");
            if (p.GetProperty("Consistenza") is not { ValueKind: JsonValueKind.Object } c || !c.TryGetProperty(Series, out var s)) continue;
            var years = s.GetProperty("Anni").EnumerateArray().SelectMany(a => a.EnumerateArray()).Select(y => y.GetString()).ToHashSet();
            if (!years.Contains($"{year}") && !years.Contains($"{year - 1}")) continue;
            var xy = f.GetProperty("geometry").GetProperty("coordinates");
            list.Add(new RainStation(p.GetProperty("Codice").GetString()!, p.GetProperty("Nome").GetString()!, xy[1].GetDouble(), xy[0].GetDouble()));
        }
        return list;
    }

    public static Dictionary<DateOnly, double> ParseRain(byte[] json)
    {
        using var doc = JsonDocument.Parse(json);
        var rain = new Dictionary<DateOnly, double>();
        foreach (var d in doc.RootElement.GetProperty("properties").GetProperty("SerieDati").EnumerateArray())
        {
            if (d.GetProperty("TipoValore").GetString() == "@" || d.GetProperty("Valore").GetString() is not { } v) continue;
            if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var mm) || mm is < 0 or > 600) continue;
            rain[DateOnly.ParseExact(d.GetProperty("Data").GetString()![..10], "yyyy-MM-dd", CultureInfo.InvariantCulture)] = mm;
        }
        return rain;
    }
}

/// <summary>Pioggia misurata vicino a un punto: valori giornalieri da Start (null = nessuna stazione quel giorno).</summary>
public sealed record MeasuredRain(DateOnly Start, double?[] Rain, int Stations, double NearestKm, string Label)
{
    public double? On(DateOnly d) => d.DayNumber - Start.DayNumber is var i && i >= 0 && i < Rain.Length ? Rain[i] : null;
}

/// <summary>
/// Pluviometri delle reti regionali: li scarica un po' per volta, tiene le serie in cache, scarta i mesi con lo strumento
/// guasto e stima la pioggia di un punto dalle stazioni vicine. Se una rete non risponde si va avanti con la cache.
/// </summary>
public sealed class RainStations(IReadOnlyList<IRainStationSource> sources, Paths paths, Action<string> log, TimeSpan? pause = null, IReadOnlyList<RainArchiveNetwork>? archives = null)
{
    /// <summary>Oltre questa distanza dalla stazione più vicina la pioggia resta quella di Open-Meteo.</summary>
    public const double MaxNearestKm = 12;
    private const double RadiusKm = 25;
    private const int Neighbours = 5;
    private const int MaxFailures = 5;
    /// <summary>L'elenco delle stazioni a volte impiega più di un minuto: senza, la rete intera andrebbe persa.</summary>
    private const int ListAttempts = 4;
    /// <summary>Tempo massimo per rete a ogni avvio: un servizio lento non deve bloccare la pubblicazione notturna.</summary>
    private static readonly TimeSpan MaxTime = TimeSpan.FromMinutes(45);
    public static readonly DateOnly FirstDay = new(WeatherStore.ClimFirstYear, 1, 1);

    private sealed record Cache(DateOnly Start, List<double?> Rain, DateOnly Checked);
    private sealed record Loaded(RainStation Station, double?[] Rain, string Label);

    private List<Loaded> _all = [];
    private readonly HashSet<Loaded> _suspect = [];
    public int Count => _all.Count;
    /// <summary>Stazioni che ora segnano valori incompatibili con le vicine: l'app non le usa per la pioggia in diretta.</summary>
    public IReadOnlyList<string> Suspects => _suspect.Select(s => RainArchiveNetwork.Norm(s.Station.Name)).Distinct().Order().ToList();
    /// <summary>Reti con almeno una stazione caricata.</summary>
    public IReadOnlySet<string> Labels => _all.Select(s => s.Label).ToHashSet();

    private async Task<List<RainStation>> StationListAsync(IRainStationSource src, int year)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { return await src.StationsAsync(year); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException && attempt < ListAttempts)
            {
                log($"  {src.Label}: elenco non disponibile ({ex.Message}), riprovo…");
                await Task.Delay((pause ?? TimeSpan.FromSeconds(1)) * 10 * attempt);
            }
        }
    }

    /// <summary>Un file rovinato vale come assente: la serie si riscarica.</summary>
    private static T? TryRead<T>(string file) where T : class
    {
        try { return File.Exists(file) ? Json.Read<T>(file) : null; }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException) { return null; }
    }

    public async Task LoadAsync(DateOnly today)
    {
        foreach (var net in archives ?? [])
        {
            var a = await net.LoadAsync(paths, today, log);
            var before = Enumerable.Repeat((double?)null, Math.Max(0, a.Start.DayNumber - FirstDay.DayNumber)).ToArray();
            _all.AddRange(a.Stations.Where(s => s.Rain.Count > 0).Select(s => new Loaded(new RainStation(s.Id, s.Name, s.Lat, s.Lon), [.. before, .. s.Rain], net.Label)));
        }
        foreach (var src in sources)
        {
            var dir = Path.Combine(paths.CacheDir, "stations", src.Key);
            var listFile = Path.Combine(dir, "stations.json");
            List<RainStation> stations;
            try
            {
                stations = await StationListAsync(src, today.Year);
                if (stations.Count == 0) throw new InvalidDataException("elenco vuoto");
                Json.Write(listFile, stations);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                log($"  {src.Label}: elenco non disponibile ({ex.Message})");
                if (!File.Exists(listFile)) continue;
                stations = TryRead<List<RainStation>>(listFile) ?? [];
            }
            stations = stations.DistinctBy(s => s.Id).ToList();

            string FileOf(RainStation s) => Path.Combine(dir, "rain", s.Id + ".json");
            var caches = new Dictionary<string, Cache>();
            foreach (var s in stations) if (TryRead<Cache>(FileOf(s)) is { Rain: not null } c) caches[s.Id] = c;
            var due = stations.Where(s => !caches.ContainsKey(s.Id))
                .Concat(stations.Where(s => caches.TryGetValue(s.Id, out var c) && c.Checked < today).OrderBy(s => caches[s.Id].Checked))
                .ToList();
            if (due.Count > 0) log($"Pluviometri {src.Label}: {stations.Count} attivi, ne aggiorno {due.Count}…");
            int failures = 0, done = 0;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            foreach (var s in due)
            {
                if (clock.Elapsed > MaxTime) { log("  tempo massimo superato: il resto al prossimo avvio."); break; }
                // anche un tentativo fallito conta come controllo: la stazione torna in fondo alla fila e non blocca le altre
                caches.TryGetValue(s.Id, out var old);
                var next = (old ?? new Cache(FirstDay, [], today)) with { Checked = today };
                try
                {
                    var rain = await src.RainAsync(s);
                    // oggi è incompleto: si tiene solo fino a ieri
                    var days = rain.Keys.Where(d => d >= FirstDay && d < today).ToList();
                    int n = days.Count == 0 ? 0 : days.Max().DayNumber - FirstDay.DayNumber + 1;
                    // una serie molto più corta di prima è un errore del servizio, non un aggiornamento
                    if (old is null || n >= old.Rain.Count - 60)
                        next = new Cache(FirstDay, Enumerable.Range(0, n).Select(i => rain.TryGetValue(FirstDay.AddDays(i), out var v) ? v : (double?)null).ToList(), today);
                    failures = 0;
                    done++;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    log($"  {s.Name}: {ex.Message}");
                    // si ferma solo se è il servizio a non rispondere, non per una singola stazione con dati illeggibili
                    bool down = ex is TaskCanceledException or IOException || ex is HttpRequestException { StatusCode: null or >= System.Net.HttpStatusCode.InternalServerError };
                    if (down) failures++;
                }
                caches[s.Id] = next;
                Json.Write(FileOf(s), next);
                if (failures >= MaxFailures) { log("  il servizio non risponde: continuo con i dati in cache."); break; }
                await Task.Delay(pause ?? TimeSpan.FromSeconds(1));
            }
            if (due.Count > 0) log($"  aggiornati {done} su {due.Count}");
            _all.AddRange(stations.Where(s => caches.TryGetValue(s.Id, out var c) && c.Rain.Count > 0).Select(s => new Loaded(s, [.. caches[s.Id].Rain], src.Label)));
        }
        int spikes = DropSpikes(), bad = DropBroken();
        if (_all.Count > 0) log($"Pluviometri: {_all.Count} stazioni, {spikes} giorni e {bad} mesi scartati perché incompatibili con le stazioni vicine; {_suspect.Count} stazioni escluse ora");
    }

    /// <summary>Per le prove: serie già pronte (dal FirstDay).</summary>
    public void Set(IEnumerable<(RainStation Station, double?[] Rain)> data, string label = "prova")
    {
        _all = data.Select(d => new Loaded(d.Station, d.Rain, label)).ToList();
        DropSpikes();
        DropBroken();
    }

    public static double Km(double lat1, double lon1, double lat2, double lon2) =>
        Math.Sqrt(Math.Pow((lat1 - lat2) * 111.2, 2) + Math.Pow((lon1 - lon2) * 111.2 * Math.Cos((lat1 + lat2) / 2 * Math.PI / 180), 2));

    private List<(Loaded S, double Km)> Near(double lat, double lon) =>
        _all.Select(s => (s, Km(lat, lon, s.Station.Lat, s.Station.Lon))).Where(x => x.Item2 <= RadiusKm).OrderBy(x => x.Item2).ToList();

    private List<Loaded> Nearest6(Loaded s) => Near(s.Station.Lat, s.Station.Lon).Where(x => x.S != s).Take(6).Select(x => x.S).ToList();

    /// <summary>Toglie i giorni impossibili: oltre 100 mm e più di 4 volte il massimo delle 6 vicine (nello stesso giorno, il prima o il dopo).</summary>
    private int DropSpikes()
    {
        var found = new List<(Loaded S, int I)>();
        foreach (var s in _all)
        {
            List<Loaded>? near = null;
            for (int i = 0; i < s.Rain.Length; i++)
            {
                if (s.Rain[i] is not > 100) continue;
                near ??= Nearest6(s);
                var max = near.Select(x => Enumerable.Range(i - 1, 3).Where(d => d >= 0 && d < x.Rain.Length).Max(d => x.Rain[d])).OfType<double>().ToList();
                if (max.Count >= 3 && s.Rain[i] > 4 * max.Max()) found.Add((s, i));
            }
        }
        foreach (var (s, i) in found) s.Rain[i] = null;
        return found.Count;
    }

    /// <summary>Prima gli ultimi giorni (che si giudicano sui valori originali), poi i mesi interi.</summary>
    private int DropBroken()
    {
        _suspect.Clear();
        if (_all.Count == 0) return 0;
        var original = _all.ToDictionary(s => s, s => (double?[])s.Rain.Clone());
        var near = _all.ToDictionary(s => s, Nearest6);
        int n = DropBrokenMonths(near, out var brokenLately);
        DropRecent(original, near, brokenLately);
        return n;
    }

    /// <summary>
    /// Ultimi 30 e ultimi 10 giorni, sui soli giorni in cui ci sono sia la stazione sia la vicina: il controllo per mesi non vede quello in corso.
    /// Si toglie chi segna meno di un decimo delle vicine. Chi era già guasto rientra solo quando torna d'accordo con loro.
    /// </summary>
    private void DropRecent(Dictionary<Loaded, double?[]> original, Dictionary<Loaded, List<Loaded>> near, HashSet<Loaded> brokenLately)
    {
        int end = _all.Max(s => s.Rain.Length);
        foreach (var s in _all)
        {
            (double Own, double Around)? Compare(int days)
            {
                var pairs = new List<(double Own, double Around)>();
                foreach (var x in near[s].Where(x => !brokenLately.Contains(x)))
                {
                    double own = 0, around = 0; int n = 0;
                    for (int i = Math.Max(0, end - days); i < Math.Min(original[s].Length, original[x].Length); i++)
                        if (original[s][i] is { } a && original[x][i] is { } b) { own += a; around += b; n++; }
                    if (n >= Math.Min(8, days * 0.8)) pairs.Add((own, around));
                }
                return pairs.Count < 3 ? null : pairs.OrderBy(p => p.Around).ElementAt(pairs.Count / 2);
            }
            int drop = 0;
            foreach (var days in new[] { 10, 30 })
                if (Compare(days) is { Around: >= 10 } c && c.Own < 0.1 * c.Around) drop = days;
            if (brokenLately.Contains(s) && !(Compare(30) is { Around: >= 10 } r && r.Own / r.Around is >= 0.6 and <= 1.7)) drop = 30;
            if (drop == 0) continue;
            _suspect.Add(s);
            for (int i = Math.Max(0, end - drop); i < s.Rain.Length; i++) s.Rain[i] = null;
        }
    }

    /// <summary>
    /// Un pluviometro intasato segna troppo poco (anche zero) mentre piove, uno guasto segna troppo. Ogni stazione si confronta con la
    /// mediana delle 6 più vicine. Si tolgono:
    /// - i mesi con un totale assurdo (meno di un quinto o più di quattro volte la mediana);
    /// - gli anni in cui segna meno della metà delle vicine;
    /// - i periodi di 5 mesi in cui si allontana dal suo rapporto abituale con le vicine (sotto il 60% o oltre il 170%): il confronto
    ///   con se stessa evita di scartare chi è sempre più piovoso o più asciutto perché sta in alto o sulla costa.
    /// - le coppie di mesi molto piovosi in cui segna meno del 40% del suo solito;
    /// Due passaggi: nel secondo le vicine contano senza i mesi già scartati, così una stazione buona non paga per quelle guaste.
    /// </summary>
    private int DropBrokenMonths(Dictionary<Loaded, List<Loaded>> near, out HashSet<Loaded> brokenLately)
    {
        int len = _all.Max(s => s.Rain.Length);
        var months = Enumerable.Range(0, len).GroupBy(i => { var d = FirstDay.AddDays(i); return d.Year * 12 + d.Month - 1; })
            .Select(g => (From: g.First(), Count: g.Count())).ToList();
        double? Total(double?[] r, (int From, int Count) m)
        {
            double sum = 0; int n = 0;
            for (int i = m.From; i < Math.Min(m.From + m.Count, r.Length); i++) if (r[i] is { } v) { sum += v; n++; }
            return n > 0 && n >= m.Count * 0.8 ? sum * m.Count / n : null;
        }
        static double Median(List<double> v) { v.Sort(); return v[v.Count / 2]; }

        var totals = _all.ToDictionary(s => s, s => months.Select(m => Total(s.Rain, m)).ToArray());
        var broken = _all.ToDictionary(s => s, _ => new HashSet<int>());
        for (int pass = 0; pass < 2; pass++)
        {
            var before = broken;
            broken = _all.ToDictionary(s => s, s => BrokenMonths(totals[s], months.Select((_, m) =>
                near[s].Where(x => !before[x].Contains(m)).Select(x => totals[x][m]).OfType<double>().ToList() is { Count: >= 3 } v ? Median(v) : (double?)null).ToArray()));
        }
        // guasta nel mese in corso o in quello prima
        brokenLately = broken.Where(b => b.Value.Contains(months.Count - 1) || b.Value.Contains(months.Count - 2)).Select(b => b.Key).ToHashSet();
        foreach (var (s, bad) in broken)
            foreach (var m in bad)
                for (int i = months[m].From; i < Math.Min(months[m].From + months[m].Count, s.Rain.Length); i++) s.Rain[i] = null;
        return broken.Values.Sum(b => b.Count);

        static HashSet<int> BrokenMonths(double?[] own, double?[] around)
        {
            var bad = new HashSet<int>();
            double Ratio(int m) => own[m]!.Value / around[m]!.Value;
            // totali della stazione e delle vicine nei mesi confrontabili di una finestra
            (List<int> Months, double Own, double Around) Window(int from, int size)
            {
                var ms = Enumerable.Range(from, size).Where(m => own[m] is not null && around[m] is not null).ToList();
                return (ms, ms.Sum(m => own[m]!.Value), ms.Sum(m => around[m]!.Value));
            }
            for (int from = 0; from + 12 <= own.Length; from++)
                if (Window(from, 12) is { Months.Count: >= 10, Around: >= 300 } w && w.Own < 0.5 * w.Around)
                    bad.UnionWith(w.Months.Where(m => around[m] >= 10 && Ratio(m) < 0.75));

            var ratios = Enumerable.Range(0, own.Length).Where(m => !bad.Contains(m) && own[m] is not null && around[m] >= 20).Select(Ratio).ToList();
            double usual = ratios.Count >= 24 ? Math.Clamp(Median(ratios), 0.6, 1.6) : 1;
            for (int from = 0; from + 5 <= own.Length; from++)
            {
                if (Window(from, 5) is not { Months.Count: >= 4, Around: >= 100 } w) continue;
                double r = w.Own / w.Around / usual;
                if (r is >= 0.6 and <= 1.7) continue;
                bad.UnionWith(w.Months.Where(m => around[m] >= 10 && (r < 0.6 ? Ratio(m) / usual < 0.75 : Ratio(m) / usual > 1.35)));
            }
            for (int from = 0; from + 2 <= own.Length; from++)
                if (Window(from, 2) is { Months.Count: 2, Around: >= 100 } w && w.Own / w.Around / usual < 0.4)
                    bad.UnionWith(w.Months.Where(m => Ratio(m) / usual < 0.6));
            for (int m = 0; m < own.Length; m++)
                if (own[m] is { } t && around[m] is { } med && ((med >= 30 && t < med * 0.2) || (t > 150 && t > med * 4))) bad.Add(m);
            return bad;
        }
    }

    /// <summary>
    /// Pioggia giornaliera in un punto: media delle 5 stazioni più vicine con il dato quel giorno, pesata con 1/(distanza² + 4):
    /// il 4 evita che una stazione molto vicina decida da sola per tutto il comune.
    /// Null se non c'è una stazione entro 12 km.
    /// </summary>
    public MeasuredRain? At(double lat, double lon)
    {
        var near = Near(lat, lon);
        if (near.Count == 0 || near[0].Km > MaxNearestKm) return null;
        var rain = new double?[near.Max(x => x.S.Rain.Length)];
        for (int i = 0; i < rain.Length; i++)
        {
            double w = 0, sum = 0;
            int n = 0;
            foreach (var (s, km) in near)
            {
                // quel giorno la prima stazione con il dato deve essere abbastanza vicina
                if (n == Neighbours || (n == 0 && km > MaxNearestKm)) break;
                if (i >= s.Rain.Length || s.Rain[i] is not { } v) continue;
                double k = 1 / (km * km + 4);
                w += k; sum += k * v; n++;
            }
            if (n > 0) rain[i] = Math.Round(sum / w, 1);
        }
        // nella scheda contano le stazioni che nell'ultimo anno hanno dato valori validi per almeno metà dei giorni
        int from = Math.Max(0, rain.Length - 365);
        var active = near.Where(x => Enumerable.Range(from, rain.Length - from).Count(i => i < x.S.Rain.Length && x.S.Rain[i] is not null) * 2 >= rain.Length - from).ToList();
        if (active.Count == 0 || active[0].Km > MaxNearestKm) return null;
        return new MeasuredRain(FirstDay, rain, Math.Min(Neighbours, active.Count), Math.Round(active[0].Km, 1),
            string.Join(" e ", active.Take(Neighbours).Select(x => x.S.Label).Distinct()));
    }
}
