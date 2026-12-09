using System.Collections.Concurrent;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Prepared;
using NetTopologySuite.Index.Strtree;
using ProjNet.CoordinateSystems.Transformations;

namespace TartufoMap.Pipeline.Geo;

/// <summary>
/// Somma, per ogni comune, l'area dei poligoni di una carta tematica divisa per classe.
/// I confini comunali vengono portati nel sistema di riferimento della carta (metrico), così le aree sono in m².
/// </summary>
public sealed class Overlay : IOverlay
{
    private sealed record Item(string Id, Geometry Geom, IPreparedGeometry Prepared);

    private readonly STRtree<Item> _index = new();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, double>> _areas = new();

    /// <summary>Area di ogni comune (m²) nel sistema della carta.</summary>
    public Dictionary<string, double> ComuneArea { get; } = [];

    public Overlay(IEnumerable<(string Id, Geometry Wgs84)> comuni, MathTransform toTarget)
    {
        foreach (var (id, g) in comuni)
        {
            var p = Crs.Transform(g, toTarget);
            if (!p.IsValid) p = p.Buffer(0);
            _index.Insert(p.EnvelopeInternal, new Item(id, p, PreparedGeometryFactory.Prepare(p)));
            ComuneArea[id] = p.Area;
        }
        _index.Build();
    }

    /// <summary>Aggiunge un poligono della carta con la sua distribuzione di classi (classe → peso, somma 1).</summary>
    public void Add(Geometry g, IReadOnlyDictionary<string, double> classes)
    {
        if (g.IsEmpty || classes.Count == 0) return;
        foreach (var item in _index.Query(g.EnvelopeInternal))
        {
            double area;
            if (item.Prepared.ContainsProperly(g)) area = g.Area;
            else if (!item.Prepared.Intersects(g)) continue;
            else
            {
                try { area = item.Geom.Intersection(g).Area; }
                catch (TopologyException)
                {
                    try { area = item.Geom.Intersection(g.Buffer(0)).Area; }
                    catch (TopologyException) { continue; }
                }
            }
            if (area <= 0) continue;
            var dict = _areas.GetOrAdd(item.Id, _ => new());
            foreach (var (cls, w) in classes)
                dict.AddOrUpdate(cls, area * w, (_, v) => v + area * w);
        }
    }

    /// <summary>Elabora in parallelo un flusso di poligoni.</summary>
    public void AddAll(IEnumerable<(Geometry Geom, IReadOnlyDictionary<string, double> Classes)> items, Action<string>? log = null)
    {
        long n = 0;
        foreach (var chunk in items.Chunk(4000))
        {
            Parallel.ForEach(chunk, it => Add(it.Geom, it.Classes));
            n += chunk.Length;
            if (n % 40000 == 0) log?.Invoke($"    {n} poligoni…");
        }
        log?.Invoke($"    {n} poligoni elaborati");
    }

    /// <summary>Frazione della superficie comunale per classe (solo comuni con almeno un dato).</summary>
    public Dictionary<string, Dictionary<string, double>> Fractions() =>
        _areas.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.ToDictionary(c => c.Key, c => c.Value / ComuneArea[kv.Key]));

    /// <summary>Aree assolute per classe (m²).</summary>
    public Dictionary<string, Dictionary<string, double>> Areas() =>
        _areas.ToDictionary(kv => kv.Key, kv => kv.Value.ToDictionary(c => c.Key, c => c.Value));
}
