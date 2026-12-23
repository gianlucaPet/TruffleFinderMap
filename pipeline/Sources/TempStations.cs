using TartufoMap.Pipeline.Model;
using TartufoMap.Pipeline.Scoring;

namespace TartufoMap.Pipeline.Sources;

/// <summary>Temperature misurate riportate a un punto e a una quota: valori giornalieri da Start (null = troppo poche stazioni quel giorno).</summary>
public sealed record MeasuredTemp(DateOnly Start, double?[] Mean, double?[] Min, int Stations, double NearestKm)
{
    public (double Mean, double Min)? On(DateOnly d) =>
        d.DayNumber - Start.DayNumber is var i && i >= 0 && i < Mean.Length && Mean[i] is { } m && Min[i] is { } n ? (m, n) : null;
}

/// <summary>
/// Termometri delle reti regionali. La temperatura di un punto è la media delle 8 stazioni più adatte, vicine e a quota simile,
/// ognuna riportata alla quota del punto. I parametri sono quelli con l'errore più basso nella prova su 370 stazioni (vedi README).
/// </summary>
public sealed class TempStations(Paths paths, Action<string> log, IReadOnlyList<(IRainStationSource Min, IRainStationSource Max)> sources, TimeSpan? pause = null)
{
    private const double RadiusKm = 30;
    /// <summary>Servono almeno 3 stazioni entro questa distanza, altrimenti il modello corretto sbaglia meno.</summary>
    private const double NearKm = 20;
    private const int MinNear = 3;
    private const int Neighbours = 8;
    /// <summary>
    /// Le stazioni danno minima e massima: di quanto la loro semisomma supera la media vera, da gennaio a dicembre.
    /// Media di due misure indipendenti: 70 stazioni umbre nel 2015 e 147 marchigiane nel 2026.
    /// </summary>
    private static readonly double[] HalfSumBias = [0.25, 0.4, 0.3, 0.1, 0.05, 0, 0.1, 0.45, 0.45, 0.5, 0.35, 0.6];
    private static readonly TimeSpan MaxTime = TimeSpan.FromMinutes(25);
    public static readonly DateOnly FirstDay = RainArchive.FirstTemp;

    private sealed record Loaded(string Name, double Lat, double Lon, double Elev, double?[] Mean, double?[] Min);

    private List<Loaded> _all = [];
    public int Count => _all.Count;

    public async Task LoadAsync(DateOnly today, IEnumerable<(string Label, RainArchive Archive)> archives)
    {
        var all = new List<(RainStation Station, double?[] Min, double?[] Max, string Net)>();
        foreach (var (label, a) in archives)
            all.AddRange(a.Stations.Where(s => s.Min?.Count > 0 && s.Max?.Count > 0)
                .Select(s => (new RainStation(s.Id, s.Name, s.Lat, s.Lon, s.Elev), From(s.Min!, a.TempFrom), From(s.Max!, a.TempFrom), label)));
        var loader = new StationLoader(paths, log, pause);
        foreach (var (min, max) in sources)
        {
            var mins = await loader.LoadAsync(min, "Temperature minime", today, FirstDay, MaxTime);
            var maxs = (await loader.LoadAsync(max, "Temperature massime", today, FirstDay, MaxTime)).ToDictionary(x => x.Station.Id, x => x.Values);
            all.AddRange(mins.Where(x => maxs.ContainsKey(x.Station.Id)).Select(x => (x.Station, x.Values, maxs[x.Station.Id], min.Label)));
        }
        var data = RainStations.MergeTwins(all, d => d.Station, d => d.Net, d => d.Min.Count(v => v is not null),
                (a, b) => (a.Station with { Elev = a.Station.Elev ?? b.Station.Elev }, RainStations.Fill(a.Min, b.Min), RainStations.Fill(a.Max, b.Max), a.Net))
            .Select(d => (d.Station, d.Min, d.Max)).ToList();
        int dropped = Set(data);
        var noElev = data.Where(d => d.Item1.Elev is null).Select(d => d.Item1.Name).ToList();
        if (noElev.Count > 0) log($"  termometri senza quota, non usati: {string.Join(", ", noElev)}");
        if (_all.Count > 0) log($"Termometri: {_all.Count} stazioni, {dropped} giorni scartati perché incompatibili con le stazioni vicine");
    }

    /// <summary>La serie di un archivio, allineata al FirstDay.</summary>
    private static double?[] From(List<double?> values, DateOnly start) => start.DayNumber - FirstDay.DayNumber is var gap && gap >= 0
        ? [.. Enumerable.Repeat((double?)null, gap), .. values] : [.. values.Skip(-gap)];

    /// <summary>Serie di minime e massime dal FirstDay; restituisce i giorni scartati.</summary>
    public int Set(IEnumerable<(RainStation Station, double?[] Min, double?[] Max)> data)
    {
        _all = data.Where(d => d.Station.Elev is not null).Select(d =>
        {
            int n = Math.Min(d.Min.Length, d.Max.Length);
            var ok = Enumerable.Range(0, n).Select(i => d.Min[i] < d.Max[i]).ToArray(); // uguali: sensore bloccato
            return new Loaded(d.Station.Name, d.Station.Lat, d.Station.Lon, d.Station.Elev!.Value,
                Enumerable.Range(0, n).Select(i => ok[i] ? (d.Min[i] + d.Max[i]) / 2 - HalfSumBias[FirstDay.AddDays(i).Month - 1] : null).ToArray(),
                Enumerable.Range(0, n).Select(i => ok[i] ? d.Min[i] : null).ToArray());
        }).ToList();
        return DropBroken();
    }

