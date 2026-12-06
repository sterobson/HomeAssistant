using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Auto;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Tests;

/// <summary>
/// The plan does not charge a battery that is within a point or two of full (owner, 2026-12-06; HOME-ASSISTANT.md gotcha 61). Held at 100% the
/// battery drifts to 99%, and Force Charge at 99% draws 0 W, so a top-up there was 29 minutes of useless command and a false
/// "inverter ignoring the battery" notification at 05:21 on 2026-12-05 and 06.
/// </summary>
[TestClass]
public sealed class ChargeTaperTests
{
    // The house's battery: 20.4 kWh, 20% floor, 5 kW charge, 8 kW inverter, 3.68 kW export limit.
    private static readonly AutoBattery Battery = new(20.4, 4.08, 5, 8, 3.68);

    private static readonly DateTimeOffset Start = new(2026, 12, 6, 5, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// 05:00 to 23:00 on Intelligent Octopus Go: the last half hour of the cheap window (7.6p), then 35.6p all day, the house using 1 kW and no sun.
    /// A full battery runs dry about 20:00 and imports at 35.6p until the next night, so a kWh bought in slot 0 is worth buying if it can be stored.
    /// </summary>
    private static List<AutoSlot> LastCheapSlotThenTheDay()
    {
        List<AutoSlot> slots = [];
        for (int i = 0; i < 36; i++)
        {
            slots.Add(new AutoSlot(Start.AddMinutes(30 * i), 0.5, i == 0 ? 7.6 : 35.6, 12, 0, 0.5, false, false, new SlotRule.Free()));
        }

        return slots;
    }

    [TestMethod]
    public void ABatteryAt99Percent_IsNotChargedInTheLastCheapSlot()
    {
        AutoPlan plan = AutoPlanner.Plan(LastCheapSlotThenTheDay(), Battery, 20.2);

        plan.Slots[0].Action.ShouldNotBe(AutoAction.Charge);
        plan.Slots.ShouldAllBe(s => s.Action != AutoAction.Charge);
    }

    [TestMethod]
    [DataRow(20.196)] // 99.0% exactly, what the page reads
    [DataRow(20.2)]
    [DataRow(20.3)]
    public void ABatteryAt99Percent_BuysNothingInTheLastCheapSlot_UnderAnyName(double soc)
    {
        // Feed-in first is the other way the model charges from the grid (it fills any room below 100% at full rate), so removing "charge"
        // alone let the plan buy the same 0.2 kWh as "sending solar to the grid first", which the inverter does not do at 99% either.
        PlannedSlot first = AutoPlanner.Plan(LastCheapSlotThenTheDay(), Battery, soc).Slots[0];

        first.Action.ShouldBeOneOf(AutoAction.Hold, AutoAction.SelfUse);
        first.SocEndKwh.ShouldBeLessThanOrEqualTo(first.SocStartKwh + 1e-9);
    }

    [TestMethod]
    public void ABatteryAtTheLimit_IsNotChargedButOneBelowItIs()
    {
        // 98.5% of 20.4 kWh is 20.094: the plan's 0.1 kWh steps put 20.1 over it and 20.0 under it.
        AutoPlanner.Plan(LastCheapSlotThenTheDay(), Battery, 20.1).Slots[0].Action.ShouldNotBe(AutoAction.Charge);
        AutoPlanner.Plan(LastCheapSlotThenTheDay(), Battery, 20.0).Slots[0].Action.ShouldBe(AutoAction.Charge);
    }

    [TestMethod]
    public void ABatteryAt18kWh_IsStillChargedInTheLastCheapSlot()
    {
        AutoPlan plan = AutoPlanner.Plan(LastCheapSlotThenTheDay(), Battery, 18.0);

        plan.Slots[0].Action.ShouldBe(AutoAction.Charge);
    }

    [TestMethod]
    public void TheLimits_AreOrderedSoTheAlertStaysQuietWhereverThePlanWouldCharge()
    {
        // The alert is the more patient of the two: a charge the plan sends below its limit may still be inside the alert's quiet part.
        ChargeTaper.NoStallAlertFromPercent.ShouldBeLessThan(ChargeTaper.FullForChargingPercent);
        ChargeTaper.FullForChargingPercent.ShouldBeLessThan(100);
    }
}
