using TartufoMap.Pipeline.Model;

namespace TartufoMap.Pipeline.Scoring;

/// <summary>Aggregato meteo di una finestra temporale, con la quota di giorni per tipo di fonte e di giorni con pioggia e temperature misurate.</summary>
public sealed record WindowAggregate(
    double Rain,
    double TMean,
    double TMinAbs,
    int MaxDry,
    IReadOnlyDictionary<DataSource, double> SourceShare,
    double RainMeasured = 0,
    double TempMeasured = 0)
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

    public void SetDay(DateOnly date, DailyWeather day) => _daily[date] = day;

    public void SetSeasonal(int year, int month, MonthlyWeather value) => _seasonal[(year, month)] = value;

    /// <summary>Valore mensile stimato quando mancano i giorni: stagionale se c'è, altrimenti normale.</summary>
    public (MonthlyWeather Value, DataSource Source) MonthlyEstimate(int year, int month) =>
        _seasonal.TryGetValue((year, month), out var s)
            ? (s, DataSource.Seasonal)
            : (_normals[month - 1], DataSource.Climatology);

    /// <summary>Aggrega pioggia, temperatura e siccità tra due date incluse.</summary>
    public WindowAggregate Aggregate(DateOnly start, DateOnly end)
    {
        double rain = 0, tWeighted = 0, tDays = 0, tMinAbs = double.PositiveInfinity;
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
                    tMinAbs = Math.Min(tMinAbs, day.TMin);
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
                if (missing * 2 >= daysInRange) tMinAbs = Math.Min(tMinAbs, est.TMinAbs);
                // Siccità tipica del mese, proporzionata ai giorni mancanti.
                maxDry = Math.Max(maxDry, (int)Math.Round(est.MaxDry * Math.Min(1.0, (double)missing / daysInMonth)));
                Add(share, src, missing);
            }

            month = month.AddMonths(1);
        }

        var normalized = share.ToDictionary(kv => kv.Key, kv => kv.Value / totalDays);
        return new WindowAggregate(
            Math.Round(rain, 1),
            tDays > 0 ? Math.Round(tWeighted / tDays, 1) : double.NaN,
            double.IsPositiveInfinity(tMinAbs) ? double.NaN : Math.Round(tMinAbs, 1),
            maxDry,
            normalized,
            Math.Round((double)measured / totalDays, 2),
            Math.Round((double)tMeasured / totalDays, 2));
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
