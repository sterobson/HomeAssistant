using HomeAssistant.apps.Energy;
using HomeAssistant.Devices.Batteries;
using HomeAssistant.Devices.CarChargers;
using HomeAssistant.Devices.Meters;
using HomeAssistant.Services;
using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared;
using HomeAssistant.Shared.Energy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NetDaemon.HassModel;
using NSubstitute;
using Shouldly;
using System.Text.Json;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Concurrency;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Tests;

/// <summary>The 7-day battery projection (owner, 2026-12-02): its horizon, hours, rules, events and what it publishes.</summary>
[TestClass]
public sealed class ProjectionTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 2, 12, 10, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

    private static readonly IReadOnlyDictionary<DateOnly, double?[]> NoPast = new Dictionary<DateOnly, double?[]>();
    private static readonly IReadOnlyDictionary<DateTime, double> NoHours = new Dictionary<DateTime, double>();

    /// <summary>Intelligent Octopus Go: 7.6p from 23:30 to 05:30 UTC, 35.6p between, for the given days.</summary>
    private static List<PricePoint> IogPrices(DateTimeOffset from, int days)
    {
        List<PricePoint> prices = [];
        for (int d = 0; d < days; d++)
        {
            DateTimeOffset day = new DateTimeOffset(from.Year, from.Month, from.Day, 0, 0, 0, TimeSpan.Zero).AddDays(d);
            prices.Add(new PricePoint(day, 7.6, 12));
            prices.Add(new PricePoint(day.AddHours(5.5), 35.6, 12));
            prices.Add(new PricePoint(day.AddHours(23.5), 7.6, 12));
        }

        return prices;
    }

    private static AutoPlanRequest Request(DateTimeOffset now, IReadOnlyList<VppEvent>? events = null, bool carNow = false,
        Func<DateTime, SlotRule>? rule = null, IReadOnlyList<PricePoint>? prices = null) =>
        new(now, 50, AutoAction.SelfUse, 20, prices ?? IogPrices(now, 2), events ?? [], rule ?? (_ => new SlotRule.Free()), carNow, 20.4, 3680, 5, 8);

    private static List<AutoSlot> Build(AutoPlanRequest request, TimeZoneInfo zone, int days,
        IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)>? dispatches = null) =>
        AutoPlanService.BuildSlots(request, zone, days, NoPast, NoPast, NoHours, NoHours, dispatches ?? []);

    // ----- The horizon -----

    [TestMethod]
    public void TheProjection_RunsToTheEndOfTheSeventhDayAfterToday_InWinter()
    {
        List<AutoSlot> slots = Build(Request(Noon), TimeZoneInfo.Utc, AutoPlanService.ProjectionDays);

        slots[0].Start.ShouldBe(Noon);
        slots[0].Hours.ShouldBe(20.0 / 60, 1e-9);
        DateTimeOffset end = slots[^1].Start.AddHours(slots[^1].Hours);
        end.ShouldBe(new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero));
        slots.Count.ShouldBe(1 + 359);
        slots.Sum(s => s.Hours).ShouldBe((end - Noon).TotalHours, 1e-9);
    }

    [TestMethod]
    public void TheProjection_RunsToLocalMidnight_InSummerTime()
    {
        DateTimeOffset now = new(2026, 6, 2, 12, 10, 0, TimeSpan.Zero);

        List<AutoSlot> slots = Build(Request(now, prices: IogPrices(now, 2)), London, AutoPlanService.ProjectionDays);

        // Midnight at the start of 10 June in London is 23:00 UTC on the 9th.
        (slots[^1].Start.AddHours(slots[^1].Hours)).ShouldBe(new DateTimeOffset(2026, 6, 9, 23, 0, 0, TimeSpan.Zero));
    }

    [TestMethod]
    public void TheProjection_StillEndsAtLocalMidnight_WhenTheClocksChangeInsideIt()
    {
        // 28 March 2027: the clocks go forward, so that local day is 23 hours long.
        DateTimeOffset now = new(2027, 3, 26, 12, 0, 0, TimeSpan.Zero);

        List<AutoSlot> slots = Build(Request(now, prices: IogPrices(now, 2)), London, AutoPlanService.ProjectionDays);

        // Midnight at the start of 3 April is 23:00 UTC on 2 April (British Summer Time).
        (slots[^1].Start.AddHours(slots[^1].Hours)).ShouldBe(new DateTimeOffset(2027, 4, 2, 23, 0, 0, TimeSpan.Zero));
        slots.Sum(s => s.Hours).ShouldBe(((slots[^1].Start.AddHours(slots[^1].Hours)) - now).TotalHours, 1e-9);
    }

    [TestMethod]
    public void ThePlan_StillRunsOnlyToTheEndOfTomorrow()
    {
        List<AutoSlot> slots = Build(Request(Noon), TimeZoneInfo.Utc, AutoPlanService.PlanDays);

        (slots[^1].Start.AddHours(slots[^1].Hours)).ShouldBe(new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero));
    }

    // ----- Prices past the days Octopus has published -----

    [TestMethod]
    public void PricesAWeekPastTheLastKnownDay_RepeatThatDaysPattern()
    {
        List<PricePoint> prices = IogPrices(new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero), 2);

        // 9 December is a week past 3 December, the last day known.
        AutoPlanService.PriceAt(prices, new DateTimeOffset(2026, 12, 10, 3, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc).Import.ShouldBe(7.6);
        AutoPlanService.PriceAt(prices, new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc).Import.ShouldBe(35.6);
        AutoPlanService.PriceAt(prices, new DateTimeOffset(2026, 12, 9, 23, 45, 0, TimeSpan.Zero), TimeZoneInfo.Utc).Import.ShouldBe(7.6);
    }

    [TestMethod]
    public void PricesPastTheLastKnownDay_KeepTheLocalCheapWindow_AcrossAClockChange()
    {
        // Known: 26 and 27 March 2027 (GMT), cheap 00:00-05:30 and from 23:30 local.
        DateTimeOffset from = new(2027, 3, 26, 0, 0, 0, TimeSpan.Zero);
        List<PricePoint> prices = IogPrices(from, 2);

        // 3 April is British Summer Time: 05:15 local (04:15 UTC) is still cheap, 05:45 local (04:45 UTC) is not.
        AutoPlanService.PriceAt(prices, new DateTimeOffset(2027, 4, 3, 4, 15, 0, TimeSpan.Zero), London).Import.ShouldBe(7.6);
        AutoPlanService.PriceAt(prices, new DateTimeOffset(2027, 4, 3, 4, 45, 0, TimeSpan.Zero), London).Import.ShouldBe(35.6);
    }

    // ----- Slots: events, dispatches, the car and the rules -----

    [TestMethod]
    public void ExportEvents_MarkTheirSlots_ButNotOptedOutOrImportOnes()
    {
        DateTimeOffset at = new(2026, 12, 6, 17, 0, 0, TimeSpan.Zero);
        List<VppEvent> events =
        [
            new(at, at.AddHours(1), VppEventDirection.Export, false),
            new(at.AddDays(1), at.AddDays(1).AddHours(1), VppEventDirection.Export, true),
            new(at.AddDays(2), at.AddDays(2).AddHours(1), VppEventDirection.Import, false),
        ];

        List<AutoSlot> slots = Build(Request(Noon, events), TimeZoneInfo.Utc, AutoPlanService.ProjectionDays);

        slots.Where(s => s.IsVppExport).Select(s => s.Start).ShouldBe([at, at.AddMinutes(30)]);
    }

    [TestMethod]
    public void APlannedDispatch_MakesItsSlotsCarSlots_BilledAtTheCheapRateOnlyOnceItIsNear()
    {
        DateTimeOffset start = new(2026, 12, 2, 12, 30, 0, TimeSpan.Zero);

        // Starting within 30 minutes of now (12:10): counted as cheap (since 2026-12-04, only such a dispatch is).
        List<AutoSlot> slots = Build(Request(Noon), TimeZoneInfo.Utc, AutoPlanService.ProjectionDays, [(start, start.AddHours(1))]);

        List<AutoSlot> car = [.. slots.Where(s => s.CarCharging)];
        car.Select(s => s.Start).ShouldBe([start, start.AddMinutes(30)]);
        car.ShouldAllBe(s => s.ImportPence == 7.6);
        slots.Single(s => s.Start == start.AddHours(1)).ImportPence.ShouldBe(35.6);

        // Three days out Octopus will have re-planned it many times: the slots are flagged (the battery is held) but not priced cheap.
        DateTimeOffset far = new(2026, 12, 5, 14, 0, 0, TimeSpan.Zero);
        List<AutoSlot> farSlots = Build(Request(Noon), TimeZoneInfo.Utc, AutoPlanService.ProjectionDays, [(far, far.AddHours(1))]);
        farSlots.Where(s => s.CarCharging).Select(s => s.Start).ShouldBe([far, far.AddMinutes(30)]);
        farSlots.Where(s => s.CarCharging).ShouldAllBe(s => s.ImportPence == 35.6);
    }

    [TestMethod]
    public void TheCarIsOnlyKnownAboutWhenItIsCharging_ItIsNotForecast()
    {
        List<AutoSlot> slots = Build(Request(Noon, carNow: true), TimeZoneInfo.Utc, AutoPlanService.ProjectionDays);

        slots.Count(s => s.CarCharging).ShouldBe(1);
        slots[0].CarCharging.ShouldBeTrue();
    }

    [TestMethod]
    public void EachSlot_TakesTheRuleForItsLocalTime()
    {
        List<ResolvedZone> zones =
        [
            new() { RuleId = "auto", Action = BatteryZoneAction.Auto, TargetPercent = 20, StartMinutes = 0, EndMinutes = 1440 },
            new() { RuleId = "charge", Action = BatteryZoneAction.Import, TargetPercent = 80, StartMinutes = 60, EndMinutes = 300 },
            new() { RuleId = "export", Action = BatteryZoneAction.Export, TargetPercent = 30, StartMinutes = 1020, EndMinutes = 1200 },
        ];
        DateTime midnight = new(2026, 12, 2);

        // The same rules on the first day and on the seventh: the zones repeat every day.
        foreach (int day in new[] { 0, 1, 6 })
        {
            RuleAtMinute(zones, midnight, day, 30).ShouldBeOfType<SlotRule.Free>();
            RuleAtMinute(zones, midnight, day, 120).ShouldBeOfType<SlotRule.ChargeTo>().TargetKwh.ShouldBe(20.4 * 0.8, 1e-9);
            RuleAtMinute(zones, midnight, day, 1100).ShouldBeOfType<SlotRule.ExportTo>().TargetKwh.ShouldBe(20.4 * 0.3, 1e-9);
        }
    }

    [TestMethod]
    public void WithNoAutoZone_AMinuteOutsideEveryRule_IsSelfUse()
    {
        List<ResolvedZone> zones = [new() { RuleId = "charge", Action = BatteryZoneAction.Import, TargetPercent = 80, StartMinutes = 60, EndMinutes = 300 }];

        RuleAtMinute(zones, new DateTime(2026, 12, 2), 4, 600).ShouldBeOfType<SlotRule.SelfUseOnly>();
        RuleAtMinute([], new DateTime(2026, 12, 2), 4, 600).ShouldBeOfType<SlotRule.SelfUseOnly>();
    }

    private static SlotRule RuleAtMinute(List<ResolvedZone> zones, DateTime midnight, int day, int minute) =>
        BatteryControlService.RuleAt(zones, 20.4, midnight, midnight.AddDays(day).AddMinutes(minute));

    [TestMethod]
    public void TheFloor_IsTheAutoZonesOrTheInvertersOwn()
    {
        ResolvedZone auto = new() { Action = BatteryZoneAction.Auto, TargetPercent = 35, StartMinutes = 0, EndMinutes = 600 };
        ResolvedZone otherAuto = new() { Action = BatteryZoneAction.Auto, TargetPercent = 25, StartMinutes = 600, EndMinutes = 1440 };
        ResolvedZone manual = new() { Action = BatteryZoneAction.Export, TargetPercent = 40, StartMinutes = 0, EndMinutes = 1440 };

        BatteryControlService.ProjectionFloorPercent([auto, otherAuto], auto, 15).ShouldBe(35);
        BatteryControlService.ProjectionFloorPercent([auto, otherAuto], manual, 15).ShouldBe(35);
        BatteryControlService.ProjectionFloorPercent([manual], manual, 15).ShouldBe(15);
        BatteryControlService.ProjectionFloorPercent([manual], null, null).ShouldBe(BatteryControlService.VppDefaultFloorPercent);
    }

    // ----- The whole 7 days through the real planner -----

    [TestMethod]
    public async Task ASevenDayProjection_RunsOnADedicatedStack_AndIsQuick()
    {
        AutoPlanRequest request = Request(Noon, prices: IogPrices(Noon, 2));
        List<AutoSlot> slots = Build(request, TimeZoneInfo.Utc, AutoPlanService.ProjectionDays);
        AutoBattery battery = new(20.4, 20.4 * 0.2, 5, 8, 3.68);

        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        AutoPlan plan = await AutoPlanService.PlanOnLargeStackAsync(slots, battery, 20.4 * 0.5, AutoAction.SelfUse, TimeZoneInfo.Utc);
        watch.Stop();
        Console.WriteLine($"{slots.Count} slots planned in {watch.ElapsedMilliseconds} ms");

        plan.Slots.Count.ShouldBe(slots.Count);
        plan.Slots.ShouldAllBe(s => s.SocEndKwh >= 0 && s.SocEndKwh <= 20.4 + 1e-9);
        watch.ElapsedMilliseconds.ShouldBeLessThan(5000);
    }

    [TestMethod]
    public async Task APlannerFailure_ReachesTheCaller_NotTheThreadsUnhandledHandler()
    {
        await Should.ThrowAsync<Exception>(() => AutoPlanService.PlanOnLargeStackAsync(
            [new AutoSlot(Noon, 0.5, 1, 1, 0, 0, false, false, new SlotRule.Free())], null!, 5, null, TimeZoneInfo.Utc));
    }

    [TestMethod]
    public void AVppEvent_IsChargedForOnlyWhatItCanExportAndTheHouseUses()
    {
        // 8 hours at a flat 25p, no sun, the house using 0.3 kWh a half hour, and a one-hour event at hours 6 to 7.
        // The battery starts at its floor (20% of 20.4 kWh); the export limit is 3.68 kW.
        DateTimeOffset start = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);
        List<AutoSlot> slots = Enumerable.Range(0, 16)
            .Select(i => new AutoSlot(start.AddMinutes(30 * i), 0.5, 25, 12, 0, 0.3, i is 12 or 13, false, new SlotRule.Free()))
            .ToList();
        AutoBattery battery = new(20.4, 20.4 * 0.2, 5, 8, 3.68);

        AutoPlan plan = AutoPlanner.Plan(slots, battery, 20.4 * 0.2, AutoAction.SelfUse, TimeZoneInfo.Utc);

        // What the event takes from the battery: the export limit for the hour plus the house, through the 95% discharge
        // efficiency, with the planner's 1.1 margin on use.
        double needKwh = ((3.68 * 1.0) + (0.3 * 1.1 * 2)) / 0.95;
        double atEventStart = plan.Slots[12].SocStartKwh - (20.4 * 0.2);
        Console.WriteLine($"Charge held above the floor at the event's start: {atEventStart:F2} kWh; the event takes {needKwh:F2} kWh");
        // Plus the margin (2026-12-03: the larger of 0.5 kWh and 5% of the event's energy), which the plan prepares for.
        atEventStart.ShouldBeGreaterThan(needKwh + 0.3);
        // And what the house will use in the hour of the plan that follows the event (0.3 x 1.1 x 2 kWh), which it now keeps (owner, 2026-12-03).
        // Charge comes in whole half-hour slots at full rate and in 0.1 kWh steps, so it can overshoot by most of a slot's worth.
        atEventStart.ShouldBeLessThan(needKwh + 0.66 + 2.4);
        plan.Slots[12].Action.ShouldBe(AutoAction.Export);
    }

    // ----- Hours -----

    private static AutoSlot SlotOf(DateTimeOffset start, double hours, bool vpp = false) =>
        new(start, hours, 10, 5, 0, 0, vpp, false, new SlotRule.Free());

    private static PlannedSlot PlannedOf(DateTimeOffset start, double hours, AutoAction action, double socEnd, double solar, double load, double import,
        double export, double clipped, double cost, string reason) =>
        new(start, hours, action, 0, socEnd, solar, load, import, export, clipped, cost, reason);

    [TestMethod]
    public void Hours_AddUpTheirSlots_AndTakeTheChargeAtTheEnd()
    {
        DateTimeOffset h = new(2026, 12, 2, 13, 0, 0, TimeSpan.Zero);
        AutoProjection projection = new(
            [SlotOf(h, 0.5), SlotOf(h.AddMinutes(30), 0.5), SlotOf(h.AddHours(1), 0.5), SlotOf(h.AddMinutes(90), 0.5)],
            new AutoPlan(
            [
                PlannedOf(h, 0.5, AutoAction.Charge, 5.1, 0.2, 0.3, 1.5, 0, 0, 10.5, "a"),
                PlannedOf(h.AddMinutes(30), 0.5, AutoAction.Charge, 10.2, 0.3, 0.3, 1.0, 0.1, 0.05, 4.25, "b"),
                PlannedOf(h.AddHours(1), 0.5, AutoAction.Export, 8.16, 0, 0.6, 0, 2.0, 0, -22, "c"),
                PlannedOf(h.AddMinutes(90), 0.5, AutoAction.Export, 4.08, 0, 0.6, 0, 2.0, 0, -22, "d"),
            ], -29.25),
            h);

        List<BatteryProjectionPointDto> points = ProjectionPoints.Hourly(projection, 20.4);

        points.Count.ShouldBe(2);
        points[0].At.ShouldBe("2026-12-02T13:00:00.0000000Z");
        points[0].SocPercent.ShouldBe(50);
        points[0].SolarKwh.ShouldBe(0.5);
        points[0].LoadKwh.ShouldBe(0.6);
        points[0].ImportKwh.ShouldBe(2.5);
        points[0].ExportKwh.ShouldBe(0.1);
        points[0].ClippedKwh.ShouldBe(0.05);
        points[0].CostPence.ShouldBe(14.75);
        points[0].Action.ShouldBe("charge");
        points[0].Reason.ShouldBe("a");
        points[0].Vpp.ShouldBeFalse();
        points[1].SocPercent.ShouldBe(20);
        points[1].Action.ShouldBe("export");
        points[1].CostPence.ShouldBe(-44);
        // The charge half way through each hour, from the slot that ends at :30.
        points[0].SocMidPercent.ShouldBe(25);
        points[1].SocMidPercent.ShouldBe(40);
    }

    [TestMethod]
    public void AChargeThatStopsAtHalfPast_IsDrawnWithTheChargeAtHalfPast()
    {
        // 2026-12-02: the plan charged 22.4% to 34.0% in the half hour 11:00 to 11:30 and held to 12:00. With one point an hour
        // (34.0% at the end of the hour) the page drew a straight line from 11:00 to 12:00, as if it charged until 12:00.
        DateTimeOffset h = new(2026, 12, 2, 11, 0, 0, TimeSpan.Zero);
        AutoProjection projection = new(
            [SlotOf(h, 0.5), SlotOf(h.AddMinutes(30), 0.5)],
            new AutoPlan(
            [
                PlannedOf(h, 0.5, AutoAction.Charge, 20.4 * 0.34, 0, 0, 0, 0, 0, 0, "charging"),
                PlannedOf(h.AddMinutes(30), 0.5, AutoAction.Hold, 20.4 * 0.34, 0, 0, 0, 0, 0, 0, "holding"),
            ], 0),
            h);

        BatteryProjectionPointDto point = ProjectionPoints.Hourly(projection, 20.4).Single();

        point.SocMidPercent.ShouldBe(34);
        point.SocPercent.ShouldBe(34);
        // The hour as a whole ties (half charge, half hold) and the earlier wins, so the strip needs the halves.
        point.Action.ShouldBe("charge");
        point.ActionFirstHalf.ShouldBe("charge");
        point.ReasonFirstHalf.ShouldBe("charging");
        point.ActionSecondHalf.ShouldBe("hold");
        point.ReasonSecondHalf.ShouldBe("holding");
    }

    [TestMethod]
    public void AnHoursHalves_AreTheActionThatHeldLongestInEach_AndMissingWhereThereIsNoSlot()
    {
        DateTimeOffset h = new(2026, 12, 2, 11, 0, 0, TimeSpan.Zero);
        AutoProjection whole = new(
            [SlotOf(h, 0.5), SlotOf(h.AddMinutes(30), 0.5)],
            new AutoPlan([PlannedOf(h, 0.5, AutoAction.Hold, 5, 0, 0, 0, 0, 0, 0, "a"), PlannedOf(h.AddMinutes(30), 0.5, AutoAction.Hold, 5, 0, 0, 0, 0, 0, 0, "a")], 0),
            h);
        BatteryProjectionPointDto partial = ProjectionPoints.Hourly(new AutoProjection(
            [SlotOf(h.AddMinutes(40), 1.0 / 3)],
            new AutoPlan([PlannedOf(h.AddMinutes(40), 1.0 / 3, AutoAction.Charge, 5, 0, 0, 0, 0, 0, 0, "b")], 0),
            h.AddMinutes(40)), 20.4).Single();

        ProjectionPoints.Hourly(whole, 20.4).Single().ActionSecondHalf.ShouldBe("hold");
        partial.ActionFirstHalf.ShouldBeNull();
        partial.ActionSecondHalf.ShouldBe("charge");
    }

    [TestMethod]
    public void AnHourWithNoSlotEndingAtHalfPast_HasNoMidCharge()
    {
        // The first hour, part gone: 11:37 to 12:00 is the only slot, so nothing ends at :30.
        DateTimeOffset start = new(2026, 12, 2, 11, 37, 0, TimeSpan.Zero);
        AutoProjection projection = new(
            [SlotOf(start, 23.0 / 60)],
            new AutoPlan([PlannedOf(start, 23.0 / 60, AutoAction.Charge, 5, 0, 0, 0, 0, 0, 0, "x")], 0),
            start);

        ProjectionPoints.Hourly(projection, 20.4).Single().SocMidPercent.ShouldBeNull();
    }

    [TestMethod]
    public void AnHoursAction_IsTheOneThatHeldLongest_AndAnyVppSlotMarksIt()
    {
        DateTimeOffset h = new(2026, 12, 2, 13, 0, 0, TimeSpan.Zero);
        AutoProjection projection = new(
            [SlotOf(h, 1.0 / 3, vpp: false), SlotOf(h.AddMinutes(20), 1.0 / 6, vpp: true), SlotOf(h.AddMinutes(30), 0.5, vpp: false)],
            new AutoPlan(
            [
                PlannedOf(h, 1.0 / 3, AutoAction.Hold, 10, 0, 0, 0, 0, 0, 0, "short"),
                PlannedOf(h.AddMinutes(20), 1.0 / 6, AutoAction.Export, 9, 0, 0, 0, 0, 0, 0, "vpp"),
                PlannedOf(h.AddMinutes(30), 0.5, AutoAction.FeedIn, 9, 0, 0, 0, 0, 0, 0, "long"),
            ], 0),
            h);

        BatteryProjectionPointDto point = ProjectionPoints.Hourly(projection, 20.4).Single();

        point.Action.ShouldBe("feedIn");
        point.Reason.ShouldBe("long");
        point.Vpp.ShouldBeTrue();
    }

    [TestMethod]
    public void TheFirstPartHour_CountsOnlyWhatIsLeftOfIt_AndNothingBecomesNoPoints()
    {
        List<AutoSlot> slots = Build(Request(Noon), TimeZoneInfo.Utc, 1);
        AutoPlan plan = AutoPlanner.Plan(slots, new AutoBattery(20.4, 4.08, 5, 8, 3.68), 10.2);

        List<BatteryProjectionPointDto> points = ProjectionPoints.Hourly(new AutoProjection(slots, plan, Noon), 20.4);

        // 12:10 to midnight: the part hour from 12:10, then 11 whole hours.
        points.Count.ShouldBe(12);
        points[0].At.ShouldBe("2026-12-02T12:00:00.0000000Z");
        points[0].LoadKwh.ShouldBe(plan.Slots.Take(2).Sum(s => s.LoadKwh), 0.001);
        ProjectionPoints.Hourly(new AutoProjection([], new AutoPlan([], 0), Noon), 20.4).ShouldBeEmpty();
        ProjectionPoints.Hourly(new AutoProjection(slots, plan, Noon), 0).ShouldBeEmpty();
    }

    // ----- Re-making and publishing -----

    private static AutoPlanService MakeService(ISunlightForecast sunlight, FakeTimeProvider time) =>
        new(sunlight, Substitute.For<IEnergyHistoryApiClient>(), new HistoryService(new HomeAssistantConfiguration(), Substitute.For<ILogger<HistoryService>>()),
            Substitute.For<IHaContext>(), Substitute.For<IDeviceSettingsPersistenceService>(), new WebSynchronisationConfiguration(), time,
            Substitute.For<ILogger<AutoPlanService>>());

    [TestMethod]
    public async Task TheProjection_IsRemadeAtMostEvery15Minutes_UnlessForced()
    {
        ISunlightForecast sunlight = Substitute.For<ISunlightForecast>();
        sunlight.GetAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyDictionary<DateTime, double>?>(null));
        FakeTimeProvider time = new();
        time.SetSpecificDateTime(Noon);
        AutoPlanService service = MakeService(sunlight, time);

        AutoProjection? first = await service.GetProjectionAsync(Request(Noon), force: false);
        AutoProjection? sooner = await service.GetProjectionAsync(Request(Noon.AddMinutes(14)), force: false);
        AutoProjection? forced = await service.GetProjectionAsync(Request(Noon.AddMinutes(14)), force: true);
        AutoProjection? later = await service.GetProjectionAsync(Request(Noon.AddMinutes(14 + 16)), force: false);

        first.ShouldNotBeNull();
        sooner.ShouldBeSameAs(first);
        forced.ShouldNotBeSameAs(first);
        later.ShouldNotBeSameAs(forced);
        service.LatestProjection.ShouldBeSameAs(later);
        await sunlight.Received(3).GetAsync(Arg.Any<CancellationToken>());
        first.Slots[^1].Start.AddHours(first.Slots[^1].Hours).ShouldBe(new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero));
    }

    [TestMethod]
    public async Task TheProjection_CarriesTheSunlightReadItWasForecastFrom()
    {
        Dictionary<DateTime, double> hours = new() { [new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc)] = 100 };
        SunlightFetch fetch = new(hours, Noon, 53.5, -1.25);
        ISunlightForecast sunlight = Substitute.For<ISunlightForecast>();
        sunlight.GetAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyDictionary<DateTime, double>?>(hours));
        sunlight.LastFetch.Returns(fetch);
        FakeTimeProvider time = new();
        time.SetSpecificDateTime(Noon);

        AutoProjection? projection = await MakeService(sunlight, time).GetProjectionAsync(Request(Noon), force: false);

        projection!.Sunlight.ShouldBeSameAs(fetch);
    }

    /// <summary>The clock of the controller <see cref="CreateController"/> last built, for a test that moves time on.</summary>
    [ThreadStatic]
    private static FakeTimeProvider? LastClock;

    private static (BatteryControlService Sut, IBatteryDecisionApiClient Decisions, IAutoPlanService Plans, IHomeBattery Battery) CreateController(
        AutoProjection? projection, bool carCharging, double? minDischarge, params BatteryZoneRule[] rules) =>
        CreateController(projection, carCharging, minDischarge, null, rules);

    private static (BatteryControlService Sut, IBatteryDecisionApiClient Decisions, IAutoPlanService Plans, IHomeBattery Battery) CreateController(
        AutoProjection? projection, bool carCharging, double? minDischarge, IForecastTuning? tuning, BatteryZoneRule[] rules)
    {
        ServiceCollection services = new();
        services.AddSingleton(Substitute.For<IScheduler>());
        services.AddSingleton(Substitute.For<IHomeBattery>());
        services.AddSingleton(Substitute.For<ICarCharger>());
        services.AddSingleton(Substitute.For<IElectricityMeter>());
        services.AddSingleton(Substitute.For<ILogger<BatteryControlService>>());
        services.AddSingleton(Substitute.For<IBatteryRulesPersistenceService>());
        services.AddSingleton(Substitute.For<IElectricityRatesReader>());
        IDeviceSettingsPersistenceService settings = Substitute.For<IDeviceSettingsPersistenceService>();
        settings.GetSettingsAsync().Returns(Task.FromResult<DeviceSettingsDto?>(new DeviceSettingsDto
        {
            Battery = minDischarge == null ? null : new BatterySettingsDto { MinDischargePercent = (int)minDischarge.Value },
        }));
        services.AddSingleton(settings);
        services.AddSingleton(Substitute.For<IGracefulShutdownService>());
        services.AddSingleton(Substitute.For<IVppEventSource>());
        services.AddSingleton(Substitute.For<IBatteryDecisionApiClient>());
        services.AddSingleton(Substitute.For<IAutoPlanService>());
        if (tuning != null)
        {
            services.AddSingleton(tuning);
        }

        services.AddSingleton(new WebSynchronisationConfiguration { HouseId = "TEST" });
        services.AddSingleton<FakeTimeProvider>();
        services.AddSingleton<TimeProvider>(provider => provider.GetRequiredService<FakeTimeProvider>());
        services.AddSingleton<BatteryControlService>();
        ServiceProvider provider = services.BuildServiceProvider();

        LastClock = provider.GetRequiredService<FakeTimeProvider>();
        LastClock.SetSpecificDateTime(Noon);
        IHomeBattery battery = provider.GetRequiredService<IHomeBattery>();
        battery.CurrentChargePercent.Returns(50.0);
        battery.GetHomeBatteryState().Returns(BatteryState.NormalTOU);
        battery.BatteryCapacitykWh.Returns(20.4);
        battery.MaximumExportRateW.Returns(3680);
        provider.GetRequiredService<ICarCharger>().ChargerCurrent.Returns(carCharging ? 16.0 : 0.0);
        IAutoPlanService plans = provider.GetRequiredService<IAutoPlanService>();
        plans.GetProjectionAsync(Arg.Any<AutoPlanRequest>(), Arg.Any<bool>()).Returns(projection);
        plans.LatestProjection.Returns(projection);
        IBatteryDecisionApiClient decisions = provider.GetRequiredService<IBatteryDecisionApiClient>();
        decisions.PostDecisionsAsync(Arg.Any<string>(), Arg.Any<List<BatteryDecisionDto>>()).Returns(true);
        decisions.PostPlanAsync(Arg.Any<string>(), Arg.Any<BatteryPlanDto>()).Returns(true);

        BatteryControlService sut = provider.GetRequiredService<BatteryControlService>();
        sut.MarkAsInitialized();
        sut.SetCurrentRules(new BatteryZoneRules { Rules = [.. rules] });
        return (sut, decisions, plans, battery);
    }

    private static BatteryZoneRule ManualZone(BatteryZoneAction action, int target, int from, int to) => new()
    {
        Id = "manual",
        StartTime = new TimeDefinition { Type = TimeDefinitionType.FixedTime, FixedTimeMinutes = from },
        EndTime = new TimeDefinition { Type = TimeDefinitionType.FixedTime, FixedTimeMinutes = to },
        Action = action,
        TargetPercent = target,
    };

    private static AutoProjection TwoHourProjection()
    {
        DateTimeOffset h = new(2026, 12, 2, 13, 0, 0, TimeSpan.Zero);
        return new AutoProjection(
            [SlotOf(h, 0.5), SlotOf(h.AddMinutes(30), 0.5), SlotOf(h.AddHours(1), 0.5, vpp: true), SlotOf(h.AddMinutes(90), 0.5, vpp: true)],
            new AutoPlan(
            [
                PlannedOf(h, 0.5, AutoAction.SelfUse, 10, 0.2, 0.3, 0, 0, 0, 3, "x"),
                PlannedOf(h.AddMinutes(30), 0.5, AutoAction.SelfUse, 9, 0.2, 0.3, 0, 0, 0, 3, "x"),
                PlannedOf(h.AddHours(1), 0.5, AutoAction.Export, 6, 0, 0.3, 0, 1.8, 0, -90, "VPP"),
                PlannedOf(h.AddMinutes(90), 0.5, AutoAction.Export, 3, 0, 0.3, 0, 1.8, 0, -90, "VPP"),
            ], -174),
            h);
    }

    [TestMethod]
    public async Task WithNoAutoZone_TheProjectionIsStillMade_AndPublished()
    {
        (BatteryControlService sut, IBatteryDecisionApiClient decisions, IAutoPlanService plans, _) = CreateController(TwoHourProjection(), false, 15,
            ManualZone(BatteryZoneAction.Import, 80, 60, 300));

        await sut.SetBatteryState("unit test");

        await plans.DidNotReceive().GetPlanAsync(Arg.Any<AutoPlanRequest>(), Arg.Any<bool>());
        await plans.Received(1).GetProjectionAsync(
            Arg.Is<AutoPlanRequest>(r => r.FloorPercent == 15 && r.SocPercent == 50 && r.CapacityKwh == 20.4 && !r.CarChargingNow), false);
        await decisions.Received().PostPlanAsync("TEST", Arg.Is<BatteryPlanDto>(p =>
            p.Slots.Count == 0 && p.Projection.Count == 2 && p.Projection[0].At == "2026-12-02T13:00:00.0000000Z"
            && p.Projection[0].Action == "selfUse" && !p.Projection[0].Vpp && p.Projection[0].SocPercent == 44.1
            && p.Projection[1].Action == "export" && p.Projection[1].Vpp && p.Projection[1].CostPence == -180));
    }

    [TestMethod]
    public async Task ThePlannedDispatchPrices_ArePublishedWithThePlan_EvenWithNoAutoZone()
    {
        DispatchPriceDto stretch = new() { Start = "2026-12-02T19:00:00.0000000Z", End = "2026-12-02T21:00:00.0000000Z", ImportPence = 7.6 };
        AutoProjection projection = TwoHourProjection() with { DispatchPrices = [stretch] };
        (BatteryControlService sut, IBatteryDecisionApiClient decisions, _, _) = CreateController(projection, false, 15,
            ManualZone(BatteryZoneAction.Import, 80, 60, 300));

        await sut.SetBatteryState("unit test");

        await decisions.Received().PostPlanAsync("TEST", Arg.Is<BatteryPlanDto>(p =>
            p.Slots.Count == 0 && p.DispatchPrices.Count == 1 && p.DispatchPrices[0].ImportPence == 7.6
            && p.DispatchPrices[0].Start == stretch.Start && p.DispatchPrices[0].End == stretch.End));
    }

    [TestMethod]
    public async Task ThePlan_NamesThePlaceTheWeatherWasFor_AndNeverItsCoordinates()
    {
        AutoProjection projection = TwoHourProjection() with
        {
            Sunlight = new SunlightFetch(new Dictionary<DateTime, double>(), new DateTimeOffset(2026, 12, 2, 12, 5, 0, TimeSpan.Zero), 52.37, 4.89)
        };
        (BatteryControlService sut, IBatteryDecisionApiClient decisions, _, _) = CreateController(projection, false, 15,
            ManualZone(BatteryZoneAction.Import, 80, 60, 300));

        await sut.SetBatteryState("unit test");

        await decisions.Received().PostPlanAsync("TEST", Arg.Is<BatteryPlanDto>(p =>
            p.Weather != null && p.Weather.Used && p.Weather.Place == "Amsterdam" && p.Weather.Area == null
            && !JsonSerializer.Serialize(p, (JsonSerializerOptions?)null).Contains("52.37")));
    }

    [TestMethod]
    public async Task WithNoWeatherBehindTheProjection_ThePlanSaysSo()
    {
        (BatteryControlService sut, IBatteryDecisionApiClient decisions, _, _) = CreateController(TwoHourProjection(), false, 15,
            ManualZone(BatteryZoneAction.Import, 80, 60, 300));

        await sut.SetBatteryState("unit test");

        await decisions.Received().PostPlanAsync("TEST", Arg.Is<BatteryPlanDto>(p =>
            p.Weather != null && !p.Weather.Used && p.Weather.Place == null && p.Weather.Area == null));
    }

    [TestMethod]
    public async Task WithNoPlannedDispatch_NoDispatchPricesArePublished()
    {
        (BatteryControlService sut, IBatteryDecisionApiClient decisions, _, _) = CreateController(TwoHourProjection(), false, 15,
            ManualZone(BatteryZoneAction.Import, 80, 60, 300));

        await sut.SetBatteryState("unit test");

        await decisions.Received().PostPlanAsync("TEST", Arg.Is<BatteryPlanDto>(p => p.Projection.Count == 2 && p.DispatchPrices.Count == 0));
    }

    [TestMethod]
    public async Task TheTuningStatus_IsPublishedWithThePlan_AndTheTuningIsRunOffTheControlPass()
    {
        ForecastTuningDto status = new() { Enabled = true, Tuned = true, UseFactor = 1.04, SolarSunnyFactor = 0.95, SolarDullFactor = 1.05, Days = 20 };
        IForecastTuning tuning = Substitute.For<IForecastTuning>();
        tuning.Status.Returns(status);
        (BatteryControlService sut, IBatteryDecisionApiClient decisions, IAutoPlanService plans, _) = CreateController(TwoHourProjection(), false, 15, tuning,
            [ManualZone(BatteryZoneAction.Import, 80, 60, 300)]);

        await sut.SetBatteryState("unit test");

        await decisions.Received().PostPlanAsync("TEST", Arg.Is<BatteryPlanDto>(p => p.Tuning == status));
        await tuning.Received().RunAsync(plans, Arg.Any<DateTimeOffset>());
    }

    [TestMethod]
    public async Task TheProjection_ReadsTheRulesAsTheyApplyAtEachTime()
    {
        (BatteryControlService sut, _, IAutoPlanService plans, _) = CreateController(TwoHourProjection(), false, null,
            ManualZone(BatteryZoneAction.Import, 80, 60, 300));

        await sut.SetBatteryState("unit test");

        // Noon is outside the zone (01:00-05:00), so self-use now; the same rule is a charge target at 03:00, on any day.
        await plans.Received(1).GetProjectionAsync(Arg.Is<AutoPlanRequest>(r =>
            r.RuleAt(new DateTime(2026, 12, 2, 12, 0, 0)) is SlotRule.SelfUseOnly
            && r.RuleAt(new DateTime(2026, 12, 5, 3, 0, 0)) is SlotRule.ChargeTo
            && r.FloorPercent == BatteryControlService.VppDefaultFloorPercent), Arg.Any<bool>());
    }

    [TestMethod]
    public async Task TheCarStartingOrStopping_ForcesANewProjection()
    {
        (BatteryControlService sut, _, IAutoPlanService plans, _) = CreateController(TwoHourProjection(), true, null);

        await sut.SetBatteryState("unit test");

        await plans.Received(1).GetProjectionAsync(Arg.Is<AutoPlanRequest>(r => r.CarChargingNow), true);
    }

    [TestMethod]
    public async Task WithoutAProjection_ThePlanIsPublishedAsBefore_WithNoProjectionPoints()
    {
        (BatteryControlService sut, IBatteryDecisionApiClient decisions, _, _) = CreateController(null, false, null);

        await sut.SetBatteryState("unit test");

        await decisions.DidNotReceive().PostPlanAsync(Arg.Any<string>(), Arg.Is<BatteryPlanDto>(p => p.Projection.Count > 0));
    }

    [TestMethod]
    public async Task TodaysPrediction_IsKeptOnce_WhateverHowManyPassesFollow()
    {
        (BatteryControlService sut, IBatteryDecisionApiClient decisions, _, _) = CreateController(TwoHourProjection(), false, null);
        decisions.PostForecastSnapshotAsync(Arg.Any<string>(), Arg.Any<ForecastSnapshotDto>()).Returns(true);

        await sut.SetBatteryState("unit test");
        await Task.Delay(200);
        await sut.SetBatteryState("unit test again");
        await Task.Delay(200);

        // The projection's hours are 13:00 and 14:00 UTC on the 2nd; the clock reads 12:10.
        await decisions.Received(1).PostForecastSnapshotAsync("TEST", Arg.Is<ForecastSnapshotDto>(s =>
            s.Date == "2026-12-02" && s.Points.Count == 2 && s.Points[0].At == "2026-12-02T13:00:00.0000000Z"
            && s.MadeAt == "2026-12-02T13:00:00.0000000Z"));
    }

    [TestMethod]
    public async Task AFailedUpload_IsTriedAgainAfterFiveMinutes_NotOnTheNextPass()
    {
        (BatteryControlService sut, IBatteryDecisionApiClient decisions, _, _) = CreateController(TwoHourProjection(), false, null);
        FakeTimeProvider clock = LastClock!;
        decisions.PostForecastSnapshotAsync(Arg.Any<string>(), Arg.Any<ForecastSnapshotDto>()).Returns(false);

        await sut.SetBatteryState("unit test");
        await Task.Delay(200);
        await sut.SetBatteryState("unit test again");
        await Task.Delay(200);
        await decisions.Received(1).PostForecastSnapshotAsync(Arg.Any<string>(), Arg.Any<ForecastSnapshotDto>());

        clock.SetSpecificDateTime(Noon.AddMinutes(6));
        await sut.SetBatteryState("unit test later");
        await Task.Delay(200);

        await decisions.Received(2).PostForecastSnapshotAsync(Arg.Any<string>(), Arg.Any<ForecastSnapshotDto>());
    }

    [TestMethod]
    public async Task WithoutAProjection_NothingIsKept()
    {
        (BatteryControlService sut, IBatteryDecisionApiClient decisions, _, _) = CreateController(null, false, null);

        await sut.SetBatteryState("unit test");
        await Task.Delay(100);

        await decisions.DidNotReceive().PostForecastSnapshotAsync(Arg.Any<string>(), Arg.Any<ForecastSnapshotDto>());
    }

    [TestMethod]
    public void TheProjection_SurvivesAJsonRoundTrip()
    {
        BatteryPlanDto plan = new() { Projection = ProjectionPoints.Hourly(TwoHourProjection(), 20.4) };

        string json = System.Text.Json.JsonSerializer.Serialize(plan, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        BatteryPlanDto? back = System.Text.Json.JsonSerializer.Deserialize<BatteryPlanDto>(json, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

        json.ShouldContain("\"projection\"");
        json.ShouldContain("\"socPercent\"");
        back!.Projection.Count.ShouldBe(2);
        back.Projection[1].Vpp.ShouldBeTrue();
        back.Projection[1].CostPence.ShouldBe(-180);
    }
}
