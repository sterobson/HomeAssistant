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

/// <summary>
/// What the battery does at times no zone covers (owner, 2026-12-02): self-use, or Auto with a minimum charge, Auto being
/// the default. Zones, drawn Auto zones included, win over the default.
/// </summary>
[TestClass]
public sealed class DefaultBehaviourTests
{
    private static readonly DateTimeOffset Today = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

    internal static DateTimeOffset At(int hour, int minute = 0) => Today.AddHours(hour).AddMinutes(minute);

    internal static BatteryZoneRule Zone(string id, BatteryZoneAction action, int target, int from, int to) => new()
    {
        Id = id,
        StartTime = new TimeDefinition { Type = TimeDefinitionType.FixedTime, FixedTimeMinutes = from },
        EndTime = new TimeDefinition { Type = TimeDefinitionType.FixedTime, FixedTimeMinutes = to },
        Action = action,
        TargetPercent = target
    };

    internal static BatteryZoneRules Rules(BatteryDefaultBehaviour behaviour, int minPercent, params BatteryZoneRule[] rules) => new()
    {
        Rules = [.. rules],
        DefaultBehaviour = behaviour,
        DefaultAutoMinPercent = minPercent
    };

    internal static AutoPlan PlanOf(DateTimeOffset at, AutoAction action, string reason = "Charging at 7.6p for use from 17:00 at 35.6p") =>
        new([new PlannedSlot(at, 0.5, action, 10, 11, 0, 0.5, 1, 0, 0, 7.6, reason)], 7.6);

    internal static (BatteryControlService Sut, IHomeBattery Battery, IAutoPlanService Plans, IBatteryDecisionApiClient Decisions) Create(
        DateTimeOffset now, BatteryState state, double soc, bool carCharging, AutoPlan? plan, BatteryZoneRules rules, VppEvent? vppEvent = null)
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

