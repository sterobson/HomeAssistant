using HomeAssistant.Devices.Batteries;
using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Shared.Energy;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace HomeAssistant.Tests;

/// <summary>
/// "Aim no higher than" on an Auto zone (owner, 2026-12-14): the plan aims for each day's highest planned charge, from grid charging and
/// forecast solar together, to be at or under a level, by importing less beforehand. Advisory: solar is never exported or wasted to stay
/// under it, and imports that clearly pay (a VPP event's preparation) are left alone.
/// </summary>
[TestClass]
public sealed class AimNoHigherTests
{
    private const double Level95 = 20.4 * 0.95;

    // The house's battery: 20.4 kWh, 20% floor, 5 kW charge, 8 kW inverter, 3.68 kW export limit.
    private static readonly AutoBattery Battery = new(20.4, 4.08, 5, 8, 3.68);

    private static readonly AutoBattery Aiming = Battery with { MaxKwh = Level95 };

    private static readonly DateTimeOffset Midnight = new(2026, 12, 9, 0, 0, 0, TimeSpan.Zero);

    /// <summary>One day of half hours from 00:00 on Intelligent Octopus Go: 7.6p to 05:30 and from 23:30, 35.6p otherwise, 12p export.</summary>
    private static List<AutoSlot> Day(Func<int, double> solar, Func<int, double> load, int days = 1) =>
        [.. Enumerable.Range(0, 48 * days).Select(i =>
        {
            int minute = (i * 30) % 1440;
            bool cheap = minute < 330 || minute >= 1410;
            return new AutoSlot(Midnight.AddMinutes(30 * i), 0.5, cheap ? 7.6 : 35.6, 12, solar(i % 48), load(i % 48), false, false, new SlotRule.Free());
        })];

    /// <summary>
    /// A bright morning (08:00 to 14:00, 1.0 kWh a half hour of sun against the house's 0.4) and a hungry evening (1.4 kWh a half hour from
    /// 16:00 to 23:00), so the plan fills the battery overnight and the sun tops it up: it peaks at 100% at midday.
    /// </summary>
    private static List<AutoSlot> SunnyDay() => Day(i => i is >= 16 and < 28 ? 1.0 : 0, i => i is >= 32 and < 46 ? 1.4 : 0.4);

    private static double Peak(AutoPlan plan) => plan.Slots.Max(s => s.SocEndKwh);

    [TestMethod]
    public void ASunnyDay_HasItsOvernightChargeCut_SoThePlannedPeakIsAtTheLevel()
    {
        AutoPlan without = AutoPlanner.Plan(SunnyDay(), Battery, 5);
        AutoPlan with = AutoPlanner.Plan(SunnyDay(), Aiming, 5);

        Peak(without).ShouldBeGreaterThan(Level95 + 0.5, "the premise: left alone the plan peaks over 95%");
        Peak(with).ShouldBeLessThanOrEqualTo(Level95 + 0.15);
        Peak(with).ShouldBeGreaterThan(Level95 - 1.0, "it cuts what is over the level, not more");
        with.Slots.Take(12).Sum(s => s.ImportKwh).ShouldBeLessThan(without.Slots.Take(12).Sum(s => s.ImportKwh), "less is bought overnight");
        with.Slots.Where(s => s.Action == AutoAction.Charge).ShouldAllBe(s => s.Start < Midnight.AddHours(6), "nothing is bought at the day rate to make up for it");
        with.Slots.Sum(s => s.ClippedKwh).ShouldBeLessThanOrEqualTo(without.Slots.Sum(s => s.ClippedKwh) + 1e-6, "no solar is wasted to stay under");
    }

    [TestMethod]
    public void TheCutSlots_SayWhy()
    {
        AutoPlan plan = AutoPlanner.Plan(SunnyDay(), Aiming, 5);

        plan.Slots.Select(s => s.Reason).ShouldContain(r => r.StartsWith("Charging only to ") && r.EndsWith("leaving room for more sun than forecast (aim no higher than 95%)"));
        plan.Slots.Where(s => s.AimCapKwh != null).ShouldNotBeEmpty();
    }

