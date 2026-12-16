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
/// An Auto zone's "Target" is soft and its "Never below" is the hard floor (owner, 2026-12-04: "the target is just what it aims for, it is allowed
/// to dip below if there's no alternative"). The planner dips below the target only to cover the house where that beats buying at a price
/// well above the cheapest import still to come, and never below the floor; below the target it never exports, feeds in first or feeds the car.
/// </summary>
[TestClass]
public sealed class SoftTargetTests
{
    private const double Capacity = 20.4;
    private const double Target = Capacity * 0.20;   // 4.08 kWh
    private const double Floor = Capacity * 0.15;    // 3.06 kWh

    private static readonly DateTimeOffset Start = new(2026, 12, 4, 18, 0, 0, TimeSpan.Zero);

    /// <summary>The owner's battery with a hard floor at 15% and a soft target at 20%.</summary>
    private static AutoBattery Soft(double exportKw = 3.68) => new(Capacity, Floor, 5, 8, exportKw, TargetKwh: Target);

    /// <summary>The same with Never below off: the target is the floor, exactly as before the change.</summary>
    private static AutoBattery Hard(double exportKw = 3.68) => new(Capacity, Target, 5, 8, exportKw);

    /// <summary>
    /// Tonight, in half hours from 18:00: 35.6p until 23:30, 7.6p from 23:30 to 05:30, 35.6p after. The house uses 0.5 kWh a half hour
    /// (planned at 1.1x), no sun.
    /// </summary>
    private static List<AutoSlot> Tonight(int halfHours = 28, double export = 12, double load = 0.5, SlotRule? rule = null) =>
        Enumerable.Range(0, halfHours).Select(i =>
        {
            DateTimeOffset at = Start.AddMinutes(30 * i);
            bool night = at.TimeOfDay >= new TimeSpan(23, 30, 0) || at.TimeOfDay < new TimeSpan(5, 30, 0);
            return new AutoSlot(at, 0.5, night ? 7.6 : 35.6, export, 0, load, false, false, rule ?? new SlotRule.Free());
        }).ToList();

    private static List<AutoSlot> Flat(int halfHours = 28, double import = 25.6, double export = 12, double load = 0.5) =>
        Enumerable.Range(0, halfHours).Select(i => new AutoSlot(Start.AddMinutes(30 * i), 0.5, import, export, 0, load, false, false, new SlotRule.Free())).ToList();

    private static double Lowest(AutoPlan plan) => plan.Slots.Min(s => s.SocEndKwh);

    // ----- The levels -----

    [TestMethod]
    public void TheFloorIsNeverBelow_AndTheTargetIsSoft_UnlessNeverBelowIsOffOrNotUnderTheTarget()
    {
        NeverBelowGuard.PlanLevels(20, 15).ShouldBe((15, 20));
        NeverBelowGuard.PlanLevels(20, 0).ShouldBe((20, (double?)null), "never below off: the target is the floor, as before");
        NeverBelowGuard.PlanLevels(20, 20).ShouldBe((20, (double?)null));
        NeverBelowGuard.PlanLevels(10, 15).ShouldBe((15, (double?)null), "the guard charges under 15 whatever the plan says, so the plan never goes lower");
    }

    [TestMethod]
    public void TheProjectionPlansWithTheSameLevels()
    {
        ResolvedZone auto = new() { RuleId = "a", Action = BatteryZoneAction.Auto, TargetPercent = 20, NeverBelowPercent = 15, StartMinutes = 0, EndMinutes = 1440 };
        BatteryControlService.ProjectionLevels([auto], auto, 20).ShouldBe((15, 20));
        BatteryControlService.ProjectionFloorPercent([auto], auto, 20).ShouldBe(20, "the target, as before");

        auto.NeverBelowPercent = 0;
        BatteryControlService.ProjectionLevels([auto], auto, 20).ShouldBe((20, 20));

        ResolvedZone manual = new() { RuleId = "m", Action = BatteryZoneAction.Export, TargetPercent = 30, StartMinutes = 0, EndMinutes = 100 };
        BatteryControlService.ProjectionLevels([manual], manual, 18).ShouldBe((18, 18), "no Auto zone: the inverter's own minimum");
    }

