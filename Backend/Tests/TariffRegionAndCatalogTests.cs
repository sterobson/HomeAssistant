using HomeAssistant.apps.Energy.Octopus;
using HomeAssistant.Services.Energy.Tariffs;
using HomeAssistant.Shared.Energy;
using Shouldly;

namespace HomeAssistant.Tests;

/// <summary>The region lookup (from the tariff code the house's Octopus entities carry), the rate series, and which products stand for which tariff.</summary>
[TestClass]
public sealed class TariffRegionAndCatalogTests
{
    // ----- Region lookup -----

    [TestMethod]
    [DataRow("E-1R-IOG-SMB-FIX-12M-26-10-01-F", "F", "IOG-SMB-FIX-12M-26-10-01")]
    [DataRow("E-1R-OUTGOING-VAR-24-10-26-F", "F", "OUTGOING-VAR-24-10-26")]
    [DataRow("E-1R-GO-VAR-22-10-14-C", "C", "GO-VAR-22-10-14")]
    [DataRow("E-2R-SUPER-GREEN-24M-21-07-30-P", "P", "SUPER-GREEN-24M-21-07-30")]
    public void ARegion_IsTheLastLetterOfTheTariffCode_AndTheProductIsWhatLiesBetween(string code, string region, string product)
    {
        TariffRegion.FromTariffCode(code).ShouldBe(region);
        TariffRegion.ProductOf(code).ShouldBe(product);
        TariffRegion.NameOf(region).ShouldNotBeNullOrEmpty();
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("sensor.octopus_energy_electricity_current_rate")]
    [DataRow("E-1R-GO-VAR-22-10-14")]
    [DataRow("E-1R-GO-VAR-22-10-14-Z")]
    [DataRow("E-1R-GO-VAR-22-10-14-I")]
    [DataRow("G-1R-SVR-VAR-22-11-01-F")]
    public void ACodeThatDoesNotEndInARealRegion_HasNone_NeverAGuess(string? code)
    {
        TariffRegion.FromTariffCode(code).ShouldBeNull();
        TariffRegion.ProductOf(code).ShouldBeNull();
    }

    [TestMethod]
    public void ThereAreFourteenRegions_WithoutIAndO()
    {
        TariffRegion.Names.Count.ShouldBe(14);
        TariffRegion.Names.ContainsKey("I").ShouldBeFalse();
        TariffRegion.Names.ContainsKey("O").ShouldBeFalse();
        TariffRegion.NameOf("F").ShouldBe("North East England");
        TariffRegion.NameOf("Q").ShouldBeNull();
    }

    [TestMethod]
    public void TariffCodes_AreFoundInEntityAttributes_OnceEach()
    {
        // The attribute values of the live house's rate entities, 2026-12-02: the code is in `tariff_code` or `tariff`, among other text.
        List<string> codes = TariffRegion.FindTariffCodes(
        [
            "E-1R-IOG-SMB-FIX-12M-26-10-01-F",
            "Current rate for E-1R-IOG-SMB-FIX-12M-26-10-01-F (electricity)",
            null,
            "kWh",
            "E-1R-OUTGOING-VAR-24-10-26-F",
        ]);

        codes.ShouldBe(["E-1R-IOG-SMB-FIX-12M-26-10-01-F", "E-1R-OUTGOING-VAR-24-10-26-F"]);
    }

    [TestMethod]
    public void TheRequest_AcceptsOnlyARealMonthRegionAndExport()
    {
        new TariffWhatIfRequestDto { Month = "2026-11", Region = "F", Export = "outgoing" }.IsValid().ShouldBeTrue();
        new TariffWhatIfRequestDto { Month = "2026-11", Region = null, Export = "fixed" }.IsValid().ShouldBeTrue();
        new TariffWhatIfRequestDto { Month = "2026-13" }.IsValid().ShouldBeFalse();
        new TariffWhatIfRequestDto { Month = "2026-1" }.IsValid().ShouldBeFalse();
        new TariffWhatIfRequestDto { Month = "2026-11", Region = "I" }.IsValid().ShouldBeFalse();
        new TariffWhatIfRequestDto { Month = "2026-11", Region = "FF" }.IsValid().ShouldBeFalse();
        new TariffWhatIfRequestDto { Month = "2026-11", Export = "agile" }.IsValid().ShouldBeFalse();
    }

