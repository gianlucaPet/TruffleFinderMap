using TartufoMap.Pipeline;
using TartufoMap.Pipeline.Model;
using TartufoMap.Pipeline.Scoring;

namespace TartufoMap.Pipeline.Tests;

public class ScoringEngineTests
{
    private static readonly List<Species> AllSpecies = LoadSpecies();
    private static Species Sp(string id) => AllSpecies.Single(s => s.Id == id);

    private static List<Species> LoadSpecies()
    {
        var paths = Paths.Discover(null);
        return Json.Read<SpeciesFile>(paths.SpeciesFile).Species;
    }

    private static readonly MonthlyWeather[] Normals =
        Enumerable.Range(1, 12).Select(m => new MonthlyWeather(70, 12, 0, 10)).ToArray();

    /// <summary>Serie giornaliera sintetica: pioggia per mese (mm totali, distribuita ogni 'every' giorni).</summary>
    private static WeatherSeries Series(DateOnly from, DateOnly to, Func<int, double> monthlyRain, int every = 4, double tmean = 18, double tmin = 2)
    {
        var w = new WeatherSeries(Normals);
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            int rainyDays = (DateTime.DaysInMonth(d.Year, d.Month) + every - 1) / every;
            double rain = d.Day % every == 1 % every ? monthlyRain(d.Month) / rainyDays : 0;
            w.SetDay(d, new DailyWeather(rain, tmean, tmin, DataSource.Observed));
        }
        return w;
    }

    private static Comune Comune(double elevation = 300, params string[] known) => new()
    {
        Id = "000001", Name = "Test", Prov = "XX", Region = "Marche", Lat = 43, Lon = 13,
        Elevations = [elevation, elevation, elevation],
        KnownSpecies = known,
    };

    [Fact]
    public void Bianco_EstateSecca_PunteggioBasso_EstatePiovosa_Alto()
    {
        var from = new DateOnly(2026, 1, 1);
        var to = new DateOnly(2026, 12, 31);
        var dry = Series(from, to, m => m is >= 6 and <= 8 ? 5 : 80);
        var wet = Series(from, to, m => m is >= 6 and <= 8 ? 90 : 80);
        var c = Comune(250, "magnatum");

        var sDry = ScoringEngine.Score(c, Sp("magnatum"), dry, 2026, 11);
        var sWet = ScoringEngine.Score(c, Sp("magnatum"), wet, 2026, 11);

        Assert.True(sDry.InSeason);
        Assert.True(sWet.Score > 0.6, $"estate piovosa: {sWet.Score}");
        Assert.True(sDry.Score < 0.25, $"estate secca: {sDry.Score}");
    }

    [Fact]
    public void Bianchetto_AutunnoPiovoso_AltoAGennaio()
    {
        var w = Series(new DateOnly(2025, 6, 1), new DateOnly(2026, 2, 28), m => m is >= 9 and <= 12 ? 110 : 60, tmean: 7);
        var c = Comune(50, "borchii");

        var r = ScoringEngine.Score(c, Sp("borchii"), w, 2026, 1);

        Assert.True(r.Score > 0.7, $"bianchetto gennaio: {r.Score}");
        Assert.Equal(Reliability.High, r.Reliability);
    }

    [Fact]
    public void FuoriStagione_Zero()
    {
        var w = Series(new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), _ => 100);
        var r = ScoringEngine.Score(Comune(), Sp("magnatum"), w, 2026, 5);
        Assert.False(r.InSeason);
        Assert.Equal(0, r.Score);
    }

    [Fact]
    public void QuotaFuoriRange_HabitatNullo()
    {
        var h = ScoringEngine.Habitat(Comune(1500), Sp("magnatum"));
        Assert.Equal(0, h.Score);
    }

    [Fact]
    public void ZonaNota_HaHabitatPiuAlto()
    {
        var known = ScoringEngine.Habitat(Comune(300, "*"), Sp("magnatum"));
        var unknown = ScoringEngine.Habitat(Comune(300), Sp("magnatum"));
        Assert.True(known.Score > unknown.Score);
    }

    [Fact]
    public void MesiFuturi_SenzaDati_UsanoClimatologia_AffidabilitaBassa()
    {
        var w = new WeatherSeries(Normals);
        var r = ScoringEngine.Score(Comune(), Sp("magnatum"), w, 2027, 11);
        Assert.Equal(Reliability.Low, r.Reliability);
        Assert.All(r.Windows, x => Assert.Equal(DataSource.Climatology, x.Source));
    }

    [Fact]
    public void Aggregate_ContaGiorniSecchiConsecutivi()
    {
        var w = new WeatherSeries(Normals);
        var start = new DateOnly(2026, 7, 1);
        for (int i = 0; i < 31; i++)
            w.SetDay(start.AddDays(i), new DailyWeather(i is 0 or 30 ? 20 : 0, 25, 15, DataSource.Observed));

        var agg = w.Aggregate(start, new DateOnly(2026, 7, 31));

        Assert.Equal(29, agg.MaxDry);
        Assert.Equal(40, agg.Rain);
    }

    [Fact]
    public void Aggregate_MeseParziale_CompletaConStagionale()
    {
        var w = new WeatherSeries(Normals);
        var start = new DateOnly(2026, 12, 1);
        for (int i = 0; i < 10; i++)
            w.SetDay(start.AddDays(i), new DailyWeather(3, 5, 0, DataSource.Observed));
        w.SetSeasonal(2026, 12, new MonthlyWeather(31, 5, -3, 8));

        var agg = w.Aggregate(start, new DateOnly(2026, 12, 31));

        Assert.Equal(30 + 21, agg.Rain, 0);
        Assert.True(agg.SourceShare[DataSource.Seasonal] > 0.6);
    }
}
