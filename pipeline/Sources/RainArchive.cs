using System.Globalization;
using System.Text.Json;
using TartufoMap.Pipeline.Model;

namespace TartufoMap.Pipeline.Sources;

public sealed record ArchiveStation(string Id, string Name, double Lat, double Lon, List<double?> Rain);

/// <summary>Pioggia giornaliera (0-24, ora solare) di una rete: una serie per stazione, tutte dal giorno Start. Fonte, licenza e data servono a chi legge la copia pubblicata.</summary>
public sealed record RainArchive(DateOnly Start, List<ArchiveStation> Stations, string? Source = null, DateOnly? Updated = null);

/// <summary>Valori giornalieri di una stazione, prima di entrare nell'archivio.</summary>
public sealed record DailyReport(string Name, double Lat, double Lon, Dictionary<DateOnly, double> Rain, string? Id = null);

/// <summary>
/// Rete che non offre lo storico a ogni richiesta (Umbria, Marche): lo storico ufficiale è nel repo, i giorni nuovi si raccolgono
/// ogni notte da Meteo-Hub, che senza registrazione mostra solo gli ultimi 10 giorni. L'archivio completo si tiene in cache e si
/// pubblica con il sito: se la cache va persa si riparte dalla copia pubblicata.
/// </summary>
public sealed class RainArchiveNetwork(HttpClient http, string key, string label, string? officialCsv = null, string? backupUrl = null, string? credit = null, TimeSpan? pause = null)
{
    private const string Api = "https://meteohub.agenziaitaliameteo.it/api/observations";
    /// <summary>Giorni che si possono ancora leggere senza registrazione, con un margine.</summary>
    public const int HubDays = 8;
    private const int BackupAttempts = 4;
    private const double MinCoverage = 0.9;

    public string Key => key;
    public string Label => label;

    public async Task<RainArchive> LoadAsync(Paths paths, DateOnly today, Action<string> log)
    {
        var file = Path.Combine(paths.CacheDir, "archive", key + ".json");
        var seed = TryRead(Path.Combine(paths.StaticDir, "pioggia", key + ".json"));
        var archive = TryRead(file) ?? await BackupAsync(log) ?? seed ?? new RainArchive(RainStations.FirstDay, []);

        try
        {
            // si rileggono sempre tutti i giorni visibili: qualche stazione trasmette in ritardo e un avvio può saltare
            var reports = await HubAsync(Enumerable.Range(1, HubDays).Select(k => today.AddDays(-k)).ToList(), log);
            archive = Merge(archive, reports, today);
            log($"Pluviometri {label}: {reports.Count} stazioni lette da Meteo-Hub");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { log($"  {label}: Meteo-Hub non disponibile ({ex.Message})"); }

        if (officialCsv is not null)
            try { archive = Merge(archive, ParseUmbriaCsv(await http.GetStringAsync(officialCsv)), today); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { log($"  {label}: dati ufficiali non disponibili ({ex.Message})"); }

        // lo storico ufficiale nel repo vince su tutto
        if (seed is not null) archive = Merge(archive, Reports(seed), today);
        archive = archive with { Source = credit, Updated = today };
        Json.Write(file, archive);
        Json.Write(Path.Combine(paths.WebDataDir, "misure", key + ".json"), archive);
        return archive;
    }

    private static RainArchive? TryRead(string file)
    {
        try { return File.Exists(file) && Json.Read<RainArchive>(file) is { Stations: not null } a ? a : null; }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException) { return null; }
    }

    /// <summary>
    /// Copia pubblicata con il sito. Null solo se non c'è ancora (404): in ogni altro caso ci si ferma con un errore, perché ripartire
    /// dallo storico del repo pubblicherebbe un archivio più povero sopra l'unica copia dei giorni raccolti.
    /// </summary>
    private async Task<RainArchive?> BackupAsync(Action<string> log)
    {
        if (backupUrl is null) return null;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var r = await http.GetAsync(backupUrl);
                if (r.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
                r.EnsureSuccessStatusCode();
                var tmp = Path.GetTempFileName();
                try
                {
                    await File.WriteAllBytesAsync(tmp, await r.Content.ReadAsByteArrayAsync());
                    var a = TryRead(tmp) ?? throw new InvalidDataException("archivio illeggibile");
                    log($"  {label}: archivio ripreso dalla copia pubblicata");
                    return a;
                }
                finally { File.Delete(tmp); }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidDataException)
            {
                if (attempt == BackupAttempts) throw new InvalidOperationException($"{label}: la copia pubblicata dell'archivio non si legge ({ex.Message}). Mi fermo per non sovrascriverla.", ex);
                await Task.Delay((pause ?? TimeSpan.FromSeconds(10)) * attempt);
            }
        }
    }