    [TestMethod]
    public void TheTariffsAsked_AreKnownIdsEachOnce_AndNoneOrAnEmptyListMeansAll()
    {
        new TariffWhatIfRequestDto { Month = "2026-11", Tariffs = null }.IsValid().ShouldBeTrue();
        new TariffWhatIfRequestDto { Month = "2026-11", Tariffs = [] }.IsValid().ShouldBeTrue();
        new TariffWhatIfRequestDto { Month = "2026-11", Tariffs = ["go", "agile"] }.IsValid().ShouldBeTrue();
        new TariffWhatIfRequestDto { Month = "2026-11", Tariffs = [.. TariffWhatIfRequestDto.KnownTariffIds] }.IsValid().ShouldBeTrue();
        new TariffWhatIfRequestDto { Month = "2026-11", Tariffs = ["go", "go"] }.IsValid().ShouldBeFalse();
        new TariffWhatIfRequestDto { Month = "2026-11", Tariffs = ["economy7"] }.IsValid().ShouldBeFalse();
        new TariffWhatIfRequestDto { Month = "2026-11", Tariffs = ["GO"] }.IsValid().ShouldBeFalse();
        new TariffWhatIfRequestDto { Month = "2026-11", Tariffs = [.. TariffWhatIfRequestDto.KnownTariffIds, "go"] }.IsValid().ShouldBeFalse();
    }

    [TestMethod]
    public void TheIdsTheFunctionsAppChecksAgainst_AreTheCatalogsOwn_InTheOrderOfTheTable()
    {
        // The Functions app links the DTO and cannot see the catalog, so its list of ids is a copy: this is what keeps the two together.
        TariffCatalog.Choose(NovemberFirst(), TariffWhatIfRequestDto.ExportOutgoing).Select(o => o.Id).ShouldBe(TariffWhatIfRequestDto.KnownTariffIds);
    }

    // ----- Rate series -----

    private static OctopusTariffRate Rate(double pence, string from, string? to, string? payment = null) => new()
    {
        ValueIncVat = (decimal)pence,
        ValidFrom = DateTime.Parse(from, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal),
        ValidTo = to == null ? null : DateTime.Parse(to, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal),
        PaymentMethod = payment,
    };

    private static DateTimeOffset Utc(string iso) => DateTimeOffset.Parse(iso, null, System.Globalization.DateTimeStyles.AssumeUniversal);

    [TestMethod]
    public void ARate_IsTheRecordInForceAtThatInstant_AndNullWhereThereIsNone()
    {
        RateSeries series = new([Rate(9.4, "2026-11-01T00:30:00Z", "2026-11-01T05:30:00Z"), Rate(33, "2026-11-01T05:30:00Z", null)]);

        series.At(Utc("2026-11-01T00:29:59Z")).ShouldBeNull();
        series.At(Utc("2026-11-01T00:30:00Z")).ShouldBe(9.4);
        series.At(Utc("2026-11-01T05:29:59Z")).ShouldBe(9.4);
        series.At(Utc("2026-11-01T05:30:00Z")).ShouldBe(33);
        series.At(Utc("2030-01-01T00:00:00Z")).ShouldBe(33);
        series.Range(Utc("2026-11-01T00:00:00Z"), Utc("2026-11-02T00:00:00Z")).ShouldBe((9.4, 33));
    }

    [TestMethod]
    public void ASeriesThatStopsShortOfTheMonth_IsReportedAsAGap_NeverPricedAsFree()
    {
        RateSeries ends = new([Rate(20, "2026-11-01T00:00:00Z", "2026-11-20T00:00:00Z")]);
        RateSeries starts = new([Rate(20, "2026-11-05T00:00:00Z", null)]);
        RateSeries middle = new([Rate(20, "2026-11-01T00:00:00Z", "2026-11-10T00:00:00Z"), Rate(21, "2026-11-12T00:00:00Z", null)]);
        RateSeries whole = new([Rate(20, "2026-11-01T00:00:00Z", "2026-11-10T00:00:00Z"), Rate(21, "2026-11-10T00:00:00Z", null)]);
        DateTimeOffset from = Utc("2026-11-01T00:00:00Z");
        DateTimeOffset to = Utc("2026-12-01T00:00:00Z");

        ends.FirstGap(from, to).ShouldBe(Utc("2026-11-20T00:00:00Z"));
        starts.FirstGap(from, to).ShouldBe(from);
        middle.FirstGap(from, to).ShouldBe(Utc("2026-11-10T00:00:00Z"));
        whole.FirstGap(from, to).ShouldBeNull();
        new RateSeries([]).Covers(from, to).ShouldBeFalse();
        new RateSeries([]).IsEmpty.ShouldBeTrue();
    }

