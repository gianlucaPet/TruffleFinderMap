using System.Buffers.Binary;
using System.IO.Compression;

namespace TartufoMap.Pipeline.Geo;

/// <summary>
/// Modello digitale del terreno da tile pubblici "Terrarium" (AWS Open Data, Mapzen) a zoom 10 (~110 m/px a queste latitudini),
/// con pendenza, esposizione e reticolo idrografico ricavato dal deflusso (priority-flood + D8).
/// </summary>
public sealed class Dem
{
    public const int Zoom = 10;
    private const double Earth = 6378137.0;

    public int Px0 { get; }
    public int Py0 { get; }
    public int W { get; }
    public int H { get; }
    /// <summary>Quota (m) per pixel; ≤ 0 = mare.</summary>
    public float[] Elev { get; }
    /// <summary>Pendenza (gradi) per pixel.</summary>
    public float[] Slope { get; private set; } = [];
    /// <summary>Esposizione (gradi da nord, senso orario, direzione verso cui guarda il versante); -1 = piano.</summary>
    public float[] Aspect { get; private set; } = [];
    /// <summary>Pixel entro ~110 m da un corso d'acqua con bacino ≥ 2 km².</summary>
    public bool[] NearWater { get; private set; } = [];
    /// <summary>Pixel di impluvio: fossi e vallecole con bacino ≥ 0,25 km² (senza allargamento).</summary>
    public bool[] Channel { get; private set; } = [];

    private Dem(int px0, int py0, int w, int h, float[] elev) { Px0 = px0; Py0 = py0; W = w; H = h; Elev = elev; }

    public static double LonToPx(double lon) => (lon + 180) / 360 * 256 * (1 << Zoom);
    public static double LatToPy(double lat)
    {
        double r = lat * Math.PI / 180;
        return (1 - Math.Log(Math.Tan(r) + 1 / Math.Cos(r)) / Math.PI) / 2 * 256 * (1 << Zoom);
    }
    public static double PxToLon(double px) => px / (256.0 * (1 << Zoom)) * 360 - 180;
    public static double PyToLat(double py)
    {
        double n = Math.PI - 2 * Math.PI * py / (256.0 * (1 << Zoom));
        return 180 / Math.PI * Math.Atan(Math.Sinh(n));
    }

    /// <summary>Lato del pixel in metri alla latitudine data.</summary>
    public static double PixelMeters(double lat) => 2 * Math.PI * Earth * Math.Cos(lat * Math.PI / 180) / (256.0 * (1 << Zoom));

    public static async Task<Dem> LoadAsync(double minLon, double minLat, double maxLon, double maxLat, string cacheDir, HttpClient http, Action<string> log)
    {
        Directory.CreateDirectory(cacheDir);
        int tx0 = (int)(LonToPx(minLon) / 256), tx1 = (int)(LonToPx(maxLon) / 256);
        int ty0 = (int)(LatToPy(maxLat) / 256), ty1 = (int)(LatToPy(minLat) / 256);
        int w = (tx1 - tx0 + 1) * 256, h = (ty1 - ty0 + 1) * 256;
        var elev = new float[w * h];
        log($"DEM: {(tx1 - tx0 + 1) * (ty1 - ty0 + 1)} tile Terrarium z{Zoom} ({w}×{h} px)…");
        for (int ty = ty0; ty <= ty1; ty++)
            for (int tx = tx0; tx <= tx1; tx++)
            {
                var file = Path.Combine(cacheDir, $"{Zoom}_{tx}_{ty}.png");
                if (!File.Exists(file))
                {
                    var bytes = await http.GetByteArrayAsync($"https://s3.amazonaws.com/elevation-tiles-prod/terrarium/{Zoom}/{tx}/{ty}.png");
                    await File.WriteAllBytesAsync(file, bytes);
                }
                var (pw, ph, rgb, ch) = Png.Decode(await File.ReadAllBytesAsync(file));
                for (int y = 0; y < ph; y++)
                    for (int x = 0; x < pw; x++)
                    {
                        int o = (y * pw + x) * ch;
                        float e = rgb[o] * 256f + rgb[o + 1] + rgb[o + 2] / 256f - 32768f;
                        elev[((ty - ty0) * 256 + y) * w + (tx - tx0) * 256 + x] = e;
                    }
            }
        var dem = new Dem(tx0 * 256, ty0 * 256, w, h, elev);
        dem.ComputeTerrain();
        dem.ComputeStreams(log);
        return dem;
    }

    /// <summary>Indice del pixel che contiene (lon, lat), o -1 se fuori.</summary>
    public int IndexOf(double lon, double lat)
    {
        int x = (int)LonToPx(lon) - Px0, y = (int)LatToPy(lat) - Py0;
        return x < 0 || y < 0 || x >= W || y >= H ? -1 : y * W + x;
    }

    private void ComputeTerrain()
    {
        Slope = new float[W * H];
        Aspect = new float[W * H];
        for (int y = 1; y < H - 1; y++)
        {
            double cell = PixelMeters(PyToLat(Py0 + y + 0.5));
            for (int x = 1; x < W - 1; x++)
            {
                int i = y * W + x;
                float a = Elev[i - W - 1], b = Elev[i - W], c = Elev[i - W + 1];
                float d = Elev[i - 1], f = Elev[i + 1];
                float g = Elev[i + W - 1], hh = Elev[i + W], k = Elev[i + W + 1];
                double gx = ((c + 2 * f + k) - (a + 2 * d + g)) / (8 * cell);   // dz verso est
                double gyDown = ((g + 2 * hh + k) - (a + 2 * b + c)) / (8 * cell); // dz verso sud
                double grad = Math.Sqrt(gx * gx + gyDown * gyDown);
                Slope[i] = (float)(Math.Atan(grad) * 180 / Math.PI);
                if (grad < 1e-4) { Aspect[i] = -1; continue; }
                // il versante guarda in discesa: componente est = -gx, componente nord = +gyDown
                double asp = Math.Atan2(-gx, gyDown) * 180 / Math.PI;
                Aspect[i] = (float)(asp < 0 ? asp + 360 : asp);
            }
        }
    }

