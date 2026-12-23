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
//   dotnet run --project pipeline -- chimica        calcare e pH dei suoli toscani — una volta
//   dotnet run --project pipeline -- alberi         tipi di alberi dei boschi (Carta della Natura, ISPRA) — una volta
//   dotnet run --project pipeline -- run            aggiornamento giornaliero (meteo + punteggi + JSON)
// Opzioni: --wait (aspetta se si supera il limite orario Open-Meteo), --today=AAAA-MM-GG, --root=cartella

var command = args.FirstOrDefault(a => !a.StartsWith("--")) ?? "run";
string? Opt(string name) => args.FirstOrDefault(a => a.StartsWith($"--{name}="))?.Split('=', 2)[1];
bool wait = args.Contains("--wait");

void Log(string msg) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {msg}");

var paths = Paths.Discover(Opt("root"));
var today = Opt("today") is { } t ? DateOnly.Parse(t, CultureInfo.InvariantCulture) : DateOnly.FromDateTime(DateTime.Now);

using var http = new HttpClient(new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All }) { Timeout = TimeSpan.FromMinutes(3) };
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

    case "chimica":
        new SoilChemistry(Log).Run(paths);
        break;

    case "alberi":
        await new TreePreparer(http, Log).RunAsync(paths);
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
        // Le finestre meteo arrivano fino a 9 mesi prima del mese guardato (nero pregiato a marzo), più 2 mesi perché l'acqua nel terreno si assesti.
        var current = new DateOnly(today.Year, today.Month, 1);
        var obsStart = current.AddMonths(-(monthsBack + 11));

        // Client a parte: le risposte dei servizi regionali sono grandi e si scaricano compresse.
        using var gzip = new HttpClient(new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All }) { Timeout = TimeSpan.FromMinutes(2) };
        gzip.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible)");
        // Umbria e Marche: storico nel repo, giorni nuovi da Meteo-Hub, archivio pubblicato con il sito
        const string published = "https://gianlucapet.github.io/TruffleFinderMap/data/misure/";
        const string umbriaCsv = "https://dati.regione.umbria.it/dataset/8d60fe37-7ec1-412a-abf0-25c03caaf270/resource/dc8a39db-1d1c-4b14-8e7d-ede0adc1022c/download/rilevazioni_precipitazioni_anno_corrente_dati_giornalieri.csv";
        const string umbriaTempCsv = "https://dati.regione.umbria.it/dataset/a3d669b1-6b40-4133-ae4d-2cbbd6376a72/resource/b5784219-a065-4178-8910-dad0e68bc21b/download/rilevazioni_temperatura_aria_anno_corrente_dati_giornalieri.csv";
        const string umbriaCredit = "Pioggia e temperature misurate in Umbria: Regione Umbria – Servizio Idrografico, open data e Meteo-Hub (Agenzia ItaliaMeteo), CC BY 4.0 (https://creativecommons.org/licenses/by/4.0/deed.it). Dati rielaborati.";
        var marcheCredit = $"Pioggia e temperature misurate nelle Marche: dati della Protezione Civile della Regione Marche – Centro Funzionale (annali idrologici e SIRMIP on-line, licenza LPRM, http://app.protezionecivile.marche.it/volowebplus/lprm.php) e Meteo-Hub (Agenzia ItaliaMeteo, CC BY 4.0). Dati modificati il {today:dd/MM/yyyy}: valori giornalieri e media delle stazioni vicine a ogni comune. Posizione della stazione Gallo: © OpenStreetMap contributors (ODbL).";
        var umbria = new RainArchiveNetwork(gzip, "umbria", "Servizio Idrografico della Regione Umbria", umbriaCsv, umbriaTempCsv, published + "umbria.json", umbriaCredit);
        var marche = new RainArchiveNetwork(gzip, "marche", "Protezione Civile della Regione Marche", backupUrl: published + "marche.json", credit: marcheCredit);
        var toscana = new SirToscanaSource(gzip);
        var thermometers = new TempStations(paths, Log, [(new SirToscanaSource(gzip, SirToscanaSource.Kind.TMin, toscana), new SirToscanaSource(gzip, SirToscanaSource.Kind.TMax, toscana))]);
        var gridFile = Path.Combine(paths.StaticDir, "grid.json");
        var grid = File.Exists(gridFile) ? Json.Read<GridFile>(gridFile) : null;
        var stations = new RainStations([toscana], paths, Log, archives: [umbria, marche]);

        var weather = await new WeatherStore(client, paths, Log, stations, thermometers, grid).BuildAsync(comuni, today, obsStart);
        var credits = new (string Label, string Text)[]
        {
            (toscana.Label, "Pioggia e temperature misurate in Toscana: Settore Idrologico e Geologico Regionale (SIR) – Regione Toscana, CC BY-SA 4.0 (https://creativecommons.org/licenses/by-sa/4.0/deed.it). Dati rielaborati: media delle stazioni vicine a ogni comune. Pioggia, temperature e punteggi che ne derivano sono distribuiti con la stessa licenza."),
            (umbria.Label, umbriaCredit),
            (marche.Label, marcheCredit),
        }.Where(c => stations.Labels.Contains(c.Label)).Select(c => c.Text);
        new OutputWriter(paths, Log).Write(comuni, species, weather, grid, credits, today, obsStart, monthsBack, monthsAhead, client.UnitsUsed);
        Log($"Fatto. Chiamate Open-Meteo pesate in questo avvio: {client.UnitsUsed:0}");
        break;
    }

    default:
        Console.Error.WriteLine($"Comando sconosciuto: {command}. Usa 'prepare', 'landcover', 'soil', 'grid', 'chimica', 'alberi' o 'run'.");
        return 1;
}
return 0;