    [TestMethod]
    public void ARateListedOncePerPaymentMethod_UsesDirectDebit_AndNotTheDuplicate()
    {
        // Flexible Octopus, read live 2026-12-02: one record per payment method, from the same instant.
        RateSeries series = new([Rate(26.8904, "2026-09-30T23:00:00Z", null, "NON_DIRECT_DEBIT"), Rate(25.4552, "2026-09-30T23:00:00Z", null, "DIRECT_DEBIT")]);

        series.At(Utc("2026-11-10T12:00:00Z")).ShouldBe(25.4552);
    }

    // ----- Which products stand for which tariff -----

    private static OctopusProduct Product(string code, string direction, string display, bool variable, string from = "2024-01-01T00:00:00Z", string brand = "OCTOPUS_ENERGY") => new()
    {
        Code = code, Direction = direction, DisplayName = display, FullName = display, IsVariable = variable, Brand = brand, AvailableFrom = Utc(from),
    };

    /// <summary>An excerpt of what Octopus listed as available on 2026-11-01 (read from the public API on 2026-12-02), with a few of its look-alikes.</summary>
    private static List<OctopusProduct> NovemberFirst() =>
    [
        Product("AGILE-24-10-01", "IMPORT", "Agile Octopus", true, "2024-10-01T00:00:00Z"),
        Product("AGILE-OUTGOING-19-05-13", "EXPORT", "Agile Outgoing Octopus", true, "2018-01-01T00:00:00Z"),
        Product("COSY-22-12-08", "IMPORT", "Cosy Octopus", true, "2022-12-13T00:00:00Z"),
        Product("COSY-FIX-12M-26-10-30", "IMPORT", "Cosy Octopus 12M Fixed", false, "2026-10-30T00:00:00Z"),
        Product("FLUX-EXPORT-23-02-14", "EXPORT", "Octopus Flux Export", true, "2023-02-14T00:00:00Z"),
        Product("FLUX-IMPORT-23-02-14", "IMPORT", "Octopus Flux Import", true, "2023-02-14T00:00:00Z"),
        Product("INTELLI-FLUX-IMPORT-23-07-14", "IMPORT", "Intelligent Octopus Flux Import", true, "2023-07-13T00:00:00Z"),
        Product("GO-FIX-12M-26-10-30", "IMPORT", "Octopus Go 12M Fixed", false, "2026-10-30T00:00:00Z"),
        Product("GO-VAR-22-10-14", "IMPORT", "Octopus Go", true, "2022-10-14T00:00:00Z"),
        Product("IOG-SMB-FIX-12M-26-10-27", "IMPORT", "Intelligent Octopus Go 12M Fixed", false, "2026-10-27T00:00:00Z"),
        Product("IOG-SMB-FIX-OEV-12M-26-10-27", "IMPORT", "Intelligent Octopus Go 12M Fixed - EV Saver", false, "2026-10-27T00:00:00Z"),
        Product("IOG-SMB-VAR-26-10-29", "IMPORT", "Intelligent Octopus Go Max", true, "2026-10-29T00:00:00Z"),
        Product("OUTGOING-PRIME-FIX-12M-26-06-23", "EXPORT", "Prime Outgoing Octopus 12M Fixed", false, "2026-06-23T00:00:00Z"),
        Product("OUTGOING-SEG-FIX-12M-20-07-07", "EXPORT", "Octopus Outgoing Smart Export Guarantee", false, "2020-07-14T00:00:00Z"),
        Product("OUTGOING-SEG-FIX-12M-26-10-21", "EXPORT", "Octopus Outgoing Smart Export Guarantee", false, "2026-10-23T00:00:00Z"),
        Product("OUTGOING-VAR-24-10-26", "EXPORT", "Outgoing Octopus", true, "2024-10-28T00:00:00Z"),
        Product("VAR-22-11-01", "IMPORT", "Flexible Octopus", true, "2023-03-28T00:00:00Z"),
        Product("COOP-VAR-23-04-01", "IMPORT", "Co-op Flexible", true, "2023-04-01T00:00:00Z", "COOP_ENERGY"),
        new OctopusProduct { Code = "PREPAY-VAR-18-09-21", Direction = "IMPORT", DisplayName = "Octopus Key and Card", IsVariable = true, IsPrepay = true, Brand = "OCTOPUS_ENERGY" },
    ];