    [TestMethod]
    public void ADullDay_WhoseChargePeaksUnderTheLevelAnyway_IsNotCut()
    {
        // Export at 5p, so there is nothing to gain from filling the battery to sell the evening.
        List<AutoSlot> dull = [.. Day(i => i is >= 18 and < 26 ? 0.6 : 0, i => i is >= 32 and < 46 ? 0.5 : 0.4).Select(s => s with { ExportPence = 5 })];
        AutoPlan without = AutoPlanner.Plan(dull, Battery, 5);
        AutoPlan with = AutoPlanner.Plan(dull, Aiming, 5);

        Peak(without).ShouldBeLessThan(Level95, "the premise");
        with.Slots.ShouldBe(without.Slots);
        with.CostPence.ShouldBe(without.CostPence);
    }

    [TestMethod]
    public void WhenTheSunAloneTakesItOverTheLevel_TheBatteryIsUsedBeforehand_RatherThanHeldFull()
    {
        // Full already, with far more sun than the house can use: there is no import to cut and the day still goes over the level, but a battery
        // held full all night (as it was until 2026-12-17, importing for the house meanwhile) has no room for any of the sun.
        List<AutoSlot> blazing = Day(i => i is >= 16 and < 30 ? 3.0 : 0, _ => 0.4);
        AutoPlan without = AutoPlanner.Plan(blazing, Battery, 20.4);
        AutoPlan with = AutoPlanner.Plan(blazing, Aiming, 20.4);

        Peak(with).ShouldBeGreaterThan(Level95);
        with.Slots[15].SocEndKwh.ShouldBeLessThan(without.Slots[15].SocEndKwh - 2, "more room when the sun comes up");
        with.Slots.Take(16).Sum(s => s.ImportKwh).ShouldBeLessThan(without.Slots.Take(16).Sum(s => s.ImportKwh));
        with.Slots.Sum(s => s.ClippedKwh).ShouldBeLessThanOrEqualTo(without.Slots.Sum(s => s.ClippedKwh) + 1e-6);
    }

    [TestMethod]
    public void ALevelOfOneHundredPercent_IsExactlyThePlanWithoutOne()
    {
        AutoPlan without = AutoPlanner.Plan(SunnyDay(), Battery, 5);

        AutoPlanner.Plan(SunnyDay(), Battery with { MaxKwh = 20.4 }, 5).Slots.ShouldBe(without.Slots);
        AutoPlanner.Plan(SunnyDay(), Battery with { MaxKwh = 0 }, 5).Slots.ShouldBe(without.Slots);
        AutoPlanner.Plan(SunnyDay(), Battery with { MaxKwh = 3 }, 5).Slots.ShouldBe(without.Slots, "a level at or under the floor is no limit");
        AutoPlanner.Plan(SunnyDay(), Battery with { MaxKwh = 5, TargetKwh = 6 }, 5).Slots.ShouldBe(AutoPlanner.Plan(SunnyDay(), Battery with { TargetKwh = 6 }, 5).Slots, "so is one at or under the target");
        AutoPlanner.AimNoHigherActive(Battery with { MaxKwh = 20.4 }).ShouldBeFalse();
        AutoPlanner.AimNoHigherActive(Aiming).ShouldBeTrue();
    }

    [TestMethod]
    public void AVppEventDay_StillChargesForTheEvent()
    {
        // A 10 kWh battery with a 2 kWh floor. The event (15:00-16:00) needs about 5 kWh above the floor, so a level of 60% (6 kWh) is under
        // what the battery must hold when it starts, and the plan must charge for the event anyway.
        AutoBattery small = new(10, 2, 5, 8, 3.68);
        List<AutoSlot> slots = [.. Day(_ => 0, _ => 0.4).Select((s, i) => i is 30 or 31 ? s with { IsVppExport = true, ExportPence = 12 } : s)];

        AutoPlan without = AutoPlanner.Plan(slots, small, 2.1);
        AutoPlan with = AutoPlanner.Plan(slots, small with { MaxKwh = 6 }, 2.1);

        without.Slots.Skip(30).Take(2).ShouldAllBe(s => s.Action == AutoAction.Export);
        without.Slots[30].SocStartKwh.ShouldBeGreaterThan(6.5, "the premise: the event needs more than the level");
        with.Slots.Skip(30).Take(2).Sum(s => s.ExportKwh).ShouldBe(without.Slots.Skip(30).Take(2).Sum(s => s.ExportKwh), 0.05);
        with.Slots[30].SocStartKwh.ShouldBeGreaterThan(6.5, "the battery is held above the level for the event, not at it");
        with.Slots[30].SocStartKwh.ShouldBeLessThanOrEqualTo(without.Slots[30].SocStartKwh + 1e-6, "but it is not more than the plan without a level held");
    }