    private static List<DailyReport> Reports(RainArchive a) => a.Stations.Select(s => new DailyReport(s.Name, s.Lat, s.Lon,
        s.Rain.Select((v, i) => (v, i)).Where(x => x.v is not null).ToDictionary(x => a.Start.AddDays(x.i), x => x.v!.Value), s.Id)).ToList();

    /// <summary>Aggiunge i valori all'archivio (quelli nuovi sostituiscono i vecchi). Le stazioni si riconoscono dal codice, dal nome
    /// o, se il nome è cambiato, dalla posizione (entro 600 m, e solo se nessun'altra ha quel nome).</summary>
    public static RainArchive Merge(RainArchive a, IReadOnlyCollection<DailyReport> reports, DateOnly today)
    {
        var stations = a.Stations.Select(s => s with { Rain = [.. s.Rain] }).ToList();
        var byId = stations.DistinctBy(s => s.Id).ToDictionary(s => s.Id);
        var byName = stations.GroupBy(s => Norm(s.Name)).ToDictionary(g => g.Key, g => g.First());
        var named = reports.Select(r => Norm(r.Name)).ToHashSet();
        foreach (var r in reports)
        {
            var name = Norm(r.Name);
            if (!(r.Id is not null && byId.TryGetValue(r.Id, out var s)) && !byName.TryGetValue(name, out s) && r.Id is null)
                s = stations.Where(x => !named.Contains(Norm(x.Name)) && RainStations.Km(x.Lat, x.Lon, r.Lat, r.Lon) < 0.6)
                    .MinBy(x => RainStations.Km(x.Lat, x.Lon, r.Lat, r.Lon));
            if (s is null)
            {
                s = new ArchiveStation(r.Id ?? name, r.Name, r.Lat, r.Lon, []);
                if (!byId.TryAdd(s.Id, s)) continue;
                byName[name] = s;
                stations.Add(s);
            }
            foreach (var (d, mm) in r.Rain)
            {
                int i = d.DayNumber - a.Start.DayNumber;
                if (i < 0 || d >= today) continue; // oggi è incompleto
                while (s.Rain.Count <= i) s.Rain.Add(null);
                s.Rain[i] = Math.Round(mm, 1);
            }
        }
        return a with { Stations = stations };
    }

    /// <summary>Nome senza accenti, spazi e punteggiatura: "S.Benedetto V.S." = "S. BENEDETTO V.S.".</summary>
    public static string Norm(string name) => string.Concat(name.Normalize(System.Text.NormalizationForm.FormD)
        .Where(c => c < 128 && char.IsLetterOrDigit(c))).ToUpperInvariant();

