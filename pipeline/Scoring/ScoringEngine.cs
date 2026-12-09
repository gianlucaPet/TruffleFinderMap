using System.Globalization;
using TartufoMap.Pipeline.Model;

namespace TartufoMap.Pipeline.Scoring;

public sealed record WindowResult(
    string Label,
    double Score,
    string Text,
    DataSource Source,
    string Period,
    double Rain);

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

    /// <summary>Copertura di simbionti che consideriamo "piena" (35% della superficie comunale).</summary>
    public const double FullCoverFraction = 0.35;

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
        double cover = coverEstimated
            ? DefaultCover
            : Math.Clamp(
                s.HostClasses.Sum(h => c.LandCover!.GetValueOrDefault(h.Key) * h.Value) / FullCoverFraction,
                0, 1);

        bool soilEstimated = c.Soil is null || s.SoilClasses is null;
        double soil = soilEstimated
            ? DefaultSoil
            : Math.Clamp(c.Soil!.Sum(x => x.Value * s.SoilClasses!.GetValueOrDefault(x.Key)) / FullSoilSuitability, 0, 1);

        bool known = c.IsKnownFor(s.Id);
        double score = alt * (0.25 + 0.75 * cover) * (0.4 + 0.6 * soil) * (known ? 1.0 : 0.75);
        return new HabitatResult(Math.Round(score, 3), Math.Round(alt, 3), Math.Round(cover, 3), known, coverEstimated,
            Math.Round(soil, 3), soilEstimated);
    }

    /// <summary>Saturazioni dei fattori di terreno/esposizione: oltre questa quota della cella il fattore è pieno.</summary>
    public static readonly IReadOnlyDictionary<string, double> TopoSaturation = new Dictionary<string, double>
    {
        ["water"] = 0.3, ["sunny"] = 0.5, ["north"] = 0.5, ["flat"] = 0.5,
    };

    /// <summary>Fattore 0–1 di esposizione, pendenza e acqua per una cella, secondo i pesi "topo" della specie.</summary>
    public static double Topo(GridCell g, Species s)
    {
        if (s.Topo is null) return 1;
        double f = 1;
        foreach (var (k, w) in s.Topo)
        {
            double share = k switch { "water" => g.Wa, "sunny" => g.Su, "north" => g.No, "flat" => g.Fl, _ => 1 };
            f *= 1 - w + w * Math.Clamp(share / TopoSaturation.GetValueOrDefault(k, 0.5), 0, 1);
        }
        return f;
    }

    /// <summary>
    /// Habitat 0–1 di una cella da ~1 km: come per il comune (quota, bosco, terreno, zona nota)
    /// ma con i dati della cella, più esposizione/pendenza/acqua. Se alla cella manca un dato si usa quello del comune.
    /// </summary>
    public static double CellHabitat(GridCell g, Comune c, Species s)
    {
        double alt = g.E.Length == 0 ? 0.5 : g.E.Average(e => Trapezoid(e, s.Altitude));
        var lc = g.Lc ?? c.LandCover;
        double cover = lc is null ? DefaultCover
            : Math.Clamp(s.HostClasses.Sum(h => lc.GetValueOrDefault(h.Key) * h.Value) / FullCoverFraction, 0, 1);
        var so = g.So ?? c.Soil;
        double soil = so is null || s.SoilClasses is null ? DefaultSoil
            : Math.Clamp(so.Sum(x => x.Value * s.SoilClasses.GetValueOrDefault(x.Key)) / FullSoilSuitability, 0, 1);
        double known = c.IsKnownFor(s.Id) ? 1.0 : 0.75;
        return alt * (0.25 + 0.75 * cover) * (0.4 + 0.6 * soil) * Topo(g, s) * known;
    }

    public static ScoreResult Score(Comune c, Species s, WeatherSeries w, int year, int month)
    {
        var habitat = Habitat(c, s);
        bool inSeason = s.SeasonMonths.Contains(month);
        if (!inSeason)
            return new ScoreResult(0, habitat.Score, 0, Reliability.High, false, []);

        var target = new DateOnly(year, month, 1);
        int seasonYear = month >= s.SeasonStart ? year : year - 1;
        var seasonAnchor = new DateOnly(seasonYear, s.SeasonStart, 1);

        var results = new List<WindowResult>();
        double logSum = 0, weightSum = 0;
        double maxWeight = s.Windows.Max(x => x.Weight);
        var share = new Dictionary<DataSource, double>();

        foreach (var win in s.Windows)
        {
            var anchor = win.Anchor == "season" ? seasonAnchor : target;
            var start = anchor.AddMonths(win.From);
            var end = anchor.AddMonths(win.To + 1).AddDays(-1);
            var agg = w.Aggregate(start, end);
            var (score, text) = ScoreWindow(win, agg);

            results.Add(new WindowResult(win.Label, Math.Round(score, 3), text, agg.DominantSource, PeriodLabel(start, end), agg.Rain));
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
        if (win.Temp is { } t && !double.IsNaN(agg.TMean))
        {
            parts.Add(Trapezoid(agg.TMean, t));
            text.Add($"temp. media {agg.TMean.ToString("0.0", It)} °C (ideale {t.OptLo:0}–{t.OptHi:0})");
        }
        if (win.Frost is { } f && !double.IsNaN(agg.TMinAbs))
        {
            parts.Add(1.0 - Ramp(-agg.TMinAbs, -f.Ok, -f.Bad));
            text.Add($"minima {agg.TMinAbs.ToString("0.0", It)} °C (danni sotto {f.Ok:0})");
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
        if (v < r.Min || v > r.Max) return 0;
        if (v < r.OptLo) return r.OptLo == r.Min ? 1 : (v - r.Min) / (r.OptLo - r.Min);
        if (v > r.OptHi) return r.Max == r.OptHi ? 1 : (r.Max - v) / (r.Max - r.OptHi);
        return 1;
    }

    private static string PeriodLabel(DateOnly start, DateOnly end)
    {
        string m(DateOnly d) => It.DateTimeFormat.GetAbbreviatedMonthName(d.Month) + " " + d.Year;
        return start.Month == end.Month && start.Year == end.Year ? m(start) : $"{m(start)} – {m(end)}";
    }
}