    /// <summary>Reticolo idrografico: priority-flood dai bordi e dal mare, accumulo del deflusso, soglia sul bacino.</summary>
    private void ComputeStreams(Action<string> log)
    {
        int n = W * H;
        var visited = new bool[n];
        var parent = new int[n];
        var order = new int[n];
        int count = 0;
        var pq = new PriorityQueue<int, float>();
        for (int i = 0; i < n; i++)
        {
            int x = i % W, y = i / W;
            if (Elev[i] <= 0 || x == 0 || y == 0 || x == W - 1 || y == H - 1)
            {
                visited[i] = true;
                parent[i] = -1;
                pq.Enqueue(i, Elev[i]);
            }
        }
        var level = (float[])Elev.Clone();
        Span<int> dx = [-1, 0, 1, -1, 1, -1, 0, 1];
        Span<int> dy = [-1, -1, -1, 0, 0, 1, 1, 1];
        while (pq.TryDequeue(out int i, out float z))
        {
            order[count++] = i;
            int x = i % W, y = i / W;
            for (int k = 0; k < 8; k++)
            {
                int nx = x + dx[k], ny = y + dy[k];
                if (nx < 0 || ny < 0 || nx >= W || ny >= H) continue;
                int j = ny * W + nx;
                if (visited[j]) continue;
                visited[j] = true;
                parent[j] = i;
                level[j] = Math.Max(level[j], z + 0.001f);
                pq.Enqueue(j, level[j]);
            }
        }
        var acc = new int[n];
        for (int q = count - 1; q >= 0; q--)
        {
            int i = order[q];
            acc[i] += 1;
            if (parent[i] >= 0) acc[parent[i]] += acc[i];
        }
        // soglia: bacino ≥ 2 km² (a ~110 m/px circa 165 pixel), solo su terra
        double px = PixelMeters(43.3);
        int threshold = (int)Math.Ceiling(2e6 / (px * px));
        int small = (int)Math.Ceiling(0.25e6 / (px * px));
        Channel = new bool[n];
        for (int i = 0; i < n; i++) Channel[i] = Elev[i] > 0 && acc[i] >= small;
        var stream = new bool[n];
        int streams = 0;
        for (int i = 0; i < n; i++)
            if (Elev[i] > 0 && acc[i] >= threshold) { stream[i] = true; streams++; }
        // vicinanza: entro 1 pixel (~110 m)
        NearWater = new bool[n];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                if (!stream[y * W + x]) continue;
                for (int yy = Math.Max(0, y - 1); yy <= Math.Min(H - 1, y + 1); yy++)
                    for (int xx = Math.Max(0, x - 1); xx <= Math.Min(W - 1, x + 1); xx++)
                        NearWater[yy * W + xx] = true;
            }
        log($"DEM: {streams} pixel di corso d'acqua (bacino ≥ 2 km², soglia {threshold} px)");
    }
}

/// <summary>Decoder PNG minimo (8 bit, RGB/RGBA, non interlacciato) per i tile Terrarium.</summary>
public static class Png
{
    public static (int W, int H, byte[] Data, int Channels) Decode(byte[] png)
    {
        int pos = 8, w = 0, h = 0, ch = 3;
        using var idat = new MemoryStream();
        while (pos < png.Length)
        {
            int len = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos));
            var type = System.Text.Encoding.ASCII.GetString(png, pos + 4, 4);
            var data = png.AsSpan(pos + 8, len);
            if (type == "IHDR")
            {
                w = BinaryPrimitives.ReadInt32BigEndian(data);
                h = BinaryPrimitives.ReadInt32BigEndian(data[4..]);
                if (data[8] != 8 || data[12] != 0) throw new NotSupportedException("PNG non supportato");
                ch = data[9] switch { 2 => 3, 6 => 4, _ => throw new NotSupportedException($"PNG tipo colore {data[9]}") };
            }
            else if (type == "IDAT") idat.Write(data);
            else if (type == "IEND") break;
            pos += 12 + len;
        }
        idat.Position = 0;
        using var z = new ZLibStream(idat, CompressionMode.Decompress);
        int stride = w * ch;
        var raw = new byte[(stride + 1) * h];
        z.ReadExactly(raw);
        var outp = new byte[stride * h];
        for (int y = 0; y < h; y++)
        {
            byte f = raw[y * (stride + 1)];
            int src = y * (stride + 1) + 1, dst = y * stride;
            for (int x = 0; x < stride; x++)
            {
                int a = x >= ch ? outp[dst + x - ch] : 0;
                int b = y > 0 ? outp[dst - stride + x] : 0;
                int c = x >= ch && y > 0 ? outp[dst - stride + x - ch] : 0;
                int v = raw[src + x];
                outp[dst + x] = (byte)(f switch
                {
                    0 => v,
                    1 => v + a,
                    2 => v + b,
                    3 => v + ((a + b) >> 1),
                    4 => v + Paeth(a, b, c),
                    _ => throw new NotSupportedException("filtro PNG"),
                });
            }
        }
        return (w, h, outp, ch);
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }
}
