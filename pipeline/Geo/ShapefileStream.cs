using System.Text;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO.Esri;
using NetTopologySuite.IO.Esri.Shapefiles.Readers;

namespace TartufoMap.Pipeline.Geo;

/// <summary>Lettura a flusso di uno shapefile poligonale: geometria + attributi richiesti come stringhe.</summary>
public static class ShapefileStream
{
    static ShapefileStream() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static IEnumerable<(Geometry Geom, Dictionary<string, string> Attr)> Read(string shpPath, string[] fields, Encoding? encoding = null)
    {
        var options = new ShapefileReaderOptions
        {
            Encoding = encoding ?? Encoding.GetEncoding(1252),
            GeometryBuilderMode = GeometryBuilderMode.FixInvalidShapes,
        };
        using var reader = Shapefile.OpenRead(shpPath, options);
        while (reader.Read(out var deleted))
        {
            if (deleted || reader.Geometry is not { IsEmpty: false } g) continue;
            var attr = new Dictionary<string, string>(fields.Length);
            foreach (var f in fields)
                attr[f] = reader.Fields[f].Value?.ToString()?.Trim() ?? "";
            yield return (g, attr);
        }
    }
}
