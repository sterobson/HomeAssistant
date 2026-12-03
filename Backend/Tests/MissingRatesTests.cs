using HomeAssistant.apps.Energy;
using HomeAssistant.apps.Energy.Octopus;
using HomeAssistant.Devices.Meters;
using HomeAssistant.Services;
using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Auto;
using Microsoft.Extensions.Logging;
using NetDaemon.HassModel;
using HomeAssistant.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using System.Net;
using System.Net.Http;
using System.Reactive.Concurrency;
using System.Text;

namespace HomeAssistant.Tests;

/// <summary>
/// 2026-12-02, 20:59 UTC: Octopus's export-rate call failed during the reader's half-hourly refresh. The reader replaced its good
/// export rates with an empty set and kept it for 30 minutes, so the battery controller held 0p export from 20:59 to 21:39 and a
/// "prices missing" push notification went out at 21:15. The hourly push logged at 21:29:33 (one second before the cache was due) is
/// inferred, from timing, to have stored 0p export for that day, the next and the one after, until the push an hour later put the
/// real 12p back. Kevin's house, which runs the same code, reported the same; his logs were not reachable.
/// A rate that is not known must never be priced as 0: these pin each place that used to do it.
/// </summary>
[TestClass]
public sealed class MissingRatesTests
{
    private const string ImportTariff = "E-1R-IOG-SMB-FIX-12M-26-10-01-F";
    private const string ExportTariff = "E-1R-OUTGOING-VAR-24-10-26-F";

    // ---- OctopusReader: a failed or empty fetch keeps what it already had ----

    [TestMethod]
    public async Task AFailedExportFetch_KeepsTheExportRatesAlreadyHeld()
    {
        FakeTimeProvider time = new();
        time.SetSpecificDateTime(DateTimeOffset.UtcNow);
        FakeOctopus octopus = FakeOctopus.WithBothTariffs();
        OctopusReader sut = new(new HttpClient(octopus), Configuration(), TimeZoneInfo.Utc, time);

        DateTime now = DateTime.UtcNow;
        (await sut.GetElectricityExportRatesAsync(now, now.AddDays(1))).Single().RateIncVat.ShouldBe(12.0, 0.0001);

        // Half an hour later the cache is due, and Octopus fails the export call (it answers 410 for a request that works a moment later).
        octopus.Respond($"/{ExportTariff}/standard-unit-rates/", HttpStatusCode.Gone, "{}");
        time.SetSpecificDateTime(DateTimeOffset.UtcNow.AddMinutes(31));

        List<EnergyRate> export = await sut.GetElectricityExportRatesAsync(now, now.AddDays(1));

        octopus.Requested($"/{ExportTariff}/standard-unit-rates/").ShouldBeTrue();
        export.Count.ShouldBe(1);
        export[0].RateIncVat.ShouldBe(12.0, 0.0001);
        (await sut.GetElectricityImportRatesAsync(now, now.AddDays(1))).ShouldNotBeEmpty();
    }

    [TestMethod]
    public async Task AnEmptyExportAnswer_KeepsTheExportRatesAlreadyHeld()
    {
        FakeTimeProvider time = new();
        time.SetSpecificDateTime(DateTimeOffset.UtcNow);
        FakeOctopus octopus = FakeOctopus.WithBothTariffs();
        OctopusReader sut = new(new HttpClient(octopus), Configuration(), TimeZoneInfo.Utc, time);
        DateTime now = DateTime.UtcNow;
        (await sut.GetElectricityExportRatesAsync(now, now.AddDays(1))).ShouldNotBeEmpty();

        octopus.Respond($"/{ExportTariff}/standard-unit-rates/", HttpStatusCode.OK, FakeOctopus.NoRates);
        time.SetSpecificDateTime(DateTimeOffset.UtcNow.AddMinutes(31));

        (await sut.GetElectricityExportRatesAsync(now, now.AddDays(1))).Single().RateIncVat.ShouldBe(12.0, 0.0001);
    }

