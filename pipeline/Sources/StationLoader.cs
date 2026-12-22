using System.Text.Json;
using TartufoMap.Pipeline.Model;

namespace TartufoMap.Pipeline.Sources;

/// <summary>Scarica le serie giornaliere di una rete una stazione per volta e le tiene in cache. Se la rete non risponde si va avanti con la cache.</summary>
public sealed class StationLoader(Paths paths, Action<string> log, TimeSpan? pause = null)
{
    private const int MaxFailures = 5;
    /// <summary>L'elenco delle stazioni a volte impiega più di un minuto: senza, la rete intera andrebbe persa.</summary>
    private const int ListAttempts = 4;

    private sealed record Cache(DateOnly Start, List<double?> Rain, DateOnly Checked);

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

    /// <summary>Serie dal giorno first fino a ieri. Oltre maxTime si ferma: un servizio lento non deve bloccare la pubblicazione notturna.</summary>
    public async Task<List<(RainStation Station, double?[] Values)>> LoadAsync(IRainStationSource src, string what, DateOnly today, DateOnly first, TimeSpan maxTime)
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
            if (!File.Exists(listFile)) return [];
            stations = TryRead<List<RainStation>>(listFile) ?? [];
        }
        stations = stations.DistinctBy(s => s.Id).ToList();

        string FileOf(RainStation s) => Path.Combine(dir, "rain", s.Id + ".json");
        var caches = new Dictionary<string, Cache>();
        foreach (var s in stations) if (TryRead<Cache>(FileOf(s)) is { Rain: not null } c && c.Start == first) caches[s.Id] = c;
        var due = stations.Where(s => !caches.ContainsKey(s.Id))
            .Concat(stations.Where(s => caches.TryGetValue(s.Id, out var c) && c.Checked < today).OrderBy(s => caches[s.Id].Checked))
            .ToList();
        if (due.Count > 0) log($"{what} {src.Label}: {stations.Count} attive, ne aggiorno {due.Count}…");
        int failures = 0, done = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var again = new List<RainStation>();
        for (int k = 0; k < due.Count + again.Count; k++)
        {
            // chi non ha risposto ha un secondo tentativo alla fine
            var s = k < due.Count ? due[k] : again[k - due.Count];
            if (clock.Elapsed > maxTime) { log("  tempo massimo superato: il resto al prossimo avvio."); break; }
            // anche un tentativo fallito conta come controllo: la stazione torna in fondo alla fila e non blocca le altre
            caches.TryGetValue(s.Id, out var old);
            var next = (old ?? new Cache(first, [], today)) with { Checked = today };
            try
            {
                var rain = await src.RainAsync(s);
                // oggi è incompleto: si tiene solo fino a ieri
                var days = rain.Keys.Where(d => d >= first && d < today).ToList();
                int n = days.Count == 0 ? 0 : days.Max().DayNumber - first.DayNumber + 1;
                // una serie molto più corta di prima è un errore del servizio, non un aggiornamento
                if (old is null || n >= old.Rain.Count - 60)
                    next = new Cache(first, Enumerable.Range(0, n).Select(i => rain.TryGetValue(first.AddDays(i), out var v) ? v : (double?)null).ToList(), today);
                failures = 0;
                done++;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                log($"  {s.Name}: {ex.Message}");
                // si ferma solo se è il servizio a non rispondere, non per una singola stazione con dati illeggibili
                bool down = ex is TaskCanceledException or IOException || ex is HttpRequestException { StatusCode: null or >= System.Net.HttpStatusCode.InternalServerError };
                if (down)
                {
                    failures++;
                    if (k < due.Count) again.Add(s);
                }
            }
            caches[s.Id] = next;
            Json.Write(FileOf(s), next);
            if (failures >= MaxFailures) { log("  il servizio non risponde: continuo con i dati in cache."); break; }
            await Task.Delay(pause ?? TimeSpan.FromSeconds(1));
        }
        if (due.Count > 0) log($"  aggiornati {done} su {due.Count}");
        return stations.Where(s => caches.TryGetValue(s.Id, out var c) && c.Rain.Count > 0).Select(s => (s, (double?[])[.. caches[s.Id].Rain])).ToList();
    }
}