    // ----- What the plan does -----

    [TestMethod]
    public void Tonight_ThePlanUsesTheBandThroughThePeakRatherThanBuyAt356p_AndNoLower()
    {
        // 5.5 kWh (27%) at 18:00: it reaches 20% at about 19:15 and the night window is not until 23:30.
        AutoPlan soft = AutoPlanner.Plan(Tonight(), Soft(), 5.5, AutoAction.SelfUse);
        AutoPlan hard = AutoPlanner.Plan(Tonight(), Hard(), 5.5, AutoAction.SelfUse);

        Lowest(hard).ShouldBeGreaterThanOrEqualTo(Target - 0.05, "with Never below off the plan stops at 20%, as it always did");
        Lowest(soft).ShouldBeLessThan(Target - 0.5, "the band is used");
        Lowest(soft).ShouldBeGreaterThanOrEqualTo(Floor - 0.02, "and never lower than Never below");

        // The band's energy is bought at the night rate later, not at 35.6p now.
        double soonImport = soft.Slots.Take(11).Sum(s => s.ImportKwh);   // 18:00 to 23:30
        double hardImport = hard.Slots.Take(11).Sum(s => s.ImportKwh);
        (hardImport - soonImport).ShouldBeGreaterThan(0.8, "about a kWh less imported through the peak");

        PlannedSlot dip = soft.Slots.First(s => s.SocEndKwh < Target - 0.05);
        dip.Action.ShouldBe(AutoAction.SelfUse);
        dip.Reason.ShouldBe("Below the 20% target: the battery covers the house rather than buying at 35.6p (never lower than 15%)");
    }

    [TestMethod]
    public void TheDipIsRefilledInTheNightWindow_SoTheMorningStartsBackAtTheTarget()
    {
        AutoPlan soft = AutoPlanner.Plan(Tonight(), Soft(), 5.5, AutoAction.SelfUse);

        // Not used during the night window itself, where importing is the alternative.
        soft.Slots.Where(s => s.Start.TimeOfDay >= new TimeSpan(23, 30, 0) || s.Start.TimeOfDay < new TimeSpan(5, 30, 0))
            .ShouldAllBe(s => s.SocEndKwh >= s.SocStartKwh - 0.001, "the battery is held or charged while power is cheap, never drawn below the target");
        soft.Slots.Single(s => s.Start == Start.AddHours(12)).SocStartKwh.ShouldBeGreaterThanOrEqualTo(Target - 0.05);
    }

    [TestMethod]
    public void OnAFlatPrice_ThePlanDoesNotDip()
    {
        // Importing is no dearer later, so nothing justifies leaving the target: the quarter penny that favours using charge is far under the penalty.
        foreach (double start in new[] { 4.5, 6, 10, 20 })
        {
            AutoPlan soft = AutoPlanner.Plan(Flat(), Soft(), start, AutoAction.SelfUse);
            Lowest(soft).ShouldBeGreaterThanOrEqualTo(Target - 0.05, $"start {start}");
        }
    }

    [TestMethod]
    public void ABatteryAlreadyUnderTheTarget_OnAFlatPrice_IsNotDrawnFurther()
    {
        AutoPlan soft = AutoPlanner.Plan(Flat(), Soft(), 3.5, AutoAction.SelfUse);

        Lowest(soft).ShouldBeGreaterThanOrEqualTo(3.5 - 0.05);
    }

