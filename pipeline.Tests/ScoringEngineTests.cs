using TartufoMap.Pipeline;
using TartufoMap.Pipeline.Geo;
using TartufoMap.Pipeline.Model;
using TartufoMap.Pipeline.Scoring;
using TartufoMap.Pipeline.Sources;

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

    /// <summary>Comune con boschi simbionti abbondanti e terreno ideale.</summary>
    private static Comune Ideal(Comune c, string soil)
    {
        c.LandCover = new() { ["311"] = 0.5, ["312"] = 0.5 };
        c.Soil = new() { [soil] = 1.0 };
        return c;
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
        var c = Ideal(Comune(250, "magnatum"), "alluvionale");

        var sDry = ScoringEngine.Score(c, Sp("magnatum"), dry, 2026, 11);
        var sWet = ScoringEngine.Score(c, Sp("magnatum"), wet, 2026, 11);

        Assert.True(sDry.InSeason);
        Assert.True(sWet.Score > 0.6, $"estate piovosa: {sWet.Score}");
        Assert.True(sDry.Score < sWet.Score * 0.4, $"estate secca: {sDry.Score}, piovosa: {sWet.Score}");
    }

    [Fact]
    public void Bianchetto_AutunnoPiovoso_AltoAGennaio()
    {
        var w = Series(new DateOnly(2025, 6, 1), new DateOnly(2026, 2, 28), m => m is >= 9 and <= 12 ? 110 : 60, tmean: 7);
        var c = Ideal(Comune(50, "borchii"), "sabbioso");

        var r = ScoringEngine.Score(c, Sp("borchii"), w, 2026, 1);

        Assert.True(r.Score > 0.7, $"bianchetto gennaio: {r.Score}");
        Assert.Equal(Reliability.High, r.Reliability);
    }

    [Fact]
    public void DateLegali_PresentiEValide_PerOgniSpecieERegione()
    {
        foreach (var s in AllSpecies)
        {
            Assert.NotNull(s.Legal);
            Assert.Equal(["Marche", "Toscana", "Umbria"], s.Legal.Keys.Order());
            foreach (var p in s.Legal.Values.SelectMany(x => x))
                foreach (var d in new[] { p.From, p.To })
                    Assert.True(d.StartsWith("last-sun-")
                        ? int.Parse(d[9..]) is >= 1 and <= 12
                        : DateOnly.TryParseExact("2026-" + d, "yyyy-MM-dd", out _), $"{s.Id}: {d}");
        }
    }

    /// <summary>Data di un estremo legale nell'anno: MM-GG oppure "last-sun-MM" (ultima domenica del mese).</summary>
    private static DateOnly LegalDate(string d, int year)
    {
        if (!d.StartsWith("last-sun-")) return DateOnly.ParseExact($"{year}-{d}", "yyyy-MM-dd");
        int month = int.Parse(d[9..]);
        var last = new DateOnly(year, month, DateTime.DaysInMonth(year, month));
        return last.AddDays(-(int)last.DayOfWeek);
    }

    private static bool IsOpen(LegalPeriod p, DateOnly day)
    {
        var (from, to) = (LegalDate(p.From, day.Year), LegalDate(p.To, day.Year));
        return from <= to ? day >= from && day <= to : day >= from || day <= to;
    }

    [Fact]
    public void MesiDiStagione_CoincidonoConIMesiApertiInAlmenoUnaRegione()
    {
        foreach (var s in AllSpecies)
        {
            var periods = s.Legal!.Values.SelectMany(x => x).ToList();
            for (int year = 2024; year <= 2031; year++)
            {
                var open = new SortedSet<int>();
                for (var d = new DateOnly(year, 1, 1); d.Year == year; d = d.AddDays(1))
                    if (periods.Any(p => IsOpen(p, d))) open.Add(d.Month);
                Assert.True(open.SequenceEqual(s.SeasonMonths.Order()),
                    $"{s.Id} {year}: aperti {string.Join(",", open)}, seasonMonths {string.Join(",", s.SeasonMonths)}");
            }
        }
    }

    [Theory]
    [InlineData("aestivum", 5, 3, 5)]      // piogge primaverili mar–mag
    [InlineData("melanosporum", 11, 6, 8)] // piogge estive giu–ago
    [InlineData("magnatum", 9, 6, 8)]      // piogge estive giu–ago
    public void MesePrimaDellInizioStagione_UsaLePioggeDellaStagioneCheInizia(string id, int month, int dryFrom, int dryTo)
    {
        // Stesso meteo piovoso nei due anni, tranne la finestra decisiva: secca solo in dryYear.
        double Weather(int? dryYear)
        {
            var w = Series(new DateOnly(2024, 1, 1), new DateOnly(2026, 12, 31), _ => 150);
            if (dryYear is { } y)
                for (var d = new DateOnly(y, dryFrom, 1); d < new DateOnly(y, dryTo, 1).AddMonths(1); d = d.AddDays(1))
                    w.SetDay(d, new DailyWeather(0, 18, 2, DataSource.Observed));
            return ScoringEngine.Score(Comune(400, id), Sp(id), w, 2026, month).Weather;
        }

        double wet = Weather(null), dryBefore = Weather(2025), dryNow = Weather(2026);
        Assert.True(dryNow < wet * 0.5, $"{id}: stagione che inizia secca {dryNow}, piovosa {wet}");
        Assert.Equal(wet, dryBefore, 3);
    }

    [Fact]
    public void AncoraDiStagione_NegliAltriMesi_RestaQuellaDiPrima()
    {
        foreach (var s in AllSpecies)
            for (int year = 2024; year <= 2027; year++)
                for (int month = 1; month <= 12; month++)
                {
                    if ((month - s.SeasonStart + 12) % 12 >= 10) continue;
                    var before = new DateOnly(month >= s.SeasonStart ? year : year - 1, s.SeasonStart, 1);
                    Assert.True(before == ScoringEngine.SeasonAnchor(s, year, month), $"{s.Id} {month}/{year}");
                }
    }

    [Fact]
    public void OgniMeseDiStagione_HaLeSueFinestreMeteo()
    {
        foreach (var s in AllSpecies)
            foreach (int m in s.SeasonMonths)
                Assert.NotEmpty(ScoringEngine.WindowsFor(s, m));
    }

    [Fact]
    public void Scorzone_InAutunno_SegueLeStesseRegoleDellUncinato()
    {
        // Primavera secca, fine estate piovosa, dicembre freddo: conta la fine estate, non la primavera né il caldo.
        double Weather(string id, int month, int dryFrom, int dryTo) => ScoringEngine.Score(Comune(500, id), Sp(id),
            Series(new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), m => m >= dryFrom && m <= dryTo ? 5 : 120, tmean: 6), 2026, month).Weather;

        foreach (int month in new[] { 10, 11, 12 })
        {
            Assert.Equal(1.0, Weather("aestivum", month, 3, 5), 3);
            Assert.True(Weather("aestivum", month, 8, 9) < 0.5);
            Assert.Equal(Weather("uncinatum", month, 8, 9), Weather("aestivum", month, 8, 9), 3);
        }
        Assert.True(Weather("aestivum", 7, 3, 5) < 0.5); // d'estate contano ancora le piogge di primavera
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
    public void PinetaSuSabbia_BianchettoHabitatAlto_ComuneSenzaBoschiBasso()
    {
        var pineta = Comune(50, "borchii");
        pineta.LandCover = new() { ["312"] = 0.4, ["210"] = 0.6 };
        pineta.Soil = new() { ["sabbioso"] = 0.8, ["alluvionale"] = 0.2 };
        var campi = Comune(50);
        campi.LandCover = new() { ["210"] = 0.9, ["112"] = 0.1 };
        campi.Soil = new() { ["argilloso"] = 1.0 };

        var hPineta = ScoringEngine.Habitat(pineta, Sp("borchii"));
        var hCampi = ScoringEngine.Habitat(campi, Sp("borchii"));
        Assert.True(hPineta.Score >= 0.95, $"pineta {hPineta.Score}");
        Assert.True(hCampi.Score < 0.3, $"campi {hCampi.Score}");
    }

    [Fact]
    public void Cella_FondovalleVicinoAlTorrente_MeglioPerIlBianco_VersanteAlSole_MeglioPerIlNero()
    {
        var c = Comune(300, "*");
        GridCell Cell(double wa, double su) => new()
        {
            C = c.Id, E = [250, 300, 350], Wa = wa, Su = su, No = 0, Fl = 0.2,
            Lc = new() { ["311"] = 0.6 }, So = new() { ["marnoso"] = 0.5, ["calcareo"] = 0.5 },
        };
        var fondovalle = Cell(wa: 0.6, su: 0.1);
        var versante = Cell(wa: 0.0, su: 0.8);

        Assert.True(ScoringEngine.CellHabitat(fondovalle, c, Sp("magnatum")) > ScoringEngine.CellHabitat(versante, c, Sp("magnatum")));
        Assert.True(ScoringEngine.CellHabitat(versante, c, Sp("melanosporum")) > ScoringEngine.CellHabitat(fondovalle, c, Sp("melanosporum")));
    }

    [Fact]
    public void Cella_InCittaOSulLago_HabitatQuasiNullo_CampagnaConSiepi_UnFondo()
    {
        var c = Comune(300, "*");
        GridCell Cell(Dictionary<string, double> lc) => new()
        {
            C = c.Id, E = [250, 300, 350], Wa = 0.3, Su = 0.3, No = 0.3, Fl = 0.2,
            Lc = lc, So = new() { ["marnoso"] = 1.0 },
        };
        var citta = ScoringEngine.CellHabitat(Cell(new() { ["111"] = 0.95, ["511"] = 0.05 }), c, Sp("magnatum"));
        var lago = ScoringEngine.CellHabitat(Cell(new() { ["512"] = 1.0 }), c, Sp("magnatum"));
        var campi = ScoringEngine.CellHabitat(Cell(new() { ["211"] = 1.0 }), c, Sp("magnatum"));
        Assert.True(citta < 0.05, $"città {citta}");
        Assert.Equal(0, lago, 3);
        Assert.InRange(campi, 0.15, 0.3);
    }

    [Fact]
    public void Bianco_BoschettiEFossiNellaCampagna_BastanoPerUnaZonaPiena()
    {
        // il bianco vive in strisce di bosco lungo i fossi: il 20% di bosco nella cella è già habitat pieno
        var lc = new Dictionary<string, double> { ["311"] = 0.2, ["210"] = 0.8 };
        Assert.Equal(1.0, ScoringEngine.Cover(lc, Sp("magnatum")), 3);
        Assert.True(ScoringEngine.Cover(lc, Sp("melanosporum")) < 0.6);
    }

    [Fact]
    public void Acqua_FossiMinoriContano_MaMenoDeiTorrenti()
    {
        GridCell Cell(double wa, double im) => new() { C = "x", E = [300], Wa = wa, Im = im };
        Assert.Equal(0, ScoringEngine.WaterShare(Cell(0, 0)), 3);
        Assert.Equal(0.7, ScoringEngine.WaterShare(Cell(0, 0.12)), 3);
        Assert.Equal(1, ScoringEngine.WaterShare(Cell(0.3, 0.12)), 3);
        Assert.Equal(0.7, ScoringEngine.WaterShare(Cell(0.15, 0.2)), 3); // il massimo dei due, non la somma
    }

    [Fact]
    public void ZonaNota_SfumataAiConfini()
    {
        Assert.Equal(1.0, ScoringEngine.KnownFactor(1), 3);
        Assert.Equal(0.9, ScoringEngine.KnownFactor(0), 3);
        Assert.Equal(0.95, ScoringEngine.KnownFactor(0.5), 3);
    }

    private static readonly Paths Files = Paths.Discover(null);
    private static readonly KnownAreasFile KnownAreas = Json.Read<KnownAreasFile>(Files.KnownAreasFile);

    [Fact]
    public void ZoneNote_TuttiIComuniEsistonoNellaLoroRegione()
    {
        var comuni = Json.Read<List<Comune>>(Files.ComuniFile);
        Assert.Empty(ComuniPreparer.ApplyKnownAreas(KnownAreas, AllSpecies.Select(s => s.Id).ToArray(), comuni));

        foreach (var o in KnownAreas.Official!)
        {
            Assert.Contains(AllSpecies, s => s.Id == o.Species);
            Assert.Equal(o.Comuni.Length, o.Comuni.Distinct().Count());
            // un nome, un solo comune: niente omonimi nella stessa regione
            Assert.Equal(o.Comuni.Length, comuni.Count(c => c.KnownBy.GetValueOrDefault(o.Species)?.Any(x => x.Label == o.Label) == true));
        }
        Assert.Equal(81, KnownAreas.Official.Single(o => o is { Region: "Toscana", Species: "magnatum" }).Comuni.Length);
        Assert.Equal(8, KnownAreas.Official.Single(o => o is { Region: "Toscana", Species: "borchii" }).Comuni.Length);
        Assert.Equal(15, KnownAreas.Official.Single(o => o.Region == "Umbria").Comuni.Length);
    }

    [Fact]
    public void ZoneNote_ListaAManoEFontiUfficialiSiSommano()
    {
        Comune C(string name, string region) => new() { Id = name + region, Name = name, Prov = "XX", Region = region };
        var file = new KnownAreasFile(
            new() { ["Uno"] = ["borchii"], ["Due"] = ["*"], ["Manca"] = ["borchii"] },
            [new OfficialArea("Marche", "melanosporum", "carta", "", ["Uno", "Due", "Assente"], Vocation: true)]);
        List<Comune> comuni = [C("Uno", "Marche"), C("Uno", "Umbria"), C("Due", "Marche"), C("Tre", "Marche")];

        var missing = ComuniPreparer.ApplyKnownAreas(file, ["melanosporum", "borchii"], comuni);

        Assert.Equal(["Assente (Marche)", "Manca"], missing);
        Assert.Equal([new KnownSource("carta", true)], comuni[0].KnownBy["melanosporum"]);
        Assert.Equal([new KnownSource(ComuniPreparer.TraditionalLabel)], comuni[0].KnownBy["borchii"]);
        Assert.True(comuni[0].IsVocationOnly("melanosporum"));
        Assert.False(comuni[0].IsVocationOnly("borchii"));
        Assert.False(comuni[2].IsVocationOnly("melanosporum")); // carta e tradizione: la presenza è nota
        Assert.False(comuni[1].IsKnownFor("melanosporum")); // omonimo di un'altra regione
        Assert.True(comuni[2].IsKnownFor("melanosporum") && comuni[2].IsKnownFor("borchii"));
        Assert.Empty(comuni[3].KnownSpecies);
    }

    [Fact]
    public void MeteoSpostatoInQuota_TemperatureCalano_PioggiaUguale()
    {
        var w = new WeatherSeries(Normals);
        var day = new DateOnly(2026, 7, 10);
        w.SetDay(day, new DailyWeather(12, 24, 16, DataSource.Observed));
        var su = w.Shifted((500 * WeatherSeries.MeanLapse, 500 * WeatherSeries.MinLapse)); // 500 m più in alto
        Assert.Equal(21.25, su.Daily[day].TMean, 2);
        Assert.Equal(13.75, su.Daily[day].TMin, 2);
        Assert.Equal(12, su.Daily[day].Rain);
        Assert.Equal(Math.Round(Normals[0].TMean - 2.75, 1), su.Normal(1).TMean, 1);
        Assert.Same(w, w.Shifted((0, 0)));
    }

    [Fact]
    public void AcquaNelTerreno_LaPioggiaRiempie_LEvaporazioneSvuota()
    {
        double Water(double mm, DateOnly from, DateOnly to)
        {
            var w = new WeatherSeries(Normals);
            for (var d = new DateOnly(2026, 1, 1); d <= new DateOnly(2026, 12, 31); d = d.AddDays(1))
                w.SetDay(d, new DailyWeather(d.Day % 6 == 1 ? mm : 0, d.Month is >= 6 and <= 9 ? 24 : 8, d.Month is >= 6 and <= 9 ? 17 : 3, DataSource.Observed));
            return w.Aggregate(from, to).Water;
        }
        var (giu, ago) = (new DateOnly(2026, 6, 1), new DateOnly(2026, 8, 31));
        Assert.InRange(Water(12, new DateOnly(2026, 1, 1), new DateOnly(2026, 2, 28)), 85, 100); // d'inverno resta pieno
        Assert.InRange(Water(0, new DateOnly(2026, 7, 1), ago), 0, 1);                            // senza pioggia si svuota
        double poca = Water(5, giu, ago), tanta = Water(20, giu, ago);
        Assert.True(poca < tanta && tanta <= 100, $"poca pioggia {poca}, tanta {tanta}");
    }

    [Fact]
    public void AcquaNelTerreno_MesiFuturiConLeStime_SenzaDatiNessunVincolo()
    {
        var w = new WeatherSeries(Normals);
        Assert.True(double.IsNaN(w.Aggregate(new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 30)).Water));
        w.SetDay(new DateOnly(2026, 1, 1), new DailyWeather(0, 8, 3, DataSource.Observed));
        double prima = w.Aggregate(new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 30)).Water;
        Assert.InRange(prima, 1, 99);
        w.SetSeasonal(2026, 6, new MonthlyWeather(300, 12, 0, 5)); // il conto si rifà quando arrivano dati nuovi
        Assert.True(w.Aggregate(new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 30)).Water > prima);
    }

    [Theory]
    [InlineData(6, 15, 28, 14, 6.6, 6.9)]  // giugno caldo: 0,0023 · 45,8 · √14 · 17,1
    [InlineData(1, 15, 5, 8, 0.6, 1.0)]    // gennaio
    public void Evaporazione_ValoriTipiciDellItaliaCentrale(int month, int day, double t, double range, double min, double max) =>
        Assert.InRange(WeatherSeries.Evaporation(new DateOnly(2026, month, day), t, range), min, max);

    [Fact]
    public void AcquaECaldo_PenalitaFinoAlMinimo_MaiZero()
    {
        var win = new WeatherWindow("estate", "season", 0, 0, null, null, null, null, 1, null, new WaterReq(5, 25, 0.3));
        double At(double water) => ScoringEngine.ScoreWindow(win, new WindowAggregate(0, 20, 10, 0, new Dictionary<DataSource, double>(), Water: water)).Score;
        Assert.Equal(0.3, At(0), 3);
        Assert.Equal(0.65, At(15), 3);
        Assert.Equal(1, At(40), 3);
        // senza il dato la pioggia pesa come prima
        var both = win with { Rain = new RainReq(50, 150) };
        double Rain(double water) => ScoringEngine.ScoreWindow(both, new WindowAggregate(100, 20, 10, 0, new Dictionary<DataSource, double>(), Water: water)).Score;
        Assert.Equal(Rain(25), Rain(double.NaN), 6);
        var caldo = new Range4(14, 17, 24, 28, 0.4);
        Assert.Equal(1, ScoringEngine.Trapezoid(24, caldo));
        Assert.Equal(0.7, ScoringEngine.Trapezoid(26, caldo), 3);
        Assert.Equal(0.4, ScoringEngine.Trapezoid(33, caldo), 3);
        Assert.Equal(0, ScoringEngine.Trapezoid(13, caldo));
        Assert.Equal(0, ScoringEngine.Trapezoid(28, new Range4(14, 17, 23, 27)));
    }

    [Fact]
    public void AcquaNelTerreno_FontiDeboli_AlMassimo5PerCento()
    {
        foreach (var s in AllSpecies.Where(s => s.Id != "melanosporum"))
            foreach (var win in s.Windows.Where(w => w.Water is not null))
            {
                double At(double water) => ScoringEngine.ScoreWindow(win, new WindowAggregate(500, 18, 10, 0, new Dictionary<DataSource, double>(), Water: water)).Score;
                Assert.True(At(0) >= 0.949 * At(100), $"{s.Id} {win.Label}: {At(0)} su {At(100)}");
            }
    }

    [Fact]
    public void Gelate_ContaIlFreddoRipetuto_NonUnaNotteSola()
    {
        double Cold(int nights)
        {
            var w = new WeatherSeries(Normals);
            for (int d = 1; d <= 31; d++) w.SetDay(new DateOnly(2026, 1, d), new DailyWeather(0, 3, d <= nights ? -12 : 0, DataSource.Observed));
            return w.Aggregate(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)).TMinAbs;
        }
        Assert.Equal(-4, Cold(1), 1);
        Assert.Equal(-12, Cold(3), 1);
        // senza giorni: la notte più fredda stimata, riportata alla media delle 3 più fredde
        Assert.Equal(0.9, new WeatherSeries(Normals).Aggregate(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)).TMinAbs, 1);
    }

    [Fact]
    public void Terreno_CalcareEPh_CorreggonoIlTipoDiRoccia()
    {
        var s = Sp("magnatum");
        Dictionary<string, double> rock = new() { ["alluvionale"] = 1 };
        double Chem(string k) => ScoringEngine.Soil(rock, new() { [k] = 1 }, s);
        Assert.Equal(1, ScoringEngine.Soil(rock, null, s), 3);
        Assert.Equal(1, Chem("calcareo"), 3);
        Assert.Equal(0, Chem("acido"), 3);
        Assert.InRange(Chem("subacido"), 0.4, 0.5);
        // roccia poco adatta ma suolo calcareo: sale
        Dictionary<string, double> poor = new() { ["calcareo"] = 1 };
        Assert.True(ScoringEngine.Soil(poor, new() { ["calcareo"] = 1 }, s) > ScoringEngine.Soil(poor, null, s));
        // fonti deboli: nessun effetto
        var weak = Sp("uncinatum");
        Assert.Equal(ScoringEngine.Soil(rock, null, weak), ScoringEngine.Soil(rock, new() { ["acido"] = 1 }, weak), 6);
    }

    [Fact]
    public void ZonaNota_TerrenoAdattoSenzaRitrovamenti_ValeLaMeta()
    {
        var nota = Comune(400, "melanosporum");
        var carta = Comune(400, "melanosporum");
        carta.KnownBy = new() { ["melanosporum"] = [new KnownSource("carta", true)] };
        Assert.Equal(1, nota.KnownLevel("melanosporum"));
        Assert.Equal(0.5, carta.KnownLevel("melanosporum"));
        Assert.Equal(0, carta.KnownLevel("magnatum"));
        carta.KnownBy["melanosporum"].Add(new KnownSource("elenco"));
        Assert.Equal(1, carta.KnownLevel("melanosporum"));
    }

    [Fact]
    public void PioggiaPerZona_SoloLontanoDalCentroDelComune()
    {
        var grid = new GridFile { Lon0 = 12.5, Lat0 = 42.5, Dlon = 0.0125, Dlat = 0.009 };
        GridCell Cell(double lat, double lon) => new() { C = "000001", I = (int)((lon - 12.5) / 0.0125), J = (int)((lat - 42.5) / 0.009) };
        var c = Comune(); // centro 43, 13
        string Key(double lat, double lon, string own = "43.00_13.00#000001") => WeatherStore.ZoneKey(own, c, grid, Cell(lat, lon));
        Assert.Equal("43.00_13.00#000001", Key(43.02, 13.01));
        Assert.Equal("43.00_13.00#000001.1,0", Key(43.07, 13.01));
        Assert.Equal("43.00_13.00#000001.0,-1", Key(43.0, 12.9));
        Assert.Equal("43.00_13.00", WeatherStore.CellOf(Key(43.07, 13.01)));
        Assert.Equal("43.00_13.00", Key(43.07, 13.01, "43.00_13.00")); // comune senza stazioni vicine: una serie sola
    }

    [Fact]
    public void Gelate_SenzaGeloPunteggioPieno()
    {
        var win = new WeatherWindow("gelate", "target", 0, 0, null, null, null, new FrostReq(-5, -12), 1);
        double At(double min) => ScoringEngine.ScoreWindow(win, new WindowAggregate(0, 5, min, 0, new Dictionary<DataSource, double>())).Score;
        Assert.Equal(1, At(2));
        Assert.Equal(1, At(-5));
        Assert.InRange(At(-8.5), 0.5, 0.55);
        Assert.Equal(0.05, At(-15), 3);
    }

    [Fact]
    public void NormaliDellaCellaLarga_AllineateAlPuntoMeteo()
    {
        // il punto meteo è 4 °C più freddo della cella larga e piove il 40% in più: temperatura allineata, pioggia a metà
        var days = new List<(DateOnly, double, double)>();
        for (var d = new DateOnly(2025, 1, 1); d < new DateOnly(2026, 7, 1); d = d.AddDays(1))
        {
            var n = Normals[d.Month - 1];
            days.Add((d, n.Rain * 1.4 / DateTime.DaysInMonth(d.Year, d.Month), n.TMean - 4));
        }
        var cal = Sources.WeatherStore.Calibrate(Normals, days);
        Assert.Equal(Normals[6].TMean - 4, cal[6].TMean, 1);
        Assert.Equal(Normals[0].TMinAbs - 4, cal[0].TMinAbs, 1);
        Assert.Equal(Normals[6].Rain * 1.2, cal[6].Rain, 0);
    }

    [Fact]
    public void HabitatIdeale_ConMeteoIdeale_ArrivaA100()
    {
        var c = Comune(400, "melanosporum");
        c.LandCover = new() { ["311"] = 0.6 };
        c.Soil = new() { ["calcareo"] = 1.0 };
        Assert.Equal(1.0, ScoringEngine.Habitat(c, Sp("melanosporum")).Score);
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

    [Fact]
    public void BoscoMarche_TipoDaCorine_AltrimentiComposizioneDelComune()
    {
        var clc = new ClassRaster(0, 0, 1000, 1000, 50);
        double[][] Box(double x0, double x1) => [[x0, 0, x1, 0, x1, 1000, x0, 1000, x0, 0]];
        clc.FillRings(Box(0, 300), clc.Id("312", () => new Dictionary<string, double> { ["312"] = 1 }));
        clc.FillRings(Box(300, 600), clc.Id("211", () => new Dictionary<string, double> { ["211"] = 1 }));
        var f = new MarcheForest(clc);
        f.Learn([("A", 100, 500), ("A", 450, 500), ("B", 450, 500)], 100); // A: 100 ha di conifere note; B: nessun tipo noto
        var wood = new Dictionary<string, double> { [MarcheForest.Wood] = 1 };

        Assert.Equal(1, f.Resolve("A", 100, 500, wood)["312"]);              // tipo letto nel punto
        Assert.Equal(0.54, f.Resolve("A", 450, 500, wood)["312"], 3);        // bosco piccolo: metà nota, metà tipica
        Assert.Equal(MarcheForest.Typical, f.Resolve("B", 450, 500, wood));  // comune senza dati
        var field = new Dictionary<string, double> { ["211"] = 1 };
        Assert.Same(field, f.Resolve("A", 100, 500, field));                 // ciò che non è bosco non cambia
    }

    [Fact]
    public void BoscoMarche_PagineCorine_ContinuaFinoAllUltima()
    {
        static byte[] B(string s) => System.Text.Encoding.UTF8.GetBytes(s);
        Assert.Equal((2, true), MarcheForest.PageInfo(B("{\"features\":[{},{}],\"exceededTransferLimit\":true}")));
        Assert.Equal((1, false), MarcheForest.PageInfo(B("{\"features\":[{}]}")));
        Assert.Throws<InvalidOperationException>(() => MarcheForest.PageInfo(B("{\"error\":{\"code\":500}}")));
    }

    [Fact]
    public void BoscoMarche_NeiDatiNonRestaBoscoSenzaTipo()
    {
        var comuni = Json.Read<List<Comune>>(Files.ComuniFile);
        var grid = Json.Read<GridFile>(Path.Combine(Files.StaticDir, "grid.json"));
        Assert.DoesNotContain(comuni, c => c.LandCover?.ContainsKey(MarcheForest.Wood) == true);
        Assert.DoesNotContain(grid.Cells, c => c.Lc?.ContainsKey(MarcheForest.Wood) == true);
        Assert.All(comuni.Where(c => c.LandCover is not null), c => Assert.InRange(c.LandCover!.Values.Sum(), 0, 1.01));
    }

    [Fact]
    public void Alberi_CorreggonoIlBosco_ENonDannoMaiPiuDiPrima()
    {
        var s = AllSpecies.First(x => x.Id == "magnatum");
        Assert.Equal(1, ScoringEngine.TreeFactor(null, s));
        Assert.Equal(1, ScoringEngine.TreeFactor(new Dictionary<string, double> { ["roverella"] = 1 }, s));
        Assert.Equal(0.35, ScoringEngine.TreeFactor(new Dictionary<string, double> { ["esotiche"] = 1 }, s));
        // quote arrotondate che non fanno 1: conta la proporzione
        Assert.Equal((1 + s.Trees!["castagno"]) / 2, ScoringEngine.TreeFactor(new Dictionary<string, double> { ["roverella"] = 0.49, ["castagno"] = 0.49 }, s), 6);
        var lc = new Dictionary<string, double> { ["311"] = 0.4 };
        Assert.True(ScoringEngine.CoverFactor(lc, s, new Dictionary<string, double> { ["castagno"] = 1 }) < ScoringEngine.CoverFactor(lc, s));
        // solo robinia: il fondo del terreno utilizzabile più un terzo del bosco
        Assert.Equal(0.25 + 0.75 * 0.35, ScoringEngine.CoverFactor(lc, s, new Dictionary<string, double> { ["esotiche"] = 1 }), 6);
    }

    [Fact]
    public void Alberi_OgniGruppoHaUnPesoPerOgniSpecie()
    {
        var groups = Json.Read<TartufoMap.Pipeline.Geo.TreePreparer.GroupsFile>(Path.Combine(Paths.Discover(null).StaticDir, "alberi.json")).Groups;
        Assert.Equal(groups.Values.Sum(c => c.Length), groups.Values.SelectMany(c => c).Distinct().Count());
        foreach (var s in AllSpecies)
        {
            Assert.Equal(groups.Keys.Order(), s.Trees!.Keys.Order());
            Assert.All(s.Trees, t => Assert.InRange(t.Value, t.Key == "esotiche" ? 0.35 : 0.7, t.Key == "esotiche" ? 0.35 : 1));
        }
        // fonti deboli: gli alberi ospiti tolgono al massimo circa il 5%
        foreach (var s in AllSpecies.Where(s => s.Id is "brumale" or "macrosporum"))
            Assert.All(s.Trees!.Where(t => t.Key != "esotiche"), t => Assert.True(t.Value >= 0.94));
        var known = groups.Keys.ToHashSet();
        Assert.All(Json.Read<List<Comune>>(Paths.Discover(null).ComuniFile).Where(c => c.Trees is not null), c =>
        {
            Assert.Subset(known, c.Trees!.Keys.ToHashSet());
            Assert.InRange(c.Trees.Values.Sum(), 0.85, 1.05);
        });
    }

    [Fact]
    public void ComposizioneDeiBoschi_QuoteESogliaMinima()
    {
        Assert.Null(TartufoMap.Pipeline.Geo.TreePreparer.Mix(new Dictionary<string, int>(), 100));
        Assert.Null(TartufoMap.Pipeline.Geo.TreePreparer.Mix(new Dictionary<string, int> { ["cerro"] = 1 }, 100));
        Assert.Equal(new Dictionary<string, double> { ["cerro"] = 0.75, ["faggio"] = 0.25 },
            TartufoMap.Pipeline.Geo.TreePreparer.Mix(new Dictionary<string, int> { ["faggio"] = 10, ["cerro"] = 30 }, 100));
    }
}