    [TestMethod]
    public void AChargeABatteryRuleOrAHappyHourMakes_IsLeftAlone()
    {
        // The same sunny day, but 03:00-05:30 is a booked Happy Hour (free import) and the owner's rule charges 01:00-03:00 to 100%.
        List<AutoSlot> slots = [.. SunnyDay().Select((s, i) => i is >= 2 and < 6 ? s with { Rule = new SlotRule.ChargeTo(20.4) }
            : i is >= 6 and < 11 ? s with { FreeImportKwh = 8 } : s)];

        AutoPlan without = AutoPlanner.Plan(slots, Battery, 5);
        AutoPlan with = AutoPlanner.Plan(slots, Aiming, 5);

        // After them the battery is over the level, and since 2026-12-17 the sun is then sold rather than stored.
        with.Slots.Take(11).ShouldBe(without.Slots.Take(11));
    }

    [TestMethod]
    public void OnFlux_TheNightChargeIsCutAndNothingIsBoughtAtTheDearerRates()
    {
        // The second house's case: 15.5p from 02:00 to 05:00, 35.8p from 16:00 to 19:00 (29p export), 25.6p otherwise (10.6p export), a
        // 15 kWh battery, sun in the middle of the day and a hungry evening.
        AutoBattery kevin = new(15, 2.25, 5, 8, 7.6, TargetKwh: 3);
        List<AutoSlot> slots = [.. Enumerable.Range(0, 48).Select(i =>
        {
            int hour = i / 2;
            (double import, double export) = hour switch
            {
                >= 2 and < 5 => (15.473, 4.5162),
                >= 16 and < 19 => (35.7813, 29.0119),
                _ => (25.6271, 10.6377),
            };
            double solar = i is >= 18 and < 28 ? 1.2 : 0;
            double load = i is >= 34 and < 46 ? 1.2 : 0.4;
            return new AutoSlot(Midnight.AddMinutes(30 * i), 0.5, import, export, solar, load, false, false, new SlotRule.Free());
        })];

        AutoPlan without = AutoPlanner.Plan(slots, kevin, 3);
        AutoPlan with = AutoPlanner.Plan(slots, kevin with { MaxKwh = 15 * 0.8 }, 3);

        Peak(without).ShouldBeGreaterThan(12.2, "the premise");
        Peak(with).ShouldBeLessThanOrEqualTo(12.2);
        with.Slots.Where(s => s.Action == AutoAction.Charge).ShouldAllBe(s => s.Start.Hour >= 2 && s.Start.Hour < 5, "it does not buy at 25.6p to make up for the 15.5p it gave up");
    }

    [TestMethod]
    public void ATwoDayPlan_CapsEachDayOnItsOwn()
    {
        AutoPlan plan = AutoPlanner.Plan(Day(i => i is >= 16 and < 28 ? 1.0 : 0, i => i is >= 32 and < 46 ? 1.4 : 0.4, days: 2), Aiming, 5);

        for (int day = 0; day < 2; day++)
        {
            plan.Slots.Skip(day * 48).Take(48).Max(s => s.SocEndKwh).ShouldBeLessThanOrEqualTo(Level95 + 0.15, $"day {day + 1}");
        }
    }

    // ----- The settings -----