    [TestMethod]
    public void WithNeverBelowOff_ThePlanIsTheOneItAlwaysWas()
    {
        // Structural: a target at or under the floor leaves every new branch dead, so these plans match slot for slot.
        foreach (List<AutoSlot> slots in new[] { Tonight(), Flat(), Tonight(export: 60) })
        {
            AutoPlan before = AutoPlanner.Plan(slots, Hard(), 5.5, AutoAction.SelfUse);
            AutoPlan targetEqualsFloor = AutoPlanner.Plan(slots, Hard() with { TargetKwh = Target }, 5.5, AutoAction.SelfUse);
            AutoPlan targetUnderFloor = AutoPlanner.Plan(slots, Hard() with { TargetKwh = Target - 1 }, 5.5, AutoAction.SelfUse);

            foreach (AutoPlan other in new[] { targetEqualsFloor, targetUnderFloor })
            {
                other.CostPence.ShouldBe(before.CostPence);
                other.Slots.Select(s => (s.Action, s.SocEndKwh, s.ImportKwh, s.ExportKwh, s.Reason))
                    .ShouldBe(before.Slots.Select(s => (s.Action, s.SocEndKwh, s.ImportKwh, s.ExportKwh, s.Reason)));
            }
        }
    }

    [TestMethod]
    public void BelowTheTarget_ThePlanNeverExportsOrFeedsIn_EvenAtAHighExportPrice()
    {
        // 60p export against 35.6p import: buying to sell is allowed, but only from what is above the target.
        List<AutoSlot> slots = Tonight(export: 60);
        foreach (double start in new[] { 3.3, 3.8, 4.5, 8 })
        {
            AutoPlan soft = AutoPlanner.Plan(slots, Soft(), start, AutoAction.SelfUse);

            soft.Slots.Where(s => s.SocStartKwh < Target - 0.1).ShouldAllBe(s => s.Action != AutoAction.Export && s.Action != AutoAction.FeedIn, $"start {start}");
            soft.Slots.Where(s => s.Action == AutoAction.Export).ShouldAllBe(s => s.SocEndKwh >= Target - 0.1, $"an export stops at the target (start {start})");
        }
    }

    [TestMethod]
    public void AboveTheTarget_TheSameEnergyIsExported_AsWhenTheTargetWasTheFloor()
    {
        // The band is not spare energy to sell: a kWh exported at 12p earns 11.4p and costs 8p to buy back at 7.6p, so the 3.4p margin must not
        // tempt the plan to export what would carry the house and then cover the last of the evening from the band. From 12 kWh at 19:00 (about
        // 8 kWh above the target, the house needing about 5 to 23:30) total exports match the old plan's and the battery still ends the evening at the target.
        List<AutoSlot> slots = Tonight().Skip(2).ToList();
        foreach (double start in new[] { 12, 16, 20 })
        {
            AutoPlan soft = AutoPlanner.Plan(slots, Soft(), start, AutoAction.SelfUse);
            AutoPlan hard = AutoPlanner.Plan(slots, Hard(), start, AutoAction.SelfUse);

            soft.Slots.Sum(s => s.ExportKwh).ShouldBe(hard.Slots.Sum(s => s.ExportKwh), 0.15, $"start {start}");
            soft.Slots.Where(s => s.Start < Start.AddHours(5.5)).Min(s => s.SocEndKwh).ShouldBeGreaterThanOrEqualTo(Target - 0.1, $"no dip before the night window (start {start})");
        }
    }

    [TestMethod]
    public void ACheapChargeBeforeTheEvening_IsStillTaken()
    {
        // A 7.6p dispatch at 13:00-14:00 and 35.6p until the night window: the band does not make the plan skip the cheap top-up.
        DateTimeOffset noon = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        List<AutoSlot> slots = Enumerable.Range(0, 24).Select(i =>
        {
            DateTimeOffset at = noon.AddMinutes(30 * i);
            bool dispatch = at.Hour == 13;
            bool night = at.TimeOfDay >= new TimeSpan(23, 30, 0);
            return new AutoSlot(at, 0.5, dispatch || night ? 7.6 : 35.6, 12, 0, 0.5, false, false, new SlotRule.Free());
        }).ToList();

        AutoPlan soft = AutoPlanner.Plan(slots, Soft(), 4.2, AutoAction.SelfUse);
        AutoPlan hard = AutoPlanner.Plan(slots, Hard(), 4.2, AutoAction.SelfUse);

        double softCharge = soft.Slots.Take(4).Where(s => s.Action == AutoAction.Charge).Sum(s => s.ImportKwh);
        double hardCharge = hard.Slots.Take(4).Where(s => s.Action == AutoAction.Charge).Sum(s => s.ImportKwh);
        hardCharge.ShouldBeGreaterThan(1);
        softCharge.ShouldBeGreaterThanOrEqualTo(hardCharge - 0.2);
    }

