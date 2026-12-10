using HomeAssistant.Services.Energy.Auto;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Tests;

/// <summary>
/// After the night's cheap rate the battery covers the house until the sun is up, so the sun has room even when it was
/// forecast too low (owner, 2026-12-10).
/// </summary>
[TestClass]
public sealed class MorningSelfUseTests
{
    private static readonly AutoBattery Battery = new(15, 2.25, 5, 8, 7.6, TargetKwh: 3);

    private static readonly DateTimeOffset Midnight = new(2026, 12, 9, 0, 0, 0, TimeSpan.Zero);

    private static List<AutoSlot> Day(int fromHour = 0, int days = 1) =>
        [.. Enumerable.Range(fromHour * 2, (48 * days) - (fromHour * 2)).Select(i =>
        {
            DateTimeOffset at = Midnight.AddMinutes(30 * i);
            (double import, double export) = at.Hour switch
            {
                >= 2 and < 5 => (15.473, 4.5162),
                >= 16 and < 19 => (35.7813, 29.0119),
                _ => (25.6271, 10.6377),
            };
            return new AutoSlot(at, 0.5, import, export, 0, 0.4, false, false, new SlotRule.Free());
        })];

    /// <summary>A good recent day: nothing until 09:00, then well over what the house uses.</summary>
    private static double Best(int hour) => hour is >= 9 and < 15 ? 2.0 : 0;

    private static List<int> Marked(IReadOnlyList<AutoSlot> slots) =>
        [.. slots.Where(s => s.RunFromBattery).Select(s => (s.Start.Hour * 60) + s.Start.Minute)];

    [TestMethod]
    public void FromTheEndOfTheCheapRate_UntilTheSunWouldCoverTheHouse()
    {
        IReadOnlyList<AutoSlot> slots = AutoPlanner.WithMorningSelfUse(Day(), Best, TimeZoneInfo.Utc);

        Marked(slots).ShouldBe([300, 330, 360, 390, 420, 450, 480, 510]);
    }

    [TestMethod]
    public void WhereNoRecentDayCoversTheHouse_ItEndsAtNoon()
    {
        IReadOnlyList<AutoSlot> slots = AutoPlanner.WithMorningSelfUse(Day(), _ => 0, TimeZoneInfo.Utc);

        Marked(slots)[0].ShouldBe(300);
        Marked(slots)[^1].ShouldBe(690);
    }

    [TestMethod]
    public void APlanMadeMidMorning_StillKnowsTheCheapRateFromTomorrow()
    {
        IReadOnlyList<AutoSlot> slots = AutoPlanner.WithMorningSelfUse(Day(fromHour: 7, days: 2), Best, TimeZoneInfo.Utc);

        slots[0].RunFromBattery.ShouldBeTrue();
    }

    [TestMethod]
    public void AFullBattery_CoversTheHouseInsteadOfHoldingForThePeak()
    {
        // Left to itself the plan holds a full battery all morning: using it costs the 29p the peak would pay.
        AutoPlan before = AutoPlanner.Plan(Day(fromHour: 5, days: 2), Battery, 15);
        before.Slots.Take(8).ShouldContain(s => s.Action == AutoAction.Hold);

        AutoPlan after = AutoPlanner.Plan(AutoPlanner.WithMorningSelfUse(Day(fromHour: 5, days: 2), Best, TimeZoneInfo.Utc), Battery, 15);

        after.Slots.Take(8).ShouldAllBe(s => s.Action == AutoAction.SelfUse || s.Action == AutoAction.Export);
        after.Slots[8].SocStartKwh.ShouldBeLessThan(15 - 3);
        after.Slots.Take(8).ShouldContain(s => s.Reason.Contains("until the sun is up"));
    }

    [TestMethod]
    public void AtTheTarget_ItMayStillHold()
    {
        AutoPlan plan = AutoPlanner.Plan(AutoPlanner.WithMorningSelfUse(Day(fromHour: 5, days: 2), Best, TimeZoneInfo.Utc), Battery, 3);

        plan.Slots.Take(8).ShouldAllBe(s => s.SocEndKwh > 2.9);
    }

    [TestMethod]
    public void NothingIsMarked_WithAVppEventToBuyFor_OrOnOnePriceAllDay()
    {
        List<AutoSlot> event_ = [.. Day().Select(s => s.Start.Hour == 17 ? s with { IsVppExport = true } : s)];
        List<AutoSlot> flat = [.. Day().Select(s => s with { ImportPence = 25 })];

        Marked(AutoPlanner.WithMorningSelfUse(event_, Best, TimeZoneInfo.Utc)).ShouldBeEmpty();
        Marked(AutoPlanner.WithMorningSelfUse(flat, Best, TimeZoneInfo.Utc)).ShouldBeEmpty();
    }
}
