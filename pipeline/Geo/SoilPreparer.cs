using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using NetTopologySuite.Geometries;
using TartufoMap.Pipeline.Model;

namespace TartufoMap.Pipeline.Geo;

/// <summary>
/// Terreno prevalente per comune, ricavato dalla litologia delle carte regionali:
/// Toscana = DB Pedologico 1:10.000 (substrato del sottosistema di paesaggio);
/// Umbria = Carta geologica regionale; Marche = Carta geologica regionale 1:10.000.
/// Ogni unità viene classificata con le parole chiave di Data/Static/lithology_map.json.
/// </summary>
public sealed class SoilPreparer(Action<string> log)
{
    private sealed record LithologyMap(List<string> Skip, Dictionary<string, List<string>> Classes);

    private LithologyMap _map = null!;
    private readonly ConcurrentDictionary<string, double> _unclassified = new();

    /// <summary>Carica la tabella delle parole chiave (lithology_map.json).</summary>
    public SoilPreparer Load(Paths paths)
    {
        _map = JsonSerializer.Deserialize<LithologyMap>(File.ReadAllText(Path.Combine(paths.StaticDir, "lithology_map.json")), Json.Options)!;
        return this;
    }

    /// <summary>Testo del substrato per le unità del DB Pedologico toscano.</summary>
    public static string Substrate(string s)
    {
        int i = s.IndexOf("substrat", StringComparison.OrdinalIgnoreCase);
        if (i < 0) i = s.IndexOf("litologia", StringComparison.OrdinalIgnoreCase);
        return i >= 0 ? s[i..] : s;
    }

    public void Run(Paths paths)
    {
        Load(paths);
        var dir = Path.Combine(paths.CacheDir, "soil");
        var geoms = ComuniPreparer.LoadGeometries(paths);
        var comuni = Json.Read<List<Comune>>(paths.ComuniFile);
        var results = new Dictionary<string, (Dictionary<string, double> Soil, string Source)>();
        void Merge(Dictionary<string, Dictionary<string, double>> areas, string source)
        {
            foreach (var (id, a) in areas)
            {
                double tot = a.Values.Sum();
                if (tot <= 0) continue;
                results[id] = (a.Where(c => c.Value / tot >= 0.005).ToDictionary(c => c.Key, c => Math.Round(c.Value / tot, 3)), source);
            }
        }

        Merge(Toscana(dir, geoms.Where(g => g.Region == "Toscana")), "DB Pedologico, Regione Toscana");
        Merge(Umbria(dir, geoms.Where(g => g.Region == "Umbria")), "Carta geologica, Regione Umbria");
        Merge(Marche(dir, geoms.Where(g => g.Region == "Marche")), "Carta geologica 1:10.000, Regione Marche");

        log("Unità non classificate con più superficie (da aggiungere a lithology_map.json):");
        foreach (var (t, a) in _unclassified.OrderByDescending(x => x.Value).Take(25))
            log($"  {a / 1e6,8:0.0} km²  {t[..Math.Min(140, t.Length)]}");

        int n = 0;
        foreach (var c in comuni)
        {
            if (!results.TryGetValue(c.Id, out var r)) { log($"  senza dato: {c.Name} ({c.Region})"); continue; }
            c.Soil = r.Soil;
            c.SoilSource = r.Source;
            n++;
        }
        Json.Write(paths.ComuniFile, comuni);
        log($"Terreno scritto per {n}/{comuni.Count} comuni in {paths.ComuniFile}");
    }

    /// <summary>Distanza massima (caratteri) tra la prima e la seconda classe perché la roccia sia considerata "mista".</summary>
    private const int MixWindow = 40;

    /// <summary>
    /// Classi del testo. Vince la parola chiave che compare per prima. Se una seconda classe diversa compare subito dopo,
    /// nello stesso campo (es. "marnoso-arenacea", "calcari marnosi", "argille e sabbie"), la roccia è mista:
    /// 60% alla prima, 40% alla seconda. Null = da escludere o sconosciuta.
    /// </summary>
    public IReadOnlyDictionary<string, double>? ClassifyMix(string text, double area = 0)
    {
        var t = text.ToLowerInvariant();
        if (_map.Skip.Any(t.Contains)) return null;
        var hits = new List<(int Pos, string Cls)>();
        foreach (var (cls, words) in _map.Classes)
        {
            int pos = int.MaxValue;
            foreach (var w in words)
            {
                int i = t.IndexOf(w, StringComparison.Ordinal);
                if (i >= 0 && i < pos) pos = i;
            }
            if (pos != int.MaxValue) hits.Add((pos, cls));
        }
        if (hits.Count == 0)
        {
            if (area > 0) _unclassified.AddOrUpdate(text, area, (_, v) => v + area);
            return null;
        }
        hits.Sort();
        var first = hits[0];
        int bar = t.IndexOf('|', first.Pos);
        int limit = Math.Min(first.Pos + MixWindow, bar < 0 ? int.MaxValue : bar);
        var second = hits.Skip(1).FirstOrDefault(h => h.Pos <= limit);
        return second.Cls is null
            ? new Dictionary<string, double> { [first.Cls] = 1 }
            : new Dictionary<string, double> { [first.Cls] = 0.6, [second.Cls] = 0.4 };
    }

    /// <summary>Chiave testuale stabile di una distribuzione di classi (per i raster).</summary>
    public static string Key(IReadOnlyDictionary<string, double> mix) => string.Join(',', mix.Select(x => $"{x.Key}:{x.Value}"));