    [TestMethod]
    public void AManualSelfUseZone_KeepsTheTargetAsItsFloor()
    {
        // Only a free slot may dip: slots a battery rule fixes (a manual self-use zone) are planned as before.
        AutoPlan soft = AutoPlanner.Plan(Tonight(rule: new SlotRule.SelfUseOnly()), Soft(), 5.5, AutoAction.SelfUse);

        Lowest(soft).ShouldBeGreaterThanOrEqualTo(Target - 0.05);
    }

    [TestMethod]
    public void AVppEvent_ExportsOnlyDownToTheTarget_AsItAlwaysDid()
    {
        // A 15:00-16:00 event (112p) starting at 15:00 with 5.6 kWh (27%) and no time to charge first: 1.5 kWh above the target. The plan exports
        // that and stops at the target, not the floor (the event could use the band's 1 kWh at 112p, but the target is what the event may take).
        // The controller's own discharge overlay goes down to the inverter-minimum-based MinDischargePercent whatever the Auto target: unchanged.
        DateTimeOffset three = new(2026, 12, 4, 15, 0, 0, TimeSpan.Zero);
        List<AutoSlot> slots = Enumerable.Range(0, 2).Select(i =>
            new AutoSlot(three.AddMinutes(30 * i), 0.5, 35.6, 12, 0, 0.2, true, false, new SlotRule.Free())).ToList();

        // A 0.1 kW charger: an event slot is a very high export price, so with a normal one the plan buys at the peak rate inside the event to export it.
        AutoPlan soft = AutoPlanner.Plan(slots, Soft() with { ChargeKw = 0.1 }, 5.6, AutoAction.SelfUse);
        AutoPlan hard = AutoPlanner.Plan(slots, Hard() with { ChargeKw = 0.1 }, 5.6, AutoAction.SelfUse);

        soft.Slots.Where(s => s.Action == AutoAction.Export).ShouldNotBeEmpty();
        soft.Slots[^1].SocEndKwh.ShouldBeGreaterThanOrEqualTo(Target - 0.1, "the event does not take the band");
        soft.Slots.Sum(s => s.ExportKwh).ShouldBe(hard.Slots.Sum(s => s.ExportKwh), 0.1);
    }

    [TestMethod]
    public void TheCarIsNeverFedFromTheBattery_BelowTheTargetOrAbove()
    {
        // A charging car allows only charge or hold: the band changes nothing about that.
        List<AutoSlot> slots = Tonight().Select(s => s with { CarCharging = true }).ToList();
        AutoPlan soft = AutoPlanner.Plan(slots, Soft(), 3.5, AutoAction.SelfUse);

        soft.Slots.ShouldAllBe(s => s.Action == AutoAction.Charge || s.Action == AutoAction.Hold);
    }

