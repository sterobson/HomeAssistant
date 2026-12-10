using HomeAssistant.Services.Energy.Auto;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Tests;

/// <summary>
/// No buying above the cheapest rate to sell again for a few pence. A house on Octopus Flux bought 3% at 25.6p on the
/// afternoon of 2026-12-09, already at 93%, to export at 29.0p: 0.6p a kWh after the losses. The 8p rule judged the export
/// half hour (29.0p against the 15.5p night: fine) and never what the power being bought just then had cost.
/// </summary>
[TestClass]
public sealed class ThinTopUpTests
{
    // 15 kWh, 15% floor, 5 kW charge, 8 kW inverter, 7.6 kW export limit, 20% target.
    private static readonly AutoBattery Battery = new(15, 2.25, 5, 8, 7.6, TargetKwh: 3);

    private static readonly AutoBattery Limited = Battery with { LimitThinTopUps = true };

    private static readonly DateTimeOffset Midnight = new(2026, 12, 9, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Octopus Flux as stored on 2026-12-09: cheap 02:00-05:00, peak 16:00-19:00.</summary>
    private static (double Import, double Export) Flux(DateTimeOffset at) => at.Hour switch
    {
        >= 2 and < 5 => (15.473, 4.5162),
        >= 16 and < 19 => (35.7813, 29.0119),
        _ => (25.6271, 10.6377),
    };

    /// <summary>Half-hour slots from <paramref name="fromHour"/> today to the end of tomorrow, dull, the house using 0.8 kW.</summary>
    private static List<AutoSlot> Slots(int fromHour, Func<DateTimeOffset, (double Import, double Export)> prices, double use = 0.4) =>
        [.. Enumerable.Range(fromHour * 2, 96 - (fromHour * 2)).Select(i =>
        {
            DateTimeOffset at = Midnight.AddMinutes(30 * i);
            (double import, double export) = prices(at);
            return new AutoSlot(at, 0.5, import, export, 0, use, false, false, new SlotRule.Free());
        })];

    private static IEnumerable<PlannedSlot> Charging(AutoPlan plan) => plan.Slots.Where(s => s.Action == AutoAction.Charge);

    private static double PriceOf(PlannedSlot slot) => Flux(slot.Start).Import;

    [TestMethod]
    public void ANearlyFullBattery_IsNotToppedUpAtTheDayRateToSellAtThePeak()
    {
        List<AutoSlot> slots = Slots(15, Flux);

        // What happened: the plan as it was buys at 25.6p before the 16:00 peak.
        Charging(AutoPlanner.Plan(slots, Battery, 0.93 * 15)).ShouldContain(s => PriceOf(s) > 20);

        AutoPlan plan = AutoPlanner.Plan(slots, Limited, 0.93 * 15);

        // Nothing above the night rate today. (Tomorrow the battery is too small for the house from 05:00 to midnight, so a
        // day-rate buy for the 35.8p peak is right there.)
        Charging(plan).Where(s => s.Start.Day == 9).ShouldBeEmpty();
        // What it already holds is still sold at the peak.
        plan.Slots.Where(s => s.Start.Hour is >= 16 and < 19 && s.Start.Day == 9).ShouldContain(s => s.Action == AutoAction.Export);
    }

    [TestMethod]
    public void UseAtTheSamePrice_IsNoReasonToBuyAhead()
    {
        // 09:00, 60%, a dull day: the battery already holds the 16:00 peak. The day's own use costs the same 25.6p whether it
        // is bought now or then, so it must not count towards what may be bought now.
        AutoPlan plan = AutoPlanner.Plan(Slots(9, Flux), Limited, 9);

        Charging(plan).Where(s => s.Start.Day == 9).ShouldBeEmpty();
    }

    [TestMethod]
    public void TheCheapNightIsStillBoughtToSellAtThePeak()
    {
        AutoPlan plan = AutoPlanner.Plan(Slots(0, Flux), Limited, 3);

        Charging(plan).ShouldContain(s => PriceOf(s) < 16);
        plan.Slots.Where(s => s.Start.Hour is >= 16 and < 19).ShouldContain(s => s.Action == AutoAction.Export);
    }

    [TestMethod]
    public void WhatTheHouseWillNeedAtThePeak_IsStillBoughtAtTheDayRate_AndNoMore()
    {
        // Empty at 14:00 with a heavy house: 1.5 kW. From 16:00 power is 35.8p, and nothing cheaper comes until 02:00.
        List<AutoSlot> slots = Slots(14, Flux, use: 0.75);
        AutoPlan plan = AutoPlanner.Plan(slots, Limited, 3);

        Charging(plan).ShouldContain(s => s.Start.Day == 9 && s.Start.Hour >= 14 && s.Start.Hour < 16);
        // The house from 16:00 to 02:00 is 20 half hours of 0.75 kWh, planned 10% high, more than the battery can hold.
        plan.Slots.Where(s => s.Start.Day == 9 && s.Start.Hour >= 16 && s.Start.Hour < 19).Sum(s => s.ImportKwh).ShouldBeLessThan(0.1);

        // With a light house the buying stops at what the house needs until the cheap night, above the 20% target.
        AutoPlan light = AutoPlanner.Plan(Slots(14, Flux, use: 0.25), Limited, 3);
        double need = Enumerable.Range(0, 24).Sum(_ => 0.25 * AutoPlanner.LoadMargin) / 0.95;
        light.Slots.Where(s => s.Action == AutoAction.Charge && PriceOf(s) > 20).ShouldAllBe(s => s.SocEndKwh <= 3 + need + 0.11);
    }

    [TestMethod]
    public void TheCheapestRateIsNeverLimited()
    {
        // Intelligent Octopus Go: 7.6p 23:30-05:30, 35.6p otherwise, 12p export. Charging at night to export in the evening
        // makes 3.6p and the owner allows it.
        static (double, double) Go(DateTimeOffset at) => (at.Hour * 60 + at.Minute is >= 1410 or < 330 ? 7.6 : 35.6, 12);
        AutoBattery battery = new(20.4, 4.08, 5, 8, 3.68);
        List<AutoSlot> slots = Slots(18, Go, use: 0.5);

        AutoPlan before = AutoPlanner.Plan(slots, battery, 16);
        AutoPlan after = AutoPlanner.Plan(slots, battery with { LimitThinTopUps = true }, 16);

        after.Slots.Select(s => s.Action).ShouldBe(before.Slots.Select(s => s.Action));
        after.CostPence.ShouldBe(before.CostPence, 0.001);
        after.Slots.ShouldContain(s => s.Action == AutoAction.Export);
    }

    [TestMethod]
    public void WhereTheCheapestSlotCannotFillEnough_TheNextCheapestStillBuysForTheHouse()
    {
        // One half hour at 9p after four at 10p, then 30p for the rest: the 9p slot can only take 2.5 kWh.
        static (double, double) Prices(DateTimeOffset at) => (at.Day == 9 && at.Hour < 2 ? 10 : at.Day == 9 && at.Hour == 2 && at.Minute == 0 ? 9 : 30, 5);
        AutoPlan plan = AutoPlanner.Plan(Slots(0, Prices, use: 0.3), Limited, 3);

        Charging(plan).Count(s => s.Start.Hour < 2).ShouldBeGreaterThanOrEqualTo(2);
    }

    [TestMethod]
    public void AVppEventIsStillBoughtForAtTheDayRate()
    {
        List<AutoSlot> slots = [.. Slots(10, Flux).Select(s => s.Start.Day == 9 && s.Start.Hour == 15 ? s with { IsVppExport = true } : s)];

        AutoPlan before = AutoPlanner.Plan(slots, Battery, 3);
        AutoPlan after = AutoPlanner.Plan(slots, Limited, 3);

        Charging(after).Count(s => s.Start.Day == 9 && s.Start.Hour is >= 10 and < 15).ShouldBe(Charging(before).Count(s => s.Start.Day == 9 && s.Start.Hour is >= 10 and < 15));
        after.Slots.Where(s => s.Start.Day == 9 && s.Start.Hour == 15).ShouldAllBe(s => s.Action == AutoAction.Export);
    }

    [TestMethod]
    public void AManualChargeZoneIsLeftAlone()
    {
        List<AutoSlot> slots = [.. Slots(15, Flux).Select(s => s.Start.Day == 9 && s.Start.Hour == 15 ? s with { Rule = new SlotRule.ChargeTo(15) } : s)];

        AutoPlan plan = AutoPlanner.Plan(slots, Limited, 0.93 * 15);

        plan.Slots[0].Action.ShouldBe(AutoAction.Charge);
    }
}
