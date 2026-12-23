using System.Globalization;
using System.Net;
using System.Text.Json;

namespace TartufoMap.Pipeline.Sources;

public sealed record GeoPoint(double Lat, double Lon);

public sealed record DailyRow(DateOnly Date, double? Rain, double? TMean, double? TMin);

public sealed record MonthlyAnomalyRow(int Year, int Month, double? RainAnomaly, double? TempAnomaly);

public sealed class QuotaExceededException(string message) : Exception(message);

/// <summary>
/// Client Open-Meteo (gratuito, uso non commerciale). Rispetta i limiti: le chiamate sono "pesate"
/// (località × giorni/14), massimo ~600/minuto e 5000/ora: qui restiamo sotto 500/minuto.
/// </summary>
public sealed class OpenMeteoClient(HttpClient http, bool waitOnHourlyLimit, Action<string> log, TimeSpan? pause = null)
{
    private const string DailyVars = "precipitation_sum,temperature_2m_mean,temperature_2m_min";
    private const double MaxUnitsPerMinute = 450;
    private const int MaxLocationsPerRequest = 50;
    private readonly Queue<(DateTime At, double Units)> _recent = new();
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public double UnitsUsed { get; private set; }

    public async Task<List<List<DailyRow>>> ArchiveAsync(IReadOnlyList<GeoPoint> points, DateOnly start, DateOnly end)
    {
        int days = end.DayNumber - start.DayNumber + 1;
        var result = new List<List<DailyRow>>();
        foreach (var batch in Batches(points, UnitsPerLocation(days)))
        {
            var url = "https://archive-api.open-meteo.com/v1/archive?" + Coords(batch) +
                      $"&start_date={start:yyyy-MM-dd}&end_date={end:yyyy-MM-dd}&daily={DailyVars}&timezone=Europe%2FRome";
            using var doc = await GetAsync(url, batch.Count * UnitsPerLocation(days));
            result.AddRange(ParseDaily(doc));
        }
        return result;
    }

    /// <summary>
    /// Previsioni: temperature del modello scelto da Open-Meteo, pioggia di ECMWF IFS a 9 km. Provate su 51 stazioni (giugno–dicembre 2026):
    /// il modello automatico prevede solo il 63% della pioggia che cade, ECMWF il 90%, e sbaglia meno anche nella settimana.
    /// Nei giorni che ECMWF non dà (di solito l'ultimo) resta la pioggia del modello automatico.
    /// </summary>
    private const string RainModel = "ecmwf_ifs", TempModel = "best_match";

    public async Task<List<List<DailyRow>>> ForecastAsync(IReadOnlyList<GeoPoint> points, int pastDays, int forecastDays)
    {
        double units = UnitsPerLocation(pastDays + forecastDays);
        var result = new List<List<DailyRow>>();
        foreach (var batch in Batches(points, units))
        {
            var url = "https://api.open-meteo.com/v1/forecast?" + Coords(batch) +
                      $"&past_days={pastDays}&forecast_days={forecastDays}&daily={DailyVars}&models={TempModel},{RainModel}&timezone=Europe%2FRome";
            using var doc = await GetAsync(url, batch.Count * units);
            result.AddRange(ParseForecast(doc));
        }
        return result;
    }

    /// <summary>Anomalie mensili ECMWF SEAS5 (rispetto alla climatologia del modello), circa 6 mesi.</summary>
    public async Task<List<List<MonthlyAnomalyRow>>> SeasonalAsync(IReadOnlyList<GeoPoint> points)
    {
        var result = new List<List<MonthlyAnomalyRow>>();
        foreach (var batch in Batches(points, 1))
        {
            var url = "https://seasonal-api.open-meteo.com/v1/seasonal?" + Coords(batch) +
                      "&monthly=precipitation_anomaly,temperature_2m_anomaly";
            using var doc = await GetAsync(url, batch.Count);
            foreach (var loc in Locations(doc))
            {
                var m = loc.GetProperty("monthly");
                var times = m.GetProperty("time").EnumerateArray().Select(t => DateOnly.Parse(t.GetString()!, Inv)).ToList();
                var rain = Values(m, "precipitation_anomaly");
                var temp = Values(m, "temperature_2m_anomaly");
                result.Add(times.Select((t, i) => new MonthlyAnomalyRow(t.Year, t.Month, rain[i], temp[i])).ToList());
            }
        }
        return result;
    }

    /// <summary>Quota (m) da DEM a 90 m, fino a 100 punti per chiamata.</summary>
    public async Task<List<double>> ElevationAsync(IReadOnlyList<GeoPoint> points)
    {
        var result = new List<double>();
        foreach (var batch in points.Chunk(100))
        {
            var url = "https://api.open-meteo.com/v1/elevation?" + Coords(batch);
            using var doc = await GetAsync(url, 1);
            result.AddRange(doc.RootElement.GetProperty("elevation").EnumerateArray().Select(e => e.GetDouble()));
        }
        return result;
    }

    private static double UnitsPerLocation(int days) => Math.Max(1.0, days / 14.0);

