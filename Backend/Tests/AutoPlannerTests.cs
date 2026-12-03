using HomeAssistant.Services.Energy.Auto;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace HomeAssistant.Tests;

/// <summary>The Auto zone's planner and forecasters (owner, 2026-12-01).</summary>
[TestClass]
public sealed class AutoPlannerTests
{
    // The house's battery: 20.4 kWh, 20% floor, 5 kW charge, 8 kW inverter, 3.68 kW export limit.
    private static readonly AutoBattery Battery = new(20.4, 4.08, 5, 8, 3.68);

    private static readonly DateTimeOffset Start = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

    private static AutoSlot Slot(int halfHour, double import, double export = 12, double solar = 0, double load = 0.5,
        bool vpp = false, bool car = false, SlotRule? rule = null) =>
        new(Start.AddMinutes(30 * halfHour), 0.5, import, export, solar, load, vpp, car, rule ?? new SlotRule.Free());

    /// <summary>A day on Intelligent Octopus Go from 18:00: 35.6p until 23:30, 7.6p to 05:30, then 35.6p, house using 1 kW.</summary>
    private static List<AutoSlot> IogDay(int halfHours = 48, Func<int, double>? solar = null)
    {
        List<AutoSlot> slots = [];
        for (int i = 0; i < halfHours; i++)
        {
            int minute = (18 * 60 + (30 * i)) % 1440;
            bool cheap = minute >= 23 * 60 + 30 || minute < 5 * 60 + 30;
            slots.Add(Slot(i, cheap ? 7.6 : 35.6, solar: solar?.Invoke(i) ?? 0));
        }

        return slots;
    }

    [TestMethod]
    public void ACheapWindowBeforeThePeak_IsUsedToCharge()
    {
        // 23:30 onwards is cheap; the battery starts at its floor.
        List<AutoSlot> slots = IogDay().Skip(11).ToList();
        AutoPlan plan = AutoPlanner.Plan(slots, Battery, 4.08);

        plan.Slots.Take(12).Count(s => s.Action == AutoAction.Charge).ShouldBeGreaterThan(5);
        plan.Slots.Skip(12).Where(s => s.Action == AutoAction.Charge).ShouldBeEmpty();
    }

    /// <summary>The battery with wear counted at the 5p estimate. Wear is off by default (owner, 2026-12-02), so the tests of what it does set it.</summary>
    private static readonly AutoBattery BatteryWithWear = Battery with { WearPencePerKwh = 5.0 };

