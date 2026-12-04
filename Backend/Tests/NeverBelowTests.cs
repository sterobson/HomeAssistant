using HomeAssistant.Devices.Batteries;
using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Shared.Energy;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace HomeAssistant.Tests;

/// <summary>
/// An Auto zone's "Never below" level (owner, 2026-12-04): under it the battery is charged from the grid, back up to the zone's target, whatever
/// the plan says. The target defaults to 20% and "never below" to 15%.
/// </summary>
[TestClass]
public sealed class NeverBelowTests
{
    private static BatteryZoneRules AutoGaps(int target = 20, int neverBelow = 15, params BatteryZoneRule[] zones)
    {
        BatteryZoneRules rules = DefaultBehaviourTests.Rules(BatteryDefaultBehaviour.Auto, target, zones);
        rules.DefaultAutoNeverBelowPercent = neverBelow;
        return rules;
    }

    // ----- The pure rule -----

    [TestMethod]
    public void TheGuard_StartsBelowTheLevel_NotAtIt()
    {
        NeverBelowGuard.ShouldCharge(14.9, 20, 15, false).ShouldBeTrue();
        NeverBelowGuard.ShouldCharge(15, 20, 15, false).ShouldBeFalse();
        NeverBelowGuard.ShouldCharge(17, 20, 15, false).ShouldBeFalse("between the two levels nothing starts it");
    }

    [TestMethod]
    public void OnceCharging_TheGuardCarriesOnUntilTheTarget()
    {
        NeverBelowGuard.ShouldCharge(16, 20, 15, true).ShouldBeTrue("above the level that set it off, below the target");
        NeverBelowGuard.ShouldCharge(19.9, 20, 15, true).ShouldBeTrue();
        NeverBelowGuard.ShouldCharge(20, 20, 15, true).ShouldBeFalse();
    }

    [TestMethod]
    public void ATargetAtOrUnderTheLevel_RecoversAHysteresisBandAboveIt_AndNeverPastFull()
    {
        NeverBelowGuard.RecoverToPercent(10, 15).ShouldBe(17, "a target under the level would start and stop at the same charge");
        NeverBelowGuard.RecoverToPercent(15, 15).ShouldBe(17);
        NeverBelowGuard.RecoverToPercent(20, 15).ShouldBe(20);
        NeverBelowGuard.RecoverToPercent(100, 99).ShouldBe(100);
        NeverBelowGuard.ShouldCharge(16, 10, 15, true).ShouldBeTrue();
        NeverBelowGuard.ShouldCharge(17, 10, 15, true).ShouldBeFalse();
    }

    [TestMethod]
    public void ALevelOfZero_SwitchesTheGuardOff()
    {
        NeverBelowGuard.ShouldCharge(0, 20, 0, false).ShouldBeFalse();
        NeverBelowGuard.ShouldCharge(5, 20, 0, true).ShouldBeFalse();
    }

    // ----- The settings -----

    [TestMethod]
    public void WhenNothingWasChosen_TheLevelsAreTwentyAndFifteen()
    {
        BatteryZoneRules rules = BatteryRuleMapper.MapFromDto(new BatteryZoneRulesDto
        {
            Rules = [new BatteryZoneRuleDto { Id = "a", Action = "auto", TargetPercent = 20 }]
        });

        rules.DefaultAutoMinPercent.ShouldBe(20);
        rules.DefaultAutoNeverBelowPercent.ShouldBe(15);
        rules.Rules[0].NeverBelowPercent.ShouldBe(15);
        BatteryControlService.DefaultZone(rules)!.NeverBelowPercent.ShouldBe(15);
    }

    [TestMethod]
    public void TheLevels_SurviveTheRoundTrip_AndAreClamped()
    {
        BatteryZoneRules rules = AutoGaps(25, 12, DefaultBehaviourTests.Zone("a", BatteryZoneAction.Auto, 30, 0, 600));
        rules.Rules[0].NeverBelowPercent = 8;

        BatteryZoneRulesDto dto = BatteryRuleMapper.MapToDto(rules);
        dto.DefaultAutoNeverBelowPercent.ShouldBe(12);
        dto.Rules[0].NeverBelowPercent.ShouldBe(8);

        BatteryZoneRules back = BatteryRuleMapper.MapFromDto(dto);
        back.DefaultAutoNeverBelowPercent.ShouldBe(12);
        back.Rules[0].NeverBelowPercent.ShouldBe(8);

        BatteryRuleMapper.MapFromDto(new BatteryZoneRulesDto { DefaultAutoNeverBelowPercent = 250 }).DefaultAutoNeverBelowPercent.ShouldBe(100);
        BatteryRuleMapper.MapFromDto(new BatteryZoneRulesDto { DefaultAutoNeverBelowPercent = -5 }).DefaultAutoNeverBelowPercent.ShouldBe(0);
    }

    [TestMethod]
    public void ADrawnZone_CarriesItsOwnLevelIntoTheResolvedZone()
    {
        BatteryZoneRules rules = AutoGaps(20, 15, DefaultBehaviourTests.Zone("a", BatteryZoneAction.Auto, 30, 0, 600));
        rules.Rules[0].NeverBelowPercent = 9;

        List<ResolvedZone> zones = BatteryZoneResolver.ResolveAllZones(rules, []);

        zones.Count.ShouldBe(1);
        zones[0].NeverBelowPercent.ShouldBe(9);
    }

    // ----- The controller -----

