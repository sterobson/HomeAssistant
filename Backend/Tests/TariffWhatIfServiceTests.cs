using HomeAssistant.apps.Energy.Octopus;
using HomeAssistant.Services;
using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Tariffs;
using HomeAssistant.Shared;
using HomeAssistant.Shared.Energy;
using Microsoft.Extensions.Logging;
using NetDaemon.HassModel;
using NetDaemon.HassModel.Entities;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace HomeAssistant.Tests;

/// <summary>Octopus's public API as the client meets it (shapes read live on 2026-12-02), and the service that prices a month from it, with fakes.</summary>
[TestClass]
public sealed class TariffWhatIfServiceTests
{
    private static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

    private static DateTimeOffset Utc(string iso) => DateTimeOffset.Parse(iso, null, System.Globalization.DateTimeStyles.AssumeUniversal);

    // ----- The client -----

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!.ToString());
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private static OctopusTariffClient Client(StubHandler handler) =>
        new(new HttpClient(handler), Substitute.For<ILogger<OctopusTariffClient>>(), null, TimeProvider.System, London, TimeSpan.Zero);

    private const string IogDetail = """
        {"code":"IOG-SMB-FIX-12M-26-10-27","single_register_electricity_tariffs":{},"four_rate_ev_electricity_tariffs":{"_F":{"direct_debit_monthly":{"code":"E-1R-IOG-SMB-FIX-12M-26-10-27-F","standing_charge_inc_vat":60.97}}}}
        """;

    [TestMethod]
    public async Task AFourRateTariff_HasItsNightWindowPlacedFromTheDayAndNightRates()
    {
        // Intelligent Go publishes one open-ended day record and one night record and no unit-rates of its own (live, 2026-12-02).
        StubHandler handler = new(r => r.RequestUri!.AbsolutePath switch
        {
            "/v1/products/IOG-SMB-FIX-12M-26-10-27/" => Json(IogDetail),
            string p when p.EndsWith("/standard-unit-rates/") => Json("""{"count":0,"next":null,"results":[]}"""),
            string p when p.EndsWith("/day-unit-rates/") => Json("""{"count":1,"next":null,"results":[{"value_inc_vat":37.2179,"valid_from":"2026-10-27T00:00:00Z","valid_to":null,"payment_method":null}]}"""),
            string p when p.EndsWith("/night-unit-rates/") => Json("""{"count":1,"next":null,"results":[{"value_inc_vat":7.9,"valid_from":"2026-10-27T00:00:00Z","valid_to":null,"payment_method":null}]}"""),
            string p when p.EndsWith("/standing-charges/") => Json("""{"count":1,"next":null,"results":[{"value_inc_vat":60.97,"valid_from":"2026-10-27T00:00:00Z","valid_to":null,"payment_method":null}]}"""),
            _ => Json("{}", HttpStatusCode.NotFound),
        });

        TariffRatesResult result = await Client(handler).GetRatesAsync("IOG-SMB-FIX-12M-26-10-27", "F", Utc("2026-11-01T00:00:00Z"), Utc("2026-12-01T00:00:00Z"), CancellationToken.None);

        result.Error.ShouldBeNull();
        result.Rates!.TariffCode.ShouldBe("E-1R-IOG-SMB-FIX-12M-26-10-27-F");
        result.Rates.Unit.At(Utc("2026-11-10T02:00:00Z")).ShouldBe(7.9);
        result.Rates.Unit.At(Utc("2026-11-10T12:00:00Z")).ShouldBe(37.2179);
        result.Rates.Unit.At(Utc("2026-11-10T23:30:00Z")).ShouldBe(7.9);
        result.Rates.Standing.At(Utc("2026-11-10T12:00:00Z")).ShouldBe(60.97);
        result.Rates.Unit.Covers(Utc("2026-11-01T00:00:00Z"), Utc("2026-12-01T00:00:00Z")).ShouldBeTrue();
    }

    [TestMethod]
    public async Task ARegionThatTheProductDoesNotOffer_IsReportedAsSuch()
    {
        StubHandler handler = new(_ => Json(IogDetail));

        TariffRatesResult result = await Client(handler).GetRatesAsync("IOG-SMB-FIX-12M-26-10-27", "Z", Utc("2026-11-01T00:00:00Z"), Utc("2026-12-01T00:00:00Z"), CancellationToken.None);

        result.Rates.ShouldBeNull();
        result.Error.ShouldBe("Not offered in region Z");
    }

    [TestMethod]
    public async Task OctopusSometimesAnswers410_ThenTheSameRequestWorks_SoItIsRetried()
    {
        int calls = 0;
        StubHandler handler = new(r =>
        {
            if (r.RequestUri!.AbsolutePath == "/v1/products/" && calls++ < 2)
            {
                return Json("{}", HttpStatusCode.Gone);
            }

            return Json("""{"count":1,"next":null,"results":[{"code":"GO-VAR-22-10-14","direction":"IMPORT","display_name":"Octopus Go","is_variable":true,"is_prepay":false,"is_business":false,"is_tracker":false,"brand":"OCTOPUS_ENERGY","available_from":"2022-10-14T00:00:00+01:00","available_to":null}]}""");
        });

        IReadOnlyList<OctopusProduct>? products = await Client(handler).GetProductsAsync(Utc("2026-11-01T00:00:00Z"), CancellationToken.None);

        products.ShouldNotBeNull();
        products!.Single().Code.ShouldBe("GO-VAR-22-10-14");
        calls.ShouldBe(3);
        handler.Urls[0].ShouldContain("available_at=2026-11-01T00:00:00Z");
    }

    [TestMethod]
    public async Task OctopusThatNeverAnswers_GivesNothing_NotAnEmptyList()
    {
        StubHandler handler = new(_ => Json("{}", HttpStatusCode.Gone));

        IReadOnlyList<OctopusProduct>? products = await Client(handler).GetProductsAsync(Utc("2026-11-01T00:00:00Z"), CancellationToken.None);
        TariffRatesResult rates = await Client(handler).GetRatesAsync("GO-VAR-22-10-14", "F", Utc("2026-11-01T00:00:00Z"), Utc("2026-12-01T00:00:00Z"), CancellationToken.None);

        products.ShouldBeNull();
        rates.Rates.ShouldBeNull();
        rates.Error.ShouldNotBeNullOrEmpty();
    }

    [TestMethod]
    public async Task APagedAnswer_IsFollowedToTheEnd_AndARecordWithNoStartApplies_FromTheBeginning()
    {
        // A 31-day Agile month is 1,488 half hours against a page of 1,500, so a following page must not be dropped; Agile Outgoing's
        // standing charge has valid_from null (live, 2026-12-02).
        const string detail = """{"single_register_electricity_tariffs":{"_F":{"direct_debit_monthly":{"code":"E-1R-AGILE-24-10-01-F"}}}}""";
        StubHandler handler = new(r =>
        {
            string url = r.RequestUri!.ToString();
            if (r.RequestUri.AbsolutePath == "/v1/products/AGILE-24-10-01/")
            {
                return Json(detail);
            }

            if (url.Contains("standard-unit-rates") && !url.Contains("page=2"))
            {
                return Json("""{"count":2,"next":"https://api.octopus.energy/v1/products/AGILE-24-10-01/electricity-tariffs/E-1R-AGILE-24-10-01-F/standard-unit-rates/?page=2","results":[{"value_inc_vat":40.5,"valid_from":"2026-11-01T00:30:00Z","valid_to":"2026-11-01T01:00:00Z"}]}""");
            }

            if (url.Contains("standard-unit-rates"))
            {
                return Json("""{"count":2,"next":null,"results":[{"value_inc_vat":39.1,"valid_from":"2026-11-01T00:00:00Z","valid_to":"2026-11-01T00:30:00Z"}]}""");
            }

            return Json("""{"count":1,"next":null,"results":[{"value_inc_vat":0.0,"valid_from":null,"valid_to":null,"payment_method":null}]}""");
        });

        TariffRatesResult result = await Client(handler).GetRatesAsync("AGILE-24-10-01", "F", Utc("2026-11-01T00:00:00Z"), Utc("2026-11-01T01:00:00Z"), CancellationToken.None);

        result.Rates.ShouldNotBeNull();
        result.Rates!.Unit.At(Utc("2026-11-01T00:15:00Z")).ShouldBe(39.1);
        result.Rates.Unit.At(Utc("2026-11-01T00:45:00Z")).ShouldBe(40.5);
        result.Rates.Standing.At(Utc("2026-11-01T00:00:00Z")).ShouldBe(0);
    }

    [TestMethod]
    public void ThePaymentMethodKey_IsDirectDebitWhenOffered_ElseTheOnlyOne()
    {
        using JsonDocument flexible = JsonDocument.Parse("""{"single_register_electricity_tariffs":{"_F":{"varying":{"code":"E-1R-VAR-22-11-01-F"}}}}""");
        using JsonDocument both = JsonDocument.Parse("""{"single_register_electricity_tariffs":{"_F":{"direct_debit_monthly":{"code":"A-F"},"varying":{"code":"B-F"}}}}""");

        OctopusTariffClient.FindTariffCode(flexible.RootElement, "F").ShouldBe(("E-1R-VAR-22-11-01-F", false));
        OctopusTariffClient.FindTariffCode(both.RootElement, "F").ShouldBe(("A-F", false));
        OctopusTariffClient.FindTariffCode(both.RootElement, "G").ShouldBe((null, false));
    }

    // ----- The service -----

    private sealed class LondonClock : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => London;

        public override DateTimeOffset GetUtcNow() => Utc("2026-12-02T12:00:00Z");
    }

    /// <summary>Every product but Agile has a flat 20p import (and 10p export) over the month; Agile's region is "not offered"; Tracker is not listed.</summary>
    private sealed class FakeOctopus : IOctopusTariffSource
    {
        public Task<IReadOnlyList<OctopusProduct>?> GetProductsAsync(DateTimeOffset availableAt, CancellationToken cancellationToken)
        {
            OctopusProduct P(string code, string direction, string name, bool variable) => new()
            {
                Code = code, Direction = direction, DisplayName = name, IsVariable = variable, Brand = "OCTOPUS_ENERGY", AvailableFrom = Utc("2024-01-01T00:00:00Z"),
            };

            IReadOnlyList<OctopusProduct>? products =
            [
                P("IOG-SMB-FIX-12M-26-10-27", "IMPORT", "Intelligent Octopus Go 12M Fixed", false), P("GO-VAR-22-10-14", "IMPORT", "Octopus Go", true),
                P("FLUX-IMPORT-23-02-14", "IMPORT", "Octopus Flux Import", true), P("FLUX-EXPORT-23-02-14", "EXPORT", "Octopus Flux Export", true),
                P("AGILE-24-10-01", "IMPORT", "Agile Octopus", true), P("AGILE-OUTGOING-19-05-13", "EXPORT", "Agile Outgoing Octopus", true),
                P("COSY-22-12-08", "IMPORT", "Cosy Octopus", true), P("VAR-22-11-01", "IMPORT", "Flexible Octopus", true), P("OUTGOING-VAR-24-10-26", "EXPORT", "Outgoing Octopus", true),
            ];
            return Task.FromResult(products);
        }

        public Task<TariffRatesResult> GetRatesAsync(string productCode, string region, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
        {
            if (productCode.StartsWith("AGILE-24", StringComparison.Ordinal))
            {
                return Task.FromResult(new TariffRatesResult(null, $"Not offered in region {region}"));
            }

            double pence = productCode.Contains("OUTGOING", StringComparison.Ordinal) || productCode.Contains("EXPORT", StringComparison.Ordinal) ? 10 : 20;
            OctopusTariffRate Flat(double value) => new() { ValueIncVat = (decimal)value, ValidFrom = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
            return Task.FromResult(new TariffRatesResult(new TariffRates("E-1R-" + productCode + "-" + region, new RateSeries([Flat(pence)]), new RateSeries([Flat(50)])), null));
        }
    }

    private static (TariffWhatIfService Sut, List<TariffWhatIfResultDto> Published) CreateService(bool withBattery = true, IHaContext? ha = null, IOctopusTariffSource? octopusSource = null)
    {
        IAutoPlanService plans = Substitute.For<IAutoPlanService>();
        plans.CurrentBattery.Returns(withBattery ? new AutoBattery(20.4, 4.08, 5, 8, 3.68) : null);
        IEnergyHistoryApiClient history = Substitute.For<IEnergyHistoryApiClient>();
        history.GetDayAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(call =>
        {
            string date = (string)call[1];
            if (date == "2026-11-09")
            {
                return Task.FromResult<List<EnergyBackfillPoint>?>(null); // unreadable
            }

            // A night of cheap charging, a sunny midday and an evening peak.
            List<EnergyBackfillPoint> points = [.. Enumerable.Range(0, 24).Select(h => new EnergyBackfillPoint
            {
                Hour = h,
                GridKwh = h < 5 ? 2.5 : h is >= 11 and <= 14 ? -0.8 : h is >= 17 and <= 21 ? 0.7 : 0.1,
                SolarKwh = h is >= 9 and <= 15 ? 1.2 : 0,
                HouseKwh = h < 5 ? 0.5 : 0.7,
                ImportCostPence = 20,
                ExportCostPence = 0,
            })];
            return Task.FromResult<List<EnergyBackfillPoint>?>(points);
        });

        // What the service posts to the Functions app, copied as it goes (the service keeps changing its own result).
        List<TariffWhatIfResultDto> published = [];
        ITariffWhatIfApiClient api = Substitute.For<ITariffWhatIfApiClient>();
        api.PostResultAsync(Arg.Any<string>(), Arg.Any<TariffWhatIfResultDto>()).Returns(call =>
        {
            lock (published)
            {
                published.Add(JsonSerializer.Deserialize<TariffWhatIfResultDto>(JsonSerializer.Serialize(call[1]))!);
            }

            return Task.FromResult(true);
        });
        TariffWhatIfService sut = new(Substitute.For<ISignalRConnectionService>(), plans, octopusSource ?? new FakeOctopus(), history, ha ?? Substitute.For<IHaContext>(),
            api, new WebSynchronisationConfiguration { HouseId = "TEST-HOUSE" }, new LondonClock(), Substitute.For<ILogger<TariffWhatIfService>>());
        return (sut, published);
    }

    private static TariffWhatIfRequestDto Request() => new() { RequestId = "r1", Month = "2026-11", Region = "F", Export = TariffWhatIfRequestDto.ExportOutgoing };

    [TestMethod]
    public async Task TheMonthIsAnsweredRepricedFirst_ThenPlannedTariffByTariff_AndTheLastMessageIsFinal()
    {
        (TariffWhatIfService sut, List<TariffWhatIfResultDto> published) = CreateService();
        List<string> seen = [];

        await sut.AnswerAsync(Request(), result =>
        {
            published.Add(JsonSerializer.Deserialize<TariffWhatIfResultDto>(JsonSerializer.Serialize(result))!); // a copy: the service keeps changing its own
            return Task.CompletedTask;
        }, "TEST-HOUSE");

        published.Count.ShouldBe(1 + 5); // repriced, then one per tariff that can be planned (IOG, Go, Flux, Cosy, Flexible)
        published[0].Final.ShouldBeFalse();
        published[0].Tariffs.Where(t => t.Available).ShouldAllBe(t => t.Repriced != null && t.Planned == null);
        published[^1].Final.ShouldBeTrue();
        published.Take(published.Count - 1).ShouldAllBe(p => !p.Final);
        published.Select(p => p.Tariffs.Count(t => t.Planned != null)).ShouldBe([0, 1, 2, 3, 4, 5]);

        TariffWhatIfResultDto last = published[^1];
        last.Ok.ShouldBeTrue();
        last.Region.ShouldBe("F");
        last.RegionSource.ShouldBe("request");
        last.Tariffs.Select(t => t.Id).ShouldBe(["iog", "go", "flux", "agile", "cosy", "tracker", "flexible"]);
        last.Data!.DaysInMonth.ShouldBe(30);
        last.Data.MissingHours.ShouldBe(24); // the day the server could not be read
        last.Data.MissingDays.Single().Date.ShouldBe("2026-11-09");
        last.Notes.ShouldContain(n => n.Contains("could not be read from the server"));
        last.Notes.ShouldContain(n => n.Contains("left out of every figure"));
    }

    [TestMethod]
    public async Task ATariffThatCannotBePriced_SaysWhy_AndHasNoFigures_NeverZero()
    {
        (TariffWhatIfService sut, List<TariffWhatIfResultDto> published) = CreateService();
        TariffWhatIfResultDto? last = null;

        await sut.AnswerAsync(Request(), result =>
        {
            last = JsonSerializer.Deserialize<TariffWhatIfResultDto>(JsonSerializer.Serialize(result));
            return Task.CompletedTask;
        }, "TEST-HOUSE");

        TariffResultDto agile = last!.Tariffs.Single(t => t.Id == "agile");
        agile.Available.ShouldBeFalse();
        agile.Reason.ShouldContain("Not offered in region F");
        agile.Repriced.ShouldBeNull();
        agile.Planned.ShouldBeNull();
        TariffResultDto tracker = last.Tariffs.Single(t => t.Id == "tracker");
        tracker.Available.ShouldBeFalse();
        tracker.Reason.ShouldContain("no Tracker product");
        published.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task TheFigures_AreSelfConsistent_AndEveryTariffStartsFromTheSameCharge()
    {
        (TariffWhatIfService sut, _) = CreateService();
        TariffWhatIfResultDto? last = null;

        await sut.AnswerAsync(Request(), result =>
        {
            last = JsonSerializer.Deserialize<TariffWhatIfResultDto>(JsonSerializer.Serialize(result));
            return Task.CompletedTask;
        }, "TEST-HOUSE");

        foreach (TariffResultDto t in last!.Tariffs.Where(t => t.Available))
        {
            t.Repriced!.TotalPence.ShouldBe(t.Repriced.ImportPence - t.Repriced.ExportPence + t.Repriced.StandingPence, 0.05);
            t.Repriced.StandingPence.ShouldBe(30 * 50);
            t.Planned!.TotalPence.ShouldBe(t.Planned.ImportPence - t.Planned.ExportPence + t.Planned.StandingPence + t.Planned.ChargeAdjustmentPence, 0.05);
            t.Planned.StartChargePercent.ShouldBe(50, 0.1);
            t.Days.Count.ShouldBe(30);
            t.Days.Single(d => d.Date == "2026-11-09").RepricedPence.ShouldBeNull(); // no data that day: no figure, not a zero
        }

        last.Actual!.Cost.StandingPence.ShouldBe(0); // the house's own tariff is unknown here, so no standing charge is invented
        last.Actual.StandingFrom.ShouldBeNull();
        last.Notes.ShouldContain(n => n.Contains("no standing charge"));
    }

    private static IHaContext HaWithOctopusEntities()
    {
        IHaContext ha = Substitute.For<IHaContext>();
        ha.GetState(Arg.Any<string>()).Returns((EntityState?)null);
        // As the live house's entities read on 2026-12-02: the tariff code is in an attribute, import and export entities apart.
        (string Id, string Json)[] entities =
        [
            ("sensor.octopus_energy_electricity_abc_123_current_rate", "{ \"tariff\": \"E-1R-IOG-SMB-FIX-12M-26-10-01-F\", \"unit\": \"GBP/kWh\" }"),
            ("sensor.octopus_energy_electricity_abc_123_export_current_rate", "{ \"tariff\": \"E-1R-OUTGOING-VAR-24-10-26-F\" }"),
            ("sensor.solax_inverter_battery_capacity", "{ \"tariff\": \"E-1R-GO-VAR-22-10-14-C\" }"),
        ];
        List<Entity> all = [];
        foreach ((string id, string json) in entities)
        {
            ha.GetState(id).Returns(new EntityState { EntityId = id, AttributesJson = JsonDocument.Parse(json).RootElement });
            all.Add(new Entity(ha, id));
        }

        ha.GetAllEntities().Returns(all);
        return ha;
    }

    [TestMethod]
    public async Task TheHousesRegionAndOwnTariff_AreReadFromItsOctopusEntities_AndItsStandingChargeIsAddedToWhatWasPaid()
    {
        (TariffWhatIfService sut, _) = CreateService(ha: HaWithOctopusEntities());
        TariffWhatIfResultDto? last = null;
        TariffWhatIfRequestDto request = Request();
        request.Region = null;

        await sut.AnswerAsync(request, result =>
        {
            last = JsonSerializer.Deserialize<TariffWhatIfResultDto>(JsonSerializer.Serialize(result));
            return Task.CompletedTask;
        }, "TEST-HOUSE");

        last!.Region.ShouldBe("F"); // not the C of the inverter entity: only the Octopus integration's entities are read
        last.RegionName.ShouldBe("North East England");
        last.RegionSource.ShouldBe("tariff code");
        last.CurrentTariffCode.ShouldBe("E-1R-IOG-SMB-FIX-12M-26-10-01-F");
        last.CurrentId.ShouldBe("iog");
        last.Tariffs.Single(t => t.Current).Id.ShouldBe("iog");
        last.Actual!.StandingFrom.ShouldBe("Intelligent Go");
        last.Actual.Cost.StandingPence.ShouldBe(30 * 50);
        last.Actual.Cost.TotalPence.ShouldBe(last.Actual.Cost.ImportPence - last.Actual.Cost.ExportPence + last.Actual.Cost.StandingPence, 0.05);
    }

    [TestMethod]
    public async Task WithoutARegion_TheAppSaysSo_AndPricesNothing()
    {
        (TariffWhatIfService sut, _) = CreateService();
        TariffWhatIfResultDto? last = null;
        TariffWhatIfRequestDto request = Request();
        request.Region = null;

        await sut.AnswerAsync(request, result =>
        {
            last = result;
            return Task.CompletedTask;
        }, "TEST-HOUSE");

        last!.Ok.ShouldBeFalse();
        last.Final.ShouldBeTrue();
        last.Error.ShouldContain("region");
        last.Tariffs.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task WithoutTheBatterySize_TheRepricedFiguresStillCome_AndTheWhyIsGiven()
    {
        (TariffWhatIfService sut, _) = CreateService(withBattery: false);
        List<TariffWhatIfResultDto> messages = [];

        await sut.AnswerAsync(Request(), result =>
        {
            messages.Add(JsonSerializer.Deserialize<TariffWhatIfResultDto>(JsonSerializer.Serialize(result))!);
            return Task.CompletedTask;
        }, "TEST-HOUSE");

        messages.Count.ShouldBe(1);
        messages[0].Final.ShouldBeTrue();
        messages[0].Tariffs.Where(t => t.Available).ShouldAllBe(t => t.Repriced != null && t.Planned == null && t.PlannedReason != null);
    }

    // ----- The message the SignalR event delivers, and what the service posts back -----

    private static JsonElement RequestJson(string month = "2026-11", string requestId = "h1") =>
        JsonSerializer.SerializeToElement(new { requestId, month, region = "F", export = "outgoing" });

    [TestMethod]
    public async Task ARequestMessage_IsAnsweredByOnePostPerStep_ToTheFunctionsAppWithTheHouseId()
    {
        (TariffWhatIfService sut, List<TariffWhatIfResultDto> posted) = CreateService();

        await sut.HandleAsync(RequestJson());

        posted.Count.ShouldBe(6); // repriced, then one per tariff that can be planned
        posted.ShouldAllBe(p => p.RequestId == "h1" && p.Ok);
        posted.Take(5).ShouldAllBe(p => !p.Final);
        posted[^1].Final.ShouldBeTrue();
        posted[^1].Tariffs.Where(t => t.Available).ShouldAllBe(t => t.Planned != null);
    }

    [TestMethod]
    public async Task ARequestOutsideWhatTheAppWillPrice_IsStillAnswered_AndNothingIsFetched()
    {
        (TariffWhatIfService sut, List<TariffWhatIfResultDto> posted) = CreateService();

        await sut.HandleAsync(RequestJson(month: "2026-13"));

        posted.Count.ShouldBe(1);
        posted[0].Ok.ShouldBeFalse();
        posted[0].Final.ShouldBeTrue();
        posted[0].Error.ShouldNotBeNullOrEmpty();
        posted[0].Tariffs.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task OnlyTheTariffsTheRequestNames_ArePriced_AndAChosenOneThatCannotBeKeepsItsReason()
    {
        (TariffWhatIfService sut, List<TariffWhatIfResultDto> posted) = CreateService();
        // The camelCase array the Functions app relays over SignalR.
        JsonElement message = JsonSerializer.SerializeToElement(new { requestId = "h1", month = "2026-11", region = "F", export = "outgoing", tariffs = new[] { "tracker", "go", "agile" } });

        await sut.HandleAsync(message);

        posted.Count.ShouldBe(1 + 1); // repriced, then Go planned: Agile is not offered in the region and Tracker is not listed
        TariffWhatIfResultDto last = posted[^1];
        last.Ok.ShouldBeTrue();
        last.Final.ShouldBeTrue();
        last.Tariffs.Select(t => t.Id).ShouldBe(["go", "agile", "tracker"]); // the table's own order, not the request's
        last.Tariffs.Single(t => t.Id == "go").Planned.ShouldNotBeNull();
        last.Tariffs.Single(t => t.Id == "tracker").Reason.ShouldContain("no Tracker product");
        last.Tariffs.Single(t => t.Id == "agile").Reason.ShouldContain("Not offered in region F");
        last.Tariffs.Where(t => !t.Available).ShouldAllBe(t => t.Repriced == null && t.Planned == null);
        last.Notes.ShouldNotContain(n => n.Contains("although it was not chosen"));
    }

    [TestMethod]
    public async Task TheHousesOwnTariff_IsPricedEvenWhenItWasNotChosen_SoThereIsAlwaysABaseline()
    {
        (TariffWhatIfService sut, _) = CreateService(ha: HaWithOctopusEntities());
        TariffWhatIfResultDto? last = null;
        TariffWhatIfRequestDto request = Request();
        request.Region = null;
        request.Tariffs = ["go", "flexible"];

        await sut.AnswerAsync(request, result =>
        {
            last = JsonSerializer.Deserialize<TariffWhatIfResultDto>(JsonSerializer.Serialize(result));
            return Task.CompletedTask;
        }, "TEST-HOUSE");

        last!.Tariffs.Select(t => t.Id).ShouldBe(["iog", "go", "flexible"]);
        last.CurrentId.ShouldBe("iog");
        last.Tariffs.Single(t => t.Current).Id.ShouldBe("iog");
        last.Tariffs.Single(t => t.Id == "iog").Planned.ShouldNotBeNull();
        last.Actual!.StandingFrom.ShouldBe("Intelligent Go");
        last.Actual.Cost.StandingPence.ShouldBe(30 * 50);
        last.Notes.ShouldContain(n => n.Contains("Intelligent Go") && n.Contains("although it was not chosen"));
    }

    [TestMethod]
    public async Task AnEmptyChoice_MeansAllSeven_AsAnOlderPageSends()
    {
        (TariffWhatIfService sut, _) = CreateService();
        TariffWhatIfResultDto? last = null;
        TariffWhatIfRequestDto request = Request();
        request.Tariffs = [];

        await sut.AnswerAsync(request, result =>
        {
            last = JsonSerializer.Deserialize<TariffWhatIfResultDto>(JsonSerializer.Serialize(result));
            return Task.CompletedTask;
        }, "TEST-HOUSE");

        last!.Tariffs.Select(t => t.Id).ShouldBe(TariffWhatIfRequestDto.KnownTariffIds);
    }

    [TestMethod]
    public async Task ARequestForATariffTheAppDoesNotKnow_IsAnsweredAsOutsideWhatItWillPrice()
    {
        (TariffWhatIfService sut, List<TariffWhatIfResultDto> posted) = CreateService();
        JsonElement message = JsonSerializer.SerializeToElement(new { requestId = "h1", month = "2026-11", region = "F", export = "outgoing", tariffs = new[] { "go", "economy7" } });

        await sut.HandleAsync(message);

        posted.Count.ShouldBe(1);
        posted[0].Ok.ShouldBeFalse();
        posted[0].Final.ShouldBeTrue();
        posted[0].Tariffs.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task ASecondRequestRightAfterTheFirst_IsRefusedAsTooSoon_WithTheRetryFlag()
    {
        (TariffWhatIfService sut, List<TariffWhatIfResultDto> posted) = CreateService();

        await sut.HandleAsync(RequestJson(requestId: "first"));
        posted.Clear();
        await sut.HandleAsync(RequestJson(requestId: "second")); // the clock is fixed, so no time has passed

        posted.Count.ShouldBe(1);
        posted[0].RequestId.ShouldBe("second");
        posted[0].Ok.ShouldBeFalse();
        posted[0].Retry.ShouldBeTrue();
        posted[0].Error!.ShouldContain("Too soon");
    }

    /// <summary>A source that holds the first request inside the product list until released.</summary>
    private sealed class BlockedOctopus : IOctopusTariffSource
    {
        public TaskCompletionSource Entered { get; } = new();

        public TaskCompletionSource Release { get; } = new();

        public async Task<IReadOnlyList<OctopusProduct>?> GetProductsAsync(DateTimeOffset availableAt, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task;
            return await new FakeOctopus().GetProductsAsync(availableAt, cancellationToken);
        }

        public Task<TariffRatesResult> GetRatesAsync(string productCode, string region, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken) =>
            new FakeOctopus().GetRatesAsync(productCode, region, from, to, cancellationToken);
    }

    [TestMethod]
    public async Task ARequestWhileAnotherIsBeingWorkedOut_IsRefusedAtOnce_AndTheFirstStillFinishes()
    {
        BlockedOctopus blocked = new();
        (TariffWhatIfService sut, List<TariffWhatIfResultDto> posted) = CreateService(octopusSource: blocked);

        Task first = sut.HandleAsync(RequestJson(requestId: "first"));
        await blocked.Entered.Task;
        await sut.HandleAsync(RequestJson(requestId: "second"));
        TariffWhatIfResultDto refused = posted.Single();
        blocked.Release.SetResult();
        await first;

        refused.RequestId.ShouldBe("second");
        refused.Retry.ShouldBeTrue();
        refused.Error!.ShouldContain("still being worked out");
        posted.Last().RequestId.ShouldBe("first");
        posted.Last().Final.ShouldBeTrue();
    }

    [TestMethod]
    public async Task AMessageThatIsNotARequest_IsIgnored()
    {
        (TariffWhatIfService sut, List<TariffWhatIfResultDto> posted) = CreateService();

        await sut.HandleAsync(JsonSerializer.SerializeToElement(new { month = "2026-11" })); // no requestId, so nobody to answer
        await sut.HandleAsync(JsonSerializer.SerializeToElement("not an object"));

        posted.ShouldBeEmpty();
    }

    [TestMethod]
    public void TheRegistrations_ResolveTheService_FromWhatTheBatteryServicesAlreadyHave()
    {
        // EnergyApp takes the service in its constructor, so a registration that cannot be resolved would stop the battery controller starting.
        // program.cs registers the rest; the stand-ins here are the things it registers that the service needs.
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton(Substitute.For<ISignalRConnectionService>());
        services.AddSingleton(Substitute.For<IAutoPlanService>());
        services.AddSingleton(Substitute.For<IEnergyHistoryApiClient>());
        services.AddSingleton(Substitute.For<IHaContext>());
        services.AddSingleton<TimeProvider>(new LondonClock());
        services.AddSingleton(new WebSynchronisationConfiguration { HouseId = "TEST-HOUSE", ScheduleApiUrl = "http://localhost:1/" });
        services.AddTariffWhatIf();

        using ServiceProvider provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        using IServiceScope scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<TariffWhatIfService>().ShouldNotBeNull();
        scope.ServiceProvider.GetRequiredService<ITariffWhatIfApiClient>().ShouldBeOfType<TariffWhatIfApiClient>();
        scope.ServiceProvider.GetRequiredService<IOctopusTariffSource>().ShouldBeOfType<OctopusTariffClient>();
    }

    [TestMethod]
    public void TheResult_IsSmallEnoughForOneSignalRMessage()
    {
        // Seven tariffs of 31 days, each repriced and planned: far under Azure's 1 MB REST limit, and under what the page should hold in memory.
        TariffWhatIfResultDto result = new() { RequestId = "x", Month = "2026-10", Ok = true };
        for (int t = 0; t < 7; t++)
        {
            TariffResultDto row = new() { Id = "t" + t, Name = "Tariff " + t, ImportProduct = "SOME-PRODUCT-26-10-27", Available = true, Repriced = new TariffCostDto { TotalPence = 12345.67 }, Planned = new TariffCostDto { TotalPence = 9876.54 } };
            row.Rules = ["A rule that is listed and not modelled, about this long, which the page prints under the tariff.", "Another rule of much the same length as the first one."];
            row.Days = [.. Enumerable.Range(1, 31).Select(d => new TariffDayDto { Date = $"2026-10-{d:D2}", RepricedPence = 456.78, PlannedPence = 345.67 })];
            result.Tariffs.Add(row);
        }

        JsonSerializer.Serialize(result, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }).Length.ShouldBeLessThan(60_000);
    }
}