    private List<(Loaded S, double Km, double Weight)> Near(double lat, double lon, double elev, Loaded? except = null) => _all
        .Where(s => s != except).Select(s => (S: s, Km: RainStations.Km(lat, lon, s.Lat, s.Lon))).Where(x => x.Km <= RadiusKm)
        // 16 km²: una stazione molto vicina non decide da sola; 10 m di quota contano come 1 km
        .Select(x => (x.S, x.Km, 1 / (x.Km * x.Km + 16 + Math.Pow((x.S.Elev - elev) / 10, 2)))).OrderByDescending(x => x.Item3).ToList();

    private static (double Mean, double Min)? Estimate(List<(Loaded S, double Km, double Weight)> near, double elev, int day)
    {
        double w = 0, mean = 0, min = 0;
        int n = 0, close = 0;
        foreach (var (s, km, k) in near)
        {
            if (day >= s.Mean.Length || s.Mean[day] is not { } m || s.Min[day] is not { } lo) continue;
            if (km <= NearKm) close++;
            if (n >= Neighbours) { if (close >= MinNear) break; continue; }
            w += k; mean += k * (m + WeatherSeries.MeanLapse * (elev - s.Elev)); min += k * (lo + WeatherSeries.MinLapse * (elev - s.Elev)); n++;
        }
        return close < MinNear ? null : (mean / w, min / w);
    }

    /// <summary>
    /// Ogni stazione si confronta con la stima delle vicine e con il suo scarto abituale da loro (una conca fredda resta fredda):
    /// si tolgono i giorni che se ne allontanano di oltre 7 °C (9 per la minima) e quelli in cui l'allontanamento medio su 31 giorni supera 3 °C.
    /// </summary>
    private int DropBroken()
    {
        var bad = new List<(Loaded S, int Day)>();
        foreach (var s in _all)
        {
            var near = Near(s.Lat, s.Lon, s.Elev, s);
            var diff = Enumerable.Range(0, s.Mean.Length).Select(i => s.Mean[i] is { } m && Estimate(near, s.Elev, i) is { } e
                ? (Mean: m - e.Mean, Min: s.Min[i]!.Value - e.Min) : ((double Mean, double Min)?)null).ToArray();
            var known = diff.OfType<(double Mean, double Min)>().ToList();
            if (known.Count < 30) continue;
            double usual = known.Select(d => d.Mean).Order().ElementAt(known.Count / 2), usualMin = known.Select(d => d.Min).Order().ElementAt(known.Count / 2);
            for (int i = 0; i < diff.Length; i++)
            {
                if (diff[i] is not { } d) continue;
                var around = diff[Math.Max(0, i - 15)..Math.Min(diff.Length, i + 16)].OfType<(double Mean, double Min)>().ToList();
                if (Math.Abs(d.Mean - usual) > 7 || Math.Abs(d.Min - usualMin) > 9 || (around.Count >= 15 && Math.Abs(around.Average(x => x.Mean) - usual) > 3)) bad.Add((s, i));
            }
        }
        foreach (var (s, i) in bad) { s.Mean[i] = null; s.Min[i] = null; }
        return bad.Count;
    }

    /// <summary>Temperature in un punto, alla quota indicata. Null se non ci sono abbastanza stazioni vicine.</summary>
    public MeasuredTemp? At(double lat, double lon, double elev)
    {
        var near = Near(lat, lon, elev);
        if (near.Count(x => x.Km <= NearKm) < MinNear) return null;
        var days = Enumerable.Range(0, near.Max(x => x.S.Mean.Length)).Select(i => Estimate(near, elev, i)).ToArray();
        // nella scheda contano le stazioni usate davvero: attive per almeno metà dell'ultimo anno
        int from = Math.Max(0, days.Length - 365);
        var used = near.Where(x => x.S.Mean.Skip(from).Count(v => v is not null) * 2 >= days.Length - from).Take(Neighbours).ToList();
        return used.Count == 0 || days.All(d => d is null) ? null : new MeasuredTemp(FirstDay, days.Select(d => d?.Mean).ToArray(), days.Select(d => d?.Min).ToArray(),
            used.Count, Math.Round(used.Min(x => x.Km), 1));
    }
}

/// <summary>
/// Di quanto il modello meteo sbaglia in un comune, mese per mese (gennaio = 0): serve a correggere i giorni senza misure,
/// le previsioni e le medie storiche, così passato e futuro restano allineati.
/// </summary>
public sealed record TempBias(double[] Mean, double[] Min)
{
    public static readonly TempBias None = new(new double[12], new double[12]);

    public static TempBias From(IEnumerable<(DateOnly Date, double Mean, double Min)> model, MeasuredTemp measured)
    {
        var diffs = model.Select(d => (d.Date.Month, V: measured.On(d.Date) is { } m ? (Mean: m.Mean - d.Mean, Min: m.Min - d.Min) : ((double Mean, double Min)?)null))
            .Where(x => x.V is not null).Select(x => (x.Month, V: x.V!.Value)).ToList();
        if (diffs.Count < 60) return None;
        var by = diffs.ToLookup(x => x.Month, x => x.V);
        double[] Of(Func<(double Mean, double Min), double> f) => Enumerable.Range(1, 12)
            .Select(m => by[m].Count() >= 15 ? by[m].Average(f) : diffs.Average(x => f(x.V))).ToArray();
        return new TempBias(Of(x => x.Mean), Of(x => x.Min));
    }

    public MonthlyWeather[] Apply(MonthlyWeather[] normals) => normals.Select((n, m) =>
        n with { TMean = Math.Round(n.TMean + Mean[m], 1), TMinAbs = Math.Round(n.TMinAbs + Min[m], 1) }).ToArray();
}
