using System.Text.Json;
using System.Text.Json.Serialization;

namespace TartufoMap.Pipeline.Model;

/// <summary>Trapezio: 0 sotto Min, sale fino a OptLo, pieno fino a OptHi, scende a MaxScore (di norma 0) su Max e oltre.</summary>
public sealed record Range4(double Min, double OptLo, double OptHi, double Max, double MaxScore = 0);

/// <summary>Pioggia totale nella finestra: minimo sotto il quale il punteggio è minimo, ottimale da cui è pieno.</summary>
public sealed record RainReq(double Min, double Opt);

/// <summary>
/// Acqua disponibile nel terreno (% media della finestra): da Opt in su punteggio pieno, a Min o sotto MinScore,
/// tanto più alto quanto più le prove sono deboli.
/// </summary>
public sealed record WaterReq(double Min, double Opt, double MinScore);

/// <summary>Temperatura minima assoluta: da Ok in su nessun danno, a Bad (o sotto) danno pieno.</summary>
public sealed record FrostReq(double Ok, double Bad);

/// <summary>Finestra meteo di una specie; Months = mesi di raccolta in cui vale (null = tutti).</summary>
public sealed record WeatherWindow(
    string Label,
    string Anchor,
    int From,
    int To,
    RainReq? Rain,
    int? MaxDry,
    Range4? Temp,
    FrostReq? Frost,
    double Weight,
    int[]? Months = null,
    WaterReq? Water = null);

public sealed record Species(
    string Id,
    string Name,
    string Latin,
    string Color,
    int[] SeasonMonths,
    int SeasonStart,
    string SeasonNote,
    string Hosts,
    string Soil,
    Range4 Altitude,
    Dictionary<string, double> HostClasses,
    Dictionary<string, double>? SoilClasses,
    Dictionary<string, double>? Topo,
    WeatherWindow[] Windows,
    double? FullCover = null,
    Dictionary<string, LegalPeriod[]>? Legal = null,
    // quanto va bene ogni classe di calcare e pH (0–1); null = fonti troppo deboli, non si usa
    Dictionary<string, double>? SoilChem = null,
    // quanto ogni gruppo di alberi ospita la specie (0–1), vedi TreePreparer
    Dictionary<string, double>? Trees = null);

/// <summary>Periodo di raccolta consentito: MM-GG oppure "last-sun-MM" (ultima domenica del mese); To prima di From = passa l'anno.</summary>
public sealed record LegalPeriod(string From, string To, string? Note = null);

public sealed record SpeciesFile(List<Species> Species);

/// <summary>Zone tartufigene note: lista a mano (Areas: comune → specie) più le fonti ufficiali, tutte parziali.</summary>
public sealed record KnownAreasFile(Dictionary<string, string[]> Areas, List<OfficialArea>? Official = null);

/// <summary>
/// Elenco o carta regionale: i comuni della regione indicati per una specie. Label = fonte mostrata nella scheda.
/// Vocation = la fonte dice che il terreno è adatto, non che il tartufo c'è.
/// </summary>
public sealed record OfficialArea(string Region, string Species, string Label, string Url, string[] Comuni, bool Vocation = false);

public sealed record KnownSource(string Label, bool Vocation = false);

public sealed class Comune
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Prov { get; init; }
    public required string Region { get; init; }
    public double Lat { get; init; }
    public double Lon { get; init; }
    /// <summary>Quote (m) campionate su una griglia dentro il confine comunale.</summary>
    public double[] Elevations { get; init; } = [];
    /// <summary>Specie con presenza nota (id oppure "*").</summary>
    public string[] KnownSpecies { get; set; } = [];
    /// <summary>Per specie, da dove viene la zona nota. Ricalcolato a ogni avvio, non salvato in comuni.json.</summary>
    [JsonIgnore]
    public Dictionary<string, List<KnownSource>> KnownBy { get; set; } = [];
    /// <summary>Frazione di superficie per classe CORINE (es. "311" → 0.34). Null = non ancora calcolata.</summary>
    public Dictionary<string, double>? LandCover { get; set; }
    /// <summary>Carta da cui viene LandCover (es. "CLC 2018 Umbria").</summary>
    public string? LandCoverSource { get; set; }
    /// <summary>Frazione di superficie per classe di terreno (calcareo, marnoso, …). Null = non calcolato.</summary>
    public Dictionary<string, double>? Soil { get; set; }
    public string? SoilSource { get; set; }
    /// <summary>Quota di suolo per classe di calcare e pH (solo Toscana, vedi SoilChemistry).</summary>
    public Dictionary<string, double>? SoilChem { get; set; }
    /// <summary>Composizione dei boschi per gruppo di alberi (somma 1). Null = quasi niente bosco.</summary>
    public Dictionary<string, double>? Trees { get; set; }

    /// <summary>Indicato solo da carte di vocazione: terreno adatto, presenza non accertata.</summary>
    public bool IsVocationOnly(string speciesId) =>
        KnownBy.TryGetValue(speciesId, out var by) && by.All(x => x.Vocation);

    /// <summary>1 = presenza nota, 0,5 = solo carta di vocazione, 0 = non è negli elenchi.</summary>
    public double KnownLevel(string speciesId) => !IsKnownFor(speciesId) ? 0 : IsVocationOnly(speciesId) ? 0.5 : 1;

    public bool IsKnownFor(string speciesId) =>
        KnownSpecies.Contains("*") || KnownSpecies.Contains(speciesId);
}

