using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Prepared;
using NetTopologySuite.Index.Strtree;
using ProjNet.CoordinateSystems.Transformations;

namespace TartufoMap.Pipeline.Geo;

/// <summary>
/// Come <see cref="Overlay"/>, ma per campionamento: ogni comune è coperto da una griglia regolare di punti
/// (es. uno ogni 150 m) e ogni punto prende la classe del poligono della carta che lo contiene.
/// Molto più veloce dell'intersezione esatta con carte da centinaia di migliaia di poligoni complessi;
/// l'errore sulle percentuali è trascurabile a scala comunale.
/// </summary>
public sealed class SampleOverlay : IOverlay
{
    private readonly double[] _x, _y;
    private readonly int[] _comune;
    private readonly IReadOnlyDictionary<string, double>?[] _cls;
    private readonly string[] _ids;
    private readonly int[] _pointsPerComune;
    private readonly STRtree<int> _index = new();
    private readonly double _spacing;
    /// <summary>Punti sul reticolo globale (kx, ky) → indice; i punti fuori reticolo (comuni minuscoli) sono a parte.</summary>
    private readonly Dictionary<long, int> _lattice = [];
    private readonly List<int> _offLattice = [];

    private static long Key(long kx, long ky) => (ky << 32) ^ (uint)kx;

    public Dictionary<string, double> ComuneArea { get; } = [];

    public SampleOverlay(IEnumerable<(string Id, Geometry Wgs84)> comuni, MathTransform toTarget, double spacing = 150)
    {
        var xs = new List<double>();
        var ys = new List<double>();
        var cs = new List<int>();
        var ids = new List<string>();
        _spacing = spacing;
        var factory = new GeometryFactory();
        var off = new HashSet<int>();
        foreach (var (id, g) in comuni)
        {
            var p = Crs.Transform(g, toTarget);
            if (!p.IsValid) p = p.Buffer(0);
            int ci = ids.Count;
            ids.Add(id);
            ComuneArea[id] = p.Area;
            var prep = PreparedGeometryFactory.Prepare(p);
            var env = p.EnvelopeInternal;
            int before = xs.Count;
            // griglia allineata a multipli di spacing: comuni vicini non si sovrappongono
            for (double y = Math.Floor(env.MinY / spacing) * spacing + spacing / 2; y < env.MaxY; y += spacing)
                for (double x = Math.Floor(env.MinX / spacing) * spacing + spacing / 2; x < env.MaxX; x += spacing)
                    if (prep.Contains(factory.CreatePoint(new Coordinate(x, y))))
                    { xs.Add(x); ys.Add(y); cs.Add(ci); }
            if (xs.Count == before) // comune più piccolo della griglia
            {
                var ip = p.InteriorPoint;
                off.Add(xs.Count);
                xs.Add(ip.X); ys.Add(ip.Y); cs.Add(ci);
            }
        }
        _x = [.. xs]; _y = [.. ys]; _comune = [.. cs]; _ids = [.. ids];
        _cls = new IReadOnlyDictionary<string, double>?[_x.Length];
        _pointsPerComune = new int[_ids.Length];
        for (int i = 0; i < _x.Length; i++)
        {
            _pointsPerComune[_comune[i]]++;
            _index.Insert(new Envelope(_x[i], _x[i], _y[i], _y[i]), i);
            if (off.Contains(i)) _offLattice.Add(i);
            else _lattice.TryAdd(Key((long)Math.Floor(_x[i] / spacing), (long)Math.Floor(_y[i] / spacing)), i);
        }
        _index.Build();
    }

    public int PointCount => _x.Length;

    public void Add(Geometry g, IReadOnlyDictionary<string, double> classes)
    {
        if (g.IsEmpty || classes.Count == 0) return;
        var hits = _index.Query(g.EnvelopeInternal);
        if (hits.Count == 0) return;
        IPreparedGeometry prep;
        try { prep = PreparedGeometryFactory.Prepare(g.IsValid ? g : g.Buffer(0)); }
        catch (TopologyException) { return; }
        var factory = g.Factory;
        foreach (var i in hits)
        {
            if (_cls[i] is not null) continue;
            try
            {
                if (prep.Contains(factory.CreatePoint(new Coordinate(_x[i], _y[i])))) _cls[i] = classes;
            }
            catch (TopologyException) { }
        }
    }