        provider.GetRequiredService<FakeTimeProvider>().SetSpecificDateTime(now);
        provider.GetRequiredService<IVppEventSource>().NextEvent(Arg.Any<DateTimeOffset>()).Returns(vppEvent);
        IHomeBattery battery = provider.GetRequiredService<IHomeBattery>();
        battery.CurrentChargePercent.Returns(soc);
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
        sut.SetCurrentRules(rules);
        return (sut, battery, plans, decisions);
    }

    // ----- The setting itself -----

    [TestMethod]
    public void WhenTheSettingIsMissing_TheGapsAreAutoAtTwentyPercent()
    {
        BatteryZoneRules rules = BatteryRuleMapper.MapFromDto(new BatteryZoneRulesDto());

        rules.DefaultBehaviour.ShouldBe(BatteryDefaultBehaviour.Auto);
        rules.DefaultAutoMinPercent.ShouldBe(20);
        BatteryControlService.DefaultZone(rules)!.TargetPercent.ShouldBe(20);
    }

    [TestMethod]
    public void AnUnknownBehaviour_IsAuto_AndSelfUseIsKept()
    {
        BatteryRuleMapper.MapFromDto(new BatteryZoneRulesDto { DefaultBehaviour = "something-else" }).DefaultBehaviour.ShouldBe(BatteryDefaultBehaviour.Auto);

        BatteryZoneRules selfUse = BatteryRuleMapper.MapFromDto(new BatteryZoneRulesDto { DefaultBehaviour = "selfUse", DefaultAutoMinPercent = 35 });
        selfUse.DefaultBehaviour.ShouldBe(BatteryDefaultBehaviour.SelfUse);
        selfUse.DefaultAutoMinPercent.ShouldBe(35);
        BatteryControlService.DefaultZone(selfUse).ShouldBeNull();
    }

    [TestMethod]
    public void TheSetting_SurvivesTheLocalCacheRoundTrip_AndIsClamped()
    {
        BatteryZoneRulesDto dto = BatteryRuleMapper.MapToDto(Rules(BatteryDefaultBehaviour.SelfUse, 45));
        dto.DefaultBehaviour.ShouldBe("selfUse");
        dto.DefaultAutoMinPercent.ShouldBe(45);

        BatteryZoneRules back = BatteryRuleMapper.MapFromDto(dto);
        back.DefaultBehaviour.ShouldBe(BatteryDefaultBehaviour.SelfUse);
        back.DefaultAutoMinPercent.ShouldBe(45);

        BatteryRuleMapper.MapFromDto(new BatteryZoneRulesDto { DefaultAutoMinPercent = 250 }).DefaultAutoMinPercent.ShouldBe(100);
        BatteryRuleMapper.MapFromDto(new BatteryZoneRulesDto { DefaultAutoMinPercent = -5 }).DefaultAutoMinPercent.ShouldBe(0);
    }

    [TestMethod]
    public void ABareRulesObject_IsSelfUse_WhichIsWhatTheControllerDidBeforeTheSettingExisted()
    {
        new BatteryZoneRules().DefaultBehaviour.ShouldBe(BatteryDefaultBehaviour.SelfUse);
    }

    // ----- Which zone is in force -----

    [TestMethod]
    public void ADrawnZoneWinsOverTheDefault_AndADrawnAutoZoneKeepsItsOwnMinimum()
    {
        ResolvedZone defaultZone = BatteryControlService.DefaultZone(Rules(BatteryDefaultBehaviour.Auto, 20))!;
        ResolvedZone export = new() { RuleId = "export", Action = BatteryZoneAction.Export, TargetPercent = 30, StartMinutes = 600, EndMinutes = 900 };
        ResolvedZone auto = new() { RuleId = "auto", Action = BatteryZoneAction.Auto, TargetPercent = 10, StartMinutes = 900, EndMinutes = 1200 };
        List<ResolvedZone> zones = [export, auto];

        BatteryControlService.ZoneAt(zones, defaultZone, 700).ShouldBe(export);
        ResolvedZone? drawnAuto = BatteryControlService.ZoneAt(zones, defaultZone, 1000);
        drawnAuto.ShouldBe(auto);
        drawnAuto!.TargetPercent.ShouldBe(10, "the drawn Auto zone's own minimum, not the default's 20");
        ResolvedZone? gap = BatteryControlService.ZoneAt(zones, defaultZone, 100);
        gap.ShouldBe(defaultZone);
        gap!.IsDefault.ShouldBeTrue();

        BatteryControlService.IsAutoAt(zones, defaultZone, 100).ShouldBeTrue();
        BatteryControlService.IsAutoAt(zones, defaultZone, 1000).ShouldBeTrue();
        BatteryControlService.IsAutoAt(zones, defaultZone, 700).ShouldBeFalse("a manual zone wins");
        BatteryControlService.IsAutoAt(zones, null, 100).ShouldBeFalse("self-use gaps are not Auto");
        BatteryControlService.IsAutoAt(zones, null, 1000).ShouldBeTrue("a drawn Auto zone is Auto either way");
    }

    [TestMethod]
    public void TheControllersAnswerToIsAutoAt_FollowsTheRulesItWasGiven()
    {
        (BatteryControlService auto, _, _, _) = Create(At(12), BatteryState.NormalTOU, 50, false, null,
            Rules(BatteryDefaultBehaviour.Auto, 20, Zone("export", BatteryZoneAction.Export, 30, 600, 900)));
        (BatteryControlService selfUse, _, _, _) = Create(At(12), BatteryState.NormalTOU, 50, false, null,
            Rules(BatteryDefaultBehaviour.SelfUse, 20, Zone("export", BatteryZoneAction.Export, 30, 600, 900)));

        auto.IsAutoAt(new DateTime(2026, 12, 4, 17, 0, 0)).ShouldBeTrue();
        auto.IsAutoAt(new DateTime(2026, 12, 4, 12, 0, 0)).ShouldBeFalse();
        selfUse.IsAutoAt(new DateTime(2026, 12, 4, 17, 0, 0)).ShouldBeFalse();
    }

    [TestMethod]
    public void TheDefaultOnlyCountsTowardsTheProjectionsFloor_WhereSomeTimeIsUncovered()
    {
        ResolvedZone defaultZone = BatteryControlService.DefaultZone(Rules(BatteryDefaultBehaviour.Auto, 25))!;
        ResolvedZone allDay = new() { RuleId = "export", Action = BatteryZoneAction.Export, TargetPercent = 40, StartMinutes = 0, EndMinutes = 1440 };
        ResolvedZone night = new() { RuleId = "charge", Action = BatteryZoneAction.Import, TargetPercent = 80, StartMinutes = 60, EndMinutes = 300 };

        BatteryControlService.HasUncoveredTime([allDay]).ShouldBeFalse();
        BatteryControlService.HasUncoveredTime([night]).ShouldBeTrue();
        BatteryControlService.HasUncoveredTime([]).ShouldBeTrue();

        BatteryControlService.ProjectionFloorPercent([night], night, 15, defaultZone).ShouldBe(25, "the gaps are Auto keeping 25%");
        BatteryControlService.ProjectionFloorPercent([allDay], allDay, 15, defaultZone).ShouldBe(15, "no gap: the default never applies");
        BatteryControlService.ProjectionFloorPercent([night], night, 15, null).ShouldBe(15, "self-use gaps: the inverter's own minimum");
        BatteryControlService.ProjectionFloorPercent([], defaultZone, 15, defaultZone).ShouldBe(25);
    }

    // ----- The controller -----

    [TestMethod]
    public async Task WithTheDefaultAuto_AGapIsPlannedByTheAutoPlanner_AndRecordedAsAuto()
    {
        (BatteryControlService sut, IHomeBattery battery, IAutoPlanService plans, IBatteryDecisionApiClient decisions) = Create(
            At(12), BatteryState.NormalTOU, 50, false, PlanOf(At(12), AutoAction.Charge), Rules(BatteryDefaultBehaviour.Auto, 35));

        await sut.SetBatteryState("unit test");

        battery.Received(1).SetHomeBatteryState(BatteryState.ForceCharging);
        await plans.Received(1).GetPlanAsync(Arg.Is<AutoPlanRequest>(r => r.FloorPercent == 15 && r.TargetPercent == 35 && r.SocPercent == 50), Arg.Any<bool>());
        await decisions.Received(1).PostDecisionsAsync("TEST", Arg.Is<List<BatteryDecisionDto>>(d =>
            d[0].Cause == "auto" && d[0].State == "ForceCharging" && d[0].ZoneRuleId == null
            && d[0].Reason == "Charging at 7.6p for use from 17:00 at 35.6p"));
    }

    [TestMethod]
    public async Task WithTheDefaultSelfUse_AGapIsLeftToTheInverter_AsBefore()
    {
        (BatteryControlService sut, IHomeBattery battery, IAutoPlanService plans, IBatteryDecisionApiClient decisions) = Create(
            At(12), BatteryState.ForceDischarging, 50, false, PlanOf(At(12), AutoAction.Charge), Rules(BatteryDefaultBehaviour.SelfUse, 20));

        await sut.SetBatteryState("unit test");

        battery.Received(1).SetHomeBatteryState(BatteryState.NormalTOU);
        await plans.DidNotReceive().GetPlanAsync(Arg.Any<AutoPlanRequest>(), Arg.Any<bool>());
        await decisions.Received(1).PostDecisionsAsync("TEST", Arg.Is<List<BatteryDecisionDto>>(d =>
            d[0].Cause == "default" && d[0].Reason == "No battery rule active: normal self-use"));
    }

    [TestMethod]
    public async Task WithTheDefaultAuto_AManualZoneStillWins()
    {
        (BatteryControlService sut, IHomeBattery battery, IAutoPlanService plans, _) = Create(
            At(12), BatteryState.NormalTOU, 50, false, PlanOf(At(12), AutoAction.Charge),
            Rules(BatteryDefaultBehaviour.Auto, 20, Zone("export", BatteryZoneAction.Export, 30, 600, 900)));

        await sut.SetBatteryState("unit test");

        battery.Received(1).SetHomeBatteryState(BatteryState.ForceDischarging);
        await plans.DidNotReceive().GetPlanAsync(Arg.Any<AutoPlanRequest>(), Arg.Any<bool>());
    }

    [TestMethod]
    public async Task WithTheDefaultAuto_ADrawnAutoZoneKeepsItsOwnMinimum()
    {
        (BatteryControlService sut, _, IAutoPlanService plans, _) = Create(
            At(12), BatteryState.NormalTOU, 50, false, PlanOf(At(12), AutoAction.SelfUse),
            Rules(BatteryDefaultBehaviour.Auto, 20, Zone("auto", BatteryZoneAction.Auto, 10, 600, 900)));

        await sut.SetBatteryState("unit test");

        // The zone's own target (10) with the default never-below (15) over it: the floor is 15 and there is no band (the guard charges under 15 anyway).
        await plans.Received(1).GetPlanAsync(Arg.Is<AutoPlanRequest>(r => r.FloorPercent == 15 && r.TargetPercent == null), Arg.Any<bool>());
    }

    [TestMethod]
    public async Task WithTheDefaultAuto_AndNoPlan_TheGapFallsBackToSelfUse_AndSaysWhy()
    {
        (BatteryControlService sut, IHomeBattery battery, _, IBatteryDecisionApiClient decisions) = Create(
            At(12), BatteryState.ForceDischarging, 50, false, null, Rules(BatteryDefaultBehaviour.Auto, 20));

        await sut.SetBatteryState("unit test");

        battery.Received(1).SetHomeBatteryState(BatteryState.NormalTOU);
        await decisions.Received(1).PostDecisionsAsync("TEST", Arg.Is<List<BatteryDecisionDto>>(d =>
            d[0].Cause == "default" && d[0].Reason.StartsWith("No zone covers this time and no Auto plan")));
    }

    [TestMethod]
    public async Task WhileTheCarCharges_ADefaultAutoGapNeverDischargesIntoIt()
    {
        (BatteryControlService sut, IHomeBattery battery, _, _) = Create(
            At(12), BatteryState.NormalTOU, 50, true, PlanOf(At(12), AutoAction.Export), Rules(BatteryDefaultBehaviour.Auto, 20));

        await sut.SetBatteryState("unit test");

        battery.Received(1).SetHomeBatteryState(BatteryState.Stopped);
    }

    // ----- The VPP overlay in a default-Auto gap -----

    [TestMethod]
    public async Task DuringAnExportEvent_ADefaultAutoGapStillDischarges_WhateverThePlanSays()
    {
        (BatteryControlService sut, IHomeBattery battery, _, IBatteryDecisionApiClient decisions) = Create(
            At(17, 10), BatteryState.NormalTOU, 80, false, PlanOf(At(17), AutoAction.SelfUse), Rules(BatteryDefaultBehaviour.Auto, 20),
            new VppEvent(At(17), At(18), VppEventDirection.Export, false));

        await sut.SetBatteryState("unit test");

        battery.Received(1).SetHomeBatteryState(BatteryState.ForceDischarging);
        await decisions.Received(1).PostDecisionsAsync("TEST", Arg.Is<List<BatteryDecisionDto>>(d => d[0].Cause == "vpp"));
    }

    [TestMethod]
    public async Task BeforeAnEvent_ADefaultAutoGapIsNotHeldByTheVppReserve_ButASelfUseGapIs()
    {
        // 16:00, 40% charged (below the 46.6% the event needs, above the latest-start line of 32.6%), event at 17:00: with self-use gaps the VPP plan stops the battery (the "hold" case); in Auto
        // the plan prices the event itself, so the VPP overlay leaves its decision alone.
        VppEvent vppEvent = new(At(17), At(18), VppEventDirection.Export, false);
        (BatteryControlService auto, IHomeBattery autoBattery, _, _) = Create(
            At(16), BatteryState.NormalTOU, 40, false, PlanOf(At(16), AutoAction.SelfUse), Rules(BatteryDefaultBehaviour.Auto, 20), vppEvent);
        (BatteryControlService selfUse, IHomeBattery selfUseBattery, _, _) = Create(
            At(16), BatteryState.NormalTOU, 40, false, null, Rules(BatteryDefaultBehaviour.SelfUse, 20), vppEvent);

        await auto.SetBatteryState("unit test");
        await selfUse.SetBatteryState("unit test");

        autoBattery.DidNotReceive().SetHomeBatteryState(Arg.Any<BatteryState>());
        selfUseBattery.Received(1).SetHomeBatteryState(BatteryState.Stopped);
    }

    // ----- The projection follows the controller -----

    [TestMethod]
    public void TheProjection_TreatsAGapAsAutoExactlyWhereTheControllerDoes()
    {
        DateTime midnight = new(2026, 12, 2);
        ResolvedZone defaultZone = BatteryControlService.DefaultZone(Rules(BatteryDefaultBehaviour.Auto, 20))!;
        List<ResolvedZone> zones =
        [
            new() { RuleId = "charge", Action = BatteryZoneAction.Import, TargetPercent = 80, StartMinutes = 60, EndMinutes = 300 },
            new() { RuleId = "export", Action = BatteryZoneAction.Export, TargetPercent = 30, StartMinutes = 1080, EndMinutes = 1200 }
        ];

        for (int day = 0; day < 3; day++)
        {
            for (int minute = 0; minute < 1440; minute += 30)
            {
                DateTime local = midnight.AddDays(day).AddMinutes(minute);
                bool controllerSaysAuto = BatteryControlService.IsAutoAt(zones, defaultZone, minute);
                SlotRule rule = BatteryControlService.RuleAt(zones, 20.4, midnight, local, defaultZone);

                (rule is SlotRule.Free).ShouldBe(controllerSaysAuto, $"day {day}, minute {minute}");
                BatteryControlService.RuleAt(zones, 20.4, midnight, local, null).ShouldNotBeOfType<SlotRule.Free>("self-use gaps are never free");
            }
        }

        BatteryControlService.RuleAt(zones, 20.4, midnight, midnight.AddHours(12), defaultZone).ShouldBeOfType<SlotRule.Free>();
        BatteryControlService.RuleAt(zones, 20.4, midnight, midnight.AddHours(2), defaultZone).ShouldBeOfType<SlotRule.ChargeTo>();
        BatteryControlService.RuleAt(zones, 20.4, midnight, midnight.AddHours(12), null).ShouldBeOfType<SlotRule.SelfUseOnly>();
    }

    [TestMethod]
    public async Task WithTheDefaultAuto_TheProjectionIsPlannedWithTheDefaultsMinimumAndFreeGaps()
    {
        (BatteryControlService sut, _, IAutoPlanService plans, _) = Create(
            At(12), BatteryState.NormalTOU, 50, false, PlanOf(At(12), AutoAction.SelfUse),
            Rules(BatteryDefaultBehaviour.Auto, 30, Zone("export", BatteryZoneAction.Export, 30, 600, 900)));

        await sut.SetBatteryState("unit test");

        // The active zone is the manual export; the gaps are Auto aiming for 30% and never below 15%, so the projection's floor is 15 with a
        // soft target of 30, and 17:00 is free.
        await plans.Received().GetProjectionAsync(Arg.Is<AutoPlanRequest>(r =>
            r.FloorPercent == 15 && r.TargetPercent == 30
            && r.RuleAt(new DateTime(2026, 12, 2, 17, 0, 0)) is SlotRule.Free
            && r.RuleAt(new DateTime(2026, 12, 2, 12, 0, 0)) is SlotRule.ExportTo), Arg.Any<bool>());
    }
}
