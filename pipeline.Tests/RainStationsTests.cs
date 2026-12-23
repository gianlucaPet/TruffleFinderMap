using System.Text;
using TartufoMap.Pipeline.Model;
using TartufoMap.Pipeline.Sources;

namespace TartufoMap.Pipeline.Tests;

public class RainStationsTests
{
    private static readonly DateOnly Day0 = RainStations.FirstDay;

    private static RainStations Store(params (string Id, double Lat, double Lon, double?[] Rain)[] s)
    {
        var r = new RainStations([], Paths.Discover(null), _ => { });
        r.Set(s.Select(x => (new RainStation(x.Id, x.Id, x.Lat, x.Lon), x.Rain)));
        return r;
    }

    private static double?[] Days(int n, double mm) => Enumerable.Repeat((double?)mm, n).ToArray();

    [Fact]
    public void StessaStazioneInDueReti_SiUnisce_NellaStessaReteRestaDistinta()
    {
        (RainStation S, string Net, double?[] V)[] all =
        [
            (new("a", "Montedoglio", 43.60, 12.05), "toscana", [9, null, 3]),
            (new("b", "MONTEDOGLIO", 43.601, 12.05), "umbria", [1, 2]),
            (new("c", "Montedoglio", 43.70, 12.05), "umbria", [5]),
            (new("d", "Roccastrada", 43.00, 11.16), "toscana", [1]),
            (new("e", "Roccastrada", 43.005, 11.16), "toscana", [2]),
        ];
        var r = RainStations.MergeTwins(all, x => x.S, x => x.Net, x => x.V.Count(v => v is not null), (a, b) => a with { V = RainStations.Fill(a.V, b.V) });
        Assert.Equal(["a", "c", "d", "e"], r.Select(x => x.S.Id).Order());
        Assert.Equal([9, 2, 3], r.Single(x => x.S.Id == "a").V);
    }
    [Fact]
    public void Sir_LeggeStazioniAttiveEPioggia_ScartandoMancantiEAssurdi()
    {
        var list = SirToscanaSource.ParseStations(Encoding.UTF8.GetBytes("""
            {"features":[
              {"geometry":{"coordinates":[11.5,43.2]},"properties":{"Codice":"A","Nome":"Attiva","Consistenza":{"PLUVIOMETRIA - Aggregazione a 24 ore (0-24)":{"Anni":[["2025","2026"]]}}}},
              {"geometry":{"coordinates":[11.6,43.3]},"properties":{"Codice":"B","Nome":"Chiusa","Consistenza":{"PLUVIOMETRIA - Aggregazione a 24 ore (0-24)":{"Anni":[["2001"]]}}}},
              {"geometry":{"coordinates":[11.7,43.4]},"properties":{"Codice":"C","Nome":"Solo falda","Consistenza":{"FREATIMETRIA - Livello medio giornaliero":{"Anni":[["2026"]]}}}},
              {"geometry":{"coordinates":[11.8,43.5]},"properties":{"Codice":"D","Nome":"Vuota","Consistenza":[]}}]}
            """), 2026);
        Assert.Equal(new RainStation("A", "Attiva", 43.2, 11.5), Assert.Single(list));

        var rain = SirToscanaSource.ParseRain(Encoding.UTF8.GetBytes("""
            {"properties":{"SerieDati":[
              {"Data":"2026-12-18 00:00:00","Valore":"32.1","TipoValore":"P"},
              {"Data":"2026-12-19 00:00:00","Valore":null,"TipoValore":"@"},
              {"Data":"2026-12-20 00:00:00","Valore":"9999","TipoValore":"N"},
              {"Data":"2026-12-21 00:00:00","Valore":"0.0","TipoValore":"P"}]}}
            """));
        Assert.Equal(2, rain.Count);
        Assert.Equal(32.1, rain[new DateOnly(2026, 12, 18)]);
        Assert.Equal(0, rain[new DateOnly(2026, 12, 21)]);
    }