public enum DataSource
{
    Observed = 0,
    Forecast = 1,
    Seasonal = 2,
    Climatology = 3,
}

/// <summary>Meteo di un giorno; RainMeasured e TempMeasured = valori delle stazioni vicine, non stimati.</summary>
public sealed record DailyWeather(double Rain, double TMean, double TMin, DataSource Source, bool RainMeasured = false, bool TempMeasured = false);

/// <summary>Valori mensili "normali" (media di più anni) o stimati (normale + anomalia stagionale).</summary>
public sealed record MonthlyWeather(double Rain, double TMean, double TMinAbs, int MaxDry);

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static readonly JsonSerializerOptions Compact = new(Options) { WriteIndented = false };

    public static T Read<T>(string path) =>
        JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options)
        ?? throw new InvalidDataException($"File JSON vuoto: {path}");

    public static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // nome definitivo solo a scrittura finita: un'interruzione non lascia un file a metà
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(value, Compact));
        File.Move(path + ".tmp", path, overwrite: true);
    }
}

/// <summary>Griglia di celle (~1 km) con le caratteristiche fisse del territorio, preparata dal comando 'grid'.</summary>
public sealed class GridFile
{
    public double Lon0 { get; init; }
    public double Lat0 { get; init; }
    public double Dlon { get; init; }
    public double Dlat { get; init; }
    public List<string> Localities { get; init; } = [];
    public List<GridCell> Cells { get; init; } = [];
    /// <summary>Quota (m) del punto di ogni cella meteo fine, per correggere la temperatura in base alla quota della cella.</summary>
    public Dictionary<string, double>? WeatherElev { get; init; }

    public (double Lat, double Lon) Center(GridCell g) => (Lat0 + (g.J + 0.5) * Dlat, Lon0 + (g.I + 0.5) * Dlon);
}

public sealed class GridCell
{
    public int I { get; init; }
    public int J { get; init; }
    /// <summary>Comune (codice ISTAT) che contiene il centro della cella.</summary>
    public required string C { get; init; }
    /// <summary>Quota: 10°, 50° e 90° percentile (m).</summary>
    public double[] E { get; init; } = [];
    /// <summary>Pendenza media (gradi).</summary>
    public double Sl { get; init; }
    /// <summary>Quota di superficie esposta a sud (SE–SO), a nord (NO–NE), quasi piana, vicina a corsi d'acqua.</summary>
    public double Su { get; init; }
    public double No { get; init; }
    public double Fl { get; init; }
    public double Wa { get; init; }
    /// <summary>Quota di superficie esposta a est (ENE–ESE) e a ovest (OSO–ONO).</summary>
    public double Ea { get; init; }
    public double We { get; init; }
    /// <summary>Quota di superficie su fossi e vallecole minori (bacino ≥ 0,25 km²).</summary>
    public double Im { get; init; }
    public Dictionary<string, double>? Lc { get; init; }
    public Dictionary<string, double>? So { get; init; }
    /// <summary>Quota di suolo per classe di calcare e pH (solo Toscana, vedi SoilChemistry).</summary>
    public Dictionary<string, double>? Ch { get; set; }
    /// <summary>Composizione dei boschi per gruppo di alberi (somma 1, vedi TreePreparer). Null = quasi niente bosco.</summary>
    public Dictionary<string, double>? Tr { get; set; }
    /// <summary>Indice della località abitata più vicina in GridFile.Localities (-1 = nessuna entro 6 km).</summary>
    public int Loc { get; init; } = -1;
}
