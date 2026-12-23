using TartufoMap.Pipeline.Model;
using System.Text;
using TartufoMap.Pipeline.Sources;

namespace TartufoMap.Pipeline.Tests;

public class RainArchiveTests
{
    private static readonly DateOnly D10 = new(2026, 12, 10);

    /// <summary>Risposta di Meteo-Hub con un valore ogni 15 minuti nei giorni UTC dati.</summary>
    private static byte[] Hub(string name, DateTime from, int count, Func<DateTime, double> mm) => Encoding.UTF8.GetBytes(
        $$"""{"descr":{},"data":[{"stat":{"lat":43.5,"lon":13.1,"net":"dpcn-marche","details":[{"var":"B01019","val":"{{name}}"}]},"prod":[{"var":"B13011","lev":"1,0,0,0","trange":"1,0,900","val":[{{string.Join(",", Enumerable.Range(0, count).Select(i => from.AddMinutes(15 * i)).Select(t => FormattableString.Invariant($"{{\"val\":{mm(t)},\"ref\":\"{t:yyyy-MM-ddTHH:mm:ss}\",\"rel\":1}}")))}}]}]}]}""");

    [Fact]
    public void MeteoHub_SommaIlGiornoSolare_ConLOraDiFineIntervallo()
    {
        var all = new Dictionary<string, RainArchiveNetwork.HubStation>();
        // giorno solare 10/12 = intervalli che finiscono dopo le 23 UTC del 9 e fino alle 23 UTC del 10 compresi
        double Mm(DateTime t) => t == new DateTime(2026, 12, 9, 23, 0, 0) ? 50 : t == new DateTime(2026, 12, 9, 23, 15, 0) ? 1 : t == new DateTime(2026, 12, 10, 23, 0, 0) ? 2 : t == new DateTime(2026, 12, 10, 23, 15, 0) ? 70 : 0;
        RainArchiveNetwork.AddHub(all, Hub("Prova", new(2026, 12, 9), 96, Mm));
        RainArchiveNetwork.AddHub(all, Hub("Prova", new(2026, 12, 10), 96, Mm));
        RainArchiveNetwork.AddHub(all, Hub("Prova", new(2026, 12, 10), 96, Mm)); // un doppione non raddoppia la pioggia
        var r = Assert.Single(RainArchiveNetwork.DailyFromHub(all.Values, [D10]));
        Assert.Equal(3, r.Rain[D10]);
        Assert.Single(r.Rain);
    }

    [Fact]
    public void MeteoHub_GiornoIncompleto_NonVale()
    {
        var all = new Dictionary<string, RainArchiveNetwork.HubStation>();
        RainArchiveNetwork.AddHub(all, Hub("Prova", new(2026, 12, 9, 23, 15, 0), 80, _ => 1));
        Assert.Empty(RainArchiveNetwork.DailyFromHub(all.Values, [D10]));
    }

    [Fact]
    public void Archivio_AggiungeGiorniStazioniESostituisceSenzaToccareIlRestoNeOggi()
    {
        var a = new RainArchive(new(2026, 12, 8), [new("7", "S. Angelo", 43, 13, [1, null])]);
        var m = RainArchiveNetwork.Merge(a, [
            new DailyReport("S.ANGELO", 43, 13, new() { [new(2026, 12, 9)] = 4.04, [D10] = 9 }),
            new DailyReport("Nuova", 43.2, 13, new() { [new(2026, 12, 9)] = 5, [new(2026, 12, 1)] = 3 })], D10);
        Assert.Equal([1, 4], m.Stations[0].Rain);
        Assert.Equal([null, 5], m.Stations.Single(s => s.Name == "Nuova").Rain);
        Assert.Equal([1, null], a.Stations[0].Rain); // l'originale non cambia
    }

    [Fact]
    public void Archivio_NomeCambiato_SiRiconosceDallaPosizione()
    {
        var a = new RainArchive(D10, [new("1", "Ponte Nuovo di Torgiano", 43, 12.4, [1]), new("2", "Orvieto Scalo", 42.7, 12.1, [1])]);
        DailyReport R(string n, double lat, double lon, double mm) => new(n, lat, lon, new() { [new(2026, 12, 11)] = mm });
        var m = RainArchiveNetwork.Merge(a, [R("Ponte Nuovo di Torg.", 43.003, 12.4, 5), R("Orvieto Scalo", 42.7, 12.1, 6), R("Ponte Adunata", 42.704, 12.1, 7)], new(2026, 12, 20));
        Assert.Equal(3, m.Stations.Count);
        Assert.Equal([1, 5], m.Stations[0].Rain);
        Assert.Equal([1, 6], m.Stations[1].Rain); // vicina a Ponte Adunata, ma c'è già con il suo nome
    }