    [Fact]
    public void Pioggia_PesaDiPiuLaStazioneVicina_EUsaLeAltreSeManca()
    {
        // a 1,1 e 3,3 km dal punto
        var s = Store(("vicina", 43.01, 11, [10, null, null, 1, 1]), ("lontana", 43.03, 11, [0, 5, null, 1, 1]));
        var r = s.At(43, 11)!;
        Assert.Equal(7.4, r.Rain[0]!.Value, 1);    // pesi 1/(1,1²+4) e 1/(3,3²+4): 74% e 26%
        Assert.Equal(5, r.Rain[1]);
        Assert.Null(r.On(Day0.AddDays(2)));        // nessun dato: resta la stima dei modelli
        Assert.Null(r.On(Day0.AddDays(99)));
        Assert.Null(r.On(Day0.AddDays(-1)));
        Assert.Equal(1.1, r.NearestKm);
    }

    [Fact]
    public void Pioggia_NessunaStazioneVicina_NessunaMisura()
    {
        var s = Store(("lontana", 43.12, 11, Days(3, 5))); // 13 km
        Assert.Null(s.At(43, 11));
        // la vicina non ha il dato quel giorno: una sola stazione a 13 km non basta
        Assert.Null(Store(("vicina", 43.01, 11, [1, null, 1]), ("lontana", 43.12, 11, [1, 8, 1])).At(43, 11)!.Rain[1]);
    }

    [Fact]
    public void PluviometroIntasato_IlMeseVieneScartato()
    {
        double?[] ok = Days(31, 3), zero = Days(31, 0);
        var r = Store(("rotta", 43, 11, zero), ("a", 43.02, 11, ok), ("b", 43.03, 11, [.. ok]), ("c", 43.04, 11, [.. ok])).At(43, 11)!;
        Assert.All(r.Rain, v => Assert.Equal(3, v)); // conta solo chi funziona, anche se la rotta è la più vicina
        Assert.Equal((3, 2.2), (r.Stations, r.NearestKm)); // e la scheda non cita quella rotta
        // mese secco per tutti: lo zero è vero e resta
        double?[] dry = Days(31, 0.3);
        Assert.InRange(Store(("a", 43, 11, Days(31, 0)), ("b", 43.02, 11, dry), ("c", 43.03, 11, [.. dry]), ("d", 43.04, 11, [.. dry])).At(43, 11)!.Rain[0]!.Value, 0, 0.1);
    }

    [Fact]
    public void PluviometroCheSegnaMenoDelSolito_SiTolgonoSoloIMesiGuasti()
    {
        // 4 anni: "strana" misura sempre metà delle vicine, "guasta" dall'ultimo anno segna il 40%
        int n = 4 * 365, y3 = 3 * 365;
        double?[] ok = Days(n, 3), half = Days(n, 1.8), broken = Enumerable.Range(0, n).Select(i => (double?)(i < y3 ? 3 : 1.2)).ToArray();
        var s = Store(("guasta", 43, 11, broken), ("strana", 43.2, 11.2, half), ("a", 43.02, 11, ok), ("b", 43.03, 11, [.. ok]), ("c", 43.04, 11, [.. ok]),
            ("d", 43.18, 11.2, [.. ok]), ("e", 43.17, 11.2, [.. ok]), ("f", 43.16, 11.2, [.. ok]));
        Assert.Equal(3, s.At(43, 11)!.Rain[n - 40]);                    // conta solo chi funziona
        Assert.InRange(s.At(43.2, 11.2)!.Rain[n - 40]!.Value, 1.8, 2.9); // la differenza abituale resta
    }

