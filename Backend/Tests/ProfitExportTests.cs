using HomeAssistant.Services.Energy.Auto;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Tests;

/// <summary>
/// Buying power to sell it at a good price (owner, 2026-12-03: "if it costs 30p to import but we can sell for 50p, then that's
/// definitely worth topping up"), next to the 2026-12-01 rule it qualifies ("don't import then export during cheap periods
/// just for a few pence"), and a VPP event as simply a very high export price.
/// </summary>
[TestClass]
public sealed class ProfitExportTests
{
    // 20.4 kWh, 20% floor, 5 kW charge, 8 kW inverter, 3.68 kW export limit: the owner's battery.
    private static readonly AutoBattery Battery = new(20.4, 4.08, 5, 8, 3.68);

    private static readonly DateTimeOffset Start = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

    private static AutoSlot Slot(int halfHour, double import, double export, bool vpp = false) =>
        new(Start.AddMinutes(30 * halfHour), 0.5, import, export, 0, 0.5, vpp, false, new SlotRule.Free());

    /// <summary>A day at one import price with an hour (10:00-11:00, slots 20 and 21) of better export. Dull, house using 1 kW.</summary>
    private static List<AutoSlot> DayWithAGoodExportHour(double import, double dayExport, double goodExport, bool vpp = false) =>
        Enumerable.Range(0, 24).Select(i => Slot(i, import, i is 20 or 21 ? goodExport : dayExport, vpp && i is 20 or 21)).ToList();

    private static List<int> ChargingSlots(AutoPlan plan) =>
        plan.Slots.Select((s, i) => (s, i)).Where(t => t.s.Action == AutoAction.Charge).Select(t => t.i).ToList();

    [TestMethod]
    public void ThirtyPenceInAndFiftyPenceOut_IsWorthTopUpFor()
    {
        AutoPlan plan = AutoPlanner.Plan(DayWithAGoodExportHour(30, 12, 50), Battery, 4.08);

        ChargingSlots(plan).ShouldNotBeEmpty();
        plan.Slots[20].Action.ShouldBe(AutoAction.Export);
        plan.Slots[20].ExportKwh.ShouldBeGreaterThan(1.7);
        // Charge comes in whole slots at full rate (two of them, 4.75 kWh), so the window gets most of what it can take, not every watt.
        plan.Slots[21].ExportKwh.ShouldBeGreaterThan(1.2);
        plan.Slots[20].Reason.ShouldContain("worth buying the power for");
        plan.Slots[ChargingSlots(plan)[0]].Reason.ShouldContain("to export at 50.0p");

        // And it really does pay: the day costs less than it would with the battery doing nothing special.
        double without = AutoPlanner.Plan(DayWithAGoodExportHour(30, 12, 50), Battery with { MinArbitrageProfitPence = 1e9 }, 4.08).CostPence;
        plan.CostPence.ShouldBeLessThan(without - 20);
    }

    [TestMethod]
    public void AFewPenceOfMargin_IsNotWorthIt()
    {
        // 30p in, 38p out: 38 - 30 / 0.9025 = 4.8p after the losses, under the 8p minimum: the 2026-12-01 rule stands.
        AutoPlan plan = AutoPlanner.Plan(DayWithAGoodExportHour(30, 12, 38), Battery, 4.08);

        ChargingSlots(plan).ShouldBeEmpty();
        plan.Slots.ShouldAllBe(s => s.Action != AutoAction.Export);
    }

    [TestMethod]
    public void TheOwnersNightAgainstTwelvePence_IsStillNotWorthIt()
    {
        // The trade the owner called pointless: 7.6p overnight against a flat 12p export, 3.6p after losses.
        List<AutoSlot> slots = Enumerable.Range(0, 24).Select(i => Slot(i, i < 11 ? 7.6 : 35.6, 12)).ToList();
        AutoPlan plan = AutoPlanner.Plan(slots, Battery, 4.08);

        // It may charge for the house, but never to export what it bought: no export in the cheap hours.
        plan.Slots.Take(11).ShouldAllBe(s => s.Action != AutoAction.Export);
    }

