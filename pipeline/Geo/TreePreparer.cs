using System.IO.Compression;
using System.Text.Json;
using TartufoMap.Pipeline.Model;

namespace TartufoMap.Pipeline.Geo;

/// <summary>
/// Tipi di alberi dei boschi (comando 'alberi') dalla Carta della Natura di ISPRA, carte degli habitat 1:25.000 (Marche, Umbria)
/// e 1:50.000 (Toscana), CC BY 4.0. Data/Static/alberi.json raggruppa i codici degli habitat; qui diventano la composizione
/// dei boschi di ogni cella da 1 km e di ogni comune. Dove c'è bosco e quanto lo dicono le carte regionali.
/// Aggiorna solo i campi Tr di grid.json e Trees di comuni.json.
/// </summary>
public sealed class TreePreparer(HttpClient http, Action<string> log)
{
    public sealed record GroupsFile(Dictionary<string, string[]> Groups);

    private const string Service = "https://sinacloud.isprambiente.it/arcgisina/rest/services/Natura/Carta_degli_Habitat_scala_1_50_000_e_1_25_000/MapServer/0/query";
    private const string Field = "natura.natura.habitat.";
    private const int Page = 1000, Samples = 10;
    private const double RasterStep = 50;
    /// <summary>Sotto questa quota di bosco la composizione non dice niente: la cella resta senza e vale quella del comune.</summary>
    private const double MinWood = 0.02;

    public async Task RunAsync(Paths paths)
    {
        var groupOf = Json.Read<GroupsFile>(Path.Combine(paths.StaticDir, "alberi.json")).Groups
            .SelectMany(g => g.Value.Select(code => (code, g.Key))).ToDictionary(x => x.code, x => x.Key);
        var gridFile = Path.Combine(paths.StaticDir, "grid.json");
        var grid = Json.Read<GridFile>(gridFile);
        var comuni = Json.Read<List<Comune>>(paths.ComuniFile);
        foreach (var (region, code) in new[] { ("Marche", "MAR"), ("Umbria", "UMB"), ("Toscana", "TOS") })
        {
            var dir = Path.Combine(paths.CacheDir, "landcover", "carta_natura_" + code);
            await DownloadAsync(dir, code);
            var own = comuni.Where(c => c.Region == region).ToDictionary(c => c.Id);
            var cells = grid.Cells.Where(c => own.ContainsKey(c.C)).ToList();
            var points = Count(grid, cells, dir, groupOf);
            for (int k = 0; k < cells.Count; k++) cells[k].Tr = Mix(points[k], Samples * Samples);
            foreach (var c in own.Values)
            {
                var ks = Enumerable.Range(0, cells.Count).Where(k => cells[k].C == c.Id).ToList();
                c.Trees = Mix(ks.SelectMany(k => points[k]).GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.Sum(x => x.Value)), ks.Count * Samples * Samples);
            }
            log($"  {region}: alberi noti in {cells.Count(c => c.Tr is not null)} celle su {cells.Count} e {own.Values.Count(c => c.Trees is not null)} comuni su {own.Count}");
        }
        Json.Write(gridFile, grid);
        Json.Write(paths.ComuniFile, comuni);
    }

    /// <summary>Composizione dei boschi (somma 1) dai punti di bosco per gruppo; null con quasi niente bosco.</summary>
    public static Dictionary<string, double>? Mix(IReadOnlyDictionary<string, int> points, int all)
    {
        int wood = points.Values.Sum();
        return wood == 0 || wood < MinWood * all ? null
            : points.Where(x => (double)x.Value / wood >= 0.02).OrderByDescending(x => x.Value).ToDictionary(x => x.Key, x => Math.Round((double)x.Value / wood, 2));
    }

    /// <summary>Per ogni cella, quanti dei suoi 10×10 punti cadono in ogni gruppo di alberi.</summary>
    private static Dictionary<string, int>[] Count(GridFile grid, List<GridCell> cells, string dir, Dictionary<string, string> groupOf)
    {
        var toMap = Crs.FromWgs84(Crs.Utm33);
        var corners = cells.SelectMany(c => new[] { (0, 0), (0, 1), (1, 0), (1, 1) }.Select(k => toMap.Transform(grid.Lon0 + (c.I + k.Item1) * grid.Dlon, grid.Lat0 + (c.J + k.Item2) * grid.Dlat))).ToList();
        var raster = new ClassRaster(corners.Min(p => p.x) - 100, corners.Min(p => p.y) - 100, corners.Max(p => p.x) + 100, corners.Max(p => p.y) + 100, RasterStep);
        foreach (var (code, rings) in MarcheForest.ReadPages(dir, "p_*.json.gz", Field + "codice"))
            if (groupOf.TryGetValue(code, out var g)) raster.FillRings(rings, raster.Id(g, () => new Dictionary<string, double> { [g] = 1 }));

        var result = new Dictionary<string, int>[cells.Count];
        Parallel.For(0, cells.Count, k =>
        {
            var n = result[k] = [];
            for (int a = 0; a < Samples; a++)
                for (int b = 0; b < Samples; b++)
                {
                    var (x, y) = toMap.Transform(grid.Lon0 + (cells[k].I + (a + 0.5) / Samples) * grid.Dlon, grid.Lat0 + (cells[k].J + (b + 0.5) / Samples) * grid.Dlat);
                    if (raster.At(x, y) is { } d) n[d.Keys.First()] = n.GetValueOrDefault(d.Keys.First()) + 1;
                }
        });
        return result;
    }

    /// <summary>Scarica la carta di una regione a pagine (GeoJSON, UTM33); le pagine già in cache non si riscaricano.</summary>
    private async Task DownloadAsync(string dir, string region)
    {
        Directory.CreateDirectory(dir);
        var where = $"{Field}regione='{region}'";
        long last = -1;
        int total = 0;
        for (int page = 0; ; page++)
        {
            var file = Path.Combine(dir, $"p_{page:D4}.json.gz");
            if (!File.Exists(file))
            {
                var bytes = await http.GetByteArrayAsync($"{Service}?where={Uri.EscapeDataString($"({where}) AND {Field}objectid>{last}")}&outFields={Field}objectid,{Field}codice"
                    + $"&orderByFields={Field}objectid&resultRecordCount={Page}&outSR=32633&geometryPrecision=1&f=geojson");
                // il servizio risponde 200 anche con un errore, e una pagina vuota vuol dire che è finita
                if (MarcheForest.PageInfo(bytes).Count == 0) break;
                await using (var gz = new GZipStream(File.Create(file + ".tmp"), CompressionLevel.Fastest)) await gz.WriteAsync(bytes);
                File.Move(file + ".tmp", file, true);
                await Task.Delay(300);
            }
            await using var zip = new GZipStream(File.OpenRead(file), CompressionMode.Decompress);
            using var doc = await JsonDocument.ParseAsync(zip);
            var ids = doc.RootElement.GetProperty("features").EnumerateArray().Select(f => f.GetProperty("properties").GetProperty(Field + "objectid").GetInt64()).ToList();
            last = ids.Max();
            total += ids.Count;
        }
        log($"Carta della Natura {region}: {total} poligoni");
    }
}
