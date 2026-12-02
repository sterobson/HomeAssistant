using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Vpp;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Tests;

/// <summary>
/// The owner asked (2026-12-02) whether the 7-day projection prices the days after Octopus's published rates with the
/// daily tariff pattern. It does: these tests pin that for the real shape of the planner's price list (yesterday, today
/// and, once published, tomorrow, as <c>BatteryControlService.BuildPricePoints</c> makes them), through the slots and
/// through the plan itself. (The page, not the planner, was what lacked the pattern: see <c>assumedPricing.test.js</c>.)
/// </summary>
[TestClass]
public sealed class ProjectionTariffPatternTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 2, 12, 10, 0, TimeSpan.Zero);
    private static readonly IReadOnlyDictionary<DateOnly, double?[]> NoPast = new Dictionary<DateOnly, double?[]>();
    private static readonly IReadOnlyDictionary<DateTime, double> NoHours = new Dictionary<DateTime, double>();

    private const double Cheap = 7.6;
    private const double Peak = 35.6;

    /// <summary>Intelligent Octopus Go for the given UTC days: 7.6p from midnight to 05:30 and from 23:30, 35.6p between.</summary>
    private static List<PricePoint> Iog(DateTimeOffset firstDay, int days)
    {
        List<PricePoint> prices = [];
        for (int d = 0; d < days; d++)
        {
            DateTimeOffset day = new DateTimeOffset(firstDay.Year, firstDay.Month, firstDay.Day, 0, 0, 0, TimeSpan.Zero).AddDays(d);
            prices.Add(new PricePoint(day, Cheap, 12));
            prices.Add(new PricePoint(day.AddHours(5.5), Peak, 12));
            prices.Add(new PricePoint(day.AddHours(23.5), Cheap, 12));
        }

        return prices;
    }

    private static List<AutoSlot> Slots(IReadOnlyList<PricePoint> prices)
    {
        AutoPlanRequest request = new(Noon, 50, AutoAction.SelfUse, 20, prices, [], _ => new SlotRule.Free(), false, 20.4, 3680, 5, 8);
        return AutoPlanService.BuildSlots(request, TimeZoneInfo.Utc, AutoPlanService.ProjectionDays, NoPast, NoPast, NoHours, NoHours, []);
    }

    private static bool IsCheapTime(DateTimeOffset at) => at.TimeOfDay < TimeSpan.FromHours(5.5) || at.TimeOfDay >= TimeSpan.FromHours(23.5);

    /// <summary>Yesterday, today and tomorrow, as the controller's cached slots give the planner; or without tomorrow.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void EveryProjectedDay_IsPricedWithTheDailyPattern_NeverFlatOrZero(bool tomorrowPublished)
    {
        List<PricePoint> prices = Iog(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), tomorrowPublished ? 3 : 2);

        List<AutoSlot> slots = Slots(prices);

        slots.Select(s => s.Start.Date).Distinct().Count().ShouldBe(AutoPlanService.ProjectionDays);
        foreach (AutoSlot slot in slots)
        {
            slot.ImportPence.ShouldBe(IsCheapTime(slot.Start) ? Cheap : Peak, $"at {slot.Start:u}");
            slot.ExportPence.ShouldBe(12, $"at {slot.Start:u}");
        }

        // The days after the published ones (3 December onwards, 2 onwards without tomorrow) have both rates, every day.
        foreach (IGrouping<DateTime, AutoSlot> day in slots.GroupBy(s => s.Start.Date).Where(g => g.Key >= new DateTime(2026, 12, 4)))
        {
            day.Select(s => s.ImportPence).Distinct().OrderBy(p => p).ToList().ShouldBe(new List<double> { Cheap, Peak }, $"on {day.Key:yyyy-MM-dd}");
        }
    }

    [TestMethod]
    public void ThePlan_BuysTheCheapWindowEveryDay_AndNeverChargesAtThePeak()
    {
        List<AutoSlot> slots = Slots(Iog(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), 3));
        AutoBattery battery = new(20.4, 20.4 * 0.2, 5, 8, 3.68);

        AutoPlan plan = AutoPlanner.Plan(slots, battery, 10.2, AutoAction.SelfUse, TimeZoneInfo.Utc);

        // Days 3 to 8 (4 to 9 December): the battery is charged in the cheap window, and no charge slot is at the peak rate.
        foreach (IGrouping<DateTime, (PlannedSlot Planned, AutoSlot Slot)> day in plan.Slots.Zip(slots, (p, s) => (Planned: p, Slot: s))
                     .GroupBy(x => x.Planned.Start.Date).Where(g => g.Key >= new DateTime(2026, 12, 4)))
        {
            day.Count(x => x.Planned.Action == AutoAction.Charge && x.Slot.ImportPence == Cheap).ShouldBeGreaterThan(0, $"on {day.Key:yyyy-MM-dd}");
            day.Count(x => x.Planned.Action == AutoAction.Charge && x.Slot.ImportPence == Peak).ShouldBe(0, $"on {day.Key:yyyy-MM-dd}");

            // What is bought is mostly bought cheap, not spread flat across the day.
            double cheapKwh = day.Where(x => x.Slot.ImportPence == Cheap).Sum(x => x.Planned.ImportKwh);
            double peakKwh = day.Where(x => x.Slot.ImportPence == Peak).Sum(x => x.Planned.ImportKwh);
            cheapKwh.ShouldBeGreaterThan(peakKwh, $"on {day.Key:yyyy-MM-dd}");
        }
    }

    [TestMethod]
    public void ARateOverrideOnToday_IsNotRepeatedOnTheFutureDays_WhenTomorrowIsPublished()
    {
        // The controller overlays the live rate on today (a dispatch at 7.6p at 10:30). Tomorrow's published rates are the last
        // day known, so the days beyond repeat tomorrow's, not today's override.
        List<PricePoint> prices = Iog(new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero), 2);
        prices.Add(new PricePoint(new DateTimeOffset(2026, 12, 2, 10, 30, 0, TimeSpan.Zero), Cheap, 12));
        prices.Add(new PricePoint(new DateTimeOffset(2026, 12, 2, 11, 0, 0, TimeSpan.Zero), Peak, 12));

        AutoPlanService.PriceAt(prices.OrderBy(p => p.At).ToList(), new DateTimeOffset(2026, 12, 6, 10, 45, 0, TimeSpan.Zero), TimeZoneInfo.Utc)
            .Import.ShouldBe(Peak);
    }
}