    [TestMethod]
    public void TheLevel_IsOnlyUsedWhenItIsAboveTheTargetAndUnderFull()
    {
        NeverBelowGuard.PlanMaxPercent(95, 15, 20).ShouldBe(95);
        NeverBelowGuard.PlanMaxPercent(100, 15, 20).ShouldBeNull();
        NeverBelowGuard.PlanMaxPercent(20, 15, 20).ShouldBeNull("at the target");
        NeverBelowGuard.PlanMaxPercent(10, 15, 20).ShouldBeNull("under the target");
        NeverBelowGuard.PlanMaxPercent(30, 30, null).ShouldBeNull("under the floor where there is no band");
        NeverBelowGuard.PlanMaxPercent(31, 30, null).ShouldBe(31);
    }

    [TestMethod]
    public void WhenNothingWasChosen_TheLevelIsOneHundred()
    {
        BatteryZoneRules rules = BatteryRuleMapper.MapFromDto(new BatteryZoneRulesDto
        {
            Rules = [new BatteryZoneRuleDto { Id = "a", Action = "auto", TargetPercent = 20 }]
        });

        rules.DefaultAutoMaxPercent.ShouldBe(100);
        rules.Rules[0].MaxPercent.ShouldBe(100);
        BatteryControlService.DefaultZone(rules)!.MaxPercent.ShouldBe(100);
    }

    [TestMethod]
    public void TheLevels_SurviveTheRoundTrip_AndAreClamped()
    {
        BatteryZoneRules rules = DefaultBehaviourTests.Rules(BatteryDefaultBehaviour.Auto, 20, DefaultBehaviourTests.Zone("a", BatteryZoneAction.Auto, 30, 0, 600));
        rules.DefaultAutoMaxPercent = 95;
        rules.Rules[0].MaxPercent = 90;

        BatteryZoneRulesDto dto = BatteryRuleMapper.MapToDto(rules);
        dto.DefaultAutoMaxPercent.ShouldBe(95);
        dto.Rules[0].MaxPercent.ShouldBe(90);

        BatteryZoneRules back = BatteryRuleMapper.MapFromDto(dto);
        back.DefaultAutoMaxPercent.ShouldBe(95);
        back.Rules[0].MaxPercent.ShouldBe(90);
        BatteryZoneResolver.ResolveAllZones(back, [])[0].MaxPercent.ShouldBe(90);
        BatteryControlService.DefaultZone(back)!.MaxPercent.ShouldBe(95);

        BatteryRuleMapper.MapFromDto(new BatteryZoneRulesDto { DefaultAutoMaxPercent = 250 }).DefaultAutoMaxPercent.ShouldBe(100);
        BatteryRuleMapper.MapFromDto(new BatteryZoneRulesDto { DefaultAutoMaxPercent = -5 }).DefaultAutoMaxPercent.ShouldBe(0);
    }

    [TestMethod]
    public void TheProjection_TakesTheLevelFromTheSameZoneItTakesItsTargetFrom()
    {
        ResolvedZone high = new() { Action = BatteryZoneAction.Auto, TargetPercent = 30, MaxPercent = 90, EndMinutes = 600 };
        ResolvedZone low = new() { Action = BatteryZoneAction.Auto, TargetPercent = 20, MaxPercent = 95, StartMinutes = 600, EndMinutes = 1440 };
        ResolvedZone gaps = new() { Action = BatteryZoneAction.Auto, TargetPercent = 25, MaxPercent = 80, EndMinutes = 1440, IsDefault = true };

        BatteryControlService.ProjectionMaxPercent([high, low], high, null).ShouldBe(90, "the active zone");
        BatteryControlService.ProjectionMaxPercent([high, low], null, null).ShouldBe(90, "the highest target's");
        BatteryControlService.ProjectionMaxPercent([], null, gaps).ShouldBe(80, "the default for the gaps");
        BatteryControlService.ProjectionMaxPercent([], null, null).ShouldBe(100, "no Auto zone");
    }

    // ----- The controller -----

    private static AutoPlan ChargingPlan(DateTimeOffset at, double? aimCapKwh) =>
        new([new PlannedSlot(at, 0.5, AutoAction.Charge, 18, 19.38, 0, 0.5, 2, 0, 0, 7.6, "Charging at 7.6p, the cheapest time ahead", aimCapKwh)], 7.6);

    private static BatteryZoneRules AutoGaps(int max)
    {
        BatteryZoneRules rules = DefaultBehaviourTests.Rules(BatteryDefaultBehaviour.Auto, 20);
        rules.DefaultAutoMaxPercent = max;
        return rules;
    }

