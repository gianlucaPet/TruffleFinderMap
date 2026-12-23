using System.Globalization;
using TartufoMap.Pipeline.Model;

namespace TartufoMap.Pipeline.Scoring;

public sealed record WindowResult(
    string Label,
    double Score,
    string Text,
    DataSource Source,
    string Period,
    double Rain,
    double RainMeasured = 0,
    double TempMeasured = 0);

public sealed record HabitatResult(double Score, double Altitude, double Cover, bool Known, bool CoverEstimated, double Soil, bool SoilEstimated);

public sealed record ScoreResult(
    double Score,
    double Habitat,
    double Weather,
    Reliability Reliability,
    bool InSeason,
    IReadOnlyList<WindowResult> Windows);

public enum Reliability { High, Medium, Low }

/// <summary>Calcolo puro (senza I/O) della probabilità di tartufo per comune, specie e mese.</summary>
public static class ScoringEngine
{
    private const double Floor = 0.05;
    private static readonly CultureInfo It = CultureInfo.GetCultureInfo("it-IT");

    /// <summary>Copertura di simbionti che consideriamo "piena" (35% della superficie), se la specie non ne indica un'altra.</summary>
    public const double FullCoverFraction = 0.35;

    /// <summary>Peso del "fondo" di habitat su terreno aperto (siepi, filari, alberi sparsi) rispetto al bosco simbionte.</summary>
    private const double OpenGround = 0.25;

    /// <summary>
    /// Quota di superficie dove un tartufo può crescere: esclusi aree urbane e artificiali (1xx), acque (5xx),
    /// spiagge, rocce nude e ghiacciai (331, 332, 335).
    /// </summary>
    public static double Usable(IReadOnlyDictionary<string, double>? lc) =>
        lc is null ? 1 : Math.Clamp(1 - lc.Where(x => x.Key[0] is '1' or '5' || x.Key is "331" or "332" or "335").Sum(x => x.Value), 0, 1);

    /// <summary>Bosco simbionte 0–1: somma pesata delle classi ospiti, piena oltre la copertura "piena" della specie.</summary>
    public static double Cover(IReadOnlyDictionary<string, double>? lc, Species s) => lc is null
        ? DefaultCover
        : Math.Clamp(s.HostClasses.Sum(h => lc.GetValueOrDefault(h.Key) * h.Value) / (s.FullCover ?? FullCoverFraction), 0, 1);

    /// <summary>
    /// Quanto gli alberi del bosco ospitano la specie, 0–1: media dei pesi di trees sulla composizione dei boschi.
    /// 1 se la composizione non è nota: resta il solo bosco di latifoglie o conifere.
    /// </summary>
    public static double TreeFactor(IReadOnlyDictionary<string, double>? trees, Species s) =>
        trees is null || s.Trees is null || trees.Values.Sum() is not (> 0 and var all) ? 1
            : Math.Clamp(trees.Sum(t => t.Value * s.Trees.GetValueOrDefault(t.Key)) / all, 0, 1);

    /// <summary>Fattore di uso del suolo: un fondo sul terreno utilizzabile più il bosco simbionte (0 in città o sull'acqua), corretto per il tipo di alberi.</summary>
    public static double CoverFactor(IReadOnlyDictionary<string, double>? lc, Species s, IReadOnlyDictionary<string, double>? trees = null) =>
        OpenGround * Usable(lc) + (1 - OpenGround) * Cover(lc, s) * TreeFactor(trees, s);

    /// <summary>
    /// Fattore "zona nota": 1 in zona tartufigena nota, 0,90 fuori; known = quota 0–1 di zona nota nei dintorni,
    /// dove un comune indicato solo da una carta di vocazione vale 0,5 (terreno adatto, presenza non accertata).
    /// Pesa poco perché elenchi e carte sono parziali: un comune che non c'è può comunque avere tartufi.
    /// </summary>
    public static double KnownFactor(double known) => 0.9 + 0.1 * Math.Clamp(known, 0, 1);

    /// <summary>Idoneità media del terreno oltre la quale il terreno conta come pienamente adatto.</summary>
    public const double FullSoilSuitability = 0.75;

    /// <summary>Valori usati se bosco o terreno non sono stati calcolati per il comune.</summary>
    public const double DefaultCover = 0.6;
    public const double DefaultSoil = 0.7;

    /// <summary>
    /// Habitat 0–1 = quota adatta × bosco simbionte × terreno adatto × presenza nota.
    /// Vale 1 per un comune alla quota giusta, con boschi simbionti e terreno ideale, in zona tartufigena nota.
    /// </summary>
    public static HabitatResult Habitat(Comune c, Species s)
    {
        double alt = c.Elevations.Length == 0
            ? 0.5
            : c.Elevations.Average(e => Trapezoid(e, s.Altitude));

        bool coverEstimated = c.LandCover is null;
        double cover = Cover(c.LandCover, s) * TreeFactor(c.Trees, s);

        bool soilEstimated = c.Soil is null || s.SoilClasses is null;
        double soil = Soil(c.Soil, c.SoilChem, s);

        bool known = c.IsKnownFor(s.Id);
        double score = alt * CoverFactor(c.LandCover, s, c.Trees) * (0.4 + 0.6 * soil) * KnownFactor(c.KnownLevel(s.Id));
        return new HabitatResult(Math.Round(score, 3), Math.Round(alt, 3), Math.Round(cover, 3), known, coverEstimated,
            Math.Round(soil, 3), soilEstimated);
    }

