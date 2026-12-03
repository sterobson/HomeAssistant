using HomeAssistant.Devices.Batteries;
using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Auto;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Tests;

/// <summary>
/// Feed-in priority as the inverter really behaves, and the gate that keeps it from importing (owner, 2026-12-03). Measured from the
/// recorder that morning: with no sun the inverter grid-charged the battery at up to 6 kW in that mode, and it did not discharge
/// the battery for the house, so 6.7 kWh were imported at 35.6p between 07:00 and 10:40 and 4.8 kWh of it went into the battery.
/// </summary>
[TestClass]
public sealed class FeedInPriorityTests
{
    private static readonly AutoBattery Battery = new(20.4, 4.08, 5, 8, 3.68);
    private static readonly DateTimeOffset Start = new(2026, 12, 3, 7, 0, 0, TimeSpan.Zero);

    private static AutoSlot Slot(int halfHour, double solar = 0, double load = 0.5, double import = 35.6, double export = 12) =>
        new(Start.AddMinutes(30 * halfHour), 0.5, import, export, solar, load, false, false, new SlotRule.Free());

    // ----- What the planner thinks the inverter does -----

    [TestMethod]
    public void FeedIn_WithAFullBatteryAndAHouseBiggerThanTheSun_ImportsTheDifference_NotTheBattery()
    {
        // Sun 0.4 kWh, house 0.5 kWh (Execute plans without margins): self-use has the battery cover the 0.1; feed-in imports it.
        AutoSlot slot = Slot(0, solar: 0.4, load: 0.5);

        (_, _, double feedInImport, _, _, _) = AutoPlanner.Execute(slot, Battery, 20.4, AutoAction.FeedIn);
        (_, _, double selfUseImport, _, _, _) = AutoPlanner.Execute(slot, Battery, 20.4, AutoAction.SelfUse);

        feedInImport.ShouldBe(0.1, 0.001);
        selfUseImport.ShouldBe(0, 0.001);
    }

    [TestMethod]
    public void FeedIn_BelowTheUpperLimit_ChargesTheBatteryFromTheGrid_EvenWithNoSun()
    {
        // 07:00 on 2026-12-03: no sun, battery at 98% (20 kWh), the house drawing 0.3 kW, and the inverter bought 0.94 kWh in half an hour.
        AutoSlot slot = Slot(0, solar: 0, load: 0.15);

        (_, double socEnd, double import, _, _, _) = AutoPlanner.Execute(slot, Battery, 20.0, AutoAction.FeedIn);

        import.ShouldBeGreaterThan(0.15);
        socEnd.ShouldBeGreaterThan(20.0);
    }

    [TestMethod]
    public void FeedIn_AtFull_IsTheSameAsSelfUseWhenTheSunIsAboveTheHouse()
    {
        AutoSlot slot = Slot(0, solar: 1.5, load: 0.2);

        (_, double feedInSoc, double feedInImport, double feedInExport, _, _) = AutoPlanner.Execute(slot, Battery, 20.4, AutoAction.FeedIn);
        (_, double selfUseSoc, double selfUseImport, double selfUseExport, _, _) = AutoPlanner.Execute(slot, Battery, 20.4, AutoAction.SelfUse);

        feedInImport.ShouldBe(selfUseImport, 0.001);
        feedInExport.ShouldBe(selfUseExport, 0.001);
        feedInSoc.ShouldBe(selfUseSoc, 0.001);
    }

    [TestMethod]
    public void ThePlanForTheMorningOf3December_ImportsNothingAtThePeakRate_AndNeverPicksFeedIn()
    {
        // 07:00 with the battery at 98%, 35.6p until the plan ends, a dull morning building to a little sun, a house using 0.5-1.5 kW.
        List<AutoSlot> slots = Enumerable.Range(0, 14)
            .Select(i => Slot(i, solar: i >= 4 ? 0.2 + (0.1 * (i - 4)) : 0, load: i < 4 ? 0.2 : 0.7)).ToList();

        AutoPlan plan = AutoPlanner.Plan(slots, Battery, 20.0);

        plan.Slots.ShouldAllBe(s => s.Action != AutoAction.FeedIn);
        plan.Slots.Sum(s => s.ImportKwh).ShouldBe(0, 0.01);
    }

    // ----- The gate -----

    private static LivePowerReading Live(double solar, double import = 0, double export = 0, double? battery = 0) => new(solar, battery, import, export);

    [TestMethod]
    public void TheGate_RefusesBelowTheUpperLimit()
    {
        FeedInVerdict verdict = FeedInGate.Check(Live(3000, export: 1500), 90, alreadyInFeedIn: false);

        verdict.Allowed.ShouldBeFalse();
        verdict.Reason.ShouldContain("charges it from the grid");
    }

    [TestMethod]
    public void TheGate_RefusesWhenAnythingIsUnknown()
    {
        FeedInGate.Check(null, 100, false).Allowed.ShouldBeFalse();
        FeedInGate.Check(new LivePowerReading(3000, 0, null, 0), 100, false).Allowed.ShouldBeFalse();
        FeedInGate.Check(Live(3000, export: 1500), null, false).Allowed.ShouldBeFalse();
    }

    [TestMethod]
    public void TheGate_ReadsTheHouseFromTheBalanceOfTheFlows()
    {
        // Sun 1,070, importing 1,370, battery idle: the house is 2,440 W (the reading at 10:40 on 2026-12-03).
        FeedInGate.HouseLoadW(Live(1070, import: 1370)).ShouldBe(2440);

        // The battery taking 2,000 W is not the house's.
        FeedInGate.HouseLoadW(Live(3000, import: 0, export: 0, battery: 2000)).ShouldBe(1000);
    }

    [TestMethod]
    public void TheGate_AllowsEnteringOnlyWhenTheSunIsWellAboveTheHouse()
    {
        // House 1,000 W: a 300 W surplus is the least that will do.
        FeedInGate.Check(Live(1250, export: 250), 100, false).Allowed.ShouldBeFalse();
        FeedInGate.Check(Live(1400, export: 400), 100, false).Allowed.ShouldBeTrue();
    }

    [TestMethod]
    public void TheGate_RefusesEnteringWhileTheHouseImports()
    {
        FeedInGate.Check(Live(5000, import: 200, export: 3000), 100, false).Allowed.ShouldBeFalse();
    }

    [TestMethod]
    public void TheGate_LeavesWhenAnImportAppearsInTheMode_ButIgnoresAFewWatts()
    {
        FeedInGate.Check(Live(3000, import: 400), 100, alreadyInFeedIn: true).Allowed.ShouldBeFalse();
        FeedInGate.Check(Live(3000, import: 100, export: 2000), 100, alreadyInFeedIn: true).Allowed.ShouldBeTrue();
    }
}
