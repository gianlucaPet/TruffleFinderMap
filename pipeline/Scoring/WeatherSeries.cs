using TartufoMap.Pipeline.Model;

namespace TartufoMap.Pipeline.Scoring;

/// <summary>Aggregato meteo di una finestra temporale, con la quota di giorni per tipo di fonte e di giorni con pioggia e temperature misurate.</summary>
public sealed record WindowAggregate(
    double Rain,
    double TMean,
    /// <summary>Media delle 3 notti più fredde.</summary>
    double TMinAbs,
    int MaxDry,
    IReadOnlyDictionary<DataSource, double> SourceShare,
    double RainMeasured = 0,
    double TempMeasured = 0,
    double Water = double.NaN)
{
    public DataSource DominantSource =>
        SourceShare.OrderByDescending(kv => kv.Value).First().Key;
}

/// <summary>
/// Meteo di una cella: giorni osservati/previsti, più stime mensili (stagionale) e normali climatologiche
/// per coprire i mesi senza dati giornalieri.
/// </summary>
public sealed class WeatherSeries
{
    private readonly SortedDictionary<DateOnly, DailyWeather> _daily = new();
    private readonly Dictionary<(int Year, int Month), MonthlyWeather> _seasonal = new();
    private readonly MonthlyWeather[] _normals;

    /// <param name="normals">12 valori normali (gennaio = indice 0).</param>
    public WeatherSeries(MonthlyWeather[] normals)
    {
        if (normals.Length != 12) throw new ArgumentException("Servono 12 normali mensili", nameof(normals));
        _normals = normals;
    }

    public MonthlyWeather Normal(int month) => _normals[month - 1];

    /// <summary>
    /// Variazione con la quota (°C per metro) di media e minima, ricavata da 460 termometri: di notte l'aria fredda si ferma
    /// nelle valli e la quota conta meno.
    /// </summary>
    public const double MeanLapse = -0.0055, MinLapse = -0.0045;

    /// <summary>
    /// Copia della serie con le temperature spostate di shift °C (pioggia invariata): il meteo di una zona
    /// più alta o più bassa del punto meteo. Con spostamento 0 restituisce la serie stessa.
    /// </summary>
    public WeatherSeries Shifted((double Mean, double Min) shift)
    {
        if (shift == (0, 0)) return this;
        MonthlyWeather M(MonthlyWeather m) => m with { TMean = Math.Round(m.TMean + shift.Mean, 1), TMinAbs = Math.Round(m.TMinAbs + shift.Min, 1) };
        var r = new WeatherSeries(_normals.Select(M).ToArray());
        foreach (var (d, day) in _daily) r._daily[d] = day with { TMean = day.TMean + shift.Mean, TMin = day.TMin + shift.Min };
        foreach (var (k, m) in _seasonal) r._seasonal[k] = M(m);
        return r;
    }

    public IReadOnlyDictionary<DateOnly, DailyWeather> Daily => _daily;

    public void SetDay(DateOnly date, DailyWeather day) { _daily[date] = day; _water = null; }

    public void SetSeasonal(int year, int month, MonthlyWeather value) { _seasonal[(year, month)] = value; _water = null; }

    /// <summary>Valore mensile stimato quando mancano i giorni: stagionale se c'è, altrimenti normale.</summary>
    public (MonthlyWeather Value, DataSource Source) MonthlyEstimate(int year, int month) =>
        _seasonal.TryGetValue((year, month), out var s)
            ? (s, DataSource.Seasonal)
            : (_normals[month - 1], DataSource.Climatology);

    /// <summary>
    /// Le stime mensili danno la notte più fredda; la media delle 3 più fredde è più alta di 0,9 °C (450 termometri, inverni 2025–2026).
    /// </summary>
    private const double ThreeNights = 0.9;

    /// <summary>
    /// Acqua (mm) che il terreno trattiene per le piante. 75 mm segue bene 17 sonde a 10–30 cm
    /// di profondità nelle Marche (2025–2026), quanto 100 e meglio di 50 o 150.
    /// </summary>
    public const double SoilCapacity = 75;

    private double[]? _water;

    /// <summary>
    /// Bilancio giornaliero dell'acqua nel terreno (0–1): la pioggia riempie, l'evaporazione svuota, sempre più piano sotto metà riserva;
    /// quella che non ci sta scorre via. Parte pieno dal primo giorno di dati e arriva a un anno dopo l'ultimo:
    /// nei giorni senza dati usa le stime del mese, con la pioggia in 5 giorni.
    /// </summary>
    private double[] Water()
    {
        if (_water is not null) return _water;
        if (_daily.Count == 0) return _water = [];
        var first = _daily.Keys.First();
        var range = _daily.GroupBy(d => d.Key.Month).ToDictionary(g => g.Key, g => g.Average(d => DayRange(d.Value.TMean, d.Value.TMin)));
        var water = new double[_daily.Keys.Last().AddYears(1).DayNumber - first.DayNumber + 1];
        double mm = SoilCapacity;
        for (int i = 0; i < water.Length; i++)
        {
            var date = first.AddDays(i);
            double rain, et;
            if (_daily.TryGetValue(date, out var d)) (rain, et) = (d.Rain, Evaporation(date, d.TMean, DayRange(d.TMean, d.TMin)));
            else
            {
                var est = MonthlyEstimate(date.Year, date.Month).Value;
                (rain, et) = (date.Day % 6 == 4 ? est.Rain / 5 : 0, Evaporation(date, est.TMean, range.GetValueOrDefault(date.Month, 10)));
            }
            mm = Math.Min(SoilCapacity, mm + rain);
            mm = Math.Max(0, mm - et * Math.Min(1, mm / (SoilCapacity / 2)));
            water[i] = mm / SoilCapacity;
        }
        return _water = water;
    }