    /// <summary>
    /// Terreno 0–1: adatto secondo il tipo (classes) e, dove calcare e pH sono noti (chem), media geometrica con quelli.
    /// Un suolo acido su roccia adatta, o calcareo su roccia di solito povera di calcare, viene così corretto.
    /// </summary>
    public static double Soil(Dictionary<string, double>? classes, Dictionary<string, double>? chem, Species s)
    {
        if (classes is null || s.SoilClasses is null) return DefaultSoil;
        double rock = Math.Clamp(classes.Sum(x => x.Value * s.SoilClasses.GetValueOrDefault(x.Key)) / FullSoilSuitability, 0, 1);
        return chem is null || s.SoilChem is null ? rock
            : Math.Sqrt(rock * Math.Clamp(chem.Sum(x => x.Value * s.SoilChem.GetValueOrDefault(x.Key)), 0, 1));
    }

    /// <summary>Saturazioni dei fattori di terreno/esposizione: oltre questa quota della cella il fattore è pieno.</summary>
    public static readonly IReadOnlyDictionary<string, double> TopoSaturation = new Dictionary<string, double>
    {
        ["water"] = 0.3, ["sunny"] = 0.5, ["north"] = 0.5, ["flat"] = 0.5,
    };

    /// <summary>
    /// Acqua 0–1 di una cella: pieno con il 30% di superficie vicino a torrenti (bacino ≥ 2 km²);
    /// fossi e vallecole minori (bacino ≥ 0,25 km², pieni dal 10%) valgono al massimo 0,7.
    /// </summary>
    public static double WaterShare(GridCell g) =>
        Math.Clamp(Math.Max(g.Wa / TopoSaturation["water"], 0.7 * Math.Min(1, g.Im / 0.1)), 0, 1);

    /// <summary>Fattore 0–1 di esposizione, pendenza e acqua per una cella, secondo i pesi "topo" della specie.</summary>
    public static double Topo(GridCell g, Species s)
    {
        if (s.Topo is null) return 1;
        double f = 1;
        foreach (var (k, w) in s.Topo)
        {
            double v = k == "water" ? WaterShare(g)
                : Math.Clamp((k switch { "sunny" => g.Su, "north" => g.No, "flat" => g.Fl, _ => 1 }) / TopoSaturation.GetValueOrDefault(k, 0.5), 0, 1);
            f *= 1 - w + w * v;
        }
        return f;
    }

    /// <summary>
    /// Habitat 0–1 di una cella da ~1 km: come per il comune (quota, bosco, terreno, zona nota)
    /// ma con i dati della cella, più esposizione/pendenza/acqua. Se alla cella manca un dato si usa quello del comune.
    /// known = quota di zona tartufigena nota nei dintorni della cella (null = solo il suo comune).
    /// </summary>
    public static double CellHabitat(GridCell g, Comune c, Species s, double? known = null)
    {
        double alt = g.E.Length == 0 ? 0.5 : g.E.Average(e => Trapezoid(e, s.Altitude));
        var lc = g.Lc ?? c.LandCover;
        var so = g.So ?? c.Soil;
        double soil = Soil(so, g.Ch ?? c.SoilChem, s);
        return alt * CoverFactor(lc, s, g.Tr ?? c.Trees) * (0.4 + 0.6 * soil) * Topo(g, s) * KnownFactor(known ?? c.KnownLevel(s.Id));
    }

    /// <summary>
    /// Inizio della stagione a cui appartiene il mese. In alcune regioni la raccolta apre poco prima di SeasonStart
    /// (es. scorzone a fine maggio): quei mesi (fino a 2 prima) contano per la stagione che sta per iniziare,
    /// altrimenti userebbero le piogge dell'anno precedente.
    /// </summary>
    public static DateOnly SeasonAnchor(Species s, int year, int month)
    {
        int offset = (month - s.SeasonStart + 12) % 12;
        return new DateOnly(year, month, 1).AddMonths(offset >= 10 ? 12 - offset : -offset);
    }

    /// <summary>Finestre meteo che valgono nel mese (es. lo scorzone ha regole diverse in estate e in autunno).</summary>
    public static WeatherWindow[] WindowsFor(Species s, int month) =>
        s.Windows.Where(x => x.Months is null || x.Months.Contains(month)).ToArray();

