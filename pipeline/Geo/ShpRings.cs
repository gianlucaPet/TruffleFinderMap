using System.Buffers.Binary;
using System.Text;
using NetTopologySuite.Geometries;

namespace TartufoMap.Pipeline.Geo;

/// <summary>
/// Lettore minimo di shapefile poligonali che restituisce gli anelli grezzi (x,y alternati) senza costruire
/// geometrie NTS: con poligoni da milioni di vertici e migliaia di buchi la ricostruzione è lentissima,
/// mentre per il test punto-in-poligono basta la regola pari/dispari su tutti gli anelli.
/// </summary>
public static class ShpRings
{
    static ShpRings() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public sealed record Record(double[][] Rings, Envelope Env, Dictionary<string, string> Attr);

    public static IEnumerable<Record> Read(string shpPath, string[] fields, Encoding? encoding = null)
    {
        encoding ??= Encoding.GetEncoding(1252);
        using var dbf = new DbfReader(Path.ChangeExtension(shpPath, ".dbf"), encoding);
        using var shp = new BufferedStream(File.OpenRead(shpPath), 1 << 20);
        var header = new byte[100];
        shp.ReadExactly(header);
        var recHead = new byte[8];
        while (true)
        {
            if (shp.Read(recHead, 0, 8) < 8) yield break;
            int len = BinaryPrimitives.ReadInt32BigEndian(recHead.AsSpan(4)) * 2;
            var buf = new byte[len];
            shp.ReadExactly(buf);
            var attr = dbf.Next(fields);
            if (attr is null) yield break;
            int type = BinaryPrimitives.ReadInt32LittleEndian(buf);
            if (type is not (5 or 15 or 25)) continue; // solo poligoni (anche Z/M)
            var span = buf.AsSpan();
            var env = new Envelope(
                BitConverter.ToDouble(span[4..]), BitConverter.ToDouble(span[20..]),
                BitConverter.ToDouble(span[12..]), BitConverter.ToDouble(span[28..]));
            int numParts = BinaryPrimitives.ReadInt32LittleEndian(span[36..]);
            int numPoints = BinaryPrimitives.ReadInt32LittleEndian(span[40..]);
            int ptsOff = 44 + 4 * numParts;
            var rings = new double[numParts][];
            for (int p = 0; p < numParts; p++)
            {
                int start = BinaryPrimitives.ReadInt32LittleEndian(span[(44 + 4 * p)..]);
                int end = p + 1 < numParts ? BinaryPrimitives.ReadInt32LittleEndian(span[(44 + 4 * (p + 1))..]) : numPoints;
                var r = new double[(end - start) * 2];
                for (int i = 0; i < r.Length; i++) r[i] = BitConverter.ToDouble(span[(ptsOff + 8 * (start * 2 + i))..]);
                rings[p] = r;
            }
            yield return new Record(rings, env, attr);
        }
    }

    /// <summary>Lettore DBF sequenziale (solo campi testo/numerici come stringa).</summary>
    private sealed class DbfReader : IDisposable
    {
        private readonly Stream _s;
        private readonly Encoding _enc;
        private readonly int _recLen;
        private readonly Dictionary<string, (int Off, int Len)> _fields = new(StringComparer.OrdinalIgnoreCase);
        private readonly byte[] _rec;

        public DbfReader(string path, Encoding enc)
        {
            _enc = enc;
            _s = new BufferedStream(File.OpenRead(path), 1 << 20);
            var h = new byte[32];
            _s.ReadExactly(h);
            int headerLen = BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(8));
            _recLen = BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(10));
            var fd = new byte[headerLen - 32];
            _s.ReadExactly(fd);
            int off = 1;
            for (int i = 0; i + 32 <= fd.Length && fd[i] != 0x0D; i += 32)
            {
                var name = Encoding.ASCII.GetString(fd, i, 11).TrimEnd('\0', ' ');
                int flen = fd[i + 16];
                _fields[name] = (off, flen);
                off += flen;
            }
            _rec = new byte[_recLen];
        }

        public Dictionary<string, string>? Next(string[] fields)
        {
            if (_s.Read(_rec, 0, _recLen) < _recLen) return null;
            var d = new Dictionary<string, string>(fields.Length);
            foreach (var f in fields)
                d[f] = _fields.TryGetValue(f, out var x) ? _enc.GetString(_rec, x.Off, x.Len).Trim() : "";
            return d;
        }

        public void Dispose() => _s.Dispose();
    }
}