    [TestMethod]
    public void ALongPlan_DoesNotOverflowAOneMegabyteStack()
    {
        // NetDaemon calls the planner on a thread-pool thread with a 1 MB stack. A stackalloc inside the slot loop is not
        // freed until the method returns, so it used ~0.8 MB for 96 slots and would take ~3 MB for 360 (7.5 days), and a
        // stack overflow kills the process. 360 half hours on a 1 MB thread must complete, with the same answer as here.
        List<AutoSlot> slots = IogDay(360, i => i % 48 is >= 28 and < 44 ? 1.5 : 0);
        AutoPlan expected = AutoPlanner.Plan(slots, Battery, 10);

        AutoPlan? actual = null;
        Exception? failure = null;
        Thread thread = new(() =>
        {
            try
            {
                actual = AutoPlanner.Plan(slots, Battery, 10);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }, 1024 * 1024);
        thread.Start();
        thread.Join();

        failure.ShouldBeNull();
        actual.ShouldNotBeNull();
        actual.Slots.Count.ShouldBe(360);
        actual.CostPence.ShouldBe(expected.CostPence, 1e-9);
    }

    [TestMethod]
    public void WearIsOffByDefault()
    {
        // Switched off for now at the owner's request (2026-12-02), pending investigation; the mechanism stays.
        AutoPlanner.WearPencePerKwh.ShouldBe(0.0);
        Battery.WearPencePerKwh.ShouldBe(0.0);
    }

    [TestMethod]
    public void WithoutWear_AFullBatteryBeforeACheapNight_IsExportedInTheEveningAndBoughtBack()
    {
        // 18:00, full, little use, no sun to come. With wear ignored, exporting at 12p in the evening (when importing costs
        // 35.6p, so the cheap-period rule does not apply) and buying back at 7.6p overnight is a few pence a kWh to the good.
        List<AutoSlot> slots = IogDay().Select(s => s with { LoadKwh = 0.1 }).ToList();
        AutoPlan plan = AutoPlanner.Plan(slots, Battery, 20.4);

        plan.Slots.Count(s => s.Action == AutoAction.Export).ShouldBeGreaterThan(0);
    }

    [TestMethod]
    public void WithWear_AFullBatteryBeforeACheapNight_IsNotExportedJustToBuyItBack()
    {
        // 18:00, full, little use, no sun to come: exporting at 12p to buy back at 7.6p earns only ~3.4p a kWh, which
        // 5p of wear (and the owner, 2026-12-01) makes pointless.
        List<AutoSlot> slots = IogDay().Select(s => s with { LoadKwh = 0.1 }).ToList();
        AutoPlan plan = AutoPlanner.Plan(slots, BatteryWithWear, 20.4);

        plan.Slots.ShouldAllBe(s => s.Action != AutoAction.Export);
    }

    [TestMethod]
    public void WithWear_TheNightBeforeABigSolarDay_TheBatteryIsNotFilledFromTheGridToExportInTheMorning()
    {
        // From 00:00 at the floor: cheap until 05:30, then 5.6 kW of sun from 08:00 to 16:00 and almost no use: ~15 kWh
        // more than the house and the export limit take, which an empty battery can just hold. Filling up at 7.6p to
        // export at 12p after 05:30 would leave the battery too full for the sun.
        List<AutoSlot> slots = Enumerable.Range(0, 48)
            .Select(i => Slot(i, i < 11 ? 7.6 : 35.6, solar: i / 2.0 is >= 8 and < 16 ? 2.8 : 0, load: 0.05)).ToList();
        AutoPlan plan = AutoPlanner.Plan(slots, BatteryWithWear, 4.08);

        // At most a half hour's charge (a charge runs at full rate) for the 05:30 start at 35.6p rather than filling up
        // (it filled to 100% before). It also used to assert that no solar was lost, which only feeding in first achieved; the inverter
        // cannot do that without grid-charging (2026-12-03), so that assertion went with it.
        plan.Slots.Take(11).Sum(s => s.ImportKwh).ShouldBeLessThan(3.5);
        plan.Slots[10].SocEndKwh.ShouldBeLessThan(Battery.CapacityKwh * 0.4);
    }

    [TestMethod]
    public void BeforeABigSolarDay_TheBatteryIsEmptiedEarlyRatherThanLoseSolar()
    {
        // From 00:00, full: 8 kW of solar from 09:00 to 15:00 against a 3.68 kW export limit, and almost no use.
        List<AutoSlot> slots = [];
        for (int i = 0; i < 48; i++)
        {
            double hour = i / 2.0;
            slots.Add(Slot(i, 25, solar: hour is >= 9 and < 15 ? 4.0 : 0, load: 0.05));
        }

        AutoPlan plan = AutoPlanner.Plan(slots, Battery, 20.4);
        AutoPlan selfUseOnly = AutoPlanner.Plan(slots.Select(s => s with { Rule = new SlotRule.SelfUseOnly() }).ToList(), Battery, 20.4);

        plan.Slots.Take(18).Count(s => s.Action == AutoAction.Export).ShouldBeGreaterThan(0);
        plan.Slots.Sum(s => s.ClippedKwh).ShouldBeLessThan(selfUseOnly.Slots.Sum(s => s.ClippedKwh) - 2);
        plan.Slots.First(s => s.Action == AutoAction.Export).Reason.ShouldStartWith("Making room for solar from 09:00");
    }

    [TestMethod]
    public void OnABigSolarDay_TheBatteryIsNotSentToFeedInFirst_BecauseThatModeGridChargesIt()
    {
        // Half full at 07:00, 5.6 kW of sun from 08:00 to 16:00, little use, 35.6p all day. Feeding in first was meant to spread the
        // battery's charging over the day so it was not full by noon, but the inverter in that mode charges the battery from the grid
        // below its upper limit (measured 2026-12-03, 4.8 kWh at 35.6p in a morning), so the plan must not choose it, and must not
        // import at the peak rate for it either.
        List<AutoSlot> slots = Enumerable.Range(0, 34)
            .Select(i => Slot(i, 35.6, solar: (7 + (i / 2.0)) is >= 8 and < 16 ? 2.8 : 0, load: 0.05)).ToList();
        AutoPlan plan = AutoPlanner.Plan(slots, Battery, 10);

        plan.Slots.ShouldAllBe(s => s.Action != AutoAction.FeedIn);
        plan.Slots.Where(s => s.Action != AutoAction.Charge).Sum(s => s.ImportKwh).ShouldBe(0, 0.01);
    }

    [TestMethod]
    public void AVppEvent_IsChargedForEvenAtThePeakRate_AndDischargesInTheEvent()
    {
        // 15:00, battery at its floor, all 25p, event 17:00-18:00: a kWh exported then earns 112p.
        List<AutoSlot> slots = Enumerable.Range(0, 8).Select(i => Slot(i, 25, vpp: i is 4 or 5)).ToList();
        AutoPlan plan = AutoPlanner.Plan(slots, Battery, 4.08);

        plan.Slots.Take(4).Count(s => s.Action == AutoAction.Charge).ShouldBeGreaterThan(0);
        plan.Slots[4].Action.ShouldBe(AutoAction.Export);
        plan.Slots[5].Action.ShouldBe(AutoAction.Export);
        plan.Slots[4].ExportKwh.ShouldBeGreaterThan(1.7);
        plan.Slots.First(s => s.Action == AutoAction.Charge).Reason.ShouldContain("VPP export event");
    }

    [TestMethod]
    public void AtAFlatPrice_AVppEventsChargeIsBoughtInTheLastSlotsThatCanDoIt()
    {
        // 00:00, battery at its floor, 25p all day, house 1 kW, event 10:00-11:00 (slots 20 and 21). Buying for it at 3 am costs
        // exactly what buying at 9 am does, so it should be bought at 9 am (owner, 2026-12-03: "import as late as we can").
        List<AutoSlot> slots = Enumerable.Range(0, 24).Select(i => Slot(i, 25, vpp: i is 20 or 21)).ToList();
        AutoPlan plan = AutoPlanner.Plan(slots, Battery, 4.08);

        List<int> charging = plan.Slots.Select((s, i) => (s, i)).Where(t => t.s.Action == AutoAction.Charge).Select(t => t.i).ToList();
        charging.ShouldNotBeEmpty();
        charging.Min().ShouldBeGreaterThanOrEqualTo(15);
        charging.Max().ShouldBeLessThan(20);
        plan.Slots.Take(15).ShouldAllBe(s => s.Action != AutoAction.Charge);
        plan.Slots[20].Action.ShouldBe(AutoAction.Export);
    }

    [TestMethod]
    public void AVppEventsCharge_CoversTheMarginAsWell_AsTheForecastEnergy()
    {
        // The plan is made with the event's energy plus the margin, but a replay of it (Execute) has none: so the plan ends the
        // slot before the event with more than the forecast alone needs, and the event's own slots, replayed, leave charge over.
        List<AutoSlot> slots = Enumerable.Range(0, 24).Select(i => Slot(i, 25, vpp: i is 20 or 21)).ToList();
        AutoPlan plan = AutoPlanner.Plan(slots, Battery, 4.08);

        double atStart = plan.Slots[19].SocEndKwh;
        double exported = plan.Slots[20].ExportKwh + plan.Slots[21].ExportKwh;
        exported.ShouldBeGreaterThan(3.5);
        // The event's energy without the margin is (3.68 + 1.0 / 0.95); with it, at least half a kWh more is held at the start.
        atStart.ShouldBeGreaterThan(4.08 + (3.68 * 0.95) + 0.5);
    }

    [TestMethod]
    public void TheVppMargin_IsTheLargerOfHalfAKwhAndFivePercentOfTheEventsEnergy_SpreadOverItsSlots()
    {
        List<AutoSlot> small = Enumerable.Range(0, 4).Select(i => Slot(i, 25, vpp: i is 1 or 2)).ToList();
        IReadOnlyList<AutoSlot> marked = AutoPlanner.WithVppMargin(small, Battery);
        marked[0].ReserveKwh.ShouldBe(0);
        marked[1].ReserveKwh.ShouldBe(0.25, 0.001);
        marked[2].ReserveKwh.ShouldBe(0.25, 0.001);
        marked[3].ReserveKwh.ShouldBe(0);

        // A five-hour event: 5% of its energy ((1.84 + 0.55) / 0.95 a half hour, ten of them) is 1.26 kWh, more than the half.
        List<AutoSlot> big = Enumerable.Range(0, 10).Select(i => Slot(i, 25, vpp: true)).ToList();
        AutoPlanner.WithVppMargin(big, Battery).Sum(s => s.ReserveKwh).ShouldBe(1.26, 0.01);
    }

    [TestMethod]
    public void InACheapWindow_TheBatteryIsNeverExportedJustToBuyItBack()
    {
        // 23:30 onwards, nearly full: 7.6p import against 12p export all night, no sun to come.
        List<AutoSlot> slots = IogDay().Skip(11).ToList();
        AutoPlan plan = AutoPlanner.Plan(slots, Battery, 19);

        plan.Slots.Take(12).ShouldAllBe(s => s.Action != AutoAction.Export);
    }

    [TestMethod]
    public void InACheapWindow_TheBatteryIsExportedToMakeRoomForSolarThatWouldBeLost()
    {
        // From 00:00, cheap until 05:30, full, then 8 kW of sun from 09:00 to 15:00 with almost no use.
        List<AutoSlot> slots = Enumerable.Range(0, 48)
            .Select(i => Slot(i, i < 11 ? 7.6 : 35.6, solar: i / 2.0 is >= 9 and < 15 ? 4.0 : 0, load: 0.05)).ToList();
        AutoPlan plan = AutoPlanner.Plan(slots, Battery, 20.4);

        plan.Slots.Take(11).Count(s => s.Action == AutoAction.Export).ShouldBeGreaterThan(0);
        plan.Slots.Take(11).Count(s => s.Action == AutoAction.Charge).ShouldBe(0);
    }

    [TestMethod]
    public void InACheapWindow_AVppEventStillExports()
    {
        List<AutoSlot> slots = Enumerable.Range(0, 8).Select(i => Slot(i, 7.6, vpp: i is 2 or 3)).ToList();
        AutoPlan plan = AutoPlanner.Plan(slots, Battery, 15);

        plan.Slots[2].Action.ShouldBe(AutoAction.Export);
        plan.Slots[3].Action.ShouldBe(AutoAction.Export);
    }

    [TestMethod]
    public void AManualZone_IsFollowedInsideItsSlots()
    {
        List<AutoSlot> slots = Enumerable.Range(0, 8).Select(i => Slot(i, 25, rule: i < 4 ? new SlotRule.ChargeTo(10) : null)).ToList();
        AutoPlan plan = AutoPlanner.Plan(slots, Battery, 5);

        plan.Slots.Take(2).ShouldAllBe(s => s.Action == AutoAction.Charge);
    }

    [TestMethod]
    public void WhileTheCarCharges_TheBatteryNeverDischarges()
    {
        List<AutoSlot> slots = IogDay().Select((s, i) => s with { CarCharging = i is >= 11 and < 20 }).ToList();
        AutoPlan plan = AutoPlanner.Plan(slots, Battery, 15);

        plan.Slots.Skip(11).Take(9).ShouldAllBe(s => s.Action == AutoAction.Charge || s.Action == AutoAction.Hold);
    }

    [TestMethod]
    public void ACheapCarCharge_FillsTheBattery_WithoutLosingSolarOnASunnyDay()
    {
        // The car charges at 7.6p from 00:00 to 04:00. Then either no sun, or 8 kW of it from 09:00 to 15:00.
        List<AutoSlot> Day(double sun) => Enumerable.Range(0, 48)
            .Select(i => Slot(i, i < 8 ? 7.6 : 35.6, solar: i / 2.0 is >= 9 and < 15 ? sun : 0, car: i < 8)).ToList();

        AutoPlan dull = AutoPlanner.Plan(Day(0), Battery, 6);
        List<AutoSlot> sunnyDay = Day(4.0);
        AutoPlan sunny = AutoPlanner.Plan(sunnyDay, Battery, 6);
        List<AutoSlot> fillAndLeave = sunnyDay.Select(s => s with { Rule = s.CarCharging ? new SlotRule.ChargeTo(20.4) : new SlotRule.SelfUseOnly() }).ToList();
        AutoPlan sunnyFilledAndLeft = AutoPlanner.Plan(fillAndLeave, Battery, 6);

        dull.Slots[7].SocEndKwh.ShouldBeGreaterThan(18);

        // On the sunny day the battery is still filled cheaply, but emptied (exported) before the sun so less is lost
        // than if it were simply filled and left on self-use.
        sunny.Slots.Sum(s => s.ClippedKwh).ShouldBeLessThan(sunnyFilledAndLeft.Slots.Sum(s => s.ClippedKwh) - 2);
        AutoPlanner.NetCostPence(sunny, sunnyDay, Battery).ShouldBeLessThan(AutoPlanner.NetCostPence(sunnyFilledAndLeft, fillAndLeave, Battery));
    }

    [TestMethod]
    public void EvenPrices_DoNotMakeThePlanFlap()
    {
        List<AutoSlot> slots = Enumerable.Range(0, 48).Select(i => Slot(i, 25, export: 12)).ToList();
        AutoPlan plan = AutoPlanner.Plan(slots, Battery, 12, AutoAction.SelfUse);

        int switches = plan.Slots.Zip(plan.Slots.Skip(1)).Count(p => p.First.Action != p.Second.Action);
        switches.ShouldBeLessThanOrEqualTo(2);
    }

    [TestMethod]
    public void TheFloorIsNeverCrossed()
    {
        AutoPlan plan = AutoPlanner.Plan(IogDay(), Battery, 6);

        plan.Slots.ShouldAllBe(s => s.SocEndKwh >= Battery.FloorKwh - 0.11);
    }

    // ===== Forecasters =====

    private static readonly DateOnly Today = new(2026, 6, 20);

    private static Dictionary<DateOnly, double?[]> Week(Func<int, double> perHour) =>
        Enumerable.Range(1, 7).ToDictionary(k => Today.AddDays(-k), _ => Enumerable.Range(0, 24).Select(h => (double?)perHour(h)).ToArray());

    [TestMethod]
    public void Solar_ScalesLastWeeksOutputByTheSunlightForecast()
    {
        Dictionary<DateOnly, double?[]> past = Week(h => h == 12 ? 4.0 : 0);
        Dictionary<DateTime, double> radiation = [];
        foreach (DateOnly day in past.Keys)
        {
            radiation[day.ToDateTime(new TimeOnly(12, 0))] = 600;
        }

        DateTime noon = Today.ToDateTime(new TimeOnly(12, 0));
        radiation[noon] = 300;

        Dictionary<DateTime, double> forecast = SolarForecaster.Forecast(Today, past, radiation, [noon]);

        forecast[noon].ShouldBe(2.0, 0.01);
    }

    [TestMethod]
    public void Solar_IsCappedAtABitOverTheBestHourSeen()
    {
        Dictionary<DateOnly, double?[]> past = Week(h => h == 12 ? 2.0 : 0);
        Dictionary<DateTime, double> radiation = past.Keys.ToDictionary(d => d.ToDateTime(new TimeOnly(12, 0)), _ => 100.0);
        DateTime noon = Today.ToDateTime(new TimeOnly(12, 0));
        radiation[noon] = 900;

        SolarForecaster.Forecast(Today, past, radiation, [noon])[noon].ShouldBe(2.25, 0.01);
    }

    [TestMethod]
    public void Solar_WithNoHistory_IsNothing()
    {
        DateTime noon = Today.ToDateTime(new TimeOnly(12, 0));
        SolarForecaster.Forecast(Today, new Dictionary<DateOnly, double?[]>(), new Dictionary<DateTime, double> { [noon] = 800 }, [noon])[noon].ShouldBe(0);
    }

    [TestMethod]
    public void Solar_TodaysRestIsCorrectedHalfwayTowardsHowTodayHasGoneSoFar()
    {
        Dictionary<DateOnly, double?[]> past = Week(h => h is >= 8 and < 16 ? 2.0 : 0);
        Dictionary<DateTime, double> radiation = [];
        foreach (DateOnly day in past.Keys.Append(Today))
        {
            for (int h = 8; h < 16; h++)
            {
                radiation[day.ToDateTime(new TimeOnly(h, 0))] = 500;
            }
        }

        // The morning made half what the model says (frost on the panels, say).
        Dictionary<DateTime, double> soFar = Enumerable.Range(8, 3).ToDictionary(h => Today.ToDateTime(new TimeOnly(h, 0)), _ => 1.0);
        DateTime afternoon = Today.ToDateTime(new TimeOnly(14, 0));

        // Ratio 0.5 is clamped to 0.6, then halfway: × 0.8.
        SolarForecaster.Forecast(Today, past, radiation, [afternoon], soFar)[afternoon].ShouldBe(1.6, 0.01);
    }

    [TestMethod]
    public void Load_IsTheWeightedWeekWithYesterdayCountingMost()
    {
        Dictionary<DateOnly, double?[]> past = Week(_ => 0.5);
        past[Today.AddDays(-1)] = Enumerable.Range(0, 24).Select(_ => (double?)1.5).ToArray();
        DateTime eight = Today.ToDateTime(new TimeOnly(20, 0));

        double weights = Enumerable.Range(0, 7).Sum(k => Math.Pow(0.8, k));
        double expected = (1.5 + ((weights - 1) * 0.5)) / weights;
        LoadForecaster.Forecast(Today, past, [eight])[eight].ShouldBe(expected, 0.001);
    }
}
