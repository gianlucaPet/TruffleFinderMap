using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Xml;
using NetTopologySuite.Geometries;
using TartufoMap.Pipeline.Model;

namespace TartufoMap.Pipeline.Geo;

/// <summary>
/// Copertura del suolo per comune (codici CORINE di 3° livello), da una carta ufficiale per regione:
/// Toscana = Uso e Copertura del Suolo 2019 (Geoscopio, WFS, già divisa per comune, con area);
/// Umbria = CORINE Land Cover 2018 (FeatureServer regionale);
/// Marche = Carta Uso del Suolo 2007 (shapefile, solo 2° livello), con il tipo di bosco da CLC 2018 (vedi <see cref="MarcheForest"/>).
/// I dati grezzi restano in pipeline/.cache/landcover; il risultato va in comuni.json.
/// </summary>
public sealed class LandCoverPreparer(HttpClient http, Action<string> log)
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Marche CUS 2007 ha solo il 2° livello: ripartizione tipica di arbusteti e colture. Il bosco resta "31" finché MarcheForest non gli dà il tipo.</summary>
    private static readonly Dictionary<string, Dictionary<string, double>> MarcheLevel2 = new()
    {
        [MarcheForest.Wood] = new() { [MarcheForest.Wood] = 1 },
        ["32"] = new() { ["321"] = 0.45, ["324"] = 0.55 },
        ["22"] = new() { ["221"] = 0.4, ["222"] = 0.2, ["223"] = 0.4 },
        ["24"] = new() { ["242"] = 0.5, ["243"] = 0.5 },
    };

    /// <summary>Distribuzione di classi di 3° livello per un codice di 2° livello della carta delle Marche.</summary>
    public static IReadOnlyDictionary<string, double> MarcheClasses(string l2) =>
        MarcheLevel2.TryGetValue(l2, out var m) ? m : new Dictionary<string, double> { [l2 + "0"] = 1 };

    public async Task RunAsync(Paths paths)
    {
        var dir = Path.Combine(paths.CacheDir, "landcover");
        Directory.CreateDirectory(dir);
        var geoms = ComuniPreparer.LoadGeometries(paths);
        var comuni = Json.Read<List<Comune>>(paths.ComuniFile);

        var results = new Dictionary<string, (Dictionary<string, double> Cover, string Source)>();
        void Merge(Dictionary<string, Dictionary<string, double>> fr, string source)
        {
            foreach (var (id, cover) in fr)
                results[id] = (cover.Where(c => c.Value >= 0.0005).ToDictionary(c => c.Key, c => Math.Round(c.Value, 4)), source);
        }

        Merge(await ToscanaAsync(dir, geoms.Where(g => g.Region == "Toscana")), "Uso e Copertura del Suolo 2019, Regione Toscana");
        Merge(await UmbriaAsync(dir, geoms.Where(g => g.Region == "Umbria")), "CORINE Land Cover 2018, Regione Umbria");
        Merge(await MarcheAsync(dir, geoms.Where(g => g.Region == "Marche")), "Carta Uso del Suolo 2007, Regione Marche; tipo di bosco da CORINE Land Cover 2018, Copernicus");

        int n = 0;
        foreach (var c in comuni)
        {
            if (!results.TryGetValue(c.Id, out var r)) { log($"  senza dato: {c.Name} ({c.Region})"); continue; }
            c.LandCover = r.Cover;
            c.LandCoverSource = r.Source;
            n++;
        }
        Json.Write(paths.ComuniFile, comuni);
        log($"Copertura del suolo scritta per {n}/{comuni.Count} comuni in {paths.ComuniFile}");
    }

    // --- Toscana: WFS MapServer, solo attributi (codistat, lv3_19, area), a pagine di 30.000 per pk_uid ---
    private async Task<Dictionary<string, Dictionary<string, double>>> ToscanaAsync(string dir, IEnumerable<(string Id, string Region, Geometry Geom)> comuni)
    {
        log("Toscana: Uso e Copertura del Suolo 2019 (Geoscopio WFS)…");
        var areas = new Dictionary<string, Dictionary<string, double>>();
        const int page = 30000;
        for (int from = 1; ; from += page)
        {
            var file = Path.Combine(dir, $"toscana_{from:D7}.xml.gz");
            if (!File.Exists(file))
            {
                var filter = $"<Filter><PropertyIsBetween><PropertyName>pk_uid</PropertyName><LowerBoundary><Literal>{from}</Literal></LowerBoundary><UpperBoundary><Literal>{from + page - 1}</Literal></UpperBoundary></PropertyIsBetween></Filter>";
                var url = "https://www502.regione.toscana.it/wmsraster/com.rt.wms.RTmap/wms?map=wmsucs&service=WFS&version=1.0.0&request=GetFeature"
                    + "&typeName=ms:rt_ucs.iducs.10k.2019.rt.full&propertyName=pk_uid,codistat,lv3_19,area&FILTER=" + Uri.EscapeDataString(filter);
                var bytes = await GetWithRetry(url);
                await using var fs = File.Create(file);
                await using var gz = new GZipStream(fs, CompressionLevel.Fastest);
                await gz.WriteAsync(bytes);
            }
            int count = 0;
            await using (var fs = File.OpenRead(file))
            await using (var gz = new GZipStream(fs, CompressionMode.Decompress))
            using (var xr = XmlReader.Create(gz, new XmlReaderSettings { Async = false }))
            {
                string? ist = null, cls = null;
                double area = 0;
                while (xr.Read())
                {
                    if (xr.NodeType != XmlNodeType.Element) continue;
                    switch (xr.LocalName)
                    {
                        case "codistat": ist = xr.ReadElementContentAsString(); break;
                        case "lv3_19": cls = xr.ReadElementContentAsString(); break;
                        case "area":
                            area = double.TryParse(xr.ReadElementContentAsString(), NumberStyles.Float, Inv, out var a) ? a : 0;
                            if (ist is { Length: 6 } && cls is { Length: 3 } && area > 0)
                            {
                                var d = areas.TryGetValue(ist, out var x) ? x : areas[ist] = [];
                                d[cls] = d.GetValueOrDefault(cls) + area;
                            }
                            count++;
                            ist = cls = null;
                            break;
                    }
                }
            }
            log($"  pagina da {from}: {count} poligoni");
            if (count < page) break;
        }
        // area comunale reale (EPSG:3003) per le frazioni
        var mt = Crs.FromWgs84(Crs.GaussBoagaOvest);
        var result = new Dictionary<string, Dictionary<string, double>>();
        foreach (var (id, _, g) in comuni)
        {
            if (!areas.TryGetValue(id, out var d)) continue;
            double total = Math.Max(Crs.Transform(g, mt).Area, d.Values.Sum());
            result[id] = d.ToDictionary(c => c.Key, c => c.Value / total);
        }
        log($"  Toscana: {result.Count} comuni");
        return result;
    }

    // --- Umbria: ArcGIS FeatureServer CLC 2018, GeoJSON in UTM33N ---
    private async Task<Dictionary<string, Dictionary<string, double>>> UmbriaAsync(string dir, IEnumerable<(string Id, string Region, Geometry Geom)> comuni)
    {
        log("Umbria: CORINE Land Cover 2018 (FeatureServer regionale)…");
        var factory = new GeometryFactory(new PrecisionModel(), 32633);
        var overlay = new Overlay(comuni.Select(c => (c.Id, c.Geom)), Crs.FromWgs84(Crs.Utm33));
        var items = new List<(Geometry, IReadOnlyDictionary<string, double>)>();
        const int page = 1000;
        for (int offset = 0; ; offset += page)
        {
            var file = Path.Combine(dir, $"umbria_{offset:D5}.json.gz");
            if (!File.Exists(file))
            {
                var url = "https://maps.regione.umbria.it/server/rest/services/Hosted/Corine_Land_Cover/FeatureServer/1/query"
                    + $"?where=1%3D1&outFields=code_18&outSR=32633&orderByFields=objectid&resultOffset={offset}&resultRecordCount={page}&f=geojson";
                var bytes = await GetWithRetry(url);
                await using var fs = File.Create(file);
                await using var gz = new GZipStream(fs, CompressionLevel.Fastest);
                await gz.WriteAsync(bytes);
            }
            int count = 0;
            await using (var fs = File.OpenRead(file))
            await using (var gz = new GZipStream(fs, CompressionMode.Decompress))
            {
                using var doc = await JsonDocument.ParseAsync(gz);
                foreach (var f in doc.RootElement.GetProperty("features").EnumerateArray())
                {
                    count++;
                    var code = f.GetProperty("properties").GetProperty("code_18").GetString();
                    if (code is not { Length: 3 } || f.GetProperty("geometry").ValueKind != JsonValueKind.Object) continue;
                    items.Add((ComuniPreparer.ReadGeometry(f.GetProperty("geometry"), factory), new Dictionary<string, double> { [code] = 1 }));
                }
            }
            log($"  pagina {offset}: {count} poligoni");
            if (count < page) break;
        }
        overlay.AddAll(items, log);
        var fr = overlay.Fractions();
        log($"  Umbria: {fr.Count} comuni");
        return fr;
    }

    // --- Marche: shapefile CUS 2007 (UTM33N), campo LIV_2, e CLC 2018 per il tipo di bosco ---
    private async Task<Dictionary<string, Dictionary<string, double>>> MarcheAsync(string dir, IEnumerable<(string Id, string Region, Geometry Geom)> comuni)
    {
        log("Marche: Carta Uso del Suolo 2007…");
        var shp = Path.Combine(dir, "marche", "Cus_07_Tot_WGS84-UTM33.shp");
        if (!File.Exists(shp))
        {
            var zip = Path.Combine(dir, "marche_cus2007.zip");
            if (!File.Exists(zip))
                throw new FileNotFoundException("Scarica https://giscartografia.regione.marche.it/Cartografia/CUS/CUS_2007_UTM-WGS84-33.zip in " + zip);
            ZipFile.ExtractToDirectory(zip, Path.Combine(dir, "marche"), true);
        }
        var toUtm = Crs.FromWgs84(Crs.Utm33);
        var list = comuni.Select(c => (c.Id, c.Geom)).ToList();
        const double spacing = 150;
        var overlay = new SampleOverlay(list, toUtm, spacing);
        overlay.AddAllRings(ShpRings.Read(shp, ["LIV_2"]).Select(r =>
        {
            var l2 = r.Attr["LIV_2"];
            return (r.Rings, r.Env, MarcheClasses(l2));
        }), log);

        await DownloadMarcheClc(dir, list);
        var env = new Envelope();
        foreach (var (_, g) in list) env.ExpandToInclude(Crs.Transform(g, toUtm).EnvelopeInternal);
        env.ExpandBy(500);
        var forest = MarcheForest.Load(dir, env);
        int missing = overlay.Points().Count(p => !forest.Covers(p.X, p.Y));
        if (missing > 0) throw new InvalidOperationException($"CLC 2018 incompleta: {missing} punti delle Marche senza codice. Cancella eea_*.json.gz da {dir} e rilancia 'landcover'.");
        forest.Learn(overlay.Points().Where(p => p.Classes.ContainsKey(MarcheForest.Wood)).Select(p => (p.Comune, p.X, p.Y)), spacing * spacing / 10_000);
        Json.Write(Path.Combine(dir, MarcheForest.MixFile), forest.Mixes); // serve anche al comando 'grid'
        var fr = overlay.Fractions(forest.Resolve);
        log($"  Marche: {fr.Count} comuni, {forest.Mixes.Count} con boschi in CLC 2018");
        return fr;
    }

    /// <summary>CLC 2018 dall'Agenzia europea dell'ambiente (il servizio ISPRA non è raggiungibile), nell'area delle Marche.</summary>
    private async Task DownloadMarcheClc(string dir, List<(string Id, Geometry Geom)> comuni)
    {
        var e = new Envelope();
        foreach (var (_, g) in comuni) e.ExpandToInclude(g.EnvelopeInternal);
        e.ExpandBy(0.02);
        var bbox = string.Join("%2C", new[] { e.MinX, e.MinY, e.MaxX, e.MaxY }.Select(v => v.ToString("0.####", Inv)));
        for (int offset = 0; ;)
        {
            var file = Path.Combine(dir, $"eea_{offset:D5}.json.gz");
            byte[] bytes;
            bool cached = File.Exists(file);
            if (cached)
            {
                await using var gz = new GZipStream(File.OpenRead(file), CompressionMode.Decompress);
                using var ms = new MemoryStream();
                await gz.CopyToAsync(ms);
                bytes = ms.ToArray();
            }
            else
                bytes = await GetWithRetry("https://image.discomap.eea.europa.eu/arcgis/rest/services/Corine/CLC2018_WM/MapServer/0/query"
                    + $"?where=1%3D1&geometry={bbox}&geometryType=esriGeometryEnvelope&inSR=4326&spatialRel=esriSpatialRelIntersects"
                    + $"&outFields=Code_18&outSR=32633&orderByFields=OBJECTID&resultOffset={offset}&resultRecordCount=1000&f=geojson");
            // ArcGIS risponde 200 anche con un errore: in cache va solo una pagina valida
            var (count, more) = MarcheForest.PageInfo(bytes);
            if (!cached)
            {
                // nome definitivo solo a scrittura finita: un'interruzione non lascia una pagina a metà
                await using (var gz = new GZipStream(File.Create(file + ".tmp"), CompressionLevel.Fastest)) await gz.WriteAsync(bytes);
                File.Move(file + ".tmp", file, true);
            }
            log($"  CLC 2018, pagina {offset}: {count} poligoni");
            if (!more || count == 0) break;
            offset += count;
        }
    }

    private async Task<byte[]> GetWithRetry(string url)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var resp = await http.GetAsync(url);
                resp.EnsureSuccessStatusCode();
                var bytes = await resp.Content.ReadAsByteArrayAsync();
                if (bytes.Length > 0 && bytes.AsSpan(0, Math.Min(400, bytes.Length)).IndexOf("ExceptionReport"u8) >= 0)
                    throw new InvalidOperationException(System.Text.Encoding.UTF8.GetString(bytes[..Math.Min(600, bytes.Length)]));
                return bytes;
            }
            catch (Exception e) when (attempt < 4 && e is HttpRequestException or TaskCanceledException)
            {
                log($"  errore ({e.Message}), riprovo…");
                await Task.Delay(TimeSpan.FromSeconds(10 * attempt));
            }
        }
    }
}