    [TestMethod]
    public async Task AColdStart_WhoseExportCallIsGoneOnce_StillGetsTheExportRates()
    {
        // Octopus answers 410 for about 1 request in 5 and 200 a moment later: the fetch asks again before it gives up.
        FakeOctopus octopus = FakeOctopus.WithBothTariffs();
        octopus.GoneFor($"/{ExportTariff}/standard-unit-rates/", 2);
        OctopusReader sut = new(new HttpClient(octopus), Configuration(), TimeZoneInfo.Utc);

        DateTime now = DateTime.UtcNow;
        List<EnergyRate> export = await sut.GetElectricityExportRatesAsync(now, now.AddDays(1));

        export.Single().RateIncVat.ShouldBe(12.0, 0.0001);
        octopus.Count($"/{ExportTariff}/standard-unit-rates/").ShouldBe(3);
    }

    [TestMethod]
    public async Task AColdStart_WhoseExportCallStaysGone_HasNoExportRatesAndNoZero()
    {
        FakeOctopus octopus = FakeOctopus.WithBothTariffs();
        octopus.Respond($"/{ExportTariff}/standard-unit-rates/", HttpStatusCode.Gone, "{}");
        OctopusReader sut = new(new HttpClient(octopus), Configuration(), TimeZoneInfo.Utc);

        DateTime now = DateTime.UtcNow;
        (await sut.GetElectricityExportRatesAsync(now, now.AddDays(1))).ShouldBeEmpty();
        PricingSlot.FromEnergyRatesExact(await sut.GetElectricityImportRatesAsync(now, now.AddDays(1)), [], DateTime.Now.Date).ShouldBeEmpty();
    }

    [TestMethod]
    public async Task AFailedRefresh_IsTriedAgainInFiveMinutes_NotThirty()
    {
        FakeTimeProvider time = new();
        DateTimeOffset start = DateTimeOffset.UtcNow;
        time.SetSpecificDateTime(start);
        FakeOctopus octopus = FakeOctopus.WithBothTariffs();
        OctopusReader sut = new(new HttpClient(octopus), Configuration(), TimeZoneInfo.Utc, time);
        DateTime now = DateTime.UtcNow;
        await sut.GetElectricityExportRatesAsync(now, now.AddDays(1));

        octopus.Respond($"/{ExportTariff}/standard-unit-rates/", HttpStatusCode.Gone, "{}");
        time.SetSpecificDateTime(start.AddMinutes(31));
        await sut.GetElectricityExportRatesAsync(now, now.AddDays(1));
        int callsAfterTheFailure = octopus.Count($"/{ExportTariff}/standard-unit-rates/");

        // Three minutes on: not asked again. Six minutes on: asked again, and this time it answers.
        time.SetSpecificDateTime(start.AddMinutes(34));
        await sut.GetElectricityExportRatesAsync(now, now.AddDays(1));
        octopus.Count($"/{ExportTariff}/standard-unit-rates/").ShouldBe(callsAfterTheFailure);

        octopus.Respond($"/{ExportTariff}/standard-unit-rates/", HttpStatusCode.OK, FakeOctopus.OpenEnded(15.0));
        time.SetSpecificDateTime(start.AddMinutes(37));
        (await sut.GetElectricityExportRatesAsync(now, now.AddDays(1))).Single().RateIncVat.ShouldBe(15.0, 0.0001);
    }

    [TestMethod]
    public async Task ARefreshThatGaveEverything_WaitsThirtyMinutes()
    {
        FakeTimeProvider time = new();
        DateTimeOffset start = DateTimeOffset.UtcNow;
        time.SetSpecificDateTime(start);
        FakeOctopus octopus = FakeOctopus.WithBothTariffs();
        OctopusReader sut = new(new HttpClient(octopus), Configuration(), TimeZoneInfo.Utc, time);
        DateTime now = DateTime.UtcNow;
        await sut.GetElectricityExportRatesAsync(now, now.AddDays(1));
        int calls = octopus.Count($"/{ExportTariff}/standard-unit-rates/");

        time.SetSpecificDateTime(start.AddMinutes(20));
        await sut.GetElectricityExportRatesAsync(now, now.AddDays(1));

        octopus.Count($"/{ExportTariff}/standard-unit-rates/").ShouldBe(calls);
    }

