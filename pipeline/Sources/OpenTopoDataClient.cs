using System.Globalization;
using System.Text.Json;

namespace TartufoMap.Pipeline.Sources;

/// <summary>
/// Quote dal DEM europeo EU-DEM 25 m tramite l'API pubblica OpenTopoData
/// (100 punti per richiesta, massimo 1 richiesta al secondo e 1000 al giorno).
/// </summary>
public sealed class OpenTopoDataClient(HttpClient http, Action<string> log)
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public async Task<List<double>> ElevationAsync(IReadOnlyList<GeoPoint> points)
    {
        var result = new List<double>(points.Count);
        int done = 0;
        foreach (var batch in points.Chunk(100))
        {
            var locs = string.Join("|", batch.Select(p => $"{p.Lat.ToString("0.#####", Inv)},{p.Lon.ToString("0.#####", Inv)}"));
            var url = "https://api.opentopodata.org/v1/eudem25m?locations=" + Uri.EscapeDataString(locs);
            for (int attempt = 1; ; attempt++)
            {
                await Task.Delay(1100);
                using var resp = await http.GetAsync(url);
                var body = await resp.Content.ReadAsStringAsync();
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(body);
                    result.AddRange(doc.RootElement.GetProperty("results").EnumerateArray()
                        .Select(r => r.GetProperty("elevation") is { ValueKind: JsonValueKind.Number } e ? e.GetDouble() : 0));
                    break;
                }
                if (attempt >= 5) throw new HttpRequestException($"OpenTopoData {(int)resp.StatusCode}: {body}");
                await Task.Delay(TimeSpan.FromSeconds(5 * attempt));
            }
            done += batch.Length;
            if (done % 2000 < 100) log($"  quote: {done}/{points.Count}");
        }
        return result;
    }
}