    private static IEnumerable<List<GeoPoint>> Batches(IReadOnlyList<GeoPoint> points, double unitsPerLocation)
    {
        int size = (int)Math.Clamp(Math.Floor(MaxUnitsPerMinute / unitsPerLocation), 1, MaxLocationsPerRequest);
        return points.Chunk(size).Select(c => c.ToList());
    }

    private static string Coords(IEnumerable<GeoPoint> pts)
    {
        var list = pts.ToList();
        return "latitude=" + string.Join(",", list.Select(p => p.Lat.ToString("0.####", Inv))) +
               "&longitude=" + string.Join(",", list.Select(p => p.Lon.ToString("0.####", Inv)));
    }

    /// <summary>Tentativi se il servizio non risponde (a volte resta muto per qualche minuto), poi HttpRequestException.</summary>
    private const int NetworkAttempts = 4;

    private async Task<(HttpStatusCode Status, string Body)> SendAsync(string url)
    {
        for (int attempt = 1; ; attempt++)
        {
            string error;
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                using var resp = await http.GetAsync(url, limit.Token);
                var body = await resp.Content.ReadAsStringAsync(limit.Token);
                if ((int)resp.StatusCode < 500) return (resp.StatusCode, body);
                error = $"{(int)resp.StatusCode}: {Trim(body)}";
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException) { error = ex.Message; }
            if (attempt == NetworkAttempts) throw new HttpRequestException($"Open-Meteo non risponde ({error})");
            log($"  Open-Meteo non risponde ({error}), riprovo…");
            await Task.Delay((pause ?? TimeSpan.FromSeconds(30)) * attempt);
        }
    }

    private async Task<JsonDocument> GetAsync(string url, double units)
    {
        await ThrottleAsync(units);
        for (int attempt = 1; ; attempt++)
        {
            var (status, body) = await SendAsync(url);
            if ((int)status is >= 200 and < 300)
            {
                UnitsUsed += units;
                return JsonDocument.Parse(body);
            }

            bool limited = status == HttpStatusCode.TooManyRequests || body.Contains("limit exceeded", StringComparison.OrdinalIgnoreCase);
            if (!limited)
                throw new HttpRequestException($"Open-Meteo {(int)status}: {Trim(body)}");

            bool minutely = body.Contains("Minutely", StringComparison.OrdinalIgnoreCase);
            bool daily = body.Contains("Daily", StringComparison.OrdinalIgnoreCase);
            if (daily || attempt >= 15 || (!minutely && !waitOnHourlyLimit))
                throw new QuotaExceededException($"Limite Open-Meteo raggiunto: {Trim(body)}");

            var wait = minutely ? TimeSpan.FromSeconds(65) : TimeSpan.FromMinutes(5);
            log($"  limite Open-Meteo ({Trim(body)}), attendo {wait.TotalMinutes:0.#} min…");
            await Task.Delay(wait);
        }
    }

    private async Task ThrottleAsync(double units)
    {
        while (true)
        {
            var now = DateTime.UtcNow;
            while (_recent.Count > 0 && now - _recent.Peek().At > TimeSpan.FromSeconds(61)) _recent.Dequeue();
            double used = _recent.Sum(r => r.Units);
            if (used + units <= MaxUnitsPerMinute || _recent.Count == 0) break;
            var wait = _recent.Peek().At.AddSeconds(61) - now;
            if (wait > TimeSpan.Zero) await Task.Delay(wait);
        }
        _recent.Enqueue((DateTime.UtcNow, units));
    }

    private static IEnumerable<JsonElement> Locations(JsonDocument doc) =>
        doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray() : [doc.RootElement];

    public static List<List<DailyRow>> ParseForecast(JsonDocument doc)
    {
        var all = ParseDaily(doc, "_" + TempModel);
        int i = 0;
        foreach (var loc in Locations(doc))
        {
            var daily = loc.GetProperty("daily");
            if (daily.TryGetProperty("precipitation_sum_" + RainModel, out _))
            {
                var rain = Values(daily, "precipitation_sum_" + RainModel);
                all[i] = all[i].Select((r, d) => r with { Rain = rain[d] ?? r.Rain }).ToList();
            }
            i++;
        }
        return all;
    }

    private static List<List<DailyRow>> ParseDaily(JsonDocument doc, string model = "")
    {
        var all = new List<List<DailyRow>>();
        foreach (var loc in Locations(doc))
        {
            var d = loc.GetProperty("daily");
            var times = d.GetProperty("time").EnumerateArray().Select(t => DateOnly.Parse(t.GetString()!, Inv)).ToList();
            var rain = Values(d, "precipitation_sum" + model);
            var tmean = Values(d, "temperature_2m_mean" + model);
            var tmin = Values(d, "temperature_2m_min" + model);
            all.Add(times.Select((t, i) => new DailyRow(t, rain[i], tmean[i], tmin[i])).ToList());
        }
        return all;
    }

    private static List<double?> Values(JsonElement parent, string name) =>
        parent.GetProperty(name).EnumerateArray()
            .Select(v => v.ValueKind == JsonValueKind.Number ? v.GetDouble() : (double?)null)
            .ToList();

    private static string Trim(string s) => s.Length > 200 ? s[..200] : s;
}
