using System.Globalization;
using System.Text.Json;
using TartufoMap.Pipeline.Model;

namespace TartufoMap.Pipeline.Sources;

/// <summary>Rain parte da RainArchive.Start, Min e Max (temperature) da RainArchive.TempFrom.</summary>
public sealed record ArchiveStation(string Id, string Name, double Lat, double Lon, List<double?> Rain, double? Elev = null, List<double?>? Min = null, List<double?>? Max = null);

/// <summary>Pioggia e temperature giornaliere (0-24, ora solare) di una rete: serie per stazione, tutte dallo stesso giorno. Fonte, licenza e data servono a chi legge la copia pubblicata.</summary>
public sealed record RainArchive(DateOnly Start, List<ArchiveStation> Stations, string? Source = null, DateOnly? Updated = null, DateOnly? TempStart = null)
{
    /// <summary>Le temperature servono solo per il periodo usato dal punteggio (circa 20 mesi).</summary>
    public static readonly DateOnly FirstTemp = new(2025, 1, 1);
    /// <summary>Primo giorno delle serie Min e Max.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public DateOnly TempFrom => TempStart ?? new DateOnly(2025, 1, 1);
}

/// <summary>Valori giornalieri di una stazione, prima di entrare nell'archivio.</summary>
public sealed record DailyReport(string Name, double Lat, double Lon, Dictionary<DateOnly, double> Rain, string? Id = null,
    Dictionary<DateOnly, (double Min, double Max)>? Temp = null, double? Elev = null);