    [Fact]
    public void PluviometroFermoNelMeseInCorso_SiVedeSubito()
    {
        // gennaio buono, poi febbraio appena iniziato: la "ferma" si blocca da 10 giorni
        double?[] ok = Days(43, 3), stuck = [.. Days(33, 3), .. Days(10, 0)];
        var s = Store(("Ferma S.", 43, 11, stuck), ("a", 43.02, 11, ok), ("b", 43.03, 11, [.. ok]), ("c", 43.04, 11, [.. ok]));
        Assert.Equal(["FERMAS"], s.Suspects);
        Assert.All(s.At(43, 11)!.Rain, v => Assert.Equal(3, v));
        // se è asciutto per tutti nessuno è guasto
        double?[] dry = [.. Days(33, 3), .. Days(10, 0.2)];
        Assert.Empty(Store(("ferma", 43, 11, stuck), ("a", 43.02, 11, dry), ("b", 43.03, 11, [.. dry]), ("c", 43.04, 11, [.. dry])).Suspects);
    }

    [Fact]
    public void PiccoImpossibileDiUnGiorno_VieneScartato()
    {
        double?[] calm = Days(31, 2), spike = Days(31, 2), storm = Days(31, 2);
        spike[10] = 160;
        storm[20] = 130;
        var r = Store(("picco", 43, 11, spike), ("a", 43.02, 11, storm), ("b", 43.03, 11, [.. storm]), ("c", 43.04, 11, [.. storm]), ("d", 43.05, 11, calm)).At(43, 11)!;
        Assert.Equal(2, r.Rain[10]);          // solo una stazione segna 160 mm: è un errore
        Assert.True(r.Rain[20] > 50);         // un nubifragio visto da più stazioni resta
    }

    /// <summary>Rete finta: alcune stazioni rispondono sempre con un errore.</summary>
    private sealed class FakeSource(int n, Func<int, Exception?> error) : IRainStationSource
    {
        public List<string> Asked { get; } = [];
        public string Key => "finta";
        public string Label => "finta";
        public int ListErrors { get; set; }
        public Task<List<RainStation>> StationsAsync(int year) => ListErrors-- > 0 ? Task.FromException<List<RainStation>>(new TaskCanceledException("lento")) :
            Task.FromResult(Enumerable.Range(0, n).Select(i => new RainStation($"S{i:000}", $"S{i:000}", 43 + i * 0.001, 11)).ToList());
        public Task<Dictionary<DateOnly, double>> RainAsync(RainStation s)
        {
            Asked.Add(s.Id);
            return error(int.Parse(s.Id[1..])) is { } e ? Task.FromException<Dictionary<DateOnly, double>>(e)
                : Task.FromResult(new Dictionary<DateOnly, double> { [Day0] = 5, [new DateOnly(2026, 1, 9)] = 7 });
        }
    }

