using System.Text;
using TartufoMap.Pipeline.Model;
using TartufoMap.Pipeline.Sources;

namespace TartufoMap.Pipeline.Tests;

public class TempStationsTests
{
    private static readonly DateOnly Day0 = TempStations.FirstDay;
    private static double?[] Days(int n, double v) => Enumerable.Repeat((double?)v, n).ToArray();

    private static (TempStations Store, int Dropped) Store(params (string Id, double Lat, double Elev, double?[] Min, double?[] Max)[] s)
    {
        var t = new TempStations(Paths.Discover(null), _ => { }, []);
        return (t, t.Set(s.Select(x => (new RainStation(x.Id, x.Id, x.Lat, 11, x.Elev), x.Min, x.Max))));
    }

    [Fact]
    public void Temperatura_RiportataAllaQuota()
    {
        var (t, _) = Store(("a", 43.01, 200, Days(3, 10), Days(3, 20)), ("b", 43.02, 200, Days(3, 10), Days(3, 20)), ("c", 43.03, 200, Days(3, 10), Days(3, 20)));
        var same = t.At(43, 11, 200)!.On(Day0)!.Value;
        Assert.Equal((14.75, 10), (Math.Round(same.Mean, 2), Math.Round(same.Min, 2))); // semisomma meno 0,25, a gennaio
        var up = t.At(43, 11, 700)!.On(Day0)!.Value;
        Assert.Equal((12, 7.75), (Math.Round(up.Mean, 2), Math.Round(up.Min, 2))); // 500 m più su
        Assert.Null(t.At(43, 11, 200)!.On(Day0.AddDays(3)));
        Assert.Null(t.At(43.3, 11, 200)); // stazioni a 30 km
    }

    [Fact]
    public void Temperatura_ContaDiPiuChiStaAQuotaSimile_EServonoTreStazioni()
    {
        var (t, _) = Store(("valle", 43.01, 100, Days(2, 0), Days(2, 10)), ("monte1", 43.05, 800, Days(2, 5), Days(2, 15)), ("monte2", 43.06, 800, [5, null], [15, null]));
        Assert.InRange(t.At(43, 11, 800)!.On(Day0)!.Value.Min, 4.9, 5);
        Assert.Null(t.At(43, 11, 800)!.On(Day0.AddDays(1))); // quel giorno sono solo due
    }

    [Fact]
    public void TermometroGuasto_SiScarta_ConcaFreddaResta()
    {
        int n = 120;
        double?[] min = Days(n, 5), max = Days(n, 15), drift = Days(n, 5), driftMax = Days(n, 15);
        for (int i = 80; i < n; i++) { drift[i] = 10; driftMax[i] = 20; } // sensore che deriva di 5 °C
        double?[] stuck = Days(n, 5), stuckMax = Days(n, 15);
        stuck[10] = stuckMax[10] = 3; // minima uguale alla massima
        stuckMax[20] = 40;            // picco
        var (t, dropped) = Store(("a", 43.01, 100, min, max), ("b", 43.02, 100, [.. min], [.. max]), ("c", 43.03, 100, [.. min], [.. max]), ("d", 43.04, 100, [.. min], [.. max]),
            ("conca", 43.05, 100, Days(n, -3), Days(n, 13)), ("deriva", 43.06, 100, drift, driftMax), ("strana", 43.07, 100, stuck, stuckMax));
        Assert.InRange(dropped, 35, 45); // la deriva e il picco, nessun giorno della conca
        Assert.InRange(t.At(43.06, 11, 100)!.On(Day0.AddDays(110))!.Value.Min, 0, 5);
    }

