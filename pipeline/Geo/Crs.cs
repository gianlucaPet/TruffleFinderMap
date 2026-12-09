using NetTopologySuite.Geometries;
using ProjNet.CoordinateSystems;
using ProjNet.CoordinateSystems.Transformations;

namespace TartufoMap.Pipeline.Geo;

/// <summary>Sistemi di riferimento usati dalle cartografie regionali e trasformazioni da WGS84.</summary>
public static class Crs
{
    // Gauss-Boaga (Monte Mario) con parametri TOWGS84 medi per l'Italia.
    private const string MonteMario = "GEOGCS[\"Monte Mario\",DATUM[\"Monte_Mario\",SPHEROID[\"International 1924\",6378388,297],TOWGS84[-104.1,-49.1,-9.9,0.971,-2.917,0.714,-11.68]],PRIMEM[\"Greenwich\",0],UNIT[\"degree\",0.0174532925199433]]";

    private static string GaussBoaga(string name, double cm, double fe) =>
        $"PROJCS[\"{name}\",{MonteMario},PROJECTION[\"Transverse_Mercator\"],PARAMETER[\"latitude_of_origin\",0],PARAMETER[\"central_meridian\",{cm}],PARAMETER[\"scale_factor\",0.9996],PARAMETER[\"false_easting\",{fe}],PARAMETER[\"false_northing\",0],UNIT[\"metre\",1]]";

    private static readonly CoordinateSystemFactory Csf = new();
    private static readonly CoordinateTransformationFactory Ctf = new();

    /// <summary>EPSG:3003, Gauss-Boaga fuso Ovest (Toscana).</summary>
    public static readonly CoordinateSystem GaussBoagaOvest = Csf.CreateFromWkt(GaussBoaga("Monte Mario / Italy zone 1", 9, 1500000));
    /// <summary>EPSG:3004, Gauss-Boaga fuso Est (Umbria, Marche).</summary>
    public static readonly CoordinateSystem GaussBoagaEst = Csf.CreateFromWkt(GaussBoaga("Monte Mario / Italy zone 2", 15, 2520000));
    /// <summary>EPSG:32633, UTM 33N WGS84.</summary>
    public static readonly CoordinateSystem Utm33 = ProjectedCoordinateSystem.WGS84_UTM(33, true);

    public static MathTransform FromWgs84(CoordinateSystem target) =>
        Ctf.CreateFromCoordinateSystems(GeographicCoordinateSystem.WGS84, target).MathTransform;

    /// <summary>Copia della geometria trasformata punto per punto.</summary>
    public static Geometry Transform(Geometry g, MathTransform mt)
    {
        var copy = g.Copy();
        copy.Apply(new TransformFilter(mt));
        copy.GeometryChanged();
        return copy;
    }

    private sealed class TransformFilter(MathTransform mt) : ICoordinateSequenceFilter
    {
        public void Filter(CoordinateSequence seq, int i)
        {
            var (x, y) = mt.Transform(seq.GetX(i), seq.GetY(i));
            seq.SetX(i, x);
            seq.SetY(i, y);
        }
        public bool Done => false;
        public bool GeometryChanged => true;
    }
}
