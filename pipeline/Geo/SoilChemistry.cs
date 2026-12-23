using System.Text;
using TartufoMap.Pipeline.Model;

namespace TartufoMap.Pipeline.Geo;

/// <summary>
/// Calcare e pH del suolo in Toscana (comando 'chimica'): Data/Static/suoli_toscana.json dice, per ogni unità della carta
/// dei suoli (DB Pedologico), quanta parte è calcarea, neutra o acida; qui diventa la quota di ogni cella da 1 km e comune.
/// Aggiorna solo i campi Ch di grid.json e SoilChem di comuni.json.
/// </summary>
public sealed class SoilChemistry(Action<string> log)
{
    public sealed record UnitsFile(Dictionary<string, Dictionary<string, double>> Units);

    private const int Samples = 10;
    /// <summary>Sotto questa quota di superficie con il dato la cella resta senza: il punteggio usa la media del comune.</summary>
    private const double MinCoverage = 0.3;

    public void Run(Paths paths)
    {
        var units = Json.Read<UnitsFile>(Path.Combine(paths.StaticDir, "suoli_toscana.json")).Units;
        var gridFile = Path.Combine(paths.StaticDir, "grid.json");
        var grid = Json.Read<GridFile>(gridFile);
        var comuni = Json.Read<List<Comune>>(paths.ComuniFile);
        var tuscany = comuni.Where(c => c.Region == "Toscana").Select(c => c.Id).ToHashSet();
        var cells = grid.Cells.Where(c => tuscany.Contains(c.C)).ToList();

        var toMap = Crs.FromWgs84(Crs.GaussBoagaOvest);
        var corners = cells.SelectMany(c => new[] { (0, 0), (0, 1), (1, 0), (1, 1) }.Select(k => toMap.Transform(grid.Lon0 + (c.I + k.Item1) * grid.Dlon, grid.Lat0 + (c.J + k.Item2) * grid.Dlat))).ToList();
        var raster = new ClassRaster(corners.Min(p => p.x) - 500, corners.Min(p => p.y) - 500, corners.Max(p => p.x) + 500, corners.Max(p => p.y) + 500, 100);
        var root = Directory.GetDirectories(Path.Combine(paths.CacheDir, "soil", "toscana_pedo")).First();
        Parallel.ForEach(ShpRings.Read(Path.Combine(root, "DBPEDOLOGICO.shp"), ["cod_uc"], Encoding.UTF8), r =>
        {
            var u = r.Attr["cod_uc"].Trim();
            if (units.TryGetValue(u, out var mix)) raster.FillRings(r.Rings, raster.Id(u, () => mix));
        });

        Parallel.ForEach(cells, c =>
        {
            var sum = new Dictionary<string, double>();
            int n = 0;
            for (int a = 0; a < Samples; a++)
                for (int b = 0; b < Samples; b++)
                {
                    var (x, y) = toMap.Transform(grid.Lon0 + (c.I + (a + 0.5) / Samples) * grid.Dlon, grid.Lat0 + (c.J + (b + 0.5) / Samples) * grid.Dlat);
                    if (raster.At(x, y) is not { } mix) continue;
                    n++;
                    foreach (var (k, v) in mix) sum[k] = sum.GetValueOrDefault(k) + v;
                }
            c.Ch = n < MinCoverage * Samples * Samples ? null : Shares(sum);
        });
        foreach (var c in comuni)
        {
            var own = cells.Where(g => g.C == c.Id && g.Ch is not null).ToList();
            c.SoilChem = own.Count == 0 ? null
                : Shares(own.SelectMany(g => g.Ch!).GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.Sum(x => x.Value)));
        }
        Json.Write(gridFile, grid);
        Json.Write(paths.ComuniFile, comuni);
        log($"Calcare e pH: {cells.Count(c => c.Ch is not null)} celle toscane su {cells.Count}, {comuni.Count(c => c.SoilChem is not null)} comuni su {tuscany.Count}");
    }

    private static Dictionary<string, double> Shares(Dictionary<string, double> sum)
    {
        double tot = sum.Values.Sum();
        return sum.Where(x => x.Value / tot >= 0.02).OrderByDescending(x => x.Value).ToDictionary(x => x.Key, x => Math.Round(x.Value / tot, 2));
    }
}