/// <summary>
/// Rete che non offre lo storico a ogni richiesta (Umbria, Marche): lo storico ufficiale è nel repo, i giorni nuovi si raccolgono
/// ogni notte da Meteo-Hub, che senza registrazione mostra solo gli ultimi 10 giorni. L'archivio completo si tiene in cache e si
/// pubblica con il sito: se la cache va persa si riparte dalla copia pubblicata.
/// </summary>
public sealed class RainArchiveNetwork(HttpClient http, string key, string label, string? officialCsv = null, string? officialTempCsv = null, string? backupUrl = null, string? credit = null, TimeSpan? pause = null)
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
        var seedTemp = TryRead(Path.Combine(paths.StaticDir, "temperature", key + ".json"));
        var archive = TryRead(file) ?? await BackupAsync(log) ?? seed ?? new RainArchive(RainStations.FirstDay, []);

        try
        {
            // si rileggono sempre tutti i giorni visibili: qualche stazione trasmette in ritardo e un avvio può saltare
            var reports = await HubAsync(Enumerable.Range(1, HubDays).Select(k => today.AddDays(-k)).ToList(), log);
            archive = Merge(archive, reports, today);
            log($"Stazioni {label}: {reports.Count(r => r.Rain.Count > 0)} con pioggia e {reports.Count(r => r.Temp?.Count > 0)} con temperature lette da Meteo-Hub");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { log($"  {label}: Meteo-Hub non disponibile ({ex.Message})"); }

        if (officialCsv is not null)
            try { archive = Merge(archive, ParseUmbriaCsv(await http.GetStringAsync(officialCsv)), today); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { log($"  {label}: dati ufficiali non disponibili ({ex.Message})"); }

        if (officialTempCsv is not null)
            try { archive = Merge(archive, ParseUmbriaTempCsv(await http.GetStringAsync(officialTempCsv)), today); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { log($"  {label}: temperature ufficiali non disponibili ({ex.Message})"); }

        // lo storico ufficiale nel repo vince su tutto
        foreach (var s in new[] { seed, seedTemp }) if (s is not null) archive = Merge(archive, Reports(s), today);
        archive = Place(archive, Path.Combine(paths.StaticDir, "posizioni_stazioni.json")) with { Source = credit, Updated = today };
        Json.Write(file, archive);
        Json.Write(Path.Combine(paths.WebDataDir, "misure", key + ".json"), archive);
        return archive;
    }

    /// <summary>Posizione corretta di una stazione, dai documenti ufficiali.</summary>
    public sealed record StationPlace(string Name, double Lat, double Lon, double Elev);

    /// <summary>Corregge posizione e quota delle stazioni elencate nel file (si riconoscono dal nome, entro 3 km).</summary>
    public static RainArchive Place(RainArchive a, string file)
    {
        if (!File.Exists(file)) return a;
        var places = Json.Read<List<StationPlace>>(file).ToDictionary(p => Norm(p.Name));
        return a with { Stations = a.Stations.Select(s => places.TryGetValue(Norm(s.Name), out var p) && RainStations.Km(s.Lat, s.Lon, p.Lat, p.Lon) < 3
            ? s with { Lat = p.Lat, Lon = p.Lon, Elev = p.Elev } : s).ToList() };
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
        s.Rain.Select((v, i) => (v, i)).Where(x => x.v is not null).ToDictionary(x => a.Start.AddDays(x.i), x => x.v!.Value), s.Id,
        (s.Min ?? []).Zip(s.Max ?? []).Select((v, i) => (v, i)).Where(x => x.v.First is not null && x.v.Second is not null)
            .ToDictionary(x => a.TempFrom.AddDays(x.i), x => (x.v.First!.Value, x.v.Second!.Value)), s.Elev)).ToList();

    /// <summary>Aggiunge i valori all'archivio (quelli nuovi sostituiscono i vecchi). Le stazioni si riconoscono dal codice, dal nome
    /// o, se il nome è cambiato, dalla posizione (entro 600 m, e solo se nessun'altra ha quel nome).</summary>
    public static RainArchive Merge(RainArchive a, IReadOnlyCollection<DailyReport> reports, DateOnly today)
    {
        var stations = a.Stations.Select(s => s with { Rain = [.. s.Rain], Min = [.. s.Min ?? []], Max = [.. s.Max ?? []] }).ToList();
        var byId = stations.DistinctBy(s => s.Id).ToDictionary(s => s.Id);
        var byName = stations.GroupBy(s => Norm(s.Name)).ToDictionary(g => g.Key, g => g.First());
        var elev = new Dictionary<string, double>();
        var named = reports.Select(r => Norm(r.Name)).ToHashSet();
        foreach (var r in reports)
        {
            var name = Norm(r.Name);
            if (!(r.Id is not null && byId.TryGetValue(r.Id, out var s)) && !byName.TryGetValue(name, out s) && r.Id is null)
                s = stations.Where(x => !named.Contains(Norm(x.Name)) && RainStations.Km(x.Lat, x.Lon, r.Lat, r.Lon) < 0.6)
                    .MinBy(x => RainStations.Km(x.Lat, x.Lon, r.Lat, r.Lon));
            if (s is null)
            {
                s = new ArchiveStation(r.Id ?? name, r.Name, r.Lat, r.Lon, [], r.Elev, [], []);
                if (!byId.TryAdd(s.Id, s)) continue;
                byName[name] = s;
                stations.Add(s);
            }
            foreach (var (d, mm) in r.Rain)
            {
                if (d < today) Put(s.Rain, d.DayNumber - a.Start.DayNumber, mm); // oggi è incompleto
            }
            foreach (var (d, t) in r.Temp ?? [])
            {
                // minima uguale alla massima: sensore bloccato o una sola lettura
                if (d >= today || t.Min >= t.Max) continue;
                Put(s.Min!, d.DayNumber - a.TempFrom.DayNumber, t.Min);
                Put(s.Max!, d.DayNumber - a.TempFrom.DayNumber, t.Max);
            }
            if (r.Elev is { } e) elev[s.Id] = e;
        }
        return a with { TempStart = a.TempFrom, Stations = stations.Select(s => elev.TryGetValue(s.Id, out var e) ? s with { Elev = e } : s).ToList() };

        static void Put(List<double?> list, int i, double v)
        {
            if (i < 0) return;
            while (list.Count <= i) list.Add(null);
            list[i] = Math.Round(v, 1);
        }
    }

    /// <summary>Nome senza accenti, spazi e punteggiatura: "S.Benedetto V.S." = "S. BENEDETTO V.S.".</summary>
    public static string Norm(string name) => string.Concat(name.Normalize(System.Text.NormalizationForm.FormD)
        .Where(c => c < 128 && char.IsLetterOrDigit(c))).ToUpperInvariant();

    private async Task<List<DailyReport>> HubAsync(List<DateOnly> days, Action<string> log)
    {
        // il giorno solare comincia alle 23 UTC del giorno prima
        var utc = days.SelectMany(d => new[] { d.AddDays(-1), d }).Distinct().Order().ToList();
        var intervals = new Dictionary<string, HubStation>();
        var temps = new Dictionary<string, HubTemp>();
        foreach (var d in utc)
        {
            foreach (var product in new[] { "B13011", "B12101" }) // pioggia, temperatura
            {
                var q = $"reftime: >={d:yyyy-MM-dd} 00:00,<={d:yyyy-MM-dd} 23:59;product:{product};license:CCBY_COMPLIANT";
                try
                {
                    var json = await http.GetByteArrayAsync($"{Api}?networks=dpcn-{key}&q={Uri.EscapeDataString(q)}");
                    if (product == "B13011") AddHub(intervals, json); else AddHubTemp(temps, json);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException) { log($"  {label}, {d:yyyy-MM-dd} {product}: {ex.Message}"); }
            }
        }
        // prima la pioggia: per le temperature la stazione è la stessa, con lo stesso nome
        return [.. DailyFromHub(intervals.Values, days), .. DailyTempFromHub(temps.Values, days)];
    }

    /// <summary>Intervalli di pioggia di una stazione: fine (UTC) → millimetri e durata in secondi.</summary>
    public sealed record HubStation(string Name, double Lat, double Lon, Dictionary<DateTime, (double Mm, int Seconds)> Values);

    /// <summary>Letture di temperatura (°C) di una stazione, per ora UTC.</summary>
    public sealed record HubTemp(string Name, double Lat, double Lon, Dictionary<DateTime, double> Values);

    private static IEnumerable<(string Name, double Lat, double Lon, JsonElement Prod)> HubStations(JsonDocument doc)
    {
        foreach (var o in doc.RootElement.GetProperty("data").EnumerateArray())
        {
            var stat = o.GetProperty("stat");
            var name = stat.GetProperty("details").EnumerateArray().Where(x => x.GetProperty("var").GetString() == "B01019").Select(x => x.GetProperty("val").GetString()).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(name)) yield return (name, stat.GetProperty("lat").GetDouble(), stat.GetProperty("lon").GetDouble(), o.GetProperty("prod"));
        }
    }

    /// <summary>Risposta di Meteo-Hub: temperature istantanee in kelvin, ogni 10-30 minuti.</summary>
    public static void AddHubTemp(Dictionary<string, HubTemp> stations, byte[] json)
    {
        using var doc = JsonDocument.Parse(json);
        foreach (var (name, lat, lon, prod) in HubStations(doc))
        {
            if (!stations.TryGetValue(name, out var s)) stations[name] = s = new HubTemp(name, lat, lon, []);
            foreach (var p in prod.EnumerateArray())
                foreach (var v in p.GetProperty("val").EnumerateArray())
                    if (v.GetProperty("val") is { ValueKind: JsonValueKind.Number } n && n.GetDouble() - 273.15 is >= -35 and <= 48 and var t)
                        s.Values[DateTime.Parse(v.GetProperty("ref").GetString()!, CultureInfo.InvariantCulture)] = t;
        }
    }

    /// <summary>Minima e massima 0-24 in ora solare; servono letture in almeno 23 ore su 24. I picchi di una sola lettura (oltre 6 °C da entrambe le vicine) si tolgono.</summary>
    public static List<DailyReport> DailyTempFromHub(IEnumerable<HubTemp> stations, IReadOnlyCollection<DateOnly> days) =>
        stations.Select(s => new DailyReport(s.Name, s.Lat, s.Lon, [], Temp: s.Values
                .Select(v => (At: v.Key.AddHours(1), T: v.Value)).GroupBy(v => DateOnly.FromDateTime(v.At))
                .Where(g => days.Contains(g.Key) && g.Select(v => v.At.Hour).Distinct().Count() >= 23)
                .ToDictionary(g => g.Key, g =>
                {
                    var t = g.OrderBy(v => v.At).Select(v => v.T).ToList();
                    var ok = t.Where((v, i) => i == 0 || i == t.Count - 1 || !(Math.Abs(v - t[i - 1]) > 6 && Math.Abs(v - t[i + 1]) > 6 && Math.Sign(v - t[i - 1]) == Math.Sign(v - t[i + 1]))).ToList();
                    return (ok.Min(), ok.Max());
                })))
            .Where(r => r.Temp!.Count > 0).ToList();

    /// <summary>Risposta di Meteo-Hub: pioggia a intervalli di 1, 5 o 15 minuti, con l'ora di fine intervallo in UTC.</summary>
    public static void AddHub(Dictionary<string, HubStation> stations, byte[] json)
    {
        using var doc = JsonDocument.Parse(json);
        foreach (var (name, lat, lon, prod) in HubStations(doc))
        {
            if (!stations.TryGetValue(name, out var s)) stations[name] = s = new HubStation(name, lat, lon, []);
            foreach (var p in prod.EnumerateArray())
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

    /// <summary>
    /// Open data della Regione Umbria: una riga per sensore e giorno, a volte ripetuta. Nove stazioni (es. Ficulle, Attigliano) hanno ogni
    /// giorno due righe con due tipologie di sensore e in entrambe la somma delle due, cioè il doppio della pioggia vera (verificato sulle
    /// tabelle ufficiali 2025): si dimezzano. Lo scatto del pluviometro è 0,2 mm: se compare un valore sotto 0,4 il raddoppio non c'è più.
    /// </summary>
    public static List<DailyReport> ParseUmbriaCsv(string csv)
    {
        var all = new Dictionary<string, DailyReport>();
        var types = new Dictionary<DailyReport, HashSet<string>>();
        foreach (var (r, day, cell) in UmbriaRows(csv, all, "CUMDAY", "ID_TIPOLOGIA_SENSORE?"))
        {
            if (Number(cell(0)) is not (>= 0 and <= 800 and var v)) continue;
            r.Rain[day] = r.Rain.TryGetValue(day, out var old) ? Math.Max(old, v) : v;
            (types.TryGetValue(r, out var t) ? t : types[r] = []).Add(cell(1));
        }
        foreach (var r in all.Values)
        {
            // mese per mese: se la Regione corregge il file, i mesi vecchi restano da dimezzare
            if (types.TryGetValue(r, out var t) && t.Count > 1)
                foreach (var month in r.Rain.GroupBy(x => (x.Key.Year, x.Key.Month)).Where(g => g.All(x => x.Value is 0 or > 0.35)).ToList())
                    foreach (var (d, mm) in month) r.Rain[d] = mm / 2;
            foreach (var d in r.Rain.Where(x => x.Value > 400).Select(x => x.Key).ToList()) r.Rain.Remove(d);
        }
        return [.. all.Values];
    }

    /// <summary>Come sopra, per le temperature: se una stazione ha più sensori vale il primo.</summary>
    public static List<DailyReport> ParseUmbriaTempCsv(string csv)
    {
        var all = new Dictionary<string, DailyReport>();
        foreach (var (r, day, cell) in UmbriaRows(csv, all, "MINDAY", "MAXDAY"))
            if (Number(cell(0)) is >= -35 and <= 48 and var min && Number(cell(1)) is >= -35 and <= 48 and var max)
                r.Temp!.TryAdd(day, (min, max));
        return [.. all.Values];
    }

    private static double? Number(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static IEnumerable<(DailyReport Report, DateOnly Day, Func<int, string> Cell)> UmbriaRows(string csv, Dictionary<string, DailyReport> all, params string[] columns)
    {
        var lines = csv.Split('\n');
        var head = Split(lines[0].TrimStart('\uFEFF'));
        int Col(string n) => Array.IndexOf(head, n) is var i && i >= 0 ? i : throw new InvalidDataException($"colonna {n} mancante");
        int id = Col("ID_STAZIONE"), name = Col("NOME_STAZIONE"), lat = Col("LATITUDINE"), lon = Col("LONGITUDINE"), y = Col("ANNO"), m = Col("MESE"), d = Col("GIORNO");
        // "?" in fondo: colonna facoltativa, vuota se manca
        var values = columns.Select(n => n.EndsWith('?') ? Array.IndexOf(head, n[..^1]) : Col(n)).ToArray();
        var inv = CultureInfo.InvariantCulture;
        foreach (var line in lines.Skip(1))
        {
            var c = Split(line);
            if (c.Length != head.Length || !DateOnly.TryParseExact($"{c[y]}-{c[m].PadLeft(2, '0')}-{c[d].PadLeft(2, '0')}", "yyyy-MM-dd", inv, DateTimeStyles.None, out var day)) continue;
            if (!all.TryGetValue(c[id], out var r))
                all[c[id]] = r = new DailyReport(c[name], double.Parse(c[lat], inv), double.Parse(c[lon], inv), [], c[id], []);
            yield return (r, day, i => values[i] < 0 ? "" : c[values[i]]);
        }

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