    [TestMethod]
    public void ThePenalty_ScalesWithTheTariff()
    {
        // Intelligent Go: 12p export x 0.95 less 7.6p / 0.95 is a 3.4p profit from selling and buying back, so the penalty is 4.4p.
        AutoPlanner.BelowTargetPenalty(Tonight(), Soft()).ShouldBe(4.4, 0.001, "over the profit of selling the band's neighbour and buying it back");

        // A 15.5p night with the same 12p export: nothing to make by exporting, so 30% of the cheapest import.
        AutoPlanner.BelowTargetPenalty(Tonight().Select(s => s with { ImportPence = 15.5 + (s.ImportPence > 30 ? 20 : 0) }).ToList(), Soft())
            .ShouldBe(15.5 * AutoPlanner.BelowTargetCheapestShare, 0.001, "Flux's 15.5p night asks for more");

        // A 30p export (Flux's peak) against the 15.5p night: a 12.2p profit, so the penalty follows it.
        AutoPlanner.BelowTargetPenalty(Tonight(export: 30).Select(s => s with { ImportPence = 15.5 + (s.ImportPence > 30 ? 20 : 0) }).ToList(), Soft())
            .ShouldBe((30 * 0.95) - (15.5 / 0.95) + AutoPlanner.BelowTargetMarginPence, 0.001);

        // A VPP event's bonus is not counted: it may pay for a dip.
        AutoPlanner.BelowTargetPenalty(Tonight().Select(s => s with { ExportPence = 112, IsVppExport = true }).ToList(), Soft())
            .ShouldBe(AutoPlanner.BelowTargetCheapestShare * 7.6, 0.001);
    }

    [TestMethod]
    public void ThePenalty_CountsOnlyExportsAtOrBeforeTheSlot()
    {
        // Flux: the 29p peak export comes at 16:00 tomorrow, after tonight's slots, so tonight's penalty has only the 10.6p export to go on.
        List<AutoSlot> slots = FluxFrom(Flux19, 48);
        double[] penalties = AutoPlanner.BelowTargetPenalties(slots, FluxSoft());
        double cheapest = 15.5;
        double evening = Math.Max(AutoPlanner.BelowTargetCheapestShare * cheapest, (10.6377 * 0.95) - (cheapest / 0.95) + AutoPlanner.BelowTargetMarginPence);

        penalties[0].ShouldBe(evening, 0.001, "19:00 tonight: only the 10.6p evening export is behind it");
        penalties[0].ShouldBeLessThan(10, "a dip at 25.6p saves about 8p over the 15.5p night, more than this");
        penalties[^1].ShouldBe((29.0119 * 0.95) - (cheapest / 0.95) + AutoPlanner.BelowTargetMarginPence, 0.001, "by tomorrow's peak every export counts");
        penalties[^1].ShouldBe(AutoPlanner.BelowTargetPenalty(slots, FluxSoft()), 0.0001, "the plan-wide figure is the last slot's");
        penalties.Zip(penalties.Skip(1)).ShouldAllBe(p => p.Second >= p.First - 1e-9, "only more exports join, so it never falls");
    }

    [TestMethod]
    public void OnIntelligentGo_ThePenaltyIsTheSameInEverySlot()
    {
        // One export price all through: the best export before any slot is the same one, so the owner's plans do not move.
        double[] penalties = AutoPlanner.BelowTargetPenalties(Tonight(), Soft());

        penalties.ShouldAllBe(p => Math.Abs(p - 4.4) < 0.001);
    }

    [TestMethod]
    public void OnFlux_FromTheTarget_ThePlanUsesTheBandThroughTheEveningRatherThanBuyAt256p()
    {
        AutoPlan plan = AutoPlanner.Plan(FluxFrom(Flux19, 48), FluxSoft(), 15 * 0.20, AutoAction.SelfUse);
        IEnumerable<PlannedSlot> beforeNight = plan.Slots.Where(s => s.Start < Flux19.AddHours(7));   // before 02:00

        beforeNight.Min(s => s.SocEndKwh).ShouldBeLessThan((15 * 0.20) - 0.3, "the band is used before the night window");
        plan.Slots.Min(s => s.SocEndKwh).ShouldBeGreaterThanOrEqualTo((15 * 0.15) - 0.02, "and never lower than Never below");

        // The house uses far more than the band holds (about 0.75 kWh), so some evening import is unavoidable; the band takes what it can of it.
        AutoPlan hard = AutoPlanner.Plan(FluxFrom(Flux19, 48), FluxHard(), 15 * 0.20, AutoAction.SelfUse);
        double softImport = beforeNight.Sum(s => s.ImportKwh);
        double hardImport = hard.Slots.Where(s => s.Start < Flux19.AddHours(7)).Sum(s => s.ImportKwh);
        (hardImport - softImport).ShouldBeGreaterThan(0.6, "about the band's 0.75 kWh less is bought at the 25.6p day rate");
        plan.Slots.First(s => s.SocEndKwh < (15 * 0.20) - 0.3).Action.ShouldBe(AutoAction.SelfUse);
    }

