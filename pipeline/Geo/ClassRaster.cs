namespace TartufoMap.Pipeline.Geo;

/// <summary>
/// Raster di classi (es. uso del suolo) a passo fisso in un sistema metrico, riempito per scansione di righe
/// a partire dagli anelli grezzi dei poligoni (regola pari/dispari). Ogni pixel punta a una distribuzione di classi.
/// </summary>
public sealed class ClassRaster
{
    public double MinX { get; }
    public double MinY { get; }
    public double Step { get; }
    public int Nx { get; }
    public int Ny { get; }
    private readonly ushort[] _v; // 0 = vuoto, altrimenti indice+1 in _table
    private readonly List<IReadOnlyDictionary<string, double>> _table = [];
    private readonly Dictionary<string, ushort> _keys = [];
    private readonly Lock _lock = new();

    public ClassRaster(double minX, double minY, double maxX, double maxY, double step)
    {
        Step = step;
        MinX = Math.Floor(minX / step) * step;
        MinY = Math.Floor(minY / step) * step;
        Nx = (int)Math.Ceiling((maxX - MinX) / step);
        Ny = (int)Math.Ceiling((maxY - MinY) / step);
        _v = new ushort[(long)Nx * Ny];
    }

    /// <summary>Indice (stabile) di una distribuzione di classi identificata da una chiave testuale.</summary>
    public ushort Id(string key, Func<IReadOnlyDictionary<string, double>> make)
    {
        lock (_lock)
        {
            if (_keys.TryGetValue(key, out var id)) return id;
            _table.Add(make());
            id = (ushort)_table.Count;
            _keys[key] = id;
            return id;
        }
    }

    public void FillRings(double[][] rings, ushort id)
    {
        if (id == 0) return;
        double minY = double.MaxValue, maxY = double.MinValue;
        foreach (var r in rings)
            for (int i = 1; i < r.Length; i += 2) { minY = Math.Min(minY, r[i]); maxY = Math.Max(maxY, r[i]); }
        int k0 = Math.Max(0, (int)Math.Ceiling((minY - MinY) / Step - 0.5));
        int k1 = Math.Min(Ny - 1, (int)Math.Ceiling((maxY - MinY) / Step - 0.5) - 1);
        if (k1 < k0) return;
        var rows = new List<double>?[k1 - k0 + 1];
        foreach (var r in rings)
        {
            int n = r.Length / 2;
            for (int i = 0; i < n; i++)
            {
                int j = (i + 1) % n;
                double x1 = r[2 * i], y1 = r[2 * i + 1], x2 = r[2 * j], y2 = r[2 * j + 1];
                if (y1 == y2) continue;
                double lo = Math.Min(y1, y2), hi = Math.Max(y1, y2);
                int a = Math.Max(k0, (int)Math.Ceiling((lo - MinY) / Step - 0.5));
                int b = Math.Min(k1, (int)Math.Ceiling((hi - MinY) / Step - 0.5) - 1);
                for (int k = a; k <= b; k++)
                {
                    double y = MinY + (k + 0.5) * Step;
                    (rows[k - k0] ??= []).Add(x1 + (y - y1) * (x2 - x1) / (y2 - y1));
                }
            }
        }
        for (int ri = 0; ri < rows.Length; ri++)
        {
            var xs = rows[ri];
            if (xs is null || xs.Count < 2) continue;
            xs.Sort();
            long rowOff = (long)(k0 + ri) * Nx;
            for (int q = 0; q + 1 < xs.Count; q += 2)
            {
                int c0 = Math.Max(0, (int)Math.Ceiling((xs[q] - MinX) / Step - 0.5));
                int c1 = Math.Min(Nx - 1, (int)Math.Ceiling((xs[q + 1] - MinX) / Step - 0.5) - 1);
                for (int c = c0; c <= c1; c++)
                    if (_v[rowOff + c] == 0) _v[rowOff + c] = id;
            }
        }
    }

    public IReadOnlyDictionary<string, double>? At(double x, double y)
    {
        int c = (int)((x - MinX) / Step), k = (int)((y - MinY) / Step);
        if (c < 0 || k < 0 || c >= Nx || k >= Ny) return null;
        var v = _v[(long)k * Nx + c];
        return v == 0 ? null : _table[v - 1];
    }

    public double Coverage => _v.Count(v => v != 0) / (double)_v.Length;
}