    [TestMethod]
    public void TheRowsAreTheSevenTariffs_EachOnTheRightProduct_AndTrackerIsNotListed()
    {
        List<TariffOption> options = TariffCatalog.Choose(NovemberFirst(), TariffWhatIfRequestDto.ExportOutgoing);

        options.Select(o => o.Id).ShouldBe(["iog", "go", "flux", "agile", "cosy", "tracker", "flexible"]);
        TariffOption iog = options[0];
        iog.ImportProduct.ShouldBe("IOG-SMB-FIX-12M-26-10-27"); // not the OEV one, not "Go Max"
        iog.ExportProduct.ShouldBe("OUTGOING-VAR-24-10-26");
        iog.CarAtNightRate.ShouldBeTrue();
        options[1].ImportProduct.ShouldBe("GO-VAR-22-10-14"); // variable beats the 12-month fixed one
        options[2].ImportProduct.ShouldBe("FLUX-IMPORT-23-02-14"); // not "Intelligent Octopus Flux"
        options[2].ExportProduct.ShouldBe("FLUX-EXPORT-23-02-14"); // Flux pays by its own export
        options[3].ExportProduct.ShouldBe("AGILE-OUTGOING-19-05-13"); // so does Agile
        options[4].ImportProduct.ShouldBe("COSY-22-12-08");
        options[6].ImportProduct.ShouldBe("VAR-22-11-01");

        TariffOption tracker = options[5];
        tracker.Unavailable.ShouldNotBeNull();
        tracker.ImportProduct.ShouldBeNull();
        options.Where(o => o.Id != "tracker").ShouldAllBe(o => o.Unavailable == null && o.Rules.Count > 0);
    }

    [TestMethod]
    public void OutgoingFixed_IsTheNewestFixedSmartExportGuaranteeProduct()
    {
        List<TariffOption> options = TariffCatalog.Choose(NovemberFirst(), TariffWhatIfRequestDto.ExportFixed);

        options[0].ExportProduct.ShouldBe("OUTGOING-SEG-FIX-12M-26-10-21");
        options[0].ExportName.ShouldBe("Outgoing Fixed");
        options[2].ExportProduct.ShouldBe("FLUX-EXPORT-23-02-14");
    }

    [TestMethod]
    public void ATariffWithNoExportProduct_IsUnavailable_NotPricedWithoutExport()
    {
        List<OctopusProduct> noExport = [.. NovemberFirst().Where(p => !p.IsExport)];

        List<TariffOption> options = TariffCatalog.Choose(noExport, TariffWhatIfRequestDto.ExportOutgoing);

        options.Where(o => o.Id != "tracker").ShouldAllBe(o => o.Unavailable != null && o.ExportProduct == null);
    }

    [TestMethod]
    [DataRow("E-1R-IOG-SMB-FIX-12M-26-10-01-F", "iog")]
    [DataRow("E-1R-INTELLI-FIX-12M-25-08-29-F", "iog")]
    [DataRow("E-1R-GO-VAR-22-10-14-F", "go")]
    [DataRow("E-1R-FLUX-IMPORT-23-02-14-A", "flux")]
    [DataRow("E-1R-AGILE-24-10-01-C", "agile")]
    [DataRow("E-1R-COSY-22-12-08-F", "cosy")]
    [DataRow("E-1R-VAR-22-11-01-F", "flexible")]
    [DataRow("E-1R-INTELLI-FLUX-IMPORT-23-07-14-F", null)]
    [DataRow("E-1R-OUTGOING-VAR-24-10-26-F", null)]
    public void TheHousesOwnTariffCode_IsMatchedToItsRow(string code, string? id)
    {
        TariffCatalog.FamilyOf(code).ShouldBe(id);
    }
}