    [TestMethod]
    public void OnFlux_From23Percent_ThePlanSelfUsesRatherThanHoldAndExportTheSpareAt106p()
    {
        AutoPlan plan = AutoPlanner.Plan(FluxFrom(Flux19, 48), FluxSoft(), 15 * 0.23, AutoAction.SelfUse);
        IEnumerable<PlannedSlot> beforeNight = plan.Slots.Where(s => s.Start < Flux19.AddHours(7));

        plan.Slots[0].Action.ShouldBe(AutoAction.SelfUse, "the evening is covered from the battery");
        beforeNight.ShouldAllBe(s => s.Action != AutoAction.Hold, "it does not hold at the target and import");
        beforeNight.Sum(s => s.ExportKwh).ShouldBeLessThan(0.05, "and it does not sell the spare 3% at 10.6p before the night window");
        plan.Slots.Take(2).ShouldAllBe(s => s.SocEndKwh < s.SocStartKwh - 0.4, "it covers the house from the battery: the spare 3%, then the band");
        plan.Slots.Take(4).Min(s => s.SocEndKwh).ShouldBe(15 * 0.15, 0.03, "down to Never below, no lower");
    }

    [TestMethod]
    public void OnFlux_FarAboveTheTargetAtThePeak_TheSameEnergyIsExportedAsWithTheBandOff()
    {
        // 60% at 15:00: the 29p peak (16:00-19:00) sells what is above the target and no more. The band is not sold by substitution.
        List<AutoSlot> slots = FluxFrom(Flux15, 48);
        AutoPlan soft = AutoPlanner.Plan(slots, FluxSoft(), 15 * 0.60, AutoAction.SelfUse);
        AutoPlan hard = AutoPlanner.Plan(slots, FluxHard(), 15 * 0.60, AutoAction.SelfUse);

        double SoftPeak(AutoPlan p) => p.Slots.Where(s => s.Start >= Flux15.AddHours(1) && s.Start < Flux15.AddHours(4)).Sum(s => s.ExportKwh);
        SoftPeak(soft).ShouldBe(SoftPeak(hard), 0.15, "the same export at the peak");
        soft.Slots.Where(s => s.Start < Flux15.AddHours(4)).Min(s => s.SocEndKwh).ShouldBeGreaterThanOrEqualTo((15 * 0.20) - 0.1, "no dip until the peak is over");
        soft.Slots.Min(s => s.SocEndKwh).ShouldBeGreaterThanOrEqualTo((15 * 0.15) - 0.02);
    }