    [TestMethod]
    public void TheTopUpIsBoughtLate()
    {
        // 30p all day: buying at 3 am costs what buying at 9 am does, so it is bought at 9 am.
        AutoPlan plan = AutoPlanner.Plan(DayWithAGoodExportHour(30, 12, 50), Battery, 4.08);

        List<int> charging = ChargingSlots(plan);
        charging.Min().ShouldBeGreaterThanOrEqualTo(15);
        charging.Max().ShouldBeLessThan(20);
        plan.Slots.Take(15).ShouldAllBe(s => s.Action != AutoAction.Charge);
    }

    [TestMethod]
    public void TheTopUpIsNoMoreThanTheExportWindowCanTake()
    {
        // An hour at 3.68 kW: 3.68 kWh to the grid, plus the house (1 kW, planned at 1.1x), through the 95% discharge, so about
        // 4.9 kWh from the battery, which is 5.4 kWh bought at 95%. It must not buy a full battery for a one-hour window.
        AutoPlan plan = AutoPlanner.Plan(DayWithAGoodExportHour(30, 12, 50), Battery, 4.08);

        double bought = plan.Slots.Where((s, i) => i < 20).Sum(s => s.ImportKwh) - (0.55 * 15);
        double exported = plan.Slots[20].ExportKwh + plan.Slots[21].ExportKwh;
        exported.ShouldBeGreaterThan(3.2);
        exported.ShouldBeLessThan(3.8);

        double climb = plan.Slots[19].SocEndKwh - 4.08;
        climb.ShouldBeLessThan(6.5);
        plan.Slots.Last().SocEndKwh.ShouldBeLessThan(4.08 + 1.0);
        bought.ShouldBeGreaterThan(0);
    }

    [TestMethod]
    public void TheWindowIsSizedByTheExportLimitGiven_NotAFixedOne()
    {
        // Kevin's limit is 5.6 kW against the owner's 3.68: the same window takes more, so more is bought for it.
        AutoBattery kevin = new(15, 3, 5, 8, 5.6);
        double owner = BoughtBefore(AutoPlanner.Plan(DayWithAGoodExportHour(30, 12, 50), Battery, 4.08));
        double kevins = BoughtBefore(AutoPlanner.Plan(DayWithAGoodExportHour(30, 12, 50), kevin, 3));

        kevins.ShouldBeGreaterThan(owner + 1);
    }

    private static double BoughtBefore(AutoPlan plan) =>
        plan.Slots.Where((s, i) => i < 20 && s.Action == AutoAction.Charge).Sum(s => s.ImportKwh);

    [TestMethod]
    public void AGoodExportThatImportingIsNotCheaperThan_NeedsNoRule()
    {
        // Flux-like prices (import never below export): the 2026-12-01 rule never applies, so the new one changes nothing.
        List<AutoSlot> flux = Enumerable.Range(0, 48).Select(i =>
        {
            double hour = i / 2.0;
            (double import, double export) = hour switch
            {
                >= 2 and < 5 => (17.0, 8.0),
                >= 16 and < 19 => (41.0, 30.0),
                _ => (29.0, 15.0),
            };
            return Slot(i, import, export);
        }).ToList();

        AutoPlan with = AutoPlanner.Plan(flux, Battery, 10);
        AutoPlan without = AutoPlanner.Plan(flux, Battery with { MinArbitrageProfitPence = 1e9 }, 10);

        with.CostPence.ShouldBe(without.CostPence, 1e-6);
        with.Slots.Select(s => s.Action).ShouldBe(without.Slots.Select(s => s.Action));
    }