    /// <summary>Escursione del giorno da media e minima; la semisomma di minima e massima supera la media di circa 0,3 °C.</summary>
    private static double DayRange(double mean, double min) => Math.Max(0, 2 * (mean + 0.3 - min));

    /// <summary>Evapotraspirazione di riferimento (mm al giorno), formula di Hargreaves–Samani (FAO-56, eq. 52), alla latitudine media delle tre regioni.</summary>
    public static double Evaporation(DateOnly date, double tMean, double range)
    {
        const double lat = 43.3 * Math.PI / 180;
        double day = 2 * Math.PI * date.DayOfYear / 365, dr = 1 + 0.033 * Math.Cos(day), decl = 0.409 * Math.Sin(day - 1.39);
        double ws = Math.Acos(-Math.Tan(lat) * Math.Tan(decl));
        double ra = 0.408 * 1440 / Math.PI * 0.082 * dr * (ws * Math.Sin(lat) * Math.Sin(decl) + Math.Cos(lat) * Math.Cos(decl) * Math.Sin(ws));
        return Math.Max(0, 0.0023 * (tMean + 17.8) * Math.Sqrt(range) * ra);
    }

    /// <summary>Acqua media nel terreno tra due date (% della riserva); NaN se il periodo è fuori dai dati.</summary>
    private double MeanWater(DateOnly start, DateOnly end)
    {
        var water = Water();
        if (water.Length == 0) return double.NaN;
        int first = _daily.Keys.First().DayNumber, a = Math.Max(0, start.DayNumber - first), b = Math.Min(water.Length - 1, end.DayNumber - first);
        return a > b ? double.NaN : Math.Round(100 * water.AsSpan(a, b - a + 1).ToArray().Average(), 1);
    }

    /// <summary>Aggrega pioggia, temperatura, siccità e acqua nel terreno tra due date incluse.</summary>
    public WindowAggregate Aggregate(DateOnly start, DateOnly end)
    {
        double rain = 0, tWeighted = 0, tDays = 0, tMinAbs = double.PositiveInfinity;
        var nights = new List<double>();
        int maxDry = 0, streak = 0, measured = 0, tMeasured = 0;
        var share = new Dictionary<DataSource, double>();
        int totalDays = end.DayNumber - start.DayNumber + 1;

        var month = new DateOnly(start.Year, start.Month, 1);
        while (month <= end)
        {
            var monthEnd = month.AddMonths(1).AddDays(-1);
            var from = month < start ? start : month;
            var to = monthEnd > end ? end : monthEnd;
            int daysInRange = to.DayNumber - from.DayNumber + 1;
            int daysInMonth = monthEnd.Day;

            int missing = 0;
            for (var d = from; d <= to; d = d.AddDays(1))
            {
                if (_daily.TryGetValue(d, out var day))
                {
                    rain += day.Rain;
                    if (day.RainMeasured) measured++;
                    if (day.TempMeasured) tMeasured++;
                    tWeighted += day.TMean;
                    tDays++;
                    nights.Add(day.TMin);
                    streak = day.Rain < 1.0 ? streak + 1 : 0;
                    maxDry = Math.Max(maxDry, streak);
                    Add(share, day.Source, 1);
                }
                else
                {
                    missing++;
                    streak = 0;
                }
            }

            if (missing > 0)
            {
                var (est, src) = MonthlyEstimate(month.Year, month.Month);
                double frac = (double)missing / daysInMonth;
                rain += est.Rain * frac;
                tWeighted += est.TMean * missing;
                tDays += missing;
                // La minima assoluta mensile vale solo se manca buona parte del mese.
                if (missing * 2 >= daysInRange) tMinAbs = Math.Min(tMinAbs, est.TMinAbs + ThreeNights);
                // Siccità tipica del mese, proporzionata ai giorni mancanti.
                maxDry = Math.Max(maxDry, (int)Math.Round(est.MaxDry * Math.Min(1.0, (double)missing / daysInMonth)));
                Add(share, src, missing);
            }

            month = month.AddMonths(1);
        }

        // il tartufo sta sotto terra: conta il freddo ripetuto, non una notte sola
        if (nights.Count > 0) tMinAbs = Math.Min(tMinAbs, nights.Order().Take(3).Average());

        var normalized = share.ToDictionary(kv => kv.Key, kv => kv.Value / totalDays);
        return new WindowAggregate(
            Math.Round(rain, 1),
            tDays > 0 ? Math.Round(tWeighted / tDays, 1) : double.NaN,
            double.IsPositiveInfinity(tMinAbs) ? double.NaN : Math.Round(tMinAbs, 1),
            maxDry,
            normalized,
            Math.Round((double)measured / totalDays, 2),
            Math.Round((double)tMeasured / totalDays, 2),
            MeanWater(start, end));
    }

    /// <summary>Pioggia e temperatura media di un mese intero (per i grafici).</summary>
    public (double Rain, double TMean, DataSource Source, double RainMeasured) Month(int year, int month)
    {
        var start = new DateOnly(year, month, 1);
        var agg = Aggregate(start, start.AddMonths(1).AddDays(-1));
        return (agg.Rain, agg.TMean, agg.DominantSource, agg.RainMeasured);
    }

    private static void Add(Dictionary<DataSource, double> d, DataSource k, double v) =>
        d[k] = d.TryGetValue(k, out var cur) ? cur + v : v;
}