    private sealed class Site(System.Net.HttpStatusCode code, string body = "") : HttpMessageHandler
    {
        public int Backups;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken c)
        {
            bool backup = r.RequestUri!.Host == "sito.test";
            if (backup) Backups++;
            // Meteo-Hub risponde con un formato inatteso: non deve fermare la raccolta
            return Task.FromResult(new HttpResponseMessage(backup ? code : System.Net.HttpStatusCode.OK) { Content = new StringContent(backup ? body : "{}") });
        }
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.OK, """{"start":"2026-12-10","stations":[{"id":"1","name":"a","lat":43,"lon":13,"rain":[4,5]}]}""", false, 1)]
    [InlineData(System.Net.HttpStatusCode.NotFound, "", false, 1)]
    [InlineData(System.Net.HttpStatusCode.ServiceUnavailable, "", true, 4)]
    [InlineData(System.Net.HttpStatusCode.OK, "<html>", true, 4)]
    public async Task CachePersa_CopiaPubblicataIlleggibile_NonSiSovrascrive(System.Net.HttpStatusCode code, string body, bool stops, int requests)
    {
        var root = Directory.CreateTempSubdirectory("tartufi").FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "TartufoMap.slnx"), "");
            var paths = Paths.Discover(root);
            var site = new Site(code, body);
            var net = new RainArchiveNetwork(new HttpClient(site), "prova", "Prova", backupUrl: "https://sito.test/prova.json", credit: "fonte", pause: TimeSpan.Zero);
            var published = Path.Combine(paths.WebDataDir, "misure", "prova.json");
            if (stops)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => net.LoadAsync(paths, new(2026, 12, 20), _ => { }));
                Assert.False(File.Exists(published));
            }
            else
            {
                var a = await net.LoadAsync(paths, new(2026, 12, 20), _ => { });
                Assert.Equal(body == "" ? 0 : 1, a.Stations.Count);
                Assert.Equal("fonte", Json.Read<RainArchive>(published).Source);
            }
            Assert.Equal(requests, site.Backups);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Umbria_LeggeVirgoletteDoppioniEValoriImpossibili()
    {
        var csv = "\uFEFF\"ID_STAZIONE\",\"NOME_STAZIONE\",\"COMUNE\",\"LATITUDINE\",\"LONGITUDINE\",\"ANNO\",\"MESE\",\"GIORNO\",\"CUMDAY\"\r\n" +
            "10,\"Ponte, nuovo\",\"PERUGIA\",43.1,12.4,2026,1,5,3.2\r\n10,\"Ponte, nuovo\",\"PERUGIA\",43.1,12.4,2026,1,5,3.2\r\n" +
            "10,\"Ponte, nuovo\",\"PERUGIA\",43.1,12.4,2026,1,6,7062.8\r\n10,\"Ponte, nuovo\",\"PERUGIA\",43.1,12.4,2026,1,7,\r\n";
        var r = Assert.Single(RainArchiveNetwork.ParseUmbriaCsv(csv));
        Assert.Equal(("10", "Ponte, nuovo", 43.1), (r.Id, r.Name, r.Lat));
        Assert.Equal([new KeyValuePair<DateOnly, double>(new(2026, 1, 5), 3.2)], r.Rain);
    }

    [Fact]
    public void Reti_SoloQuelleConStazioni()
    {
        var r = new RainStations([], Paths.Discover(null), _ => { });
        r.Set([(new RainStation("a", "a", 43, 11), Enumerable.Repeat((double?)1, 40).ToArray())]);
        Assert.Equal("prova", r.At(43, 11)!.Label);
        Assert.Equal(["prova"], r.Labels);
    }

    [Theory]
    [InlineData("0.4", 0.2, 5.0)] // due tipologie e scatti da 0,4: la pioggia è contata due volte
    [InlineData("0.2", 0.2, 10.0)] // c'è uno scatto da 0,2: valori giusti, il doppione non conta
    public void Umbria_DueTipologieDiSensore_DimezzaSoloSeRaddoppiata(string small, double expected, double other)
    {
        string Row(string type, int day, string mm) => $"7,{type},9,Ficulle,42.8,12.1,2026,1,{day},{mm}";
        var csv = string.Join("\n", "ID_SENSORE_DETTAGLIO,ID_TIPOLOGIA_SENSORE,ID_STAZIONE,NOME_STAZIONE,LATITUDINE,LONGITUDINE,ANNO,MESE,GIORNO,CUMDAY",
            Row("20104", 1, small), Row("20206", 1, small), Row("20104", 2, "10"), Row("20206", 2, "10"), Row("20104", 3, "0"), Row("20206", 3, "0"));
        var rain = Assert.Single(RainArchiveNetwork.ParseUmbriaCsv(csv)).Rain;
        Assert.Equal((expected, other, 0.0), (rain[new(2026, 1, 1)], rain[new(2026, 1, 2)], rain[new(2026, 1, 3)]));
    }

    [Fact]
    public void Umbria_StoricoNelRepo_NessunaStazioneRaddoppiata()
    {
        var a = Json.Read<RainArchive>(Path.Combine(Paths.Discover(null).StaticDir, "pioggia", "umbria.json"));
        foreach (var s in a.Stations.Where(s => s.Rain.Count(v => v > 0) > 100))
            Assert.True(s.Rain.Where(v => v > 0).Min() < 0.35, s.Name);
    }

    [Fact]
    public void PosizioniCorrette_SpostaSoloLaStazioneGiustaEVicina()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, """[{"name":"Ponte Buggianino","lat":42.84,"lon":12.92,"elev":414},{"name":"Prodo","lat":42.7,"lon":12.2,"elev":411}]""");
            var a = new RainArchive(D10, [new("1", "PONTE BUGGIANINO", 42.84, 12.94, []), new("2", "Prodo", 43.5, 12.2, []), new("3", "Altra", 42.84, 12.94, [])]);
            var p = RainArchiveNetwork.Place(a, file).Stations;
            Assert.Equal((12.92, 414.0), (p[0].Lon, p[0].Elev!.Value));
            Assert.Equal(a.Stations.Skip(1), p.Skip(1)); // un omonimo lontano e le altre restano dove sono
        }
        finally { File.Delete(file); }
    }
}