    [TestMethod]
    public async Task ARateOfATariffTheAccountHasLeft_IsNotServedAsTheNewOnes()
    {
        // Keeping rates over a failed fetch must not keep the OLD tariff's open-ended record once the account is on another
        // tariff whose rates Octopus does not publish.
        FakeTimeProvider time = new();
        time.SetSpecificDateTime(DateTimeOffset.UtcNow);
        FakeOctopus octopus = FakeOctopus.WithBothTariffs();
        OctopusReader sut = new(new HttpClient(octopus), Configuration(), TimeZoneInfo.Utc, time);
        DateTime now = DateTime.UtcNow;
        (await sut.GetElectricityExportRatesAsync(now, now.AddDays(1))).ShouldNotBeEmpty();

        octopus.ExportTariffCode = "E-1R-OUTGOING-FIX-12M-26-11-01-F";
        time.SetSpecificDateTime(DateTimeOffset.UtcNow.AddMinutes(31));

        (await sut.GetElectricityExportRatesAsync(now, now.AddDays(1))).ShouldBeEmpty();
    }

    // ---- ElectricityRatePushService: a day without both sides is not pushed ----

    [TestMethod]
    public async Task ADayWithNoExportRates_IsNotPushed_SoNoZeroIsStored()
    {
        PushRig rig = PushRig.Build(import: Flat(29.0), export: []);

        await rig.Sut.PushPricingForDateAsync(new DateTime(2026, 12, 2));

        rig.Pushed.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task ADayWithNoImportRates_IsNotPushed_SoNoZeroIsStored()
    {
        PushRig rig = PushRig.Build(import: [], export: Flat(12.0));

        await rig.Sut.PushPricingForDateAsync(new DateTime(2026, 12, 3));

        rig.Pushed.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task ADayWithBothSides_IsPushedWithBothPrices()
    {
        PushRig rig = PushRig.Build(import: Flat(29.0), export: Flat(12.0));

        await rig.Sut.PushPricingForDateAsync(new DateTime(2026, 12, 2));

        rig.Pushed.Count.ShouldBe(1);
        rig.Pushed[0].ShouldAllBe(s => s.ExportPrice == 12.0 && s.ImportPrice == 29.0);
    }

    [TestMethod]
    public async Task WhenTodayHadToBeLeftOut_ThePushIsTriedAgainSoon_NotAtTheNextHour()
    {
        // A restart's first push, a second after start-up, with Octopus's export call having failed.
        PushRig rig = PushRig.Build(import: Flat(29.0), export: []);
        rig.Sut.RetryDelay = TimeSpan.FromMilliseconds(50);

        await rig.Sut.PushScheduledPricingAsync();
        rig.Pushed.ShouldBeEmpty();

        // Octopus answers on the reader's retry; the push follows without anyone asking.
        rig.Rates.GetElectricityExportRatesAsync(Arg.Any<DateTime>(), Arg.Any<DateTime>()).Returns(Flat(12.0));
        for (int i = 0; i < 100 && rig.Pushed.Count == 0; i++)
        {
            await Task.Delay(50);
        }

        rig.Pushed.ShouldNotBeEmpty();
        rig.Pushed.ShouldAllBe(slots => slots.All(s => s.ExportPrice == 12.0));
    }

    [TestMethod]
    public async Task ARateOverrideOnADayWithNoExportRates_PushesNothing()
    {
        // A dispatch's override used to build slots from nothing, with export 0 and a revert to import 0.
        PushRig rig = PushRig.Build(import: Flat(35.6164), export: []);

        await rig.Sut.HandleRateChangeAsync(0.076);

        rig.Pushed.ShouldBeEmpty();
    }

    [TestMethod]
    public void ARateOverride_OnNoPublishedSlots_BuildsNoSlotsFromNothing()
    {
        List<PricingSlot> result = BatteryControlService.ApplyRateOverride([], 630, 660, 7.6);

        result.ShouldBeEmpty();
    }

    // ---- The planner: no prices is no plan ----

    [TestMethod]
    public async Task WithNoPrices_TheAutoPlannerMakesNoPlan_InsteadOfPlanningAgainstFreePower()
    {
        // PriceAt answers (0, 0) for an empty list: a plan from it charges the battery from the grid all day.
        ISunlightForecast sunlight = Substitute.For<ISunlightForecast>();
        sunlight.GetAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyDictionary<DateTime, double>?>(null));
        IDeviceSettingsPersistenceService settings = Substitute.For<IDeviceSettingsPersistenceService>();
        settings.GetSettingsAsync().Returns(Task.FromResult<DeviceSettingsDto?>(new DeviceSettingsDto()));
        FakeTimeProvider time = new();
        DateTimeOffset noon = new(2026, 12, 2, 12, 10, 0, TimeSpan.Zero);
        time.SetSpecificDateTime(noon);
        AutoPlanService sut = new(sunlight, Substitute.For<IEnergyHistoryApiClient>(),
            new HistoryService(new HomeAssistantConfiguration(), Substitute.For<ILogger<HistoryService>>()),
            Substitute.For<IHaContext>(), settings, new WebSynchronisationConfiguration(), time, Substitute.For<ILogger<AutoPlanService>>());
        AutoPlanRequest request = new(noon, 50, AutoAction.SelfUse, 20, [], [], _ => new SlotRule.Free(), false, 20.4, 3680, 5, 8);

        (await sut.GetPlanAsync(request, force: true)).ShouldBeNull();
        (await sut.GetProjectionAsync(request, force: true)).ShouldBeNull();
    }

    // ---- The month backfill: a side with no history leaves the day out ----

    [TestMethod]
    public void TheBackfill_WithNoExportHistory_BuildsNoSlots_NotAnExportPriceOfZero()
    {
        DateTime midnight = new(2026, 12, 1);
        List<NumericHistoryEntry> import =
        [
            new() { LastChanged = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc), State = 0.356 }
        ];

        List<PricingSlot> slots = BatteryHistoryBackfillService.BuildPricingSlotsFromHistory(
            import, [], midnight, midnight, midnight.AddDays(1), TimeZoneInfo.Utc);

        slots.ShouldBeEmpty();
    }

