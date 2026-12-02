using HomeAssistant.Devices.Batteries;
using HomeAssistant.Services;
using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared;
using HomeAssistant.Shared.Energy;
using Microsoft.Extensions.Logging;
using NetDaemon.HassModel;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Tests;

/// <summary>The battery page's "What if?" panel (owner, 2026-12-02): scaled inputs, export off, and never touching the live plan.</summary>
[TestClass]
public sealed class BatteryScenarioTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 2, 12, 10, 0, TimeSpan.Zero);

    private static List<PricePoint> Prices()
    {
        List<PricePoint> prices = [];
        for (int d = 0; d < 2; d++)
        {
            DateTimeOffset day = new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero).AddDays(d);
            prices.Add(new PricePoint(day, 7.6, 12));
            prices.Add(new PricePoint(day.AddHours(5.5), 35.6, 12));
            prices.Add(new PricePoint(day.AddHours(23.5), 7.6, 12));
        }

        return prices;
    }

    private static AutoPlanRequest Request(DateTimeOffset now, IReadOnlyList<VppEvent>? events = null) =>
        new(now, 50, AutoAction.SelfUse, 20, Prices(), events ?? [], _ => new SlotRule.Free(), false, 20.4, 3680, 5, 8);

    private static AutoPlanService MakeService(ISunlightForecast sunlight, FakeTimeProvider time) =>
        new(sunlight, Substitute.For<IEnergyHistoryApiClient>(), new HistoryService(new HomeAssistantConfiguration(), Substitute.For<ILogger<HistoryService>>()),
            Substitute.For<IHaContext>(), Substitute.For<IDeviceSettingsPersistenceService>(), new WebSynchronisationConfiguration(), time,
            Substitute.For<ILogger<AutoPlanService>>());

    private static ISunlightForecast NoSunlight()
    {
        ISunlightForecast sunlight = Substitute.For<ISunlightForecast>();
        sunlight.GetAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyDictionary<DateTime, double>?>(null));
        return sunlight;
    }

    private static List<AutoSlot> DaySlots(int vppFromIndex = -1, int vppCount = 0, SlotRule? rule = null)
    {
        DateTimeOffset start = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);
        return Enumerable.Range(0, 48)
            .Select(i =>
            {
                double solar = i is >= 20 and < 32 ? 2.0 : 0;
                bool vpp = vppCount > 0 && i >= vppFromIndex && i < vppFromIndex + vppCount;
                return new AutoSlot(start.AddMinutes(30 * i), 0.5, 25, 12, solar, 0.3, vpp, false, rule ?? new SlotRule.Free());
            })
            .ToList();
    }

    // ----- The scaling -----

    [TestMethod]
    public void AScenario_ScalesSolarAndUse_AndLeavesPricesAlone()
    {
        List<AutoSlot> slots = DaySlots();

        List<AutoSlot> scaled = new ProjectionScenario(1.2, 0.5, true).Apply(slots);

        scaled.Count.ShouldBe(slots.Count);
        for (int i = 0; i < slots.Count; i++)
        {
            scaled[i].SolarKwh.ShouldBe(slots[i].SolarKwh * 0.5, 1e-9);
            scaled[i].LoadKwh.ShouldBe(slots[i].LoadKwh * 1.2, 1e-9);
            scaled[i].ImportPence.ShouldBe(slots[i].ImportPence);
            scaled[i].ExportPence.ShouldBe(slots[i].ExportPence);
            scaled[i].Start.ShouldBe(slots[i].Start);
        }

        slots[24].SolarKwh.ShouldBe(2.0);
        ProjectionScenario.Live.IsLive.ShouldBeTrue();
        new ProjectionScenario(1.2, 1, true).IsLive.ShouldBeFalse();
    }

    [TestMethod]
    public void MoreUse_ScalesTheHouseOnly_TheOwnersExpectedCarChargingStaysAsItIs()
    {
        // Slot 2 has 1 kWh of car charging in it: the slot's use holds the house (0.3) plus the car's 1 kWh / the planner's margin.
        List<AutoSlot> slots = DaySlots();
        List<double> car = [.. slots.Select((_, i) => i == 2 ? 1.0 : 0.0)];
        slots[2] = slots[2] with { LoadKwh = 0.3 + (1.0 / AutoPlanner.LoadMargin), CarCharging = true };

        List<AutoSlot> scaled = new ProjectionScenario(2, 1, true).Apply(slots, car);

        scaled[2].LoadKwh.ShouldBe((0.3 * 2) + (1.0 / AutoPlanner.LoadMargin), 1e-9);
        scaled[2].CarCharging.ShouldBeTrue();
        scaled[3].LoadKwh.ShouldBe(0.3 * 2, 1e-9);
    }

    [TestMethod]
    public async Task AScenario_KeepsTheExpectedCarChargingInItsPoints()
    {
        FakeTimeProvider time = new();
        time.SetSpecificDateTime(Noon);
        IDeviceSettingsPersistenceService settings = Substitute.For<IDeviceSettingsPersistenceService>();
        settings.GetSettingsAsync().Returns(new DeviceSettingsDto
        {
            CarCharger = new CarChargerSettingsDto
            {
                ExpectedCharging = [new ExpectedCarChargeDto { Days = HomeAssistant.Shared.Climate.Days.Everyday, Start = "01:00", End = "03:00", Kw = 7, Kwh = 10 }]
            }
        });
        AutoPlanService service = new(NoSunlight(), Substitute.For<IEnergyHistoryApiClient>(),
            new HistoryService(new HomeAssistantConfiguration(), Substitute.For<ILogger<HistoryService>>()), Substitute.For<IHaContext>(), settings,
            new WebSynchronisationConfiguration(), time, Substitute.For<ILogger<AutoPlanService>>());
        await service.GetProjectionAsync(Request(Noon), force: false);

        ScenarioOutcome outcome = await service.GetScenarioProjectionAsync(new ProjectionScenario(1.5, 1, true));

        outcome.Projection.ShouldNotBeNull();
        outcome.Projection.CarKwh.ShouldNotBeNull();
        outcome.Projection.CarKwh.Sum().ShouldBe(service.LatestProjection!.CarKwh!.Sum(), 1e-9);
        ProjectionPoints.Hourly(outcome.Projection, 20.4).Sum(p => p.CarKwh).ShouldBeGreaterThan(0);
    }

    [TestMethod]
    public void NoExport_RewritesForcedExports_AndClosesTheGrid()
    {
        List<AutoSlot> slots = DaySlots(vppFromIndex: 24, vppCount: 2, rule: new SlotRule.ExportTo(5));
        ProjectionScenario noExport = new(1, 1, false);

        List<AutoSlot> scaled = noExport.Apply(slots);

        scaled.ShouldAllBe(s => !s.IsVppExport);
        scaled.ShouldAllBe(s => s.Rule is SlotRule.SelfUseOnly);
        noExport.Apply(new AutoBattery(20.4, 4, 5, 8, 3.68)).ExportLimitKw.ShouldBe(0);

        // With export allowed nothing is rewritten.
        new ProjectionScenario(1, 1, true).Apply(slots).Count(s => s.IsVppExport).ShouldBe(2);
        new ProjectionScenario(1, 1, true).Apply(new AutoBattery(20.4, 4, 5, 8, 3.68)).ExportLimitKw.ShouldBe(3.68);
    }

    [TestMethod]
    public void NoExport_AMiddayVppEventWithSolarSurplus_StoresTheSolarInsteadOfClippingIt()
    {
        // Half empty battery, a midday VPP event with solar well over the house's use.
        List<AutoSlot> slots = DaySlots(vppFromIndex: 24, vppCount: 2);
        AutoBattery battery = new(20.4, 4.08, 5, 8, 3.68);

        AutoPlan live = AutoPlanner.Plan(slots, battery, 6, AutoAction.SelfUse, TimeZoneInfo.Utc);
        ProjectionScenario noExport = new(1, 1, false);
        AutoPlan closed = AutoPlanner.Plan(noExport.Apply(slots), noExport.Apply(battery), 6, AutoAction.SelfUse, TimeZoneInfo.Utc);

        live.Slots[24].Action.ShouldBe(AutoAction.Export);
        live.Slots[24].Reason.ShouldContain("VPP");
        closed.Slots.Sum(s => s.ExportKwh).ShouldBe(0, 1e-9);
        closed.Slots[24].Action.ShouldNotBe(AutoAction.Export);
        closed.Slots[24].Reason.ShouldNotContain("VPP");
        // The surplus goes into the battery rather than being thrown away: only what the full battery cannot take is lost.
        closed.Slots[24].SocEndKwh.ShouldBeGreaterThan(closed.Slots[24].SocStartKwh);
        closed.Slots[24].ClippedKwh.ShouldBeLessThan(0.01);
    }

    [TestMethod]
    public void NoExport_NeverLabelsAnHourAsExportOrFeedIn_EvenFromAFeedInStart()
    {
        // A day with solar well over the house's use, a battery that starts in feed-in, and a high export price: with the
        // grid open the planner would feed in or export; with it closed those labels would be false.
        List<AutoSlot> slots = DaySlots();
        AutoBattery battery = new(20.4, 4.08, 5, 8, 3.68);
        ProjectionScenario noExport = new(1, 1, false);

        AutoPlan fromFeedIn = noExport.Relabel(AutoPlanner.Plan(noExport.Apply(slots), noExport.Apply(battery), 10,
            noExport.StartingAction(AutoAction.FeedIn), TimeZoneInfo.Utc));
        AutoPlan fromExport = noExport.Relabel(AutoPlanner.Plan(noExport.Apply(slots), noExport.Apply(battery), 15,
            noExport.StartingAction(AutoAction.Export), TimeZoneInfo.Utc));

        foreach (AutoPlan plan in new[] { fromFeedIn, fromExport })
        {
            plan.Slots.ShouldAllBe(s => s.Action != AutoAction.Export && s.Action != AutoAction.FeedIn);
            plan.Slots.ShouldAllBe(s => !s.Reason.Contains("grid"));
            plan.Slots.Sum(s => s.ExportKwh).ShouldBe(0, 1e-9);
        }

        // Relabelling changes names only: the energy and the cost are the planner's.
        AutoPlan raw = AutoPlanner.Plan(noExport.Apply(slots), noExport.Apply(battery), 10, noExport.StartingAction(AutoAction.FeedIn), TimeZoneInfo.Utc);
        fromFeedIn.CostPence.ShouldBe(raw.CostPence);
        fromFeedIn.Slots.Select(s => s.SocEndKwh).ShouldBe(raw.Slots.Select(s => s.SocEndKwh));

        // With export allowed nothing is renamed, and a feed-in start stays one.
        new ProjectionScenario(1, 1, true).StartingAction(AutoAction.FeedIn).ShouldBe(AutoAction.FeedIn);
        new ProjectionScenario(1, 1, true).Relabel(raw).ShouldBeSameAs(raw);
    }

    [TestMethod]
    public async Task NoExport_FromAFeedInStart_ThroughTheService_NeverSaysFeedIn()
    {
        FakeTimeProvider time = new();
        time.SetSpecificDateTime(Noon);
        AutoPlanService service = MakeService(NoSunlight(), time);
        AutoPlanRequest request = Request(Noon) with { CurrentAction = AutoAction.FeedIn };
        await service.GetProjectionAsync(request, force: false);

        ScenarioOutcome outcome = await service.GetScenarioProjectionAsync(new ProjectionScenario(1, 1, false));

        outcome.Projection.ShouldNotBeNull();
        outcome.Projection.Plan.Slots.ShouldAllBe(s => s.Action != AutoAction.FeedIn && s.Action != AutoAction.Export);
        service.LatestProjection!.Plan.Slots.ShouldContain(s => s.Action == AutoAction.FeedIn || s.Action == AutoAction.SelfUse);
    }

    [TestMethod]
    public void MoreUse_CostsMore_AndLessSolar_MeansMoreImport()
    {
        List<AutoSlot> slots = DaySlots();
        AutoBattery battery = new(20.4, 4.08, 5, 8, 3.68);
        AutoPlan live = AutoPlanner.Plan(slots, battery, 10, AutoAction.SelfUse, TimeZoneInfo.Utc);

        ProjectionScenario heavy = new(2, 1, true);
        ProjectionScenario dull = new(1, 0, true);
        AutoPlan heavyPlan = AutoPlanner.Plan(heavy.Apply(slots), battery, 10, AutoAction.SelfUse, TimeZoneInfo.Utc);
        AutoPlan dullPlan = AutoPlanner.Plan(dull.Apply(slots), battery, 10, AutoAction.SelfUse, TimeZoneInfo.Utc);

        heavyPlan.CostPence.ShouldBeGreaterThan(live.CostPence);
        dullPlan.CostPence.ShouldBeGreaterThan(live.CostPence);
        dullPlan.Slots.Sum(s => s.SolarKwh).ShouldBe(0, 1e-9);
        dullPlan.Slots.Sum(s => s.ImportKwh).ShouldBeGreaterThan(live.Slots.Sum(s => s.ImportKwh));
    }

    // ----- The service: isolation and refusals -----

    [TestMethod]
    public async Task AScenario_NeverTouchesTheLiveProjectionOrPlan()
    {
        FakeTimeProvider time = new();
        time.SetSpecificDateTime(Noon);
        AutoPlanService service = MakeService(NoSunlight(), time);
        AutoProjection? live = await service.GetProjectionAsync(Request(Noon), force: false);
        AutoPlan? plan = await service.GetPlanAsync(Request(Noon), force: false);

        ScenarioOutcome outcome = await service.GetScenarioProjectionAsync(new ProjectionScenario(2, 0.2, false));

        outcome.Error.ShouldBeNull();
        outcome.Projection.ShouldNotBeNull();
        outcome.Projection.Slots.Count.ShouldBe(live!.Slots.Count);
        outcome.Projection.Plan.CostPence.ShouldNotBe(live.Plan.CostPence);
        service.LatestProjection.ShouldBeSameAs(live);
        service.Latest.ShouldBeSameAs(plan);
        // The live slots are the ones the controller uses: still exactly as built.
        live.Slots.ShouldAllBe(s => s.LoadKwh > 0 && s.Rule is SlotRule.Free);
    }

    [TestMethod]
    public async Task AScenario_BeforeTheControllerHasMadeARequest_IsRefusedWithAReason()
    {
        FakeTimeProvider time = new();
        time.SetSpecificDateTime(Noon);
        AutoPlanService service = MakeService(NoSunlight(), time);

        ScenarioOutcome outcome = await service.GetScenarioProjectionAsync(ProjectionScenario.Live);

        outcome.Projection.ShouldBeNull();
        outcome.Error.ShouldNotBeNullOrEmpty();
        outcome.Retry.ShouldBeFalse();
    }

    [TestMethod]
    public async Task AScenario_BasedOnAStaleRequest_IsRefused()
    {
        FakeTimeProvider time = new();
        time.SetSpecificDateTime(Noon);
        AutoPlanService service = MakeService(NoSunlight(), time);
        await service.GetProjectionAsync(Request(Noon), force: false);
        time.SetSpecificDateTime(Noon + AutoPlanService.ScenarioMaxRequestAge + TimeSpan.FromMinutes(1));

        ScenarioOutcome outcome = await service.GetScenarioProjectionAsync(ProjectionScenario.Live);

        outcome.Projection.ShouldBeNull();
        outcome.Error.ShouldNotBeNullOrEmpty();
    }

    [TestMethod]
    public async Task ScenariosAreRateLimited_AndOneMayRunAgainOnceTheIntervalHasPassed()
    {
        FakeTimeProvider time = new();
        time.SetSpecificDateTime(Noon);
        AutoPlanService service = MakeService(NoSunlight(), time);
        await service.GetProjectionAsync(Request(Noon), force: false);

        ScenarioOutcome first = await service.GetScenarioProjectionAsync(ProjectionScenario.Live);
        ScenarioOutcome tooSoon = await service.GetScenarioProjectionAsync(new ProjectionScenario(1.5, 1, true));
        time.SetSpecificDateTime(Noon + AutoPlanService.ScenarioMinInterval + TimeSpan.FromSeconds(1));
        ScenarioOutcome later = await service.GetScenarioProjectionAsync(new ProjectionScenario(1.5, 1, true));

        first.Projection.ShouldNotBeNull();
        tooSoon.Projection.ShouldBeNull();
        tooSoon.Retry.ShouldBeTrue();
        later.Projection.ShouldNotBeNull();
    }

    [TestMethod]
    public async Task OverlappingScenarios_TheSecondIsRefusedAtOnce_AndTheFirstStillFinishes()
    {
        TaskCompletionSource<IReadOnlyDictionary<DateTime, double>?> release = new();
        ISunlightForecast sunlight = Substitute.For<ISunlightForecast>();
        int calls = 0;
        sunlight.GetAsync(Arg.Any<CancellationToken>()).Returns(_ => Interlocked.Increment(ref calls) == 1
            ? Task.FromResult<IReadOnlyDictionary<DateTime, double>?>(null)
            : release.Task);
        FakeTimeProvider time = new();
        time.SetSpecificDateTime(Noon);
        AutoPlanService service = MakeService(sunlight, time);
        await service.GetProjectionAsync(Request(Noon), force: false);

        Task<ScenarioOutcome> slow = service.GetScenarioProjectionAsync(new ProjectionScenario(1.5, 1, true));
        ScenarioOutcome refused = await service.GetScenarioProjectionAsync(new ProjectionScenario(1.1, 1, true));
        release.SetResult(null);
        ScenarioOutcome finished = await slow;

        refused.Projection.ShouldBeNull();
        refused.Retry.ShouldBeTrue();
        finished.Projection.ShouldNotBeNull();
    }

    // ----- The service the SignalR message reaches -----

    private static (BatteryScenarioService Sut, IBatteryScenarioApiClient Api, IAutoPlanService Plans) CreateHandler(double capacity = 20.4)
    {
        IAutoPlanService plans = Substitute.For<IAutoPlanService>();
        IHomeBattery battery = Substitute.For<IHomeBattery>();
        battery.BatteryCapacitykWh.Returns(capacity);
        IBatteryScenarioApiClient api = Substitute.For<IBatteryScenarioApiClient>();
        BatteryScenarioService sut = new(Substitute.For<ISignalRConnectionService>(), plans, battery, api,
            new WebSynchronisationConfiguration { HouseId = "TEST-HOUSE" }, Substitute.For<ILogger<BatteryScenarioService>>());
        return (sut, api, plans);
    }

    [TestMethod]
    public async Task ARequestOutsideTheRange_IsAnsweredWithAnErrorAndNeverPlanned()
    {
        (BatteryScenarioService sut, _, IAutoPlanService plans) = CreateHandler();

        BatteryScenarioResultDto result = await sut.AnswerAsync(new BatteryScenarioRequestDto { RequestId = "a", LoadFactor = 5, SolarFactor = 1 });

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNullOrEmpty();
        result.RequestId.ShouldBe("a");
        await plans.DidNotReceive().GetScenarioProjectionAsync(Arg.Any<ProjectionScenario>());
    }

    [TestMethod]
    public async Task ARefusedScenario_IsStillAnswered_WithItsReasonAndRetryFlag()
    {
        (BatteryScenarioService sut, IBatteryScenarioApiClient api, IAutoPlanService plans) = CreateHandler();
        plans.GetScenarioProjectionAsync(Arg.Any<ProjectionScenario>()).Returns(new ScenarioOutcome(null, "Another what-if is still being worked out", true));

        await sut.HandleAsync(JsonSerializer.SerializeToElement(new { requestId = "b", loadFactor = 1.2, solarFactor = 1, exportAllowed = true }));

        await api.Received(1).PostResultAsync("TEST-HOUSE", Arg.Is<BatteryScenarioResultDto>(r =>
            r.RequestId == "b" && !r.Ok && r.Retry && r.Error == "Another what-if is still being worked out"));
    }

    [TestMethod]
    public async Task AWorkingScenario_IsAnsweredWithTheSameHourlyPointsAsTheLivePlan_AndAPlausibleSize()
    {
        FakeTimeProvider time = new();
        time.SetSpecificDateTime(Noon);
        AutoPlanService service = MakeService(NoSunlight(), time);
        await service.GetProjectionAsync(Request(Noon), force: false);
        IHomeBattery battery = Substitute.For<IHomeBattery>();
        battery.BatteryCapacitykWh.Returns(20.4);
        BatteryScenarioService sut = new(Substitute.For<ISignalRConnectionService>(), service, battery, Substitute.For<IBatteryScenarioApiClient>(),
            new WebSynchronisationConfiguration { HouseId = "TEST-HOUSE" }, Substitute.For<ILogger<BatteryScenarioService>>());

        BatteryScenarioResultDto result = await sut.AnswerAsync(new BatteryScenarioRequestDto { RequestId = "c", LoadFactor = 1.2, SolarFactor = 0.4, ExportAllowed = false });

        result.Ok.ShouldBeTrue();
        result.RequestId.ShouldBe("c");
        result.Projection.Count.ShouldBe(service.LatestProjection!.Slots.Count > 0 ? ProjectionPoints.Hourly(service.LatestProjection, 20.4).Count : 0);
        result.Projection.ShouldAllBe(p => p.ExportKwh == 0 && !p.Vpp);

        // One SignalR message (Azure's REST limit is 1 MB): a week of hours is a few tens of kilobytes at most.
        string json = JsonSerializer.Serialize(result, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        json.Length.ShouldBeLessThan(100_000);
        Console.WriteLine($"{result.Projection.Count} points, {json.Length} characters");
    }

    [TestMethod]
    public void TheDtoRanges_RejectNonsense()
    {
        BatteryScenarioRequestDto.IsInRange(1, 1).ShouldBeTrue();
        BatteryScenarioRequestDto.IsInRange(0.5, 0).ShouldBeTrue();
        BatteryScenarioRequestDto.IsInRange(2, 1.5).ShouldBeTrue();
        BatteryScenarioRequestDto.IsInRange(0.4, 1).ShouldBeFalse();
        BatteryScenarioRequestDto.IsInRange(1, 1.6).ShouldBeFalse();
        BatteryScenarioRequestDto.IsInRange(double.NaN, 1).ShouldBeFalse();
        BatteryScenarioRequestDto.IsInRange(1, double.PositiveInfinity).ShouldBeFalse();
    }
}