    private Dictionary<string, Dictionary<string, double>> RunOverlay(
        IEnumerable<(string Id, string Region, Geometry Geom)> comuni, ProjNet.CoordinateSystems.CoordinateSystem crs,
        IEnumerable<(ShpRings.Record Rec, string Text)> polys)
    {
        var overlay = new SampleOverlay(comuni.Select(c => (c.Id, c.Geom)), Crs.FromWgs84(crs));
        var cache = new ConcurrentDictionary<string, IReadOnlyDictionary<string, double>?>();
        overlay.AddAllRings(polys.Select(p =>
        {
            var cls = cache.GetOrAdd(p.Text, t => ClassifyMix(t));
            if (cls is null) ClassifyMix(p.Text, RingArea(p.Rec.Rings));
            return (p.Rec.Rings, p.Rec.Env, cls ?? (IReadOnlyDictionary<string, double>)new Dictionary<string, double>());
        }), log);
        return overlay.Areas();
    }

    // --- Toscana: DB Pedologico (EPSG:3003). Testo = substrato del sottosistema (sst) o del sistema (sist_geo). ---
    private Dictionary<string, Dictionary<string, double>> Toscana(string dir, IEnumerable<(string Id, string Region, Geometry Geom)> comuni)
    {
        log("Toscana: DB Pedologico…");
        var root = Directory.GetDirectories(Path.Combine(dir, "toscana_pedo")).First();
        var sst = ReadTsv(Path.Combine(root, "sst.csv"));
        var sistGeo = ReadTsv(Path.Combine(root, "sist_geo.csv"));
        static string Substrate(string s)
        {
            int i = s.IndexOf("substrat", StringComparison.OrdinalIgnoreCase);
            if (i < 0) i = s.IndexOf("litologia", StringComparison.OrdinalIgnoreCase);
            return i >= 0 ? s[i..] : s;
        }
        var polys = ShpRings.Read(Path.Combine(root, "DBPEDOLOGICO.shp"), ["sst", "sist_geo", "udp"], Encoding.UTF8)
            .Select(r =>
            {
                var text = sst.TryGetValue(r.Attr["sst"], out var d) && d.Contains("substrat", StringComparison.OrdinalIgnoreCase) ? Substrate(d)
                    : sistGeo.TryGetValue(r.Attr["sist_geo"], out var g) ? Substrate(g)
                    : r.Attr["sst"] is "URB" ? "urbanizzato" : r.Attr["sst"];
                return (r, text);
            });
        return RunOverlay(comuni, Crs.GaussBoagaOvest, polys);
    }

    // --- Umbria: Carta geologica, poligoni POLUC (EPSG:3004) ---
    private Dictionary<string, Dictionary<string, double>> Umbria(string dir, IEnumerable<(string Id, string Region, Geometry Geom)> comuni)
    {
        log("Umbria: Carta geologica…");
        var shp = Path.Combine(dir, "umbria_geo", "POLUC.shp");
        if (!File.Exists(shp)) Extract(Path.Combine(dir, "umbria_geo.zip"), "POLUC.", Path.Combine(dir, "umbria_geo"));
        var polys = ShpRings.Read(shp, ["Titolo", "Livello", "DESCRIZION"])
            .Select(r => (r, $"{r.Attr["Titolo"]} | {r.Attr["Livello"]} | {r.Attr["DESCRIZION"]}"));
        return RunOverlay(comuni, Crs.GaussBoagaEst, polys);
    }

    // --- Marche: Carta geologica, pol_geol (EPSG:3004) ---
    private Dictionary<string, Dictionary<string, double>> Marche(string dir, IEnumerable<(string Id, string Region, Geometry Geom)> comuni)
    {
        log("Marche: Carta geologica…");
        var shp = Path.Combine(dir, "marche_geo", "pol_geol.shp");
        if (!File.Exists(shp)) Extract(Path.Combine(dir, "marche_geo.zip"), "pol_geol.", Path.Combine(dir, "marche_geo"));
        var polys = ShpRings.Read(shp, ["NOME", "NOME_COMPL", "TESSITURE"])
            .Select(r => (r, $"{r.Attr["NOME"]} | {r.Attr["NOME_COMPL"]} | {r.Attr["TESSITURE"]}"));
        return RunOverlay(comuni, Crs.GaussBoagaEst, polys);
    }

    /// <summary>Area dei poligoni shapefile: anelli esterni orari, buchi antiorari.</summary>
    private static double RingArea(double[][] rings)
    {
        double total = 0;
        foreach (var r in rings)
        {
            int n = r.Length / 2;
            double a = 0;
            for (int i = 0, j = n - 1; i < n; j = i++) a += (r[2 * j] - r[2 * i]) * (r[2 * j + 1] + r[2 * i + 1]);
            total += a / 2;
        }
        return Math.Abs(total);
    }

    public static Dictionary<string, string> ReadTsv(string path) =>
        File.ReadLines(path, Encoding.UTF8).Skip(1)
            .Select(l => l.Split('\t'))
            .Where(p => p.Length >= 2)
            .GroupBy(p => p[0].Trim())
            .ToDictionary(g => g.Key, g => g.First()[1]);

    private static void Extract(string zip, string prefix, string dest)
    {
        if (!File.Exists(zip)) throw new FileNotFoundException("Archivio non trovato: " + zip);
        Directory.CreateDirectory(dest);
        using var z = ZipFile.OpenRead(zip);
        foreach (var e in z.Entries.Where(e => e.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            e.ExtractToFile(Path.Combine(dest, e.Name), true);
    }
}
