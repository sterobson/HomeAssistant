using HomeAssistant.Services.Energy.Auto;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Tests;

/// <summary>
/// Keeping something back for the evening after a VPP event (owner, 2026-12-03: "I would like to keep something back for the evening if we
/// can, but exporting as much as possible during VPP is the priority"). The event comes first; the rest of the battery carries the house
/// until power is cheap again.
/// </summary>
[TestClass]
public sealed class EveningReserveTests
{
    private static readonly AutoBattery Battery = new(20.4, 4.08, 5, 8, 3.68);
    private static readonly AutoBattery NoEvening = Battery with { EveningReserveFraction = 0 };
    private static readonly DateTimeOffset Start = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

    /// <summary>A day from 00:00, the house using 1 kW, 35.6p except <paramref name="cheap"/>; an event 10:00-11:00 (slots 20 and 21).</summary>
    private static List<AutoSlot> Day(Func<int, double> price, int eventFirst = 20) =>
        Enumerable.Range(0, 48).Select(i =>
            new AutoSlot(Start.AddMinutes(30 * i), 0.5, price(i), 12, 0, 0.5, i == eventFirst || i == eventFirst + 1, false, new SlotRule.Free())).ToList();

    private static double ImportedAfterTheEvent(AutoPlan plan, int until) => plan.Slots.Skip(22).Take(until - 22).Sum(s => s.ImportKwh);

    private static double Exported(AutoPlan plan) => plan.Slots[20].ExportKwh + plan.Slots[21].ExportKwh;

    private static double Bought(AutoPlan plan, int upTo) => plan.Slots.Take(upTo).Where(s => s.Action == AutoAction.Charge).Sum(s => s.ImportKwh);

    [TestMethod]
    public void TheEventStillExportsInFull_WhenTheEveningIsKept()
    {
        // 35.6p until 18:00 (slot 36), 7.6p after: the evening after the event is 11:00-18:00.
        List<AutoSlot> slots = Day(i => i >= 36 ? 7.6 : 35.6);

        AutoPlan with = AutoPlanner.Plan(slots, Battery, 4.08);
        AutoPlan without = AutoPlanner.Plan(slots, NoEvening, 4.08);

        Exported(with).ShouldBe(Exported(without), 0.01);
        with.Slots[20].ExportKwh.ShouldBeGreaterThan(1.7);
    }

    [TestMethod]
    public void TheEveningReserveIsKept_WhenItFits()
    {
        // The event needs about 5.4 kWh above the floor and the evening 7 hours x 1.1 kW = 7.7 kWh: 13 of the battery's 16.3 usable.
        List<AutoSlot> slots = Day(i => i >= 36 ? 7.6 : 35.6);

        AutoPlan with = AutoPlanner.Plan(slots, Battery, 4.08);
        AutoPlan without = AutoPlanner.Plan(slots, NoEvening, 4.08);

        Bought(with, 20).ShouldBeGreaterThan(Bought(without, 20) + 5);
        // Bought at the day rate (there is nothing cheaper before the event), the last kWh or two is worth too little to chase: it makes
        // 4% of the price against whole slots of charge, so most of the evening is kept, not necessarily every watt.
        ImportedAfterTheEvent(with, 36).ShouldBeLessThan(2.5);
        ImportedAfterTheEvent(without, 36).ShouldBeGreaterThan(5);
        with.Slots[22].Reason.ShouldStartWith("Keeping");
        with.Slots[22].Reason.ShouldContain("evening");
        with.Slots[22].Reason.ShouldContain("18:00");
        with.Slots[ChargeSlots(with).First()].Reason.ShouldContain("and the evening after it");
    }

    private static List<int> ChargeSlots(AutoPlan plan) =>
        plan.Slots.Select((s, i) => (s, i)).Where(t => t.s.Action == AutoAction.Charge).Select(t => t.i).ToList();

    [TestMethod]
    public void TheEventWins_WhenTheBatteryCannotHoldBoth()
    {
        // Cheap only from 23:30 (slot 47): the evening is 12.5 hours = 13.8 kWh, with the event's 5.4 that is 19 of 16.3 usable.
        List<AutoSlot> slots = Day(i => i >= 47 ? 7.6 : 35.6);

        AutoPlan with = AutoPlanner.Plan(slots, Battery, 4.08);
        AutoPlan without = AutoPlanner.Plan(slots, NoEvening, 4.08);

        Exported(with).ShouldBe(Exported(without), 0.01);
        with.Slots[20].ExportKwh.ShouldBeGreaterThan(1.7);

        // Something is kept (more than without), but not all of it, and the plan says what is short.
        double short1 = ImportedAfterTheEvent(with, 47);
        short1.ShouldBeGreaterThan(0.5);
        short1.ShouldBeLessThan(ImportedAfterTheEvent(without, 47));
        with.Slots[22].Reason.ShouldStartWith("Keeping");
        with.Slots[22].Reason.ShouldContain("kWh short, the event comes first");
    }

    [TestMethod]
    public void TheEventWins_WhenThereIsNotTimeToChargeForBoth()
    {
        // The event starts at 02:00 (slot 4) with only 2 hours of charge before it: the event gets its energy first.
        List<AutoSlot> slots = Day(i => i >= 36 ? 7.6 : 35.6, eventFirst: 4);

        AutoPlan with = AutoPlanner.Plan(slots, Battery, 4.08);
        AutoPlan without = AutoPlanner.Plan(slots, NoEvening, 4.08);

        (with.Slots[4].ExportKwh + with.Slots[5].ExportKwh).ShouldBe(without.Slots[4].ExportKwh + without.Slots[5].ExportKwh, 0.01);
        with.Slots[4].ExportKwh.ShouldBeGreaterThan(1.7);
    }

    [TestMethod]
    public void ACheapSourceIsUsedBeforeThePeak()
    {
        // Cheap 00:00-05:00 (slots 0-9), peak until 18:00, then cheap: the evening and the event are bought at 7.6p overnight,
        // not at 35.6p just before the event.
        List<AutoSlot> slots = Day(i => i < 10 || i >= 36 ? 7.6 : 35.6);

        AutoPlan plan = AutoPlanner.Plan(slots, Battery, 4.08);

        List<int> charging = ChargeSlots(plan);
        charging.ShouldNotBeEmpty();
        charging.ShouldAllBe(i => i < 10);
        Bought(plan, 10).ShouldBeGreaterThan(10);
        ImportedAfterTheEvent(plan, 36).ShouldBeLessThan(0.5);
    }

    [TestMethod]
    public void TheStretchEndsAtACheapWindowOrTheSun()
    {
        List<AutoSlot> slots = Day(i => i >= 36 ? 7.6 : 35.6);
        AutoPlanner.EveningStretches(slots, Battery).ShouldBe([new AutoPlanner.EveningStretch(20, 22, 36)]);

        // The sun above the house at 14:00 (slot 28) ends it there.
        List<AutoSlot> sunny = slots.Select((s, i) => i >= 28 && i < 34 ? s with { SolarKwh = 1.5 } : s).ToList();
        AutoPlanner.EveningStretches(sunny, Battery).ShouldBe([new AutoPlanner.EveningStretch(20, 22, 28)]);

        // No event, no stretch.
        AutoPlanner.EveningStretches(slots.Select(s => s with { IsVppExport = false }).ToList(), Battery).ShouldBeEmpty();
    }
}
