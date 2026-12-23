using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Prepared;
using NetTopologySuite.Simplify;
using TartufoMap.Pipeline.Model;
using TartufoMap.Pipeline.Sources;

namespace TartufoMap.Pipeline.Geo;

/// <summary>
/// Prepara i comuni una volta sola: confini ISTAT (openpolis/geojson-italy), punto interno,
/// geometria semplificata per la mappa e quote campionate dentro ogni comune.
/// </summary>
public sealed class ComuniPreparer(OpenTopoDataClient elevationClient, Action<string> log)
{
    private static readonly GeometryFactory Factory = new(new PrecisionModel(), 4326);
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private const int TargetSamples = 20;

    public async Task RunAsync(Paths paths)
    {
        var features = new List<(Comune Comune, Geometry Geom)>();
        foreach (var file in Directory.GetFiles(paths.RawDir, "limits_R_*_municipalities.geojson").Order())
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            foreach (var f in doc.RootElement.GetProperty("features").EnumerateArray())
            {
                var p = f.GetProperty("properties");
                var geom = ReadGeometry(f.GetProperty("geometry"));
                if (!geom.IsValid) geom = geom.Buffer(0);
                var interior = geom.InteriorPoint;
                features.Add((new Comune
                {
                    Id = p.GetProperty("com_istat_code").GetString()!,
                    Name = p.GetProperty("name").GetString()!,
                    Prov = p.GetProperty("prov_acr").GetString()!,
                    Region = p.GetProperty("reg_name").GetString()!,
                    Lat = Math.Round(interior.Y, 5),
                    Lon = Math.Round(interior.X, 5),
                }, geom));
            }
        }
        log($"Comuni letti: {features.Count}");

        // Quote campionate su una griglia dentro ciascun comune.
        var samples = features.Select(f => SamplePoints(f.Geom)).ToList();
        var allPoints = samples.SelectMany(s => s).ToList();
        log($"Richiedo la quota di {allPoints.Count} punti…");
        var elev = await elevationClient.ElevationAsync(allPoints);

        // conserva bosco e terreno già calcolati (comandi landcover e soil)
        var previous = File.Exists(paths.ComuniFile)
            ? Json.Read<List<Comune>>(paths.ComuniFile).ToDictionary(c => c.Id)
            : [];
        var comuni = new List<Comune>();
        int offset = 0;
        for (int i = 0; i < features.Count; i++)
        {
            var c = features[i].Comune;
            var e = elev.Skip(offset).Take(samples[i].Count).Select(v => Math.Round(v)).ToArray();
            offset += samples[i].Count;
            comuni.Add(new Comune
            {
                Id = c.Id, Name = c.Name, Prov = c.Prov, Region = c.Region, Lat = c.Lat, Lon = c.Lon,
                Elevations = e,
                LandCover = previous.GetValueOrDefault(c.Id)?.LandCover,
                LandCoverSource = previous.GetValueOrDefault(c.Id)?.LandCoverSource,
                Soil = previous.GetValueOrDefault(c.Id)?.Soil,
                SoilSource = previous.GetValueOrDefault(c.Id)?.SoilSource,
                SoilChem = previous.GetValueOrDefault(c.Id)?.SoilChem,
                Trees = previous.GetValueOrDefault(c.Id)?.Trees,
            });
        }