    [Fact]
    public void ScartoDelModello_MesePerMese()
    {
        // il modello dà sempre 10 e 5: le misure 12 e 4 a gennaio, 11 e 4 a febbraio
        int n = 59;
        var measured = new MeasuredTemp(Day0, Enumerable.Range(0, n + 10).Select(i => (double?)(i < 31 ? 12 : 11)).ToArray(), Days(n + 10, 4), 3, 1);
        var model = Enumerable.Range(0, n + 10).Select(i => (Day0.AddDays(i), 10.0, 5.0));
        var b = TempBias.From(model, measured);
        Assert.Equal((2, 1, -1), (Math.Round(b.Mean[0], 2), Math.Round(b.Mean[1], 2), Math.Round(b.Min[0], 2)));
        Assert.InRange(b.Mean[6], 1.3, 1.6); // luglio non ha misure: scarto medio
        var normals = b.Apply(Enumerable.Repeat(new MonthlyWeather(50, 10, 0, 9), 12).ToArray());
        Assert.Equal(new MonthlyWeather(50, 12, -1, 9), normals[0]);
        Assert.Same(TempBias.None, TempBias.From(model.Take(40), measured)); // troppo pochi giorni
    }

    [Fact]
    public void MeteoHub_KelvinInMinimaEMassimaDelGiornoSolare()
    {
        var from = new DateTime(2026, 12, 9, 23, 0, 0);
        string Val(int i) => $"{{\"ref\":\"{from.AddMinutes(30 * i):yyyy-MM-ddTHH:mm:ss}\",\"val\":{(i == 20 ? 300 : 273.15 + (i < 48 ? i % 10 : 30)).ToString(System.Globalization.CultureInfo.InvariantCulture)}}}";
        var json = "{\"data\":[{\"stat\":{\"lat\":43,\"lon\":13,\"details\":[{\"var\":\"B01019\",\"val\":\"Prova\"}]},\"prod\":[{\"trange\":\"254,0,0\",\"val\":["
            + string.Join(",", Enumerable.Range(0, 60).Select(Val)) + "]}]}]}";
        var hub = new Dictionary<string, RainArchiveNetwork.HubTemp>();
        RainArchiveNetwork.AddHubTemp(hub, Encoding.UTF8.GetBytes(json));
        var r = Assert.Single(RainArchiveNetwork.DailyTempFromHub(hub.Values, [new(2026, 12, 10), new(2026, 12, 11)]));
        var (day, t) = Assert.Single(r.Temp!); // l'11 ha solo 6 ore; il picco di 27 °C è una sola lettura
        Assert.Equal((new DateOnly(2026, 12, 10), 0, 9), (day, Math.Round(t.Min, 1), Math.Round(t.Max, 1)));
    }

    [Fact]
    public void Archivio_UnisceLeTemperature()
    {
        var a = new RainArchive(new(2017, 1, 1), [new("7", "S. Angelo", 43, 13, [1])]);
        var m = RainArchiveNetwork.Merge(a, [new DailyReport("S.ANGELO", 43, 13, [], Temp: new() { [Day0.AddDays(1)] = (2.04, 9), [Day0.AddDays(2)] = (4, 4) }, Elev: 350)], new(2026, 1, 1));
        var s = Assert.Single(m.Stations);
        Assert.Equal([null, 2.0], s.Min!);
        Assert.Equal((350, 1), (s.Elev, s.Rain.Count));
    }

    [Fact]
    public void Umbria_TemperatureConPiuSensoriEValoriMancanti()
    {
        var csv = "ID_STAZIONE,NOME_STAZIONE,LATITUDINE,LONGITUDINE,ANNO,MESE,GIORNO,AVGDAY,MINDAY,MAXDAY\n10,Uno,43.1,12.4,2026,01,05,3,-1.5,8\n10,Uno,43.1,12.4,2026,01,05,3,-9,8\n10,Uno,43.1,12.4,2026,01,06,NA,NA,NA\n10,Uno,43.1,12.4,2026,01,07,3,1,59.9\n";
        Assert.Equal([new KeyValuePair<DateOnly, (double, double)>(new(2026, 1, 5), (-1.5, 8))], Assert.Single(RainArchiveNetwork.ParseUmbriaTempCsv(csv)).Temp!);
    }
}
