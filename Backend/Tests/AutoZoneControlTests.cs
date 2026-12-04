using HomeAssistant.apps.Energy;
using HomeAssistant.Devices.Batteries;
using HomeAssistant.Devices.CarChargers;
using HomeAssistant.Devices.Meters;
using HomeAssistant.Services;
using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared.Energy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Reactive.Concurrency;

namespace HomeAssistant.Tests;

/// <summary>How the battery controller follows an Auto zone's plan (owner, 2026-12-01).</summary>
[TestClass]
public sealed class AutoZoneControlTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    private static BatteryZoneRule Zone(string id, BatteryZoneAction action, int target, int from = 0, int to = 1440) => new()
    {
        Id = id,
        StartTime = new TimeDefinition { Type = TimeDefinitionType.FixedTime, FixedTimeMinutes = from },
        EndTime = new TimeDefinition { Type = TimeDefinitionType.FixedTime, FixedTimeMinutes = to },
        Action = action,
        TargetPercent = target,
        GraduatedTarget = action == BatteryZoneAction.Auto
    };

    private static AutoPlan PlanOf(AutoAction action, string reason = "Charging at 7.6p for use from 17:00 at 35.6p") =>
        new([new PlannedSlot(Noon, 0.5, action, 10, 11, 0, 0.5, 1, 0, 0, 7.6, reason)], 7.6);

    private static (BatteryControlService Sut, IHomeBattery Battery, IAutoPlanService Plans, IBatteryDecisionApiClient Decisions) Create(
        BatteryState state, bool carCharging, AutoPlan? plan, params BatteryZoneRule[] rules)
    {
        ServiceCollection services = new();
        services.AddSingleton(Substitute.For<IScheduler>());
        services.AddSingleton(Substitute.For<IHomeBattery>());
        services.AddSingleton(Substitute.For<ICarCharger>());
        services.AddSingleton(Substitute.For<IElectricityMeter>());
        services.AddSingleton(Substitute.For<ILogger<BatteryControlService>>());
        services.AddSingleton(Substitute.For<IBatteryRulesPersistenceService>());
        services.AddSingleton(Substitute.For<IElectricityRatesReader>());
        services.AddSingleton(Substitute.For<IDeviceSettingsPersistenceService>());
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
        battery.GetHomeBatteryState().Returns(state);
        battery.BatteryCapacitykWh.Returns(20.4);
        battery.MaximumExportRateW.Returns(3680);
        provider.GetRequiredService<ICarCharger>().ChargerCurrent.Returns(carCharging ? 16.0 : 0.0);
        IAutoPlanService plans = provider.GetRequiredService<IAutoPlanService>();
        plans.GetPlanAsync(Arg.Any<AutoPlanRequest>(), Arg.Any<bool>()).Returns(plan);
        IBatteryDecisionApiClient decisions = provider.GetRequiredService<IBatteryDecisionApiClient>();
        decisions.PostDecisionsAsync(Arg.Any<string>(), Arg.Any<List<BatteryDecisionDto>>()).Returns(true);

        BatteryControlService sut = provider.GetRequiredService<BatteryControlService>();
        sut.MarkAsInitialized();
        sut.SetCurrentRules(new BatteryZoneRules { Rules = [.. rules] });
        return (sut, battery, plans, decisions);
    }

    [TestMethod]
    [DataRow(AutoAction.Charge, BatteryState.ForceCharging)]
    [DataRow(AutoAction.Export, BatteryState.ForceDischarging)]
    [DataRow(AutoAction.Hold, BatteryState.Stopped)]
    public async Task InAnAutoZone_TheBatteryDoesWhatThePlanSaysForNow(AutoAction action, BatteryState expected)
    {
        (BatteryControlService sut, IHomeBattery battery, _, _) = Create(BatteryState.NormalTOU, false, PlanOf(action), Zone("auto", BatteryZoneAction.Auto, 20));

        await sut.SetBatteryState("unit test");

        battery.Received(1).SetHomeBatteryState(expected);
    }

    [TestMethod]
    public async Task AnAutoDecision_IsRecordedAsAuto_WithThePlansReason()
    {
        (BatteryControlService sut, _, _, IBatteryDecisionApiClient decisions) = Create(BatteryState.NormalTOU, false, PlanOf(AutoAction.Charge),
            Zone("auto", BatteryZoneAction.Auto, 20));

        await sut.SetBatteryState("unit test");

        await decisions.Received(1).PostDecisionsAsync("TEST", Arg.Is<List<BatteryDecisionDto>>(d =>
            d[0].Cause == "auto" && d[0].State == "ForceCharging" && d[0].Reason == "Charging at 7.6p for use from 17:00 at 35.6p"));
    }

    [TestMethod]
    public async Task ARateChange_RemakesThePlanAndTheProjectionAtOnce_ButOtherPassesDoNot()
    {
        // 2026-12-02: the rate went back to 35.6p at 11:00:02 and the plan and projection, made from the cheap price, were
        // reused for up to a minute and 15 minutes.
        (BatteryControlService sut, _, IAutoPlanService plans, _) = Create(BatteryState.NormalTOU, false, PlanOf(AutoAction.Charge),
            Zone("auto", BatteryZoneAction.Auto, 20));

        await sut.SetBatteryState("unit test");
        await plans.Received().GetPlanAsync(Arg.Any<AutoPlanRequest>(), false);
        await plans.DidNotReceive().GetPlanAsync(Arg.Any<AutoPlanRequest>(), true);
        await plans.DidNotReceive().GetProjectionAsync(Arg.Any<AutoPlanRequest>(), true);

        await sut.OnImportRateChangedAsync(0.356164);

        await plans.Received().GetPlanAsync(Arg.Any<AutoPlanRequest>(), true);
        await plans.Received().GetProjectionAsync(Arg.Any<AutoPlanRequest>(), true);

        // And only that once.
        plans.ClearReceivedCalls();
        await sut.SetBatteryState("unit test");
        await plans.DidNotReceive().GetPlanAsync(Arg.Any<AutoPlanRequest>(), true);
        await plans.DidNotReceive().GetProjectionAsync(Arg.Any<AutoPlanRequest>(), true);
    }

    [TestMethod]
    public async Task AManualZoneOverlappingAnAutoZone_Wins()
    {
        (BatteryControlService sut, IHomeBattery battery, IAutoPlanService plans, _) = Create(BatteryState.NormalTOU, false, PlanOf(AutoAction.Charge),
            Zone("auto", BatteryZoneAction.Auto, 20), Zone("export", BatteryZoneAction.Export, 30, 600, 900));

        await sut.SetBatteryState("unit test");

        battery.Received(1).SetHomeBatteryState(BatteryState.ForceDischarging);
        await plans.DidNotReceive().GetPlanAsync(Arg.Any<AutoPlanRequest>(), Arg.Any<bool>());
    }

    [TestMethod]
    [DataRow(AutoAction.Export)]
    [DataRow(AutoAction.SelfUse)]
    public async Task WhileTheCarCharges_AnAutoZoneNeverDischargesIntoIt(AutoAction action)
    {
        (BatteryControlService sut, IHomeBattery battery, _, _) = Create(BatteryState.NormalTOU, true, PlanOf(action), Zone("auto", BatteryZoneAction.Auto, 20));

        await sut.SetBatteryState("unit test");

        battery.Received(1).SetHomeBatteryState(BatteryState.Stopped);
    }

    [TestMethod]
    public async Task TheAutoZonesNeverBelow_IsThePlansFloor_AndItsTargetTheSoftAim()
    {
        // Since 2026-12-04 the plan may dip below the target where there is no alternative: its floor is the zone's Never below (15 by default).
        (BatteryControlService sut, _, IAutoPlanService plans, _) = Create(BatteryState.NormalTOU, false, PlanOf(AutoAction.SelfUse),
            Zone("auto", BatteryZoneAction.Auto, 35));

        await sut.SetBatteryState("unit test");

        await plans.Received(1).GetPlanAsync(Arg.Is<AutoPlanRequest>(r => r.FloorPercent == 15 && r.TargetPercent == 35 && r.SocPercent == 50), Arg.Any<bool>());
    }

    [TestMethod]
    public async Task WithNeverBelowOff_TheAutoZonesTargetIsTheFloorThePlanKeeps()
    {
        BatteryZoneRule zone = Zone("auto", BatteryZoneAction.Auto, 35);
        zone.NeverBelowPercent = 0;
        (BatteryControlService sut, _, IAutoPlanService plans, _) = Create(BatteryState.NormalTOU, false, PlanOf(AutoAction.SelfUse), zone);

        await sut.SetBatteryState("unit test");

        await plans.Received(1).GetPlanAsync(Arg.Is<AutoPlanRequest>(r => r.FloorPercent == 35 && r.TargetPercent == null && r.SocPercent == 50), Arg.Any<bool>());
    }

    [TestMethod]
    public async Task WithNoPlan_TheAutoZoneFallsBackToSelfUse()
    {
        (BatteryControlService sut, IHomeBattery battery, _, _) = Create(BatteryState.ForceDischarging, false, null, Zone("auto", BatteryZoneAction.Auto, 20));

        await sut.SetBatteryState("unit test");

        battery.Received(1).SetHomeBatteryState(BatteryState.NormalTOU);
    }

    [TestMethod]
    public void RuleMapper_ReadsAndWritesAuto()
    {
        BatteryZoneRules rules = BatteryRuleMapper.MapFromDto(new BatteryZoneRulesDto
        {
            Rules = [new BatteryZoneRuleDto { Id = "a", Action = "auto", TargetPercent = 25, StartTime = new() { Type = "fixed-time", FixedTimeMinutes = 0 }, EndTime = new() { Type = "fixed-time", FixedTimeMinutes = 1440 } }]
        });

        rules.Rules[0].Action.ShouldBe(BatteryZoneAction.Auto);
        BatteryRuleMapper.MapToDto(rules).Rules[0].Action.ShouldBe("auto");
    }

    [TestMethod]
    public void PricesPastTheLastKnownDay_RepeatTheDayBefore()
    {
        TimeZoneInfo zone = TimeZoneInfo.Utc;
        List<PricePoint> prices =
        [
            new(new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero), 7.6, 12),
            new(new DateTimeOffset(2026, 12, 2, 5, 30, 0, TimeSpan.Zero), 35.6, 12),
            new(new DateTimeOffset(2026, 12, 2, 23, 30, 0, TimeSpan.Zero), 7.6, 12),
        ];

        AutoPlanService.PriceAt(prices, new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero), zone).Import.ShouldBe(35.6);
        AutoPlanService.PriceAt(prices, new DateTimeOffset(2026, 12, 3, 3, 0, 0, TimeSpan.Zero), zone).Import.ShouldBe(7.6);
    }

    [TestMethod]
    public void OpenMeteo_HourlySunlightIsReadAsUtcHours()
    {
        Dictionary<DateTime, double> parsed = OpenMeteoClient.Parse(
            """{"hourly":{"time":["2026-12-01T11:00","2026-12-01T12:00"],"shortwave_radiation":[210.5,null]}}""");

        parsed.Count.ShouldBe(1);
        parsed[new DateTime(2026, 12, 1, 11, 0, 0, DateTimeKind.Utc)].ShouldBe(210.5);
    }
}
