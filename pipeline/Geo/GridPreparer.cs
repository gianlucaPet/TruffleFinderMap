using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Prepared;
using NetTopologySuite.Index.Strtree;
using ProjNet.CoordinateSystems;
using ProjNet.CoordinateSystems.Transformations;
using TartufoMap.Pipeline.Model;
using TartufoMap.Pipeline.Sources;

namespace TartufoMap.Pipeline.Geo;

/// <summary>
/// Griglia di celle di circa 1 km dentro i comuni, con le caratteristiche fisse del territorio di ogni cella:
/// quota, pendenza, esposizione, vicinanza ai corsi d'acqua (DEM), uso del suolo e terreno (carte regionali)
/// e località abitata più vicina (GeoNames). Scrive pipeline/Data/Static/grid.json (comando 'grid', una volta).
/// </summary>
public sealed class GridPreparer(Action<string> log)
{
    public const double Dlat = 0.009;   // ~1,0 km
    public const double Dlon = 0.0125;  // ~1,0 km a 44° N
    private const int Samples = 10;     // 10×10 punti per cella
    private const double RasterStep = 100;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly HttpClient _http = new(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
    {
        Timeout = TimeSpan.FromMinutes(15),
        DefaultRequestHeaders = { { "User-Agent", "TartufoMap/0.1" } },
    };

    public async Task RunAsync(Paths paths)
    {
        var lcDir = Path.Combine(paths.CacheDir, "landcover");
        var soilDir = Path.Combine(paths.CacheDir, "soil");
        var geoms = ComuniPreparer.LoadGeometries(paths);
        var region = geoms.ToDictionary(g => g.Id, g => g.Region);
        var env = new Envelope();
        foreach (var g in geoms) env.ExpandToInclude(g.Geom.EnvelopeInternal);

        // 1. celle: centro dentro un comune
        var tree = new STRtree<(string Id, IPreparedGeometry Prep)>();
        foreach (var (id, _, g) in geoms) tree.Insert(g.EnvelopeInternal, (id, PreparedGeometryFactory.Prepare(g)));
        tree.Build();
        double lon0 = Math.Floor(env.MinX / Dlon) * Dlon, lat0 = Math.Floor(env.MinY / Dlat) * Dlat;
        int ni = (int)Math.Ceiling((env.MaxX - lon0) / Dlon), nj = (int)Math.Ceiling((env.MaxY - lat0) / Dlat);
        var gf = new GeometryFactory(new PrecisionModel(), 4326);
        var cells = new List<(int I, int J, string C)>();
        for (int j = 0; j < nj; j++)
            for (int i = 0; i < ni; i++)
            {
                var p = gf.CreatePoint(new Coordinate(lon0 + (i + 0.5) * Dlon, lat0 + (j + 0.5) * Dlat));
                foreach (var it in tree.Query(p.EnvelopeInternal))
                    if (it.Prep.Contains(p)) { cells.Add((i, j, it.Id)); break; }
            }
        log($"Griglia: {cells.Count} celle da ~1 km");

        // 2. DEM
        var dem = await Dem.LoadAsync(env.MinX - 0.05, env.MinY - 0.05, env.MaxX + 0.05, env.MaxY + 0.05, Path.Combine(paths.CacheDir, "dem"), _http, log);
        // quota dei punti meteo (celle fini Open-Meteo): serve a correggere la temperatura con la quota di ogni cella
        var weatherElev = WeatherStore.BuildCells(Json.Read<List<Comune>>(paths.ComuniFile), WeatherStore.FineStep)
            .ToDictionary(w => w.Key, w => dem.IndexOf(w.Point.Lon, w.Point.Lat) is var k and >= 0 ? Math.Max(0, Math.Round(dem.Elev[k])) : 0);

        // 3. raster di uso del suolo e terreno
        var soilClassifier = new SoilPreparer(log).Load(paths);
        Envelope Env(CoordinateSystem crs, params string[] regions)
        {
            var mt = Crs.FromWgs84(crs);
            var e = new Envelope();
            foreach (var g in geoms.Where(g => regions.Contains(g.Region))) e.ExpandToInclude(Crs.Transform(g.Geom, mt).EnvelopeInternal);
            e.ExpandBy(500);
            return e;
        }
        var eTos3003 = Env(Crs.GaussBoagaOvest, "Toscana");
        var eUm32633 = Env(Crs.Utm33, "Umbria", "Marche");
        var eUm3004 = Env(Crs.GaussBoagaEst, "Umbria", "Marche");
        var lcTos = new ClassRaster(eTos3003.MinX, eTos3003.MinY, eTos3003.MaxX, eTos3003.MaxY, RasterStep);
        var lcUm = new ClassRaster(eUm32633.MinX, eUm32633.MinY, eUm32633.MaxX, eUm32633.MaxY, RasterStep);
        var soTos = new ClassRaster(eTos3003.MinX, eTos3003.MinY, eTos3003.MaxX, eTos3003.MaxY, RasterStep);
        var soUm = new ClassRaster(eUm3004.MinX, eUm3004.MinY, eUm3004.MaxX, eUm3004.MaxY, RasterStep);

        await ToscanaLandCover(lcDir, lcTos);
        UmbriaLandCover(lcDir, lcUm);
        MarcheLandCover(lcDir, lcUm);
        ToscanaSoil(soilDir, soTos, soilClassifier);
        GeologySoil(Path.Combine(soilDir, "umbria_geo", "POLUC.shp"), soUm, soilClassifier, r => $"{r["Titolo"]} | {r["Livello"]} | {r["DESCRIZION"]}", ["Titolo", "Livello", "DESCRIZION"]);
        GeologySoil(Path.Combine(soilDir, "marche_geo", "pol_geol.shp"), soUm, soilClassifier, r => $"{r["NOME"]} | {r["NOME_COMPL"]} | {r["TESSITURE"]}", ["NOME", "NOME_COMPL", "TESSITURE"]);

        // 4. località
        var (locNames, locPts) = await Localities(paths, env);

        // 5. statistiche per cella
        log("Statistiche per cella…");
        var mtTos = Crs.FromWgs84(Crs.GaussBoagaOvest);
        var mtUtm = Crs.FromWgs84(Crs.Utm33);
        var mt3004 = Crs.FromWgs84(Crs.GaussBoagaEst);
        var locIndex = new STRtree<int>();
        for (int k = 0; k < locPts.Count; k++) locIndex.Insert(new Envelope(locPts[k].Lon, locPts[k].Lon, locPts[k].Lat, locPts[k].Lat), k);
        locIndex.Build();

        var result = new GridCell[cells.Count];
        Parallel.For(0, cells.Count, ci =>
        {
            var (i, j, c) = cells[ci];
            double wLon = lon0 + i * Dlon, sLat = lat0 + j * Dlat;
            bool tos = region[c] == "Toscana";
            // uso del suolo e terreno: 10×10 punti
            var lc = new Dictionary<string, double>();
            var so = new Dictionary<string, double>();
            int nlc = 0, nso = 0;
            for (int a = 0; a < Samples; a++)
                for (int b = 0; b < Samples; b++)
                {
                    double lon = wLon + (a + 0.5) * Dlon / Samples, lat = sLat + (b + 0.5) * Dlat / Samples;
                    var (lx, ly) = (tos ? mtTos : mtUtm).Transform(lon, lat);
                    if ((tos ? lcTos : lcUm).At(lx, ly) is { } d1) { nlc++; foreach (var (k, w) in d1) lc[k] = lc.GetValueOrDefault(k) + w; }
                    var (sx, sy) = tos ? (lx, ly) : mt3004.Transform(lon, lat);
                    if ((tos ? soTos : soUm).At(sx, sy) is { } d2) { nso++; foreach (var (k, w) in d2) so[k] = so.GetValueOrDefault(k) + w; }
                }
            // DEM: pixel con centro nella cella
            var elev = new List<float>();
            int n = 0, su = 0, no = 0, fl = 0, wa = 0, ea = 0, we = 0, im = 0;
            double sl = 0;
            int x0 = (int)Math.Floor(Dem.LonToPx(wLon)) - dem.Px0, x1 = (int)Math.Floor(Dem.LonToPx(wLon + Dlon)) - dem.Px0;
            int y0 = (int)Math.Floor(Dem.LatToPy(sLat + Dlat)) - dem.Py0, y1 = (int)Math.Floor(Dem.LatToPy(sLat)) - dem.Py0;
            for (int y = Math.Max(0, y0); y <= Math.Min(dem.H - 1, y1); y++)
                for (int x = Math.Max(0, x0); x <= Math.Min(dem.W - 1, x1); x++)
                {
                    int k = y * dem.W + x;
                    if (dem.Elev[k] <= 0) continue;
                    n++;
                    elev.Add(dem.Elev[k]);
                    float s = dem.Slope[k], asp = dem.Aspect[k];
                    sl += s;
                    if (s < 3) fl++;
                    else if (s >= 5 && asp >= 112.5 && asp <= 247.5) su++;
                    else if (s >= 5 && asp >= 0 && (asp >= 292.5 || asp <= 67.5)) no++;
                    else if (s >= 5 && asp > 67.5 && asp < 112.5) ea++;
                    else if (s >= 5 && asp > 247.5 && asp < 292.5) we++;
                    if (dem.NearWater[k]) wa++;
                    if (dem.Channel[k]) im++;
                }
            elev.Sort();
            double Q(double q) => elev.Count == 0 ? 0 : Math.Round(elev[(int)Math.Min(elev.Count - 1, q * elev.Count)]);
            // località più vicina entro ~6 km
            double cLon = wLon + Dlon / 2, cLat = sLat + Dlat / 2;
            int best = -1;
            double bestD = double.MaxValue;
            foreach (var k in locIndex.Query(new Envelope(cLon - 0.08, cLon + 0.08, cLat - 0.055, cLat + 0.055)))
            {
                double dx = (locPts[k].Lon - cLon) * Math.Cos(cLat * Math.PI / 180), dy = locPts[k].Lat - cLat;
                double d = dx * dx + dy * dy;
                if (d < bestD) { bestD = d; best = k; }
            }
            static Dictionary<string, double>? Norm(Dictionary<string, double> d, int cnt) =>
                cnt == 0 ? null : d.Where(x => x.Value / cnt >= 0.02).OrderByDescending(x => x.Value)
                    .ToDictionary(x => x.Key, x => Math.Round(x.Value / cnt, 2));
            double R2(int v) => n == 0 ? 0 : Math.Round((double)v / n, 2);
            result[ci] = new GridCell
            {
                I = i, J = j, C = c,
                E = [Q(0.1), Q(0.5), Q(0.9)],
                Sl = n == 0 ? 0 : Math.Round(sl / n, 1),
                Su = R2(su), No = R2(no), Fl = R2(fl), Wa = R2(wa), Ea = R2(ea), We = R2(we), Im = R2(im),
                Lc = Norm(lc, nlc),
                So = Norm(so, nso),
                Loc = best,
            };
        });

        Json.Write(Path.Combine(paths.StaticDir, "grid.json"), new GridFile
        {
            Lon0 = lon0, Lat0 = lat0, Dlon = Dlon, Dlat = Dlat,
            Localities = locNames,
            Cells = [.. result],
            WeatherElev = weatherElev,
        });
        log($"Scritto grid.json: {result.Length} celle, {result.Count(r => r.Lc is null)} senza uso del suolo, {result.Count(r => r.So is null)} senza terreno");
    }

    // --- Toscana: UCS 2019 con geometria (WFS, GML, EPSG:3003), a pagine per pk_uid ---
    private async Task ToscanaLandCover(string dir, ClassRaster raster)
    {
        log("Toscana: uso del suolo con geometrie (WFS)…");
        const int page = 30000;
        for (int from = 1; ; from += page)
        {
            var file = Path.Combine(dir, $"toscana_geo_{from:D7}.xml.gz");
            if (!File.Exists(file))
            {
                var filter = $"<Filter><PropertyIsBetween><PropertyName>pk_uid</PropertyName><LowerBoundary><Literal>{from}</Literal></LowerBoundary><UpperBoundary><Literal>{from + page - 1}</Literal></UpperBoundary></PropertyIsBetween></Filter>";
                var url = "https://www502.regione.toscana.it/wmsraster/com.rt.wms.RTmap/wms?map=wmsucs&service=WFS&version=1.0.0&request=GetFeature"
                    + "&typeName=ms:rt_ucs.iducs.10k.2019.rt.full&propertyName=lv3_19,GEOMETRY&FILTER=" + Uri.EscapeDataString(filter);
                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        await using var resp = await _http.GetStreamAsync(url);
                        var tmp = file + ".tmp";
                        await using (var fs = File.Create(tmp))
                        await using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
                            await resp.CopyToAsync(gz);
                        File.Move(tmp, file, true);
                        break;
                    }
                    catch (Exception e) when (attempt < 4 && e is HttpRequestException or TaskCanceledException or IOException)
                    {
                        log($"  errore ({e.Message}), riprovo…");
                        await Task.Delay(TimeSpan.FromSeconds(15 * attempt));
                    }
                }
            }
            int count = 0;
            await using (var fs = File.OpenRead(file))
            await using (var gz = new GZipStream(fs, CompressionMode.Decompress))
            using (var xr = XmlReader.Create(gz))
            {
                var rings = new List<double[]>();
                string? code = null;
                while (xr.Read())
                {
                    if (xr.NodeType == XmlNodeType.Element)
                    {
                        if (xr.LocalName == "coordinates") rings.Add(ParseGmlCoords(xr.ReadElementContentAsString()));
                        else if (xr.LocalName == "lv3_19") code = xr.ReadElementContentAsString().Trim();
                    }
                    else if (xr.NodeType == XmlNodeType.EndElement && xr.LocalName == "featureMember")
                    {
                        count++;
                        // il primo "coordinates" è il boundedBy (Box): va scartato
                        var polyRings = rings.Where(r => r.Length >= 8).ToArray();
                        if (code is { Length: 3 } && polyRings.Length > 0)
                        {
                            var c = code;
                            raster.FillRings(polyRings, raster.Id(c, () => new Dictionary<string, double> { [c] = 1 }));
                        }
                        rings.Clear();
                        code = null;
                    }
                }
            }
            log($"  pagina da {from}: {count} poligoni");
            if (count < page) break;
        }
        log($"  copertura raster Toscana: {raster.Coverage:P0} del rettangolo");
    }

    private static double[] ParseGmlCoords(string s)
    {
        var parts = s.Split([' ', '\n', '\r', '\t', ','], StringSplitOptions.RemoveEmptyEntries);
        var r = new double[parts.Length];
        for (int i = 0; i < parts.Length; i++) r[i] = double.Parse(parts[i], Inv);
        return r;
    }

    // --- Umbria: pagine GeoJSON CLC 2018 già in cache (UTM33) ---
    private void UmbriaLandCover(string dir, ClassRaster raster)
    {
        log("Umbria: CLC 2018…");
        int n = 0;
        foreach (var file in Directory.GetFiles(dir, "umbria_*.json.gz").Order())
        {
            using var fs = File.OpenRead(file);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            using var doc = JsonDocument.Parse(gz);
            foreach (var f in doc.RootElement.GetProperty("features").EnumerateArray())
            {
                var code = f.GetProperty("properties").GetProperty("code_18").GetString();
                var g = f.GetProperty("geometry");
                if (code is not { Length: 3 } || g.ValueKind != JsonValueKind.Object) continue;
                var rings = new List<double[]>();
                var coords = g.GetProperty("coordinates");
                IEnumerable<JsonElement> polys = g.GetProperty("type").GetString() == "MultiPolygon" ? coords.EnumerateArray() : [coords];
                foreach (var poly in polys)
                    foreach (var ring in poly.EnumerateArray())
                        rings.Add(ring.EnumerateArray().SelectMany(c => new[] { c[0].GetDouble(), c[1].GetDouble() }).ToArray());
                raster.FillRings([.. rings], raster.Id(code, () => new Dictionary<string, double> { [code] = 1 }));
                n++;
            }
        }
        if (n == 0) throw new InvalidOperationException("Mancano le pagine Umbria in .cache/landcover: esegui prima 'landcover'.");
        log($"  {n} poligoni");
    }

    // --- Marche: CUS 2007 (UTM33), solo 2° livello ---
    private void MarcheLandCover(string dir, ClassRaster raster)
    {
        log("Marche: CUS 2007…");
        var shp = Path.Combine(dir, "marche", "Cus_07_Tot_WGS84-UTM33.shp");
        int n = 0;
        Parallel.ForEach(ShpRings.Read(shp, ["LIV_2"]), r =>
        {
            var l2 = r.Attr["LIV_2"];
            raster.FillRings(r.Rings, raster.Id("M" + l2, () => LandCoverPreparer.MarcheClasses(l2)));
            Interlocked.Increment(ref n);
        });
        log($"  {n} poligoni");
    }

    private void ToscanaSoil(string dir, ClassRaster raster, SoilPreparer soil)
    {
        log("Toscana: DB Pedologico…");
        var root = Directory.GetDirectories(Path.Combine(dir, "toscana_pedo")).First();
        var sst = SoilPreparer.ReadTsv(Path.Combine(root, "sst.csv"));
        var sistGeo = SoilPreparer.ReadTsv(Path.Combine(root, "sist_geo.csv"));
        Parallel.ForEach(ShpRings.Read(Path.Combine(root, "DBPEDOLOGICO.shp"), ["sst", "sist_geo"], Encoding.UTF8), r =>
        {
            var text = sst.TryGetValue(r.Attr["sst"], out var d) && d.Contains("substrat", StringComparison.OrdinalIgnoreCase) ? SoilPreparer.Substrate(d)
                : sistGeo.TryGetValue(r.Attr["sist_geo"], out var g) ? SoilPreparer.Substrate(g)
                : r.Attr["sst"] is "URB" ? "urbanizzato" : r.Attr["sst"];
            if (soil.ClassifyMix(text) is { } mix) raster.FillRings(r.Rings, raster.Id(SoilPreparer.Key(mix), () => mix));
        });
    }

    private void GeologySoil(string shp, ClassRaster raster, SoilPreparer soil, Func<Dictionary<string, string>, string> text, string[] fields)
    {
        log($"Geologia: {Path.GetFileName(shp)}…");
        Parallel.ForEach(ShpRings.Read(shp, fields), r =>
        {
            if (soil.ClassifyMix(text(r.Attr)) is { } mix) raster.FillRings(r.Rings, raster.Id(SoilPreparer.Key(mix), () => mix));
        });
    }

    /// <summary>Località abitate (GeoNames, classe P) nell'area: nomi e coordinate.</summary>
    private async Task<(List<string> Names, List<(double Lon, double Lat)> Pts)> Localities(Paths paths, Envelope env)
    {
        var dir = Path.Combine(paths.CacheDir, "geonames");
        Directory.CreateDirectory(dir);
        var zip = Path.Combine(dir, "IT.zip");
        if (!File.Exists(zip)) await File.WriteAllBytesAsync(zip, await _http.GetByteArrayAsync("https://download.geonames.org/export/dump/IT.zip"));
        var names = new List<string>();
        var pts = new List<(double, double)>();
        using var z = ZipFile.OpenRead(zip);
        using var reader = new StreamReader(z.GetEntry("IT.txt")!.Open(), Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            var p = line.Split('\t');
            if (p.Length < 8 || p[6] != "P" || p[7] is "PPLH" or "PPLQ" or "PPLW" or "PPLCH" || p[1].StartsWith('(')) continue;
            double lat = double.Parse(p[4], Inv), lon = double.Parse(p[5], Inv);
            if (lon < env.MinX - 0.1 || lon > env.MaxX + 0.1 || lat < env.MinY - 0.1 || lat > env.MaxY + 0.1) continue;
            names.Add(p[1]);
            pts.Add((lon, lat));
        }
        log($"Località GeoNames nell'area: {names.Count}");
        return (names, pts);
    }
}