        RefreshKnownAreas(paths, comuni, log);
        Json.Write(paths.ComuniFile, comuni.OrderBy(c => c.Id).ToList());
        WriteMapGeoJson(paths.WebComuniGeoJson, features);
        log($"Scritti {paths.ComuniFile} e {paths.WebComuniGeoJson}");
    }

    /// <summary>Confini comunali completi (WGS84) per regione, letti dai file openpolis.</summary>
    public static List<(string Id, string Region, Geometry Geom)> LoadGeometries(Paths paths)
    {
        var list = new List<(string, string, Geometry)>();
        foreach (var file in Directory.GetFiles(paths.RawDir, "limits_R_*_municipalities.geojson").Order())
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            foreach (var f in doc.RootElement.GetProperty("features").EnumerateArray())
            {
                var p = f.GetProperty("properties");
                var geom = ReadGeometry(f.GetProperty("geometry"));
                if (!geom.IsValid) geom = geom.Buffer(0);
                list.Add((p.GetProperty("com_istat_code").GetString()!, p.GetProperty("reg_name").GetString()!, geom));
            }
        }
        return list;
    }

    /// <summary>Fonte mostrata per i comuni della lista a mano.</summary>
    public const string TraditionalLabel = "zona tradizionale di raccolta";

    /// <summary>Applica known_areas.json senza rifare le quote.</summary>
    public static void RefreshKnownAreas(Paths paths, List<Comune> comuni, Action<string> log)
    {
        var file = Json.Read<KnownAreasFile>(paths.KnownAreasFile);
        var ids = Json.Read<SpeciesFile>(paths.SpeciesFile).Species.Select(s => s.Id).ToArray();
        foreach (var missing in ApplyKnownAreas(file, ids, comuni))
            log($"  ATTENZIONE: comune '{missing}' di known_areas.json non trovato nei confini");
    }

    /// <summary>Unisce la lista a mano e le fonti ufficiali (nome cercato dentro la regione); restituisce i nomi non trovati.</summary>
    public static List<string> ApplyKnownAreas(KnownAreasFile file, IReadOnlyCollection<string> speciesIds, List<Comune> comuni)
    {
        var missing = new List<string>();
        foreach (var c in comuni) c.KnownBy = [];
        void Add(Comune c, string species, KnownSource source)
        {
            if (!c.KnownBy.TryGetValue(species, out var sources)) c.KnownBy[species] = sources = [];
            if (!sources.Contains(source)) sources.Add(source);
        }

        var inRegion = comuni.ToLookup(c => (c.Region, Normalize(c.Name)));
        foreach (var o in file.Official ?? [])
            foreach (var name in o.Comuni)
            {
                if (!inRegion.Contains((o.Region, Normalize(name)))) missing.Add($"{name} ({o.Region})");
                foreach (var c in inRegion[(o.Region, Normalize(name))]) Add(c, o.Species, new KnownSource(o.Label, o.Vocation));
            }

        var byName = comuni.ToLookup(c => Normalize(c.Name));
        foreach (var (name, species) in file.Areas)
        {
            if (!byName.Contains(Normalize(name))) missing.Add(name);
            foreach (var c in byName[Normalize(name)])
                foreach (var s in species.Contains("*") ? speciesIds : species) Add(c, s, new KnownSource(TraditionalLabel));
        }

        foreach (var c in comuni) c.KnownSpecies = speciesIds.Where(c.KnownBy.ContainsKey).ToArray();
        return missing;
    }

    public static string Normalize(string s) =>
        s.Trim().ToLowerInvariant().Replace('’', '\'').Replace("  ", " ");

    private static List<GeoPoint> SamplePoints(Geometry geom)
    {
        var env = geom.EnvelopeInternal;
        double step = Math.Sqrt(geom.Area / TargetSamples);
        var prepared = PreparedGeometryFactory.Prepare(geom);
        var pts = new List<GeoPoint> { new(geom.InteriorPoint.Y, geom.InteriorPoint.X) };
        if (step <= 0) return pts;
        for (double y = env.MinY + step / 2; y < env.MaxY; y += step)
            for (double x = env.MinX + step / 2; x < env.MaxX; x += step)
                if (prepared.Contains(Factory.CreatePoint(new Coordinate(x, y))))
                    pts.Add(new GeoPoint(Math.Round(y, 4), Math.Round(x, 4)));
        return pts;
    }

    private static void WriteMapGeoJson(string path, List<(Comune Comune, Geometry Geom)> features)
    {
        var arr = new JsonArray();
        foreach (var (c, g) in features.OrderBy(f => f.Comune.Id))
        {
            var simple = TopologyPreservingSimplifier.Simplify(g, 0.0015);
            arr.Add(new JsonObject
            {
                ["type"] = "Feature",
                ["id"] = int.Parse(c.Id, Inv),
                ["properties"] = new JsonObject { ["id"] = c.Id, ["name"] = c.Name, ["prov"] = c.Prov, ["region"] = c.Region },
                ["geometry"] = WriteGeometry(simple),
            });
        }
        var fc = new JsonObject { ["type"] = "FeatureCollection", ["features"] = arr };
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, fc.ToJsonString());
    }

    internal static Geometry ReadGeometry(JsonElement g, GeometryFactory? factory = null)
    {
        var type = g.GetProperty("type").GetString();
        var coords = g.GetProperty("coordinates");
        return type switch
        {
            "Polygon" => ReadPolygon(coords, factory ?? Factory),
            "MultiPolygon" => (factory ?? Factory).CreateMultiPolygon(coords.EnumerateArray().Select(r => ReadPolygon(r, factory ?? Factory)).ToArray()),
            _ => throw new NotSupportedException(type),
        };
    }

    private static Polygon ReadPolygon(JsonElement rings, GeometryFactory factory)
    {
        var lr = rings.EnumerateArray()
            .Select(r => factory.CreateLinearRing(r.EnumerateArray()
                .Select(c => new Coordinate(c[0].GetDouble(), c[1].GetDouble())).ToArray()))
            .ToList();
        return factory.CreatePolygon(lr[0], lr.Skip(1).ToArray());
    }

    private static JsonObject WriteGeometry(Geometry g)
    {
        static JsonArray Ring(LineString r) =>
            new(r.Coordinates.Select(c => (JsonNode)new JsonArray(Math.Round(c.X, 4), Math.Round(c.Y, 4))).ToArray());
        static JsonArray Poly(Polygon p) =>
            new(new[] { Ring(p.ExteriorRing) }.Concat(p.InteriorRings.Select(Ring)).Select(r => (JsonNode)r).ToArray());

        return g switch
        {
            Polygon p => new JsonObject { ["type"] = "Polygon", ["coordinates"] = Poly(p) },
            MultiPolygon mp => new JsonObject
            {
                ["type"] = "MultiPolygon",
                ["coordinates"] = new JsonArray(mp.Geometries.Cast<Polygon>().Select(p => (JsonNode)Poly(p)).ToArray()),
            },
            _ => throw new NotSupportedException(g.GeometryType),
        };
    }
}
