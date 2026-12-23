using System.Net;
using TartufoMap.Pipeline.Sources;

namespace TartufoMap.Pipeline.Tests;

/// <summary>Open-Meteo a volte non risponde per qualche minuto: l'aggiornamento notturno deve andare avanti lo stesso.</summary>
public class OpenMeteoTests
{
    private const string Body = """{"daily":{"time":["2026-12-23"],"precipitation_sum_ecmwf_ifs":[7.5],"precipitation_sum_best_match":[4],"temperature_2m_mean_best_match":[5],"temperature_2m_min_best_match":[1]}}""";
    private static readonly DateOnly Day = new(2026, 12, 23);
    private static readonly List<Cell> Cells = [new("43.00_12.00", new GeoPoint(43, 12), [])];

    private sealed class Service : HttpMessageHandler
    {
        public Queue<HttpStatusCode?> Next = new();
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken c)
        {
            Calls++;
            // null = il servizio resta muto fino al tempo massimo
            var code = Next.Count > 0 ? Next.Dequeue() : HttpStatusCode.OK;
            if (code is null) throw new TaskCanceledException("tempo scaduto");
            return Task.FromResult(new HttpResponseMessage(code.Value) { Content = new StringContent(code == HttpStatusCode.OK ? Body : "guasto") });
        }
        public void Down(int times) { for (int i = 0; i < times; i++) Next.Enqueue(i % 2 == 0 ? null : HttpStatusCode.BadGateway); }
    }

    private static async Task With(Func<Service, WeatherStore, OpenMeteoClient, Task> test)
    {
        var root = Directory.CreateTempSubdirectory("tartufi").FullName;
        try
        {
            var service = new Service();
            var client = new OpenMeteoClient(new HttpClient(service), false, _ => { }, TimeSpan.Zero);
            await test(service, new WeatherStore(client, Paths.Discover(root), _ => { }), client);
        }
        finally { Directory.Delete(root, true); }
    }

    private static Task<List<List<DailyRow>>?> Forecast(WeatherStore s, OpenMeteoClient c, DateOnly today, List<Cell>? cells = null) =>
        s.OrLastAsync("forecast", cells ?? Cells, today, p => c.ForecastAsync(p, 14, 16), required: true);

    [Fact]
    public Task RispostaInattesa_StagionaleSaltata_NonFermaLAvvio() => With(async (_, store, client) =>
        // la risposta ha solo i dati giornalieri: mancano i mesi
        Assert.Null(await store.OrLastAsync("seasonal", Cells, Day, client.SeasonalAsync)));

    [Theory]
    [InlineData("8,null", 28, 8.0, 4.0)] // l'ultimo giorno ECMWF non c'è: vale il modello automatico
    [InlineData("null,8", 5, 4.0, 8.0)]  // giorni mancanti in mezzo
    public void Previsione_PioggiaDiEcmwf_TemperatureDelModelloAutomatico(string tail, int before, double first, double last)
    {
        int n = 30;
        string Rep(string v, int k) => string.Join(",", Enumerable.Repeat(v, k));
        var ecmwf = Rep("null", n - before - 2) + (n - before - 2 > 0 ? "," : "") + Rep("8", before) + "," + tail;
        var days = string.Join(",", Enumerable.Range(0, n).Select(i => $"\"{Day.AddDays(i):yyyy-MM-dd}\""));
        var json = $$"""{"daily":{"time":[{{days}}],"precipitation_sum_ecmwf_ifs":[{{ecmwf}}],"precipitation_sum_best_match":[{{Rep("4", n)}}],"temperature_2m_mean_best_match":[{{Rep("5", n)}}],"temperature_2m_min_best_match":[{{Rep("1", n)}}] } }""";
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var rows = OpenMeteoClient.ParseForecast(doc)[0];
        Assert.Equal(first, rows[^2].Rain);
        Assert.Equal(last, rows[^1].Rain);
        Assert.Equal((5.0, 1.0), (rows[^1].TMean, rows[^1].TMin));
    }

    [Fact]
    public Task ServizioMutoPerPoco_Riprova() => With(async (service, store, client) =>
    {
        service.Down(3);
        Assert.Equal(7.5, (await Forecast(store, client, Day))![0][0].Rain);
        Assert.Equal(4, service.Calls);
    });

    [Fact]
    public Task ServizioFermo_UsaLUltimaPrevisione_MaSoloSeRecenteEDegliStessiPunti() => With(async (service, store, client) =>
    {
        service.Down(4);
        await Assert.ThrowsAsync<HttpRequestException>(() => Forecast(store, client, Day)); // mai scaricata: meglio fermarsi
        Assert.NotNull(await Forecast(store, client, Day));
        service.Down(12);
        Assert.Equal(7.5, (await Forecast(store, client, Day.AddDays(3)))![0][0].Rain);
        await Assert.ThrowsAsync<HttpRequestException>(() => Forecast(store, client, Day.AddDays(4)));
        await Assert.ThrowsAsync<HttpRequestException>(() => Forecast(store, client, Day, [new("43.25_12.00", new GeoPoint(43.2, 12), [])]));
    });

    [Fact]
    public Task StoricoVuotoEServizioFermo_SiFerma_InveceDiPubblicareLeMedie() => With(async (service, store, _) =>
    {
        service.Down(40);
        var c = new TartufoMap.Pipeline.Model.Comune { Id = "1", Name = "Prova", Prov = "PG", Region = "Umbria", Lat = 43, Lon = 12, Elevations = [300] };
        await Assert.ThrowsAsync<HttpRequestException>(() => store.BuildAsync([c], Day, Day.AddYears(-2)));
    });
}