    // Octopus Flux: import 15.5p 02:00-05:00, 35.8p 16:00-19:00, 25.6271p otherwise; export 4.5162p at night, 29.0119p at the peak, 10.6377p otherwise.
    private static readonly DateTimeOffset Flux19 = new(2026, 12, 15, 19, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Flux15 = new(2026, 12, 15, 15, 0, 0, TimeSpan.Zero);

    private static List<AutoSlot> FluxFrom(DateTimeOffset first, int halfHours) =>
        Enumerable.Range(0, halfHours).Select(i =>
        {
            DateTimeOffset at = first.AddMinutes(30 * i);
            int hour = at.Hour;
            bool night = hour >= 2 && hour < 5;
            bool peak = hour >= 16 && hour < 19;
            return new AutoSlot(at, 0.5, night ? 15.5 : peak ? 35.8 : 25.6271, night ? 4.5162 : peak ? 29.0119 : 10.6377, 0, 0.5, false, false, new SlotRule.Free());
        }).ToList();

    /// <summary>Kevin's battery: 15 kWh, floor 15%, target 20%.</summary>
    private static AutoBattery FluxSoft() => new(15, 15 * 0.15, 5, 8, 3.68, TargetKwh: 15 * 0.20);

    private static AutoBattery FluxHard() => new(15, 15 * 0.20, 5, 8, 3.68);

    // ----- The controller -----

    private static BatteryZoneRules AutoGaps(int target = 20, int neverBelow = 15)
    {
        BatteryZoneRules rules = DefaultBehaviourTests.Rules(BatteryDefaultBehaviour.Auto, target);
        rules.DefaultAutoNeverBelowPercent = neverBelow;
        return rules;
    }

    [TestMethod]
    public async Task APlannedDip_IsSelfUse_NotAHold_AndTheDecisionSaysWhy()
    {
        const string reason = "Below the 20% target: the battery covers the house rather than buying at 35.6p (never lower than 15%)";
        (BatteryControlService sut, IHomeBattery battery, IAutoPlanService plans, IBatteryDecisionApiClient decisions) = DefaultBehaviourTests.Create(
            DefaultBehaviourTests.At(20), BatteryState.Stopped, 17, false, DefaultBehaviourTests.PlanOf(DefaultBehaviourTests.At(20), AutoAction.SelfUse, reason), AutoGaps());

        await sut.SetBatteryState("dip");

        battery.Received(1).SetHomeBatteryState(BatteryState.NormalTOU);
        battery.DidNotReceive().SetHomeBatteryState(BatteryState.Stopped);
        battery.DidNotReceive().SetHomeBatteryState(BatteryState.ForceCharging);
        await decisions.Received(1).PostDecisionsAsync("TEST", Arg.Is<List<BatteryDecisionDto>>(d => d[0].Cause == "auto" && d[0].State == "NormalTOU" && d[0].Reason == reason));

        // The plan is asked for with the floor at Never below and the target as the soft aim.
        await plans.Received().GetPlanAsync(Arg.Is<AutoPlanRequest>(r => r.FloorPercent == 15 && r.TargetPercent == 20), Arg.Any<bool>());
    }

    [TestMethod]
    public async Task WithNeverBelowOff_TheTargetIsTheFloorOfTheRequest()
    {
        (BatteryControlService sut, _, IAutoPlanService plans, _) = DefaultBehaviourTests.Create(
            DefaultBehaviourTests.At(20), BatteryState.NormalTOU, 30, false, DefaultBehaviourTests.PlanOf(DefaultBehaviourTests.At(20), AutoAction.SelfUse), AutoGaps(20, 0));

        await sut.SetBatteryState("off");

        await plans.Received().GetPlanAsync(Arg.Is<AutoPlanRequest>(r => r.FloorPercent == 20 && r.TargetPercent == null), Arg.Any<bool>());
    }

    [TestMethod]
    public async Task UnderNeverBelow_TheGuardStillChargesBackToTheTarget_EvenInsideAPlannedDip()
    {
        (BatteryControlService sut, IHomeBattery battery, _, IBatteryDecisionApiClient decisions) = DefaultBehaviourTests.Create(
            DefaultBehaviourTests.At(20), BatteryState.NormalTOU, 14, false,
            DefaultBehaviourTests.PlanOf(DefaultBehaviourTests.At(20), AutoAction.SelfUse, "Below the 20% target: the battery covers the house"), AutoGaps());

        await sut.SetBatteryState("under");

        battery.Received(1).SetHomeBatteryState(BatteryState.ForceCharging);
        await decisions.Received(1).PostDecisionsAsync("TEST", Arg.Is<List<BatteryDecisionDto>>(d =>
            d[0].Reason == "Charging to 20%: the battery is below its Never below 15%"));
    }
}