    [TestMethod]
    public void TheBackfill_WithBothHistories_PricesBothSides()
    {
        DateTime midnight = new(2026, 12, 1);
        List<NumericHistoryEntry> import = [new() { LastChanged = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc), State = 0.356 }];
        List<NumericHistoryEntry> export = [new() { LastChanged = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc), State = 0.12 }];

        List<PricingSlot> slots = BatteryHistoryBackfillService.BuildPricingSlotsFromHistory(
            import, export, midnight, midnight, midnight.AddDays(1), TimeZoneInfo.Utc);

        slots.Count.ShouldBe(1);
        slots[0].ImportPrice.ShouldBe(35.6, 0.0001);
        slots[0].ExportPrice.ShouldBe(12.0, 0.0001);
    }

    // ---- Helpers ----

    private static OctopusConfiguration Configuration() => new() { AccountId = "A-TEST", Token = "test" };

    private static List<EnergyRate> Flat(double pence) =>
    [
        new EnergyRate { StartTimeUtc = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), EndTimeUtc = new DateTime(2026, 12, 5, 0, 0, 0, DateTimeKind.Utc), RateIncVat = pence }
    ];

    private sealed class PushRig
    {
        public required ElectricityRatePushService Sut { get; init; }
        public required List<List<PricingSlot>> Pushed { get; init; }
        public required IElectricityRatesReader Rates { get; init; }

        public static PushRig Build(List<EnergyRate> import, List<EnergyRate> export)
        {
            FakeTimeProvider time = new();
            time.SetSpecificDateTime(new DateTimeOffset(2026, 12, 2, 21, 29, 33, TimeSpan.Zero));

            IElectricityRatesReader rates = Substitute.For<IElectricityRatesReader>();
            rates.GetElectricityImportRatesAsync(Arg.Any<DateTime>(), Arg.Any<DateTime>()).Returns(import);
            rates.GetElectricityExportRatesAsync(Arg.Any<DateTime>(), Arg.Any<DateTime>()).Returns(export);
            rates.GetCurrentElectricityImportRateAsync().Returns(import.Count > 0
                ? import[0]
                : new EnergyRate());
            rates.GetDispatchAwareImportRatesAsync(Arg.Any<DateTime>(), Arg.Any<DateTime>()).Returns([]);

            List<List<PricingSlot>> pushed = [];
            IBatteryPricingApiClient client = Substitute.For<IBatteryPricingApiClient>();
            client.PostPricingAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Do<List<PricingSlot>>(s => pushed.Add(PricingSlot.CopyOf(s))))
                .Returns(Task.CompletedTask);
            client.PostPublishedPricingAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<List<PricingSlot>>()).Returns(Task.CompletedTask);

            IDeviceSettingsPersistenceService settings = Substitute.For<IDeviceSettingsPersistenceService>();
            settings.GetSettingsAsync().Returns(new DeviceSettingsDto());

            ElectricityRatePushService sut = new(
                Substitute.For<IScheduler>(), rates, Substitute.For<IElectricityMeter>(), client,
                new WebSynchronisationConfiguration { HouseId = "test-house" }, null!, settings,
                time, NullLogger<ElectricityRatePushService>.Instance, Substitute.For<IGracefulShutdownService>(),
                Substitute.For<IEnergyRateHistoryReader>());

            return new PushRig { Sut = sut, Pushed = pushed, Rates = rates };
        }
    }

    /// <summary>The slice of Octopus's API the reader touches; rules match by URL fragment, newest first, anything else is a 404.</summary>
    private sealed class FakeOctopus : HttpMessageHandler
    {
        public const string NoRates = """{"count":0,"next":null,"previous":null,"results":[]}""";

        private readonly List<(string Fragment, HttpStatusCode Status, string Body)> _rules = [];
        private readonly List<string> _requests = [];

        public string ExportTariffCode { get; set; } = ExportTariff;

        public void Respond(string fragment, HttpStatusCode status, string body) => _rules.Insert(0, (fragment, status, body));

        /// <summary>The next <paramref name="times"/> requests whose URL has the fragment answer 410 Gone, then the rules apply as usual.</summary>
        public void GoneFor(string fragment, int times) => _goneFor[fragment] = times;

        private readonly Dictionary<string, int> _goneFor = [];

        public bool Requested(string fragment) => _requests.Any(r => r.Contains(fragment));

        public int Count(string fragment) => _requests.Count(r => r.Contains(fragment));

        public static string OpenEnded(double pence) => $$"""
            {"count":1,"next":null,"previous":null,"results":[
              {"value_exc_vat":{{pence / 1.05}},"value_inc_vat":{{pence}},"valid_from":"{{DateTime.UtcNow.AddDays(-30):yyyy-MM-dd'T'HH:mm:ss'Z'}}","valid_to":null,"payment_method":null}]}
            """;

        public static FakeOctopus WithBothTariffs()
        {
            FakeOctopus fake = new();
            fake.Respond($"/{ImportTariff}/standard-unit-rates/", HttpStatusCode.OK, OpenEnded(35.6164));
            fake.Respond($"/{ExportTariff}/standard-unit-rates/", HttpStatusCode.OK, OpenEnded(12.0));
            return fake;
        }

        private string Account() => $$"""
            {"number":"A-TEST","properties":[{"id":1,"moved_in_at":"2020-01-01T00:00:00Z","moved_out_at":null,
              "electricity_meter_points":[
                {"mpan":"1","is_export":false,"agreements":[{"tariff_code":"{{ImportTariff}}","valid_from":"2026-10-09T00:00:00Z","valid_to":null}]},
                {"mpan":"2","is_export":true,"agreements":[{"tariff_code":"{{ExportTariffCode}}","valid_from":"2025-01-01T00:00:00Z","valid_to":null}]}
              ]}]}
            """;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.ToString();
            _requests.Add(url);

            if (url.Contains("/accounts/"))
            {
                return Task.FromResult(Json(HttpStatusCode.OK, Account()));
            }

            foreach (KeyValuePair<string, int> gone in _goneFor.ToList())
            {
                if (gone.Value > 0 && url.Contains(gone.Key))
                {
                    _goneFor[gone.Key] = gone.Value - 1;
                    return Task.FromResult(Json(HttpStatusCode.Gone, "{}"));
                }
            }

            foreach ((string fragment, HttpStatusCode status, string body) in _rules)
            {
                if (url.Contains(fragment))
                {
                    return Task.FromResult(Json(status, body));
                }
            }

            return Task.FromResult(Json(HttpStatusCode.NotFound, """{"detail":"Not found."}"""));
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