    private async Task<List<DailyReport>> HubAsync(List<DateOnly> days, Action<string> log)
    {
        // il giorno solare comincia alle 23 UTC del giorno prima
        var utc = days.SelectMany(d => new[] { d.AddDays(-1), d }).Distinct().Order().ToList();
        var intervals = new Dictionary<string, HubStation>();
        foreach (var d in utc)
        {
            var q = $"reftime: >={d:yyyy-MM-dd} 00:00,<={d:yyyy-MM-dd} 23:59;product:B13011;license:CCBY_COMPLIANT";
            try { AddHub(intervals, await http.GetByteArrayAsync($"{Api}?networks=dpcn-{key}&q={Uri.EscapeDataString(q)}")); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { log($"  {label}, {d:yyyy-MM-dd}: {ex.Message}"); }
        }
        return DailyFromHub(intervals.Values, days);
    }

    /// <summary>Intervalli di pioggia di una stazione: fine (UTC) → millimetri e durata in secondi.</summary>
    public sealed record HubStation(string Name, double Lat, double Lon, Dictionary<DateTime, (double Mm, int Seconds)> Values);

    /// <summary>Risposta di Meteo-Hub: pioggia a intervalli di 1, 5 o 15 minuti, con l'ora di fine intervallo in UTC.</summary>
    public static void AddHub(Dictionary<string, HubStation> stations, byte[] json)
    {
        using var doc = JsonDocument.Parse(json);
        foreach (var o in doc.RootElement.GetProperty("data").EnumerateArray())
        {
            var stat = o.GetProperty("stat");
            var name = stat.GetProperty("details").EnumerateArray().Where(x => x.GetProperty("var").GetString() == "B01019").Select(x => x.GetProperty("val").GetString()).FirstOrDefault();
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (!stations.TryGetValue(name, out var s))
                stations[name] = s = new HubStation(name, stat.GetProperty("lat").GetDouble(), stat.GetProperty("lon").GetDouble(), []);
            foreach (var p in o.GetProperty("prod").EnumerateArray())
            {
                // "1,0,900" = accumulo (1) su 900 secondi
                var range = p.GetProperty("trange").GetString()!.Split(',');
                if (range.Length != 3 || range[0] != "1" || !int.TryParse(range[2], out var seconds) || seconds is < 60 or > 3600) continue;
                foreach (var v in p.GetProperty("val").EnumerateArray())
                    if (v.GetProperty("val") is { ValueKind: JsonValueKind.Number } n && n.GetDouble() is >= 0 and <= 80)
                        s.Values[DateTime.Parse(v.GetProperty("ref").GetString()!, CultureInfo.InvariantCulture)] = (n.GetDouble(), seconds);
            }
        }
    }

    /// <summary>Totali 0-24 in ora solare (UTC+1), come negli annali; servono misure per almeno il 90% del giorno.</summary>
    public static List<DailyReport> DailyFromHub(IEnumerable<HubStation> stations, IReadOnlyCollection<DateOnly> days) =>
        stations.Select(s => new DailyReport(s.Name, s.Lat, s.Lon, s.Values
                .GroupBy(v => DateOnly.FromDateTime(v.Key.AddHours(1).AddSeconds(-1)))
                .Where(g => days.Contains(g.Key) && g.Sum(v => v.Value.Seconds) >= MinCoverage * 86400)
                .ToDictionary(g => g.Key, g => g.Sum(v => v.Value.Mm))))
            .Where(r => r.Rain.Count > 0).ToList();

    /// <summary>Open data della Regione Umbria: una riga per sensore e giorno, a volte ripetuta.</summary>
    public static List<DailyReport> ParseUmbriaCsv(string csv)
    {
        var lines = csv.Split('\n');
        var head = Split(lines[0].TrimStart('\uFEFF'));
        int Col(string n) => Array.IndexOf(head, n) is var i && i >= 0 ? i : throw new InvalidDataException($"colonna {n} mancante");
        int id = Col("ID_STAZIONE"), name = Col("NOME_STAZIONE"), lat = Col("LATITUDINE"), lon = Col("LONGITUDINE"),
            y = Col("ANNO"), m = Col("MESE"), d = Col("GIORNO"), mm = Col("CUMDAY");
        var inv = CultureInfo.InvariantCulture;
        var all = new Dictionary<string, DailyReport>();
        foreach (var line in lines.Skip(1))
        {
            var c = Split(line);
            if (c.Length != head.Length || !double.TryParse(c[mm], NumberStyles.Float, inv, out var v) || v is < 0 or > 400) continue;
            if (!DateOnly.TryParseExact($"{c[y]}-{c[m].PadLeft(2, '0')}-{c[d].PadLeft(2, '0')}", "yyyy-MM-dd", inv, DateTimeStyles.None, out var day)) continue;
            if (!all.TryGetValue(c[id], out var r))
                all[c[id]] = r = new DailyReport(c[name], double.Parse(c[lat], inv), double.Parse(c[lon], inv), [], c[id]);
            r.Rain[day] = r.Rain.TryGetValue(day, out var old) ? Math.Max(old, v) : v;
        }
        return [.. all.Values];

        static string[] Split(string line)
        {
            var cells = new List<string>();
            var cell = new System.Text.StringBuilder();
            bool quoted = false;
            foreach (var ch in line.TrimEnd('\r'))
                if (ch == '"') quoted = !quoted;
                else if (ch == ',' && !quoted) { cells.Add(cell.ToString()); cell.Clear(); }
                else cell.Append(ch);
            cells.Add(cell.ToString());
            return [.. cells];
        }
    }
}
