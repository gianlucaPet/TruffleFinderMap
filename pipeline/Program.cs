using System.Globalization;
using TartufoMap.Pipeline;
using TartufoMap.Pipeline.Geo;
using TartufoMap.Pipeline.Model;
using TartufoMap.Pipeline.Output;
using TartufoMap.Pipeline.Sources;

// Uso:
//   dotnet run --project pipeline -- prepare        prepara i comuni (confini, quote) — una volta
//   dotnet run --project pipeline -- landcover      copertura del suolo per comune (carte regionali) — una volta
//   dotnet run --project pipeline -- soil           terreno per comune (carte geologiche/pedologiche) — una volta
//   dotnet run --project pipeline -- grid           griglia di celle ~1 km con terreno, bosco, esposizione, acqua — una volta
//   dotnet run --project pipeline -- run            aggiornamento giornaliero (meteo + punteggi + JSON)
// Opzioni: --wait (aspetta se si supera il limite orario Open-Meteo), --today=AAAA-MM-GG, --root=cartella

var command = args.FirstOrDefault(a => !a.StartsWith("--")) ?? "run";
string? Opt(string name) => args.FirstOrDefault(a => a.StartsWith($"--{name}="))?.Split('=', 2)[1];
bool wait = args.Contains("--wait");

void Log(string msg) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {msg}");

var paths = Paths.Discover(Opt("root"));
var today = Opt("today") is { } t ? DateOnly.Parse(t, CultureInfo.InvariantCulture) : DateOnly.FromDateTime(DateTime.Now);

using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
http.DefaultRequestHeaders.UserAgent.ParseAdd("TartufoMap/0.1");
var client = new OpenMeteoClient(http, wait, Log);

switch (command)
{
    case "prepare":
        await new ComuniPreparer(new OpenTopoDataClient(http, Log), Log).RunAsync(paths);
        break;

    case "landcover":
        await new LandCoverPreparer(http, Log).RunAsync(paths);
        break;

    case "grid":
        await new GridPreparer(Log).RunAsync(paths);
        break;

    case "soil":
        new SoilPreparer(Log).Run(paths);
        break;

    case "run":
    {
        if (!File.Exists(paths.ComuniFile))
        {
            Log("comuni.json non trovato: eseguo prima 'prepare'.");
            await new ComuniPreparer(new OpenTopoDataClient(http, Log), Log).RunAsync(paths);
        }

        var comuni = Json.Read<List<Comune>>(paths.ComuniFile);
        ComuniPreparer.RefreshKnownAreas(paths, comuni, Log);
        var species = Json.Read<SpeciesFile>(paths.SpeciesFile).Species;

        const int monthsBack = 12, monthsAhead = 6;
        // Le finestre meteo arrivano fino a ~7 mesi prima dell'inizio stagione: 20 mesi di storico bastano.
        var current = new DateOnly(today.Year, today.Month, 1);
        var obsStart = current.AddMonths(-(monthsBack + 8));

        var weather = await new WeatherStore(client, paths, Log).BuildAsync(comuni, today, obsStart);
        new OutputWriter(paths, Log).Write(comuni, species, weather, today, obsStart, monthsBack, monthsAhead, client.UnitsUsed);
        Log($"Fatto. Chiamate Open-Meteo pesate in questo avvio: {client.UnitsUsed:0}");
        break;
    }

    default:
        Console.Error.WriteLine($"Comando sconosciuto: {command}. Usa 'prepare', 'landcover', 'soil' o 'run'.");
        return 1;
}
return 0;