    [Fact]
    public async Task Scaricamento_ErroriEFileRovinati_NonBloccanoLeAltre()
    {
        var root = Directory.CreateTempSubdirectory("tartufi").FullName;
        try
        {
            var paths = Paths.Discover(root);
            var today = new DateOnly(2026, 1, 10);
            // 6 stazioni con dati illeggibili: le altre si scaricano lo stesso
            // elenco lento: i primi 2 tentativi scadono, il terzo riesce
            var src = new FakeSource(10, i => i < 6 ? new System.Text.Json.JsonException("rotta") : null) { ListErrors = 2 };
            var r = new RainStations([src], paths, _ => { }, TimeSpan.Zero);
            await r.LoadAsync(today);
            Assert.Equal((10, 4), (src.Asked.Count, r.Count));
            // stesso giorno: nessuna nuova richiesta; un file scritto a metà si riscarica
            var file = Path.Combine(paths.CacheDir, "stations", "finta", "rain", "S009.json");
            File.WriteAllText(file, "{\"start\":\"2017-0");
            src.Asked.Clear();
            await new RainStations([src], paths, _ => { }, TimeSpan.Zero).LoadAsync(today);
            Assert.Equal(["S009"], src.Asked);
            // servizio fermo: dopo 5 errori si ferma e usa la cache
            var down = new FakeSource(10, _ => new HttpRequestException("giù"));
            var d = new RainStations([down], paths, _ => { }, TimeSpan.Zero);
            await d.LoadAsync(today.AddDays(1));
            Assert.Equal((5, 4), (down.Asked.Count, d.Count));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Finestra_ContaIGiorniConPioggiaMisurata()
    {
        var w = new TartufoMap.Pipeline.Scoring.WeatherSeries(Enumerable.Repeat(new MonthlyWeather(70, 12, 1, 10), 12).ToArray());
        for (int i = 0; i < 30; i++) w.SetDay(new DateOnly(2026, 6, 1).AddDays(i), new DailyWeather(1, 20, 10, DataSource.Observed, RainMeasured: i < 12));
        Assert.Equal(0.4, w.Month(2026, 6).RainMeasured);
        Assert.Equal(0.4, w.Shifted((2, 2)).Month(2026, 6).RainMeasured);
        Assert.Equal(0, w.Month(2026, 7).RainMeasured);
    }

    [Fact]
    public void Normali_PioggiaDelleStazioni_TemperatureInvariate()
    {
        var normals = Enumerable.Range(1, 12).Select(_ => new MonthlyWeather(70, 12, 1, 10)).ToArray();
        int days = new DateOnly(2024, 12, 31).DayNumber - Day0.DayNumber + 1;
        var n = WeatherStore.WithMeasuredRain(normals, new MeasuredRain(Day0, Days(days, 2), 4, 1, ""));
        Assert.Equal(62, n[0].Rain);
        Assert.Equal(0, n[0].MaxDry);
        Assert.Equal((12, 1), (n[0].TMean, n[0].TMinAbs));
        // meno di 5 anni: resta la climatologia
        Assert.Equal(70, WeatherStore.WithMeasuredRain(normals, new MeasuredRain(Day0, Days(800, 2), 4, 1, ""))[0].Rain);
    }

    [Theory]
    [InlineData(0.35, 0.9, true)]  // non misura la neve
    [InlineData(0.35, 0.9, false, 24)] // due inverni non bastano
    [InlineData(0.5, 0.5, false)]  // posto sempre più asciutto delle vicine
    [InlineData(0.8, 1.5, false)]  // d'inverno segna quasi come le vicine
    public void PluviometroCheNonMisuraLaNeve_PerdeSoloLInverno(double winter, double summer, bool drops, int n = 36)
    {
        double?[] around = Enumerable.Repeat((double?)100, n).ToArray();
        var own = Enumerable.Range(0, n).Select(m => (double?)(100 * (m % 12 + 1 is >= 11 or <= 4 ? winter : summer))).ToArray();
        Assert.Equal(drops ? [0, 1, 2, 3, 10, 11, 12, 13, 14, 15, 22, 23, 24, 25, 26, 27, 34, 35] : [], RainStations.SnowMonths(own, around));
    }

    [Theory]
    [InlineData(1, true)]   // a gennaio non si usa, neanche per la pioggia in diretta
    [InlineData(8, false)]  // ad agosto è una stazione come le altre
    public void PluviometroCheNonMisuraLaNeve_SospettoSoloDInverno(int lastMonth, bool suspect)
    {
        var end = new DateOnly(2021, lastMonth, 28);
        double?[] Rain(double winter) => Enumerable.Range(0, end.DayNumber - RainStations.FirstDay.DayNumber + 1)
            .Select(i => (double?)(RainStations.FirstDay.AddDays(i).Month is >= 11 or <= 4 ? 4 * winter : 4)).ToArray();
        var s = new RainStations([], Paths.Discover(null), _ => { });
        s.Set(Enumerable.Range(0, 8).Select(k => (new RainStation($"{k}", k == 0 ? "Crinale" : $"Valle {k}", 43 + 0.03 * k, 12), Rain(k == 0 ? 0.35 : 1))));
        Assert.Equal(suspect, s.Suspects.Contains("CRINALE"));
        Assert.DoesNotContain("VALLE1", s.Suspects);
        // la pioggia del punto resta quella delle vicine: 4 mm al giorno anche d'inverno
        Assert.Equal(4, s.At(43, 12)!.On(new(2020, 1, 15)));
    }
}