    private static async Task<(IHomeBattery Battery, IBatteryDecisionApiClient Decisions, BatteryControlService Sut)> PassAsync(
        BatteryState state, double soc, BatteryZoneRules rules, AutoAction plan = AutoAction.SelfUse, bool carCharging = false)
    {
        (BatteryControlService sut, IHomeBattery battery, _, IBatteryDecisionApiClient decisions) = DefaultBehaviourTests.Create(
            DefaultBehaviourTests.At(12), state, soc, carCharging, DefaultBehaviourTests.PlanOf(DefaultBehaviourTests.At(12), plan, "The plan's own reason"), rules);

        await sut.SetBatteryState("unit test");
        return (battery, decisions, sut);
    }

    [TestMethod]
    public async Task BelowTheLevel_InAnAutoGap_TheBatteryIsChargedFromTheGrid_WhateverThePlanSays()
    {
        (IHomeBattery battery, IBatteryDecisionApiClient decisions, _) = await PassAsync(BatteryState.NormalTOU, 14, AutoGaps());

        battery.Received(1).SetHomeBatteryState(BatteryState.ForceCharging);
        await decisions.Received(1).PostDecisionsAsync("TEST", Arg.Is<List<BatteryDecisionDto>>(d =>
            d[0].Cause == "auto" && d[0].State == "ForceCharging"
            && d[0].Reason == "Charging to 20%: the battery is below its Never below 15%"));
    }

    [TestMethod]
    public async Task BelowTheLevel_WhileThePlanWantsToExport_TheBatteryIsChargedNotExported()
    {
        (IHomeBattery battery, _, _) = await PassAsync(BatteryState.ForceDischarging, 14, AutoGaps(), AutoAction.Export);

        battery.Received(1).SetHomeBatteryState(BatteryState.ForceCharging);
        battery.DidNotReceive().SetHomeBatteryState(BatteryState.ForceDischarging);
    }

    [TestMethod]
    public async Task WhileTheCarCharges_TheBatteryIsStillChargedBelowTheLevel()
    {
        (IHomeBattery battery, _, _) = await PassAsync(BatteryState.Stopped, 14, AutoGaps(), AutoAction.Hold, carCharging: true);

        battery.Received(1).SetHomeBatteryState(BatteryState.ForceCharging);
    }

    [TestMethod]
    public async Task BetweenTheLevelAndTheTarget_NothingStartsTheCharge()
    {
        (IHomeBattery battery, _, _) = await PassAsync(BatteryState.NormalTOU, 17, AutoGaps());

        battery.DidNotReceive().SetHomeBatteryState(BatteryState.ForceCharging);
    }

    [TestMethod]
    public async Task AChargeThatHasStarted_CarriesOnToTheTarget_ThenHandsBackToThePlan()
    {
        (BatteryControlService sut, IHomeBattery battery, _, _) = DefaultBehaviourTests.Create(
            DefaultBehaviourTests.At(12), BatteryState.NormalTOU, 14, false,
            DefaultBehaviourTests.PlanOf(DefaultBehaviourTests.At(12), AutoAction.SelfUse), AutoGaps());

        await sut.SetBatteryState("below");
        battery.Received(1).SetHomeBatteryState(BatteryState.ForceCharging);
        battery.ClearReceivedCalls();

        // Back over the level but under the target: still charging, so nothing changes.
        battery.GetHomeBatteryState().Returns(BatteryState.ForceCharging);
        battery.CurrentChargePercent.Returns(18.0);
        await sut.SetBatteryState("recovering");
        battery.DidNotReceive().SetHomeBatteryState(Arg.Any<BatteryState>());

        // At the target the plan's self-use is back.
        battery.CurrentChargePercent.Returns(20.0);
        await sut.SetBatteryState("recovered");
        battery.Received(1).SetHomeBatteryState(BatteryState.NormalTOU);
    }

    [TestMethod]
    public async Task ADrawnAutoZone_UsesItsOwnLevel_NotTheGapsLevel()
    {
        BatteryZoneRule zone = DefaultBehaviourTests.Zone("auto", BatteryZoneAction.Auto, 20, 600, 900);
        zone.NeverBelowPercent = 10;

        (IHomeBattery battery, _, _) = await PassAsync(BatteryState.NormalTOU, 12, AutoGaps(20, 15, zone));

        battery.DidNotReceive().SetHomeBatteryState(BatteryState.ForceCharging);
    }

    [TestMethod]
    public async Task AManualZone_IsNotTouched()
    {
        (IHomeBattery battery, _, _) = await PassAsync(BatteryState.NormalTOU, 10,
            AutoGaps(20, 15, DefaultBehaviourTests.Zone("export", BatteryZoneAction.Export, 30, 600, 900)));

        battery.DidNotReceive().SetHomeBatteryState(BatteryState.ForceCharging);
        battery.DidNotReceive().SetHomeBatteryState(BatteryState.ForceDischarging);
    }

    [TestMethod]
    public async Task ALevelOfZero_ChargesNothing()
    {
        (IHomeBattery battery, _, _) = await PassAsync(BatteryState.NormalTOU, 3, AutoGaps(20, 0));

        battery.DidNotReceive().SetHomeBatteryState(BatteryState.ForceCharging);
    }

    [TestMethod]
    public async Task SelfUseGaps_AreNotTouched()
    {
        BatteryZoneRules rules = DefaultBehaviourTests.Rules(BatteryDefaultBehaviour.SelfUse, 20);
        rules.DefaultAutoNeverBelowPercent = 15;

        (IHomeBattery battery, _, _) = await PassAsync(BatteryState.NormalTOU, 5, rules);

        battery.DidNotReceive().SetHomeBatteryState(BatteryState.ForceCharging);
    }
}