    /// <summary>
    /// Assegna la classe ai punti dentro il poligono dato come anelli grezzi (regola pari/dispari su tutti gli anelli),
    /// con una scansione per righe del reticolo: non serve costruire la geometria né distinguere i buchi.
    /// </summary>
    public void AddRings(double[][] rings, Envelope env, IReadOnlyDictionary<string, double> classes)
    {
        if (classes.Count == 0) return;
        double s = _spacing;
        long ky0 = (long)Math.Ceiling(env.MinY / s - 0.5), ky1 = (long)Math.Ceiling(env.MaxY / s - 0.5) - 1;
        if (ky1 >= ky0)
        {
            int nRows = (int)(ky1 - ky0 + 1);
            var rows = new List<double>?[nRows];
            foreach (var r in rings)
            {
                int n = r.Length / 2;
                for (int i = 0; i < n; i++)
                {
                    int j = (i + 1) % n;
                    double x1 = r[2 * i], y1 = r[2 * i + 1], x2 = r[2 * j], y2 = r[2 * j + 1];
                    if (y1 == y2) continue;
                    double ylo = Math.Min(y1, y2), yhi = Math.Max(y1, y2);
                    long a = Math.Max(ky0, (long)Math.Ceiling(ylo / s - 0.5));
                    long b = Math.Min(ky1, (long)Math.Ceiling(yhi / s - 0.5) - 1);
                    for (long k = a; k <= b; k++)
                    {
                        double y = (k + 0.5) * s;
                        (rows[k - ky0] ??= []).Add(x1 + (y - y1) * (x2 - x1) / (y2 - y1));
                    }
                }
            }
            for (int ri = 0; ri < nRows; ri++)
            {
                var xs = rows[ri];
                if (xs is null || xs.Count < 2) continue;
                xs.Sort();
                long ky = ky0 + ri;
                for (int q = 0; q + 1 < xs.Count; q += 2)
                {
                    long kxa = (long)Math.Ceiling(xs[q] / s - 0.5), kxb = (long)Math.Ceiling(xs[q + 1] / s - 0.5) - 1;
                    for (long kx = kxa; kx <= kxb; kx++)
                        if (_lattice.TryGetValue(Key(kx, ky), out int idx) && _cls[idx] is null) _cls[idx] = classes;
                }
            }
        }
        foreach (int idx in _offLattice)
        {
            if (_cls[idx] is not null || !env.Contains(_x[idx], _y[idx])) continue;
            if (EvenOdd(rings, _x[idx], _y[idx])) _cls[idx] = classes;
        }
    }

    private static bool EvenOdd(double[][] rings, double x, double y)
    {
        bool inside = false;
        foreach (var r in rings)
        {
            int n = r.Length / 2;
            for (int i = 0, j = n - 1; i < n; j = i++)
            {
                double xi = r[2 * i], yi = r[2 * i + 1], xj = r[2 * j], yj = r[2 * j + 1];
                if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi) inside = !inside;
            }
        }
        return inside;
    }

    public void AddAllRings(IEnumerable<(double[][] Rings, Envelope Env, IReadOnlyDictionary<string, double> Classes)> items, Action<string>? log = null)
    {
        log?.Invoke($"    griglia di {_x.Length} punti");
        long n = 0;
        foreach (var chunk in items.Chunk(4000))
        {
            Parallel.ForEach(chunk, it => AddRings(it.Rings, it.Env, it.Classes));
            n += chunk.Length;
            if (n % 40000 == 0) log?.Invoke($"    {n} poligoni…");
        }
        log?.Invoke($"    {n} poligoni elaborati, {_cls.Count(c => c is not null) * 100.0 / _x.Length:0}% dei punti classificati");
    }

    public void AddAll(IEnumerable<(Geometry Geom, IReadOnlyDictionary<string, double> Classes)> items, Action<string>? log = null)
    {
        log?.Invoke($"    griglia di {_x.Length} punti");
        long n = 0;
        foreach (var chunk in items.Chunk(4000))
        {
            Parallel.ForEach(chunk, it => Add(it.Geom, it.Classes));
            n += chunk.Length;
            if (n % 40000 == 0) log?.Invoke($"    {n} poligoni…");
        }
        log?.Invoke($"    {n} poligoni elaborati, {_cls.Count(c => c is not null) * 100.0 / _x.Length:0}% dei punti classificati");
    }

    /// <summary>Punti classificati: comune, coordinate (nel sistema della carta) e classe.</summary>
    public IEnumerable<(string Comune, double X, double Y, IReadOnlyDictionary<string, double> Classes)> Points() =>
        Enumerable.Range(0, _x.Length).Where(i => _cls[i] is not null).Select(i => (_ids[_comune[i]], _x[i], _y[i], _cls[i]!));

    public Dictionary<string, Dictionary<string, double>> Fractions() => Fractions((_, _, _, cls) => cls);

    /// <summary>Come Fractions, ma la classe di ogni punto passa prima da <paramref name="resolve"/> (comune, x, y, classe).</summary>
    public Dictionary<string, Dictionary<string, double>> Fractions(Func<string, double, double, IReadOnlyDictionary<string, double>, IReadOnlyDictionary<string, double>> resolve)
    {
        var res = new Dictionary<string, Dictionary<string, double>>();
        for (int i = 0; i < _x.Length; i++)
        {
            if (_cls[i] is not { } raw) continue;
            var id = _ids[_comune[i]];
            var cls = resolve(id, _x[i], _y[i], raw);
            var d = res.TryGetValue(id, out var x) ? x : res[id] = [];
            double share = 1.0 / _pointsPerComune[_comune[i]];
            foreach (var (k, w) in cls) d[k] = d.GetValueOrDefault(k) + share * w;
        }
        return res;
    }

    public Dictionary<string, Dictionary<string, double>> Areas() =>
        Fractions().ToDictionary(kv => kv.Key, kv => kv.Value.ToDictionary(c => c.Key, c => c.Value * ComuneArea[kv.Key]));
}

public interface IOverlay
{
    void AddAll(IEnumerable<(Geometry Geom, IReadOnlyDictionary<string, double> Classes)> items, Action<string>? log = null);
    Dictionary<string, Dictionary<string, double>> Fractions();
    Dictionary<string, Dictionary<string, double>> Areas();
}
