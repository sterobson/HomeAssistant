using HomeAssistant.apps.Energy;
using HomeAssistant.Devices.Batteries;
using HomeAssistant.Devices.CarChargers;
using HomeAssistant.Devices.Meters;
using HomeAssistant.Functions.Services;
using HomeAssistant.Services;
using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared;
using HomeAssistant.Shared.Energy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NetDaemon.HassModel;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Concurrency;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Tests;

/// <summary>
/// What the owner asked of usage boosts on 2026-12-02, after the first version: cancel one at any time (even while it runs, at
/// once), ended ones are gone by themselves and never kept, several can be planned and may overlap, and they can be planned a
/// week ahead, a boost past the projection's horizon being stored but counting only once inside it.
/// </summary>
[TestClass]
public sealed class UsageBoostLifecycleTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 2, 12, 10, 0, TimeSpan.Zero);

    private static readonly IReadOnlyDictionary<DateOnly, double?[]> NoPast = new Dictionary<DateOnly, double?[]>();
    private static readonly IReadOnlyDictionary<DateTime, double> NoHours = new Dictionary<DateTime, double>();

    private static List<PricePoint> IogPrices(DateTimeOffset from, int days)
    {
        List<PricePoint> prices = [];
        for (int d = 0; d < days; d++)
        {
            DateTimeOffset day = new DateTimeOffset(from.Year, from.Month, from.Day, 0, 0, 0, TimeSpan.Zero).AddDays(d);
            prices.Add(new PricePoint(day, 7.6, 12));
            prices.Add(new PricePoint(day.AddHours(5.5), 35.6, 12));
            prices.Add(new PricePoint(day.AddHours(23.5), 7.6, 12));
        }

        return prices;
    }

    private static AutoPlanRequest Request(DateTimeOffset now) =>
        new(now, 50, AutoAction.SelfUse, 20, IogPrices(now, 2), [], _ => new SlotRule.Free(), false, 20.4, 3680, 5, 8);

    private static List<AutoSlot> Projection(DateTimeOffset now, params UsageBoost[] boosts) =>
        AutoPlanService.BuildSlots(Request(now), TimeZoneInfo.Utc, AutoPlanService.ProjectionDays, NoPast, NoPast, NoHours, NoHours, [], null, boosts);

    private static UsageBoost At(int day, int fromHour, int toHour, double kwh) =>
        new(new DateTimeOffset(2026, 12, day, fromHour, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, day, toHour, 0, 0, TimeSpan.Zero), kwh);

    private static UsageBoostDto Dto(string start, string end, double kwh) => new() { Id = Guid.NewGuid().ToString(), Start = start, End = end, Kwh = kwh };

    // ----- Several, overlapping -----

    [TestMethod]
    public void SeveralBoostsAtOnce_AreAllCounted_EachInItsOwnSlots()
    {
        List<AutoSlot> slots = Projection(Noon, At(2, 16, 18, 4), At(2, 20, 21, 1), At(3, 7, 8, 2));

        slots.Sum(s => s.BoostKwh).ShouldBe(7, 1e-9);
        slots.Where(s => s.Start >= At(2, 16, 18, 0).Start && s.Start < At(2, 16, 18, 0).End).Sum(s => s.BoostKwh).ShouldBe(4, 1e-9);
        slots.Where(s => s.Start >= At(2, 20, 21, 0).Start && s.Start < At(2, 20, 21, 0).End).Sum(s => s.BoostKwh).ShouldBe(1, 1e-9);
        slots.Where(s => s.Start >= At(3, 7, 8, 0).Start && s.Start < At(3, 7, 8, 0).End).Sum(s => s.BoostKwh).ShouldBe(2, 1e-9);
    }

    [TestMethod]
    public void OverlappingBoosts_AddUpInTheSlotsTheyShare()
    {
        // 16:00-18:00 at 4 kWh is 1 kWh a half hour; 17:00-19:00 at 6 kWh is 1.5 kWh a half hour; 17:30-18:00 at 1 kWh is 1 in one slot.
        List<AutoSlot> plain = Projection(Noon);
        List<AutoSlot> slots = Projection(Noon, At(2, 16, 18, 4), At(2, 17, 19, 6), new UsageBoost(new DateTimeOffset(2026, 12, 2, 17, 30, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 2, 18, 0, 0, TimeSpan.Zero), 1));

        double At30(int hour, int minute) => slots.Single(s => s.Start == new DateTimeOffset(2026, 12, 2, hour, minute, 0, TimeSpan.Zero)).BoostKwh;
        At30(16, 0).ShouldBe(1, 1e-9);
        At30(16, 30).ShouldBe(1, 1e-9);
        At30(17, 0).ShouldBe(1 + 1.5, 1e-9);
        At30(17, 30).ShouldBe(1 + 1.5 + 1, 1e-9);
        At30(18, 0).ShouldBe(1.5, 1e-9);
        At30(18, 30).ShouldBe(1.5, 1e-9);
        At30(19, 0).ShouldBe(0);
        slots.Sum(s => s.BoostKwh).ShouldBe(4 + 6 + 1, 1e-9);

        // What the planner sees is the sum on top of the use, in each shared slot too
        for (int i = 0; i < slots.Count; i++)
        {
            (slots[i].LoadKwh - plain[i].LoadKwh).ShouldBe(slots[i].BoostKwh / AutoPlanner.LoadMargin, 1e-9);
        }

        AutoPlan plan = AutoPlanner.Plan(slots, new AutoBattery(20.4, 4.08, 5, 8, 3.68), 10.2);
        plan.Slots.Sum(s => s.LoadKwh).ShouldBe(AutoPlanner.Plan(plain, new AutoBattery(20.4, 4.08, 5, 8, 3.68), 10.2).Slots.Sum(s => s.LoadKwh) + 11, 1e-6);
    }

    [TestMethod]
    public void OverlappingBoosts_BothCountAsDrawOverAnEvent()
    {
        VppBatteryFacts facts = new(20.4, 3680, 20, 1.0, 5.0);
        VppEvent vppEvent = new(new DateTimeOffset(2026, 12, 2, 17, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 2, 18, 0, 0, TimeSpan.Zero), VppEventDirection.Export, false);

        double one = VppEventPlanner.EventEnergyKwh(vppEvent, facts with { Boosts = [At(2, 17, 18, 2)] });
        double both = VppEventPlanner.EventEnergyKwh(vppEvent, facts with { Boosts = [At(2, 17, 18, 2), At(2, 16, 19, 3)] });

        // The second is a third inside the event (17:00-18:00 of 16:00-19:00): 1 kWh more, on top of the first's 2
        (both - one).ShouldBe(1 / 0.95, 1e-9);
        (both - VppEventPlanner.EventEnergyKwh(vppEvent, facts)).ShouldBe(3 / 0.95, 1e-9);
    }

    // ----- Cancelling, even while one runs -----

    private static AutoPlanService MakeService(DeviceSettingsDto settingsHeld)
    {
        ISunlightForecast sunlight = Substitute.For<ISunlightForecast>();
        sunlight.GetAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyDictionary<DateTime, double>?>(null));
        IDeviceSettingsPersistenceService settings = Substitute.For<IDeviceSettingsPersistenceService>();
        settings.GetSettingsAsync().Returns(_ => Task.FromResult(settingsHeld));
        FakeTimeProvider time = new();
        time.SetSpecificDateTime(Noon);
        return new AutoPlanService(sunlight, Substitute.For<IEnergyHistoryApiClient>(),
            new HistoryService(new HomeAssistantConfiguration(), Substitute.For<ILogger<HistoryService>>()),
            Substitute.For<IHaContext>(), settings, new WebSynchronisationConfiguration(), time, Substitute.For<ILogger<AutoPlanService>>());
    }

    [TestMethod]
    public async Task CancellingARunningBoost_TakesItsRemainingEnergyOutOfBothPlansAtOnce()
    {
        // 11:00 to 14:00, 6 kWh; it is 12:10, so 110 of the 180 minutes, 3.67 kWh, are left
        DeviceSettingsDto held = new()
        {
            Battery = new BatterySettingsDto { UsageBoosts = [Dto("2026-12-02T11:00:00Z", "2026-12-02T14:00:00Z", 6)] },
        };
        AutoPlanService service = MakeService(held);

        AutoProjection? running = await service.GetProjectionAsync(Request(Noon), force: true);
        AutoPlan? runningPlan = await service.GetPlanAsync(Request(Noon), force: true);
        running!.Slots.Sum(s => s.BoostKwh).ShouldBe(6 * 110.0 / 180, 1e-9);
        running.Slots[0].BoostKwh.ShouldBeGreaterThan(0);

        // Cancelled: the very next re-plan has none of it, in the projection and in the plan the controller follows
        held.Battery!.UsageBoosts = [];
        AutoProjection? after = await service.GetProjectionAsync(Request(Noon), force: true);
        AutoPlan? afterPlan = await service.GetPlanAsync(Request(Noon), force: true);

        after!.Slots.Sum(s => s.BoostKwh).ShouldBe(0);
        (runningPlan!.Slots.Sum(s => s.LoadKwh) - afterPlan!.Slots.Sum(s => s.LoadKwh)).ShouldBe(6 * 110.0 / 180, 1e-9);
    }

    [TestMethod]
    public async Task CancellingARunningBoost_ForcesTheAutoPlanAndTheProjectionToBeRemadeAtOnce()
    {
        ServiceCollection services = new();
        services.AddSingleton(Substitute.For<IScheduler>());
        services.AddSingleton(Substitute.For<IHomeBattery>());
        services.AddSingleton(Substitute.For<ICarCharger>());
        services.AddSingleton(Substitute.For<IElectricityMeter>());
        services.AddSingleton(Substitute.For<ILogger<BatteryControlService>>());
        services.AddSingleton(Substitute.For<IBatteryRulesPersistenceService>());
        services.AddSingleton(Substitute.For<IElectricityRatesReader>());
        IDeviceSettingsPersistenceService settings = Substitute.For<IDeviceSettingsPersistenceService>();
        DeviceSettingsDto held = new()
        {
            Battery = new BatterySettingsDto { UsageBoosts = [Dto("2026-12-02T11:00:00Z", "2026-12-02T14:00:00Z", 6)] },
        };
        settings.GetSettingsAsync().Returns(_ => Task.FromResult(held));
        services.AddSingleton(settings);
        services.AddSingleton(Substitute.For<IGracefulShutdownService>());
        services.AddSingleton(Substitute.For<IVppEventSource>());
        services.AddSingleton(Substitute.For<IBatteryDecisionApiClient>());
        services.AddSingleton(Substitute.For<IAutoPlanService>());
        services.AddSingleton(new WebSynchronisationConfiguration { HouseId = "TEST" });
        services.AddSingleton<FakeTimeProvider>();
        services.AddSingleton<TimeProvider>(provider => provider.GetRequiredService<FakeTimeProvider>());
        services.AddSingleton<BatteryControlService>();
        ServiceProvider provider = services.BuildServiceProvider();
        provider.GetRequiredService<FakeTimeProvider>().SetSpecificDateTime(Noon);
        IHomeBattery battery = provider.GetRequiredService<IHomeBattery>();
        battery.CurrentChargePercent.Returns(50.0);
        battery.GetHomeBatteryState().Returns(BatteryState.NormalTOU);
        battery.BatteryCapacitykWh.Returns(20.4);
        battery.MaximumExportRateW.Returns(3680);
        IAutoPlanService plans = provider.GetRequiredService<IAutoPlanService>();
        AutoProjection projection = new([], new AutoPlan([], 0), Noon);
        plans.GetProjectionAsync(Arg.Any<AutoPlanRequest>(), Arg.Any<bool>()).Returns(projection);
        plans.LatestProjection.Returns(projection);
        plans.GetPlanAsync(Arg.Any<AutoPlanRequest>(), Arg.Any<bool>())
            .Returns(new AutoPlan([new PlannedSlot(Noon, 0.5, AutoAction.SelfUse, 10, 10, 0, 0.5, 0, 0, 0, 0, "x")], 0));
        IBatteryDecisionApiClient decisions = provider.GetRequiredService<IBatteryDecisionApiClient>();
        decisions.PostPlanAsync(Arg.Any<string>(), Arg.Any<BatteryPlanDto>()).Returns(true);
        decisions.PostDecisionsAsync(Arg.Any<string>(), Arg.Any<List<BatteryDecisionDto>>()).Returns(true);

        BatteryControlService sut = provider.GetRequiredService<BatteryControlService>();
        sut.MarkAsInitialized();
        // An Auto zone all day, so the controller follows the Auto plan
        sut.SetCurrentRules(new BatteryZoneRules
        {
            Rules =
            [
                new BatteryZoneRule
                {
                    Id = "auto",
                    StartTime = new TimeDefinition { Type = TimeDefinitionType.FixedTime, FixedTimeMinutes = 0 },
                    EndTime = new TimeDefinition { Type = TimeDefinitionType.FixedTime, FixedTimeMinutes = 1440 },
                    Action = BatteryZoneAction.Auto,
                    TargetPercent = 20,
                    GraduatedTarget = true,
                },
            ],
        });
        sut.Start();
        // A pass has run with the boost in force, as one always has by the time the owner cancels it
        await sut.SetBatteryState("startup");

        // The settings change, with the running boost gone
        held.Battery!.UsageBoosts = [];
        plans.ClearReceivedCalls();
        settings.SettingsUpdated += NSubstitute.Raise.Event<Func<Task>>();

        for (int i = 0; i < 100 && !plans.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IAutoPlanService.GetProjectionAsync)); i++)
        {
            await Task.Delay(20);
        }

        await plans.Received().GetPlanAsync(Arg.Any<AutoPlanRequest>(), true);
        await plans.Received().GetProjectionAsync(Arg.Any<AutoPlanRequest>(), true);
    }

    // ----- Ended boosts are not kept -----

    [TestMethod]
    public void AnEndedBoost_IsIgnoredByThePlanner_WhateverIsStored()
    {
        UsageBoost over = At(2, 8, 10, 5);

        Projection(Noon, over).Sum(s => s.BoostKwh).ShouldBe(0);
        UsageBoosts.Current([Dto("2026-12-02T08:00:00Z", "2026-12-02T10:00:00Z", 5)], Noon).ShouldBeEmpty();
    }

    [TestMethod]
    public void TheFunctionsApp_DropsBoostsAYearAfterTheyEnd_FromWhatItStores_AndKeepsTheRest()
    {
        HomeAssistant.Functions.Models.DeviceSettingsDto settings = new()
        {
            Battery = new HomeAssistant.Functions.Models.BatterySettingsDto
            {
                BatteryCapacityKwh = 20.4,
                UsageBoosts =
                [
                    new HomeAssistant.Functions.Models.UsageBoostDto { Id = "over", Kwh = 3, Start = "2025-12-01T08:00:00Z", End = "2025-12-01T10:00:00Z" },
                    new HomeAssistant.Functions.Models.UsageBoostDto { Id = "running", Kwh = 6, Start = "2026-12-02T11:00:00Z", End = "2026-12-02T14:00:00Z" },
                    new HomeAssistant.Functions.Models.UsageBoostDto { Id = "later", Kwh = 4, Start = "2026-12-02T16:00:00Z", End = "2026-12-02T18:00:00Z" },
                    new HomeAssistant.Functions.Models.UsageBoostDto { Id = "far", Kwh = 2, Start = "2026-12-20T16:00:00Z", End = "2026-12-20T18:00:00Z" },
                    new HomeAssistant.Functions.Models.UsageBoostDto { Id = "junk", Kwh = 2, Start = "x", End = "not a time" },
                    new HomeAssistant.Functions.Models.UsageBoostDto { Id = "just ended", Kwh = 1, Start = "2026-12-02T11:00:00Z", End = "2026-12-02T12:10:00Z" },
                ],
            },
        };

        UsageBoostRetention.DropExpired(settings, Noon).ShouldBeTrue();

        settings.Battery!.UsageBoosts!.Select(b => b.Id).ShouldBe(["running", "later", "far", "just ended"]);
        settings.Battery.BatteryCapacityKwh.ShouldBe(20.4);
        // Nothing more to drop: it says so, so nothing is written back
        UsageBoostRetention.DropExpired(settings, Noon).ShouldBeFalse();
    }

    [TestMethod]
    public void TheFunctionsApp_HasNothingToDropWithoutBoosts()
    {
        UsageBoostRetention.DropExpired(new HomeAssistant.Functions.Models.DeviceSettingsDto(), Noon).ShouldBeFalse();
        UsageBoostRetention.DropExpired(new HomeAssistant.Functions.Models.DeviceSettingsDto { Battery = new HomeAssistant.Functions.Models.BatterySettingsDto() }, Noon).ShouldBeFalse();
        UsageBoostRetention.DropExpired(new HomeAssistant.Functions.Models.DeviceSettingsDto { Battery = new HomeAssistant.Functions.Models.BatterySettingsDto { UsageBoosts = [] } }, Noon).ShouldBeFalse();
    }

    [TestMethod]
    public void ANameSurvivesASaveThroughTheFunctionsApp_TrimmedAndCutAtTwentyCharacters()
    {
        // The body a page would post, read and kept the way SetDeviceSettings does it: DropExpired, then NormalizeNames, then stored as JSON.
        string body = """
            { "battery": { "usageBoosts": [
              { "id": "a", "kwh": 2, "start": "2026-12-02T16:00:00Z", "end": "2026-12-02T17:00:00Z", "name": "  Oven  " },
              { "id": "b", "kwh": 2, "start": "2026-12-02T16:00:00Z", "end": "2026-12-02T17:00:00Z", "name": "Washing machine and tumble dryer" },
              { "id": "c", "kwh": 2, "start": "2026-12-02T16:00:00Z", "end": "2026-12-02T17:00:00Z", "name": "   " },
              { "id": "d", "kwh": 2, "start": "2026-12-02T16:00:00Z", "end": "2026-12-02T17:00:00Z" },
              { "id": "e", "kind": "hold", "start": "2026-12-02T16:00:00Z", "end": "2026-12-02T17:00:00Z" }
            ] } }
            """;
        HomeAssistant.Functions.Models.DeviceSettingsDto settings =
            System.Text.Json.JsonSerializer.Deserialize<HomeAssistant.Functions.Models.DeviceSettingsDto>(body, HomeAssistant.Functions.JsonConfiguration.CreateOptions())!;

        UsageBoostRetention.DropExpired(settings, Noon).ShouldBeFalse();
        UsageBoostRetention.NormalizeNames(settings).ShouldBeTrue();

        string stored = System.Text.Json.JsonSerializer.Serialize(settings, HomeAssistant.Functions.JsonConfiguration.CreateOptions());
        HomeAssistant.Functions.Models.DeviceSettingsDto readBack =
            System.Text.Json.JsonSerializer.Deserialize<HomeAssistant.Functions.Models.DeviceSettingsDto>(stored, HomeAssistant.Functions.JsonConfiguration.CreateOptions())!;
        readBack.Battery!.UsageBoosts!.Select(b => b.Name).ShouldBe(["Oven", "Washing machine and", null, null, null]);
        readBack.Battery.UsageBoosts!.Select(b => b.Id).ShouldBe(["a", "b", "c", "d", "e"]);

        // Already tidy: nothing changes, and the entries the retention keeps still have their names.
        UsageBoostRetention.NormalizeNames(readBack).ShouldBeFalse();
        UsageBoostRetention.DropExpired(readBack, new DateTimeOffset(2026, 12, 2, 16, 30, 0, TimeSpan.Zero)).ShouldBeFalse();
        readBack.Battery.UsageBoosts!.First().Name.ShouldBe("Oven");

        // The app reads what Functions stored: the same name, as the same usage.
        UsageBoosts.Current(readBack.Battery.UsageBoosts!.Select(b => new UsageBoostDto { Id = b.Id, Kind = b.Kind, Kwh = b.Kwh, Name = b.Name, Start = b.Start, End = b.End }).ToList(), Noon)
            .Select(b => b.Name).ShouldBe(["Oven", "Washing machine and", null, null]);
    }

    [TestMethod]
    public void ANameDoesNotChangeWhichBoostsAreKept_WhenOneEndsAndTheNamedOneRuns()
    {
        HomeAssistant.Functions.Models.DeviceSettingsDto settings = new()
        {
            Battery = new HomeAssistant.Functions.Models.BatterySettingsDto
            {
                UsageBoosts =
                [
                    new HomeAssistant.Functions.Models.UsageBoostDto { Id = "over", Name = "Old", Kwh = 3, Start = "2025-12-01T08:00:00Z", End = "2025-12-01T10:00:00Z" },
                    new HomeAssistant.Functions.Models.UsageBoostDto { Id = "later", Name = "Oven", Kwh = 4, Start = "2026-12-02T16:00:00Z", End = "2026-12-02T18:00:00Z" },
                ],
            },
        };

        UsageBoostRetention.DropExpired(settings, Noon).ShouldBeTrue();

        settings.Battery!.UsageBoosts!.Select(b => (b.Id, b.Name)).ShouldBe([("later", "Oven")]);
    }

    // ----- A week ahead -----

    [TestMethod]
    public void ABoostAWeekAhead_CountsInTheProjection()
    {
        // 9 December is the last day of the projection from the 2nd
        Projection(Noon, At(9, 16, 18, 4)).Sum(s => s.BoostKwh).ShouldBe(4, 1e-9);
    }

    [TestMethod]
    public void ABoostBeyondTheProjection_IsStoredButCountsNothingUntilItIsInside()
    {
        UsageBoost beyond = At(10, 10, 12, 6);
        UsageBoosts.Current([Dto("2026-12-10T10:00:00Z", "2026-12-10T12:00:00Z", 6)], Noon).ShouldHaveSingleItem().Kwh.ShouldBe(6);

        // From the 2nd the projection ends at midnight on the 10th: none of it
        Projection(Noon, beyond).Sum(s => s.BoostKwh).ShouldBe(0);

        // Two days later the horizon has moved, and all of it counts
        Projection(new DateTimeOffset(2026, 12, 4, 12, 10, 0, TimeSpan.Zero), beyond).Sum(s => s.BoostKwh).ShouldBe(6, 1e-9);
    }

    [TestMethod]
    public void ABoostAcrossTheHorizon_CountsOnlyTheShareInside()
    {
        // 23:00 on the 9th to 01:00 on the 10th, 4 kWh: only the first hour, 2 kWh, is inside
        UsageBoost across = new(new DateTimeOffset(2026, 12, 9, 23, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 10, 1, 0, 0, TimeSpan.Zero), 4);

        Projection(Noon, across).Sum(s => s.BoostKwh).ShouldBe(2, 1e-9);
    }

    [TestMethod]
    public void TheTwoDayPlan_LeavesOutABoostThatIsOnlyInTheWeek_AndTheProjectionHasIt()
    {
        UsageBoost midweek = At(6, 16, 18, 4);
        AutoPlanRequest request = Request(Noon);

        List<AutoSlot> plan = AutoPlanService.BuildSlots(request, TimeZoneInfo.Utc, AutoPlanService.PlanDays, NoPast, NoPast, NoHours, NoHours, [], null, [midweek]);

        plan.Sum(s => s.BoostKwh).ShouldBe(0);
        Projection(Noon, midweek).Sum(s => s.BoostKwh).ShouldBe(4, 1e-9);
    }
}