    public static ScoreResult Score(Comune c, Species s, WeatherSeries w, int year, int month)
    {
        var habitat = Habitat(c, s);
        bool inSeason = s.SeasonMonths.Contains(month);
        if (!inSeason)
            return new ScoreResult(0, habitat.Score, 0, Reliability.High, false, []);

        var target = new DateOnly(year, month, 1);
        var seasonAnchor = SeasonAnchor(s, year, month);

        var results = new List<WindowResult>();
        double logSum = 0, weightSum = 0;
        var windows = WindowsFor(s, month);
        double maxWeight = windows.Max(x => x.Weight);
        var share = new Dictionary<DataSource, double>();

        foreach (var win in windows)
        {
            var anchor = win.Anchor == "season" ? seasonAnchor : target;
            var start = anchor.AddMonths(win.From);
            var end = anchor.AddMonths(win.To + 1).AddDays(-1);
            var agg = w.Aggregate(start, end);
            var (score, text) = ScoreWindow(win, agg);

            results.Add(new WindowResult(win.Label, Math.Round(score, 3), text, agg.DominantSource, PeriodLabel(start, end), agg.Rain, agg.RainMeasured, agg.TempMeasured));
            // Fattore limitante: la finestra più importante pesa per intero, le altre in proporzione.
            logSum += win.Weight / maxWeight * Math.Log(Math.Max(score, Floor));
            weightSum += win.Weight;
            foreach (var (src, frac) in agg.SourceShare)
                share[src] = share.GetValueOrDefault(src) + frac * win.Weight;
        }

        double weather = Math.Exp(logSum);
        double total = habitat.Score * weather;

        double obs = (share.GetValueOrDefault(DataSource.Observed) + share.GetValueOrDefault(DataSource.Forecast)) / weightSum;
        double clim = share.GetValueOrDefault(DataSource.Climatology) / weightSum;
        var rel = obs >= 0.8 ? Reliability.High : clim > 0.5 ? Reliability.Low : Reliability.Medium;

        return new ScoreResult(Math.Round(total, 3), habitat.Score, Math.Round(weather, 3), rel, true, results);
    }

    /// <summary>Punteggio di una finestra = media geometrica delle condizioni richieste.</summary>
    public static (double Score, string Text) ScoreWindow(WeatherWindow win, WindowAggregate agg)
    {
        var parts = new List<double>();
        var text = new List<string>();

        if (win.Rain is { } r)
        {
            parts.Add(Ramp(agg.Rain, r.Min, r.Opt));
            text.Add($"pioggia {agg.Rain.ToString("0", It)} mm (ottimale ≥ {r.Opt:0})");
        }
        if (win.MaxDry is { } dry)
        {
            parts.Add(agg.MaxDry <= dry ? 1.0 : Math.Max(Floor, 1.0 - (double)(agg.MaxDry - dry) / dry));
            text.Add($"max {agg.MaxDry} gg senza pioggia (tollerati {dry})");
        }
        if (win.Water is { } wa)
        {
            // senza il dato la condizione vale 1 e resta nella media: toglierla farebbe pesare di più le altre
            bool known = !double.IsNaN(agg.Water);
            parts.Add(known ? wa.MinScore + (1 - wa.MinScore) * Math.Clamp((agg.Water - wa.Min) / (wa.Opt - wa.Min), 0, 1) : 1);
            if (known) text.Add($"acqua nel terreno {agg.Water.ToString("0", It)}%" + (wa.MinScore < 1 ? $" (ottimale ≥ {wa.Opt:0}%)" : ""));
        }
        if (win.Temp is { } t && !double.IsNaN(agg.TMean))
        {
            parts.Add(Trapezoid(agg.TMean, t));
            text.Add($"temp. media {agg.TMean.ToString("0.0", It)} °C (ideale {t.OptLo:0}–{t.OptHi:0})");
        }
        if (win.Frost is { } f && !double.IsNaN(agg.TMinAbs))
        {
            parts.Add(Ramp(agg.TMinAbs, f.Bad, f.Ok));
            text.Add($"3 notti più fredde {agg.TMinAbs.ToString("0.0", It)} °C (danni sotto {f.Ok:0})");
        }

        if (parts.Count == 0) return (1.0, "nessun vincolo");
        double score = Math.Exp(parts.Average(p => Math.Log(Math.Max(p, Floor))));
        return (score, string.Join(" · ", text));
    }

    /// <summary>0 (anzi Floor) fino a min, lineare fino a 1 su opt e oltre.</summary>
    public static double Ramp(double v, double min, double opt)
    {
        if (v <= min) return Floor;
        if (v >= opt) return 1.0;
        return Floor + (1 - Floor) * (v - min) / (opt - min);
    }

    public static double Trapezoid(double v, Range4 r)
    {
        if (v < r.Min) return 0;
        if (v > r.Max) return r.MaxScore;
        if (v < r.OptLo) return r.OptLo == r.Min ? 1 : (v - r.Min) / (r.OptLo - r.Min);
        if (v > r.OptHi) return r.Max == r.OptHi ? 1 : 1 - (1 - r.MaxScore) * (v - r.OptHi) / (r.Max - r.OptHi);
        return 1;
    }

    private static string PeriodLabel(DateOnly start, DateOnly end)
    {
        string m(DateOnly d) => It.DateTimeFormat.GetAbbreviatedMonthName(d.Month) + " " + d.Year;
        return start.Month == end.Month && start.Year == end.Year ? m(start) : $"{m(start)} – {m(end)}";
    }
}