    [TestMethod]
    public async Task AChargeStopsAtTheLevelThePlanGaveItsSlot_EvenOnAPlanAMinuteOld()
    {
        (BatteryControlService sut, IHomeBattery battery, _, IBatteryDecisionApiClient decisions) = DefaultBehaviourTests.Create(
            DefaultBehaviourTests.At(4), BatteryState.ForceCharging, 95, false, ChargingPlan(DefaultBehaviourTests.At(4), Level95), AutoGaps(95));

        await sut.SetBatteryState("unit test");

        battery.Received(1).SetHomeBatteryState(BatteryState.Stopped);
        battery.DidNotReceive().SetHomeBatteryState(BatteryState.ForceCharging);
        await decisions.Received(1).PostDecisionsAsync("TEST", Arg.Is<List<BatteryDecisionDto>>(d =>
            d[0].Reason == "Holding at 95%: leaving room for more sun than forecast (aim no higher than 95%)"));
    }

    [TestMethod]
    public async Task UnderTheLevel_TheChargeCarriesOn()
    {
        (BatteryControlService sut, IHomeBattery battery, _, _) = DefaultBehaviourTests.Create(
            DefaultBehaviourTests.At(4), BatteryState.NormalTOU, 90, false, ChargingPlan(DefaultBehaviourTests.At(4), Level95), AutoGaps(95));

        await sut.SetBatteryState("unit test");

        battery.Received(1).SetHomeBatteryState(BatteryState.ForceCharging);
    }

    [TestMethod]
    public async Task AChargeWithNoLevelFromThePlan_IsNotStopped()
    {
        (BatteryControlService sut, IHomeBattery battery, _, _) = DefaultBehaviourTests.Create(
            DefaultBehaviourTests.At(4), BatteryState.NormalTOU, 97, false, ChargingPlan(DefaultBehaviourTests.At(4), null), AutoGaps(95));

        await sut.SetBatteryState("unit test");

        battery.Received(1).SetHomeBatteryState(BatteryState.ForceCharging);
    }

    [TestMethod]
    public async Task OnceHeld_TheChargeDoesNotStartAgainUntilTheBatteryHasFallenAHysteresisBelowTheLevel()
    {
        (BatteryControlService sut, IHomeBattery battery, _, _) = DefaultBehaviourTests.Create(
            DefaultBehaviourTests.At(4), BatteryState.ForceCharging, 95, false, ChargingPlan(DefaultBehaviourTests.At(4), Level95), AutoGaps(95));
        await sut.SetBatteryState("unit test");
        battery.Received(1).SetHomeBatteryState(BatteryState.Stopped);

        battery.GetHomeBatteryState().Returns(BatteryState.Stopped);
        battery.CurrentChargePercent.Returns(94.0);
        await sut.SetBatteryState("unit test");

        battery.DidNotReceive().SetHomeBatteryState(BatteryState.ForceCharging);
    }

    [TestMethod]
    public async Task ThePlansAreAskedToAimNoHigherThanTheZonesLevel_AndNotWhenItIsOneHundred()
    {
        (BatteryControlService sut, _, IAutoPlanService plans, _) = DefaultBehaviourTests.Create(
            DefaultBehaviourTests.At(4), BatteryState.NormalTOU, 50, false, ChargingPlan(DefaultBehaviourTests.At(4), null), AutoGaps(95));
        await sut.SetBatteryState("unit test");
        await plans.Received().GetPlanAsync(Arg.Is<AutoPlanRequest>(r => r.MaxPercent == 95), Arg.Any<bool>());

        (BatteryControlService other, _, IAutoPlanService otherPlans, _) = DefaultBehaviourTests.Create(
            DefaultBehaviourTests.At(4), BatteryState.NormalTOU, 50, false, ChargingPlan(DefaultBehaviourTests.At(4), null), AutoGaps(100));
        await other.SetBatteryState("unit test");
        await otherPlans.Received().GetPlanAsync(Arg.Is<AutoPlanRequest>(r => r.MaxPercent == null), Arg.Any<bool>());
    }
}
