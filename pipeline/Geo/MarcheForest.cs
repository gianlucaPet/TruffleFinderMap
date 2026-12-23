using System.IO.Compression;
using System.Text.Json;
using NetTopologySuite.Geometries;

namespace TartufoMap.Pipeline.Geo;

/// <summary>
/// Tipo dei boschi delle Marche. La Carta Uso del Suolo 2007 dice bene DOVE c'è bosco (anche piccolo) ma non di che tipo;
/// CORINE Land Cover 2018 dice il tipo (311 latifoglie, 312 conifere, 313 misti) ma solo per i boschi da 25 ettari in su.
/// Ogni punto di bosco prende il tipo di CLC in quel punto; dove CLC non ha bosco, la composizione del comune.
/// </summary>
public sealed class MarcheForest
{
    /// <summary>Codice del bosco nella carta 2007: segnaposto da sostituire con il tipo.</summary>
    public const string Wood = "31";
    public const string MixFile = "marche_mix.json";

    /// <summary>Ripartizione tipica, usata dove mancano dati.</summary>
    public static readonly IReadOnlyDictionary<string, double> Typical =
        new Dictionary<string, double> { ["311"] = 0.85, ["312"] = 0.08, ["313"] = 0.07 };

    /// <summary>Peso della ripartizione tipica, in ettari di bosco noto: evita che pochi ettari decidano per tutto il comune.</summary>
    private const double PriorHa = 100;

    private readonly ClassRaster _clc;
    private readonly Dictionary<string, Dictionary<string, double>> _mix;

    public MarcheForest(ClassRaster clc, Dictionary<string, Dictionary<string, double>>? mix = null) => (_clc, _mix) = (clc, mix ?? []);

    public IReadOnlyDictionary<string, Dictionary<string, double>> Mixes => _mix;

    /// <summary>Legge le pagine GeoJSON di CLC 2018 già scaricate (UTM33).</summary>
    public static MarcheForest Load(string dir, Envelope env, Dictionary<string, Dictionary<string, double>>? mix = null)
    {
        var raster = new ClassRaster(env.MinX, env.MinY, env.MaxX, env.MaxY, 50);
        int n = 0;
        foreach (var (code, rings) in ReadClcPages(dir, "eea_*.json.gz", "Code_18"))
        {
            raster.FillRings(rings, raster.Id(code, () => new Dictionary<string, double> { [code] = 1 }));
            n++;
        }
        if (n == 0) throw new InvalidOperationException("Mancano le pagine CLC 2018 delle Marche in .cache/landcover: esegui prima 'landcover'.");
        return new MarcheForest(raster, mix);
    }

    /// <summary>Vero se CLC 2018 ha un codice qualsiasi in quel punto: altrimenti manca una pagina.</summary>
    public bool Covers(double x, double y) => _clc.At(x, y) is not null;

    /// <summary>Numero di poligoni di una pagina ArcGIS e se ce ne sono altre dopo.</summary>
    public static (int Count, bool More) PageInfo(byte[] json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (!r.TryGetProperty("features", out var f))
            throw new InvalidOperationException("CLC 2018: " + System.Text.Encoding.UTF8.GetString(json[..Math.Min(400, json.Length)]));
        return (f.GetArrayLength(), r.TryGetProperty("exceededTransferLimit", out var m) && m.GetBoolean());
    }

    /// <summary>Tipo di bosco secondo CLC 2018, null se in quel punto non c'è bosco.</summary>
    private IReadOnlyDictionary<string, double>? TypeAt(double x, double y) =>
        _clc.At(x, y) is { } d && Typical.ContainsKey(d.Keys.First()) ? d : null;

    /// <summary>Calcola la composizione dei boschi di ogni comune dai punti di bosco con tipo noto.</summary>
    public void Learn(IEnumerable<(string Comune, double X, double Y)> woodPoints, double haPerPoint)
    {
        var ha = new Dictionary<string, Dictionary<string, double>>();
        foreach (var (id, x, y) in woodPoints)
        {
            if (TypeAt(x, y) is not { } t) continue;
            var d = ha.TryGetValue(id, out var e) ? e : ha[id] = [];
            foreach (var k in t.Keys) d[k] = d.GetValueOrDefault(k) + haPerPoint;
        }
        foreach (var (id, d) in ha) _mix[id] = Mix(d);
    }

    public static Dictionary<string, double> Mix(IReadOnlyDictionary<string, double> knownHa)
    {
        double total = knownHa.Values.Sum() + PriorHa;
        return Typical.ToDictionary(t => t.Key, t => (knownHa.GetValueOrDefault(t.Key) + PriorHa * t.Value) / total);
    }

    /// <summary>Sostituisce il bosco generico della carta 2007 con il suo tipo; le altre classi restano come sono.</summary>
    public IReadOnlyDictionary<string, double> Resolve(string comune, double x, double y, IReadOnlyDictionary<string, double> cls) =>
        !cls.ContainsKey(Wood) ? cls : TypeAt(x, y) ?? (_mix.TryGetValue(comune, out var m) ? m : Typical);

    /// <summary>Poligoni CLC (codice e anelli) dalle pagine GeoJSON compresse in cache.</summary>
    public static IEnumerable<(string Code, double[][] Rings)> ReadClcPages(string dir, string pattern, string field) =>
        ReadPages(dir, pattern, field).Where(p => p.Code.Length == 3);

    /// <summary>Poligoni (codice e anelli) dalle pagine GeoJSON compresse in cache.</summary>
    public static IEnumerable<(string Code, double[][] Rings)> ReadPages(string dir, string pattern, string field)
    {
        foreach (var file in Directory.GetFiles(dir, pattern).Order())
        {
            using var fs = File.OpenRead(file);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            using var doc = JsonDocument.Parse(gz);
            foreach (var f in doc.RootElement.GetProperty("features").EnumerateArray())
            {
                var code = f.GetProperty("properties").GetProperty(field).GetString();
                var g = f.GetProperty("geometry");
                if (code is null || g.ValueKind != JsonValueKind.Object) continue;
                var coords = g.GetProperty("coordinates");
                IEnumerable<JsonElement> polys = g.GetProperty("type").GetString() == "MultiPolygon" ? coords.EnumerateArray() : [coords];
                yield return (code, polys.SelectMany(p => p.EnumerateArray())
                    .Select(r => r.EnumerateArray().SelectMany(c => new[] { c[0].GetDouble(), c[1].GetDouble() }).ToArray()).ToArray());
            }
        }
    }
}