    [TestMethod]
    public void AVppEvent_IsTheSameThingAsAVeryHighExportPrice()
    {
        // The same hour as an Axle event (12p + the 100p bonus) and as a plain export price of 112p: topped up late, exported at the limit.
        AutoPlan vpp = AutoPlanner.Plan(DayWithAGoodExportHour(30, 12, 12, vpp: true), Battery, 4.08);
        AutoPlan price = AutoPlanner.Plan(DayWithAGoodExportHour(30, 12, 112), Battery, 4.08);

        foreach (AutoPlan plan in new[] { vpp, price })
        {
            plan.Slots[20].Action.ShouldBe(AutoAction.Export);
            plan.Slots[21].Action.ShouldBe(AutoAction.Export);
            plan.Slots[20].ExportKwh.ShouldBeGreaterThan(1.7);
            ChargingSlots(plan).Min().ShouldBeGreaterThanOrEqualTo(15);
            ChargingSlots(plan).Max().ShouldBeLessThan(20);
        }

        // The event also carries the margin, so it holds a little more at its start than the plain price does.
        vpp.Slots[19].SocEndKwh.ShouldBeGreaterThan(price.Slots[19].SocEndKwh - 0.01);
    }

    [TestMethod]
    public void AnEventSlot_StaysMarkedAsAnEvent_WhateverThePlanDoesInIt()
    {
        // The plan prices an event as a high export price but the page still shows it as an event: the hour's vpp flag and the reason
        // come from the slot, not from the action. A battery at its floor has nothing to export, so the plan does not.
        List<AutoSlot> slots = [Slot(0, 30, 12, vpp: true), Slot(1, 30, 12, vpp: true)];
        AutoPlan plan = AutoPlanner.Plan(slots, Battery, 4.08);

        plan.Slots[0].Action.ShouldNotBe(AutoAction.Export);
        plan.Slots[0].Reason.ShouldStartWith("VPP export event");

        AutoProjection projection = new(slots, plan, Start);
        ProjectionPoints.Hourly(projection, 20.4)[0].Vpp.ShouldBeTrue();

        // With charge to give, it exports and says so as before.
        AutoPlan full = AutoPlanner.Plan(slots, Battery, 15);
        full.Slots[0].Action.ShouldBe(AutoAction.Export);
        full.Slots[0].Reason.ShouldStartWith("VPP export event: exporting at");
    }

    [TestMethod]
    public void AnEventDuringAnOctopusDispatch_HoldsAndSaysTheCarIsWhy()
    {
        // 2026-12-03: Octopus dispatched the car 12:30-16:00, over a 15:00-16:00 event. The battery sat at 100% and the plan held, but its
        // reason said the battery held nothing above its floor. A charging car is never fed from the battery in the plan, so it says that.
        List<AutoSlot> slots = [Slot(0, 7.6, 12, vpp: true) with { CarCharging = true }, Slot(1, 7.6, 12, vpp: true) with { CarCharging = true }];
        AutoPlan plan = AutoPlanner.Plan(slots, Battery, 20.4);

        plan.Slots.ShouldAllBe(s => s.Action == AutoAction.Hold);
        plan.Slots.ShouldAllBe(s => s.Reason.StartsWith("VPP export event, but the car is charging"));
        plan.Slots.ShouldAllBe(s => !s.Reason.Contains("below its floor") && !s.Reason.Contains("above its floor"));

        // Without the car, the same full battery exports into the event.
        AutoPlan free = AutoPlanner.Plan([Slot(0, 7.6, 12, vpp: true), Slot(1, 7.6, 12, vpp: true)], Battery, 20.4);
        free.Slots[0].Action.ShouldBe(AutoAction.Export);
    }

    [TestMethod]
    public void ARuleThatFixesAnEventSlot_StillExportsInIt()
    {
        // A manual battery rule over the event: the controller discharges whatever it says, so the plan shows that.
        List<AutoSlot> slots = DayWithAGoodExportHour(30, 12, 12, vpp: true)
            .Select(s => s.IsVppExport ? s with { Rule = new SlotRule.SelfUseOnly() } : s).ToList();

        AutoPlan plan = AutoPlanner.Plan(slots, Battery, 15);

        plan.Slots[20].Action.ShouldBe(AutoAction.Export);
    }
}
