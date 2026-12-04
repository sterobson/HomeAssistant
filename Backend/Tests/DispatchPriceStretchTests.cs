using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared;
using HomeAssistant.Shared.Climate;
using HomeAssistant.Shared.Energy;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Tests;

/// <summary>
/// The stretches the plan prices at a planned smart charge's rate (2026-12-03), published for the battery page so its import line
/// can show the dip before the stored prices have it. On Intelligent Octopus Go the whole house is billed at the night rate while
/// the car charges.
/// </summary>
[TestClass]
public sealed class DispatchPriceStretchTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 2, 12, 10, 0, TimeSpan.Zero);

    private static readonly IReadOnlyDictionary<DateOnly, double?[]> NoPast = new Dictionary<DateOnly, double?[]>();
    private static readonly IReadOnlyDictionary<DateTime, double> NoHours = new Dictionary<DateTime, double>();

    private static DateTimeOffset At(int day, int hour, int minute = 0) => new(2026, 12, day, hour, minute, 0, TimeSpan.Zero);

    /// <summary>Intelligent Octopus Go: 7.6p from 23:30 to 05:30 UTC, 35.6p between.</summary>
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

    private static AutoPlanRequest Request(bool carNow = false) =>
        new(Noon, 50, AutoAction.SelfUse, 20, IogPrices(Noon, 2), [], _ => new SlotRule.Free(), carNow, 20.4, 3680, 5, 8);

    private static (List<AutoSlot> Slots, List<DispatchPriceDto> Stretches) Build(
        IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> dispatches, IReadOnlyList<ExpectedCarChargeDto>? expectedCar = null, bool carNow = false)
    {
        AutoPlanRequest request = Request(carNow);
        (List<AutoSlot> slots, _) = AutoPlanService.BuildSlotsWithCar(request, TimeZoneInfo.Utc, 2, NoPast, NoPast, NoHours, NoHours, dispatches, expectedCar);
        return (slots, DispatchPriceStretches.From(request, TimeZoneInfo.Utc, slots, dispatches));
    }

    [TestMethod]
    public void ADispatchInTheEvening_IsOneStretchAtTheCheapRate()
    {
        (_, List<DispatchPriceDto> stretches) = Build([(At(2, 19), At(2, 21))]);

        DispatchPriceDto stretch = stretches.ShouldHaveSingleItem();
        stretch.Start.ShouldBe(At(2, 19).UtcDateTime.ToString("O"));
        stretch.End.ShouldBe(At(2, 21).UtcDateTime.ToString("O"));
        stretch.ImportPence.ShouldBe(7.6);
    }

    [TestMethod]
    public void AHalfHourDispatch_IsAHalfHourStretch()
    {
        (_, List<DispatchPriceDto> stretches) = Build([(At(3, 10, 30), At(3, 11))]);

        DispatchPriceDto stretch = stretches.ShouldHaveSingleItem();
        stretch.Start.ShouldBe(At(3, 10, 30).UtcDateTime.ToString("O"));
        stretch.End.ShouldBe(At(3, 11).UtcDateTime.ToString("O"));
    }

    [TestMethod]
    public void ADispatchThatStartsPartWayIntoASlot_CoversTheSlot()
    {
        // 19:10 to 19:25 lies inside the 19:00 slot, which is billed at the cheap rate as a whole (as the plan prices it).
        (_, List<DispatchPriceDto> stretches) = Build([(At(2, 19, 10), At(2, 19, 25))]);

        DispatchPriceDto stretch = stretches.ShouldHaveSingleItem();
        stretch.Start.ShouldBe(At(2, 19).UtcDateTime.ToString("O"));
        stretch.End.ShouldBe(At(2, 19, 30).UtcDateTime.ToString("O"));
    }

    [TestMethod]
    public void TouchingDispatches_AreOneStretch_ApartOnesAreTwo()
    {
        (_, List<DispatchPriceDto> joined) = Build([(At(2, 19), At(2, 20)), (At(2, 20), At(2, 21))]);
        (_, List<DispatchPriceDto> apart) = Build([(At(2, 19), At(2, 20)), (At(2, 21), At(2, 22))]);

        joined.ShouldHaveSingleItem().End.ShouldBe(At(2, 21).UtcDateTime.ToString("O"));
        apart.Count.ShouldBe(2);
        apart[1].Start.ShouldBe(At(2, 21).UtcDateTime.ToString("O"));
    }

    [TestMethod]
    public void ADispatchInsideTheNightWindow_IsNoStretch_ItCostsTheSameAsWithout()
    {
        (_, List<DispatchPriceDto> stretches) = Build([(At(3, 1), At(3, 3))]);

        stretches.ShouldBeEmpty();
    }

    [TestMethod]
    public void ADispatchThatRunsOutOfTheNightWindow_IsOnlyTheStretchAfterIt()
    {
        // The window ends at 05:30: the stretch is from there to the end of the dispatch.
        (_, List<DispatchPriceDto> stretches) = Build([(At(3, 5), At(3, 6, 30))]);

        DispatchPriceDto stretch = stretches.ShouldHaveSingleItem();
        stretch.Start.ShouldBe(At(3, 5, 30).UtcDateTime.ToString("O"));
        stretch.End.ShouldBe(At(3, 6, 30).UtcDateTime.ToString("O"));
    }

    [TestMethod]
    public void AChargeAlreadyRunning_WithNoDispatch_IsNoStretch()
    {
        // A charge running with no dispatch is not Octopus's (since 2026-12-04): billed at the day rate, so no dip and no stretch.
        (List<AutoSlot> slots, List<DispatchPriceDto> stretches) = Build([], carNow: true);

        slots[0].CarCharging.ShouldBeTrue();
        slots[0].ImportPence.ShouldBe(35.6);
        stretches.ShouldBeEmpty();
    }

    [TestMethod]
    public void TheOwnersExpectedCarCharging_WithNoDispatch_IsNoStretch_ItKeepsTheSlotsOwnPrice()
    {
        ExpectedCarChargeDto window = new() { Id = "w", Days = Days.Everyday, Start = "19:00", End = "21:00" };

        (List<AutoSlot> slots, List<DispatchPriceDto> stretches) = Build([], [window]);

        slots.First(s => s.Start == At(2, 19)).CarCharging.ShouldBeTrue();
        slots.First(s => s.Start == At(2, 19)).ImportPence.ShouldBe(35.6);
        stretches.ShouldBeEmpty();
    }

    [TestMethod]
    public void NoDispatches_NoStretches()
    {
        Build([]).Stretches.ShouldBeEmpty();
    }

    [TestMethod]
    public void TheCostsAndTheStretches_ReadTheSamePrice()
    {
        // A dispatch that starts within 30 minutes of now (12:10): the plan counts it as cheap (since 2026-12-04, only such a one does).
        (List<AutoSlot> slots, List<DispatchPriceDto> stretches) = Build([(At(2, 12, 30), At(2, 14, 30))]);

        // Every slot the stretch covers is priced at the stretch's price, and the ones around it at the published rate, so the plan's
        // cost for the hour (which comes from those slots) and the line the page draws are the same figure.
        IEnumerable<AutoSlot> inside = slots.Where(s => s.Start >= At(2, 12, 30) && s.Start < At(2, 14, 30));
        inside.Count().ShouldBe(4);
        inside.ShouldAllBe(s => s.ImportPence == stretches[0].ImportPence);
        slots[0].ImportPence.ShouldBe(35.6);
        slots.Single(s => s.Start == At(2, 14, 30)).ImportPence.ShouldBe(35.6);
    }

    [TestMethod]
    public void ADispatchFurtherOffThanThirtyMinutes_IsAStretchOnThePage_ButTheSlotsKeepTheirOwnPrice()
    {
        (List<AutoSlot> slots, List<DispatchPriceDto> stretches) = Build([(At(2, 19), At(2, 21))]);

        // The page shows what Octopus has planned; the plan does not count on it (it re-plans every half hour).
        stretches.ShouldHaveSingleItem().ImportPence.ShouldBe(7.6);
        slots.Where(s => s.Start >= At(2, 19) && s.Start < At(2, 21)).ShouldAllBe(s => s.ImportPence == 35.6 && s.CarCharging);
    }

    [TestMethod]
    public void ThePlansCostInsideAStretch_IsTheHousesImportAtTheStretchsPrice()
    {
        (List<AutoSlot> slots, List<DispatchPriceDto> stretches) = Build([(At(2, 12, 30), At(2, 14, 30))]);

        // The battery is held while the car charges, so the house imports through the stretch: that import is billed at the dispatch
        // rate the page draws, not the 35.6p the stored line still shows.
        AutoBattery battery = new(20.4, 4.08, 5, 8, 3.68);
        AutoPlan plan = AutoPlanner.Plan(slots, battery, 10);

        List<PlannedSlot> inside = [.. plan.Slots.Where(s => s.Start >= At(2, 12, 30) && s.Start < At(2, 14, 30))];
        inside.Count.ShouldBe(4);
        inside.ShouldAllBe(s => s.ImportKwh > 0);
        foreach (PlannedSlot slot in inside)
        {
            slot.CostPence.ShouldBe(slot.ImportKwh * stretches[0].ImportPence - slot.ExportKwh * 12, 1e-6);
        }
    }

    [TestMethod]
    public void TheStretches_SurviveAJsonRoundTrip()
    {
        BatteryPlanDto plan = new() { DispatchPrices = [new DispatchPriceDto { Start = "2026-12-02T19:00:00.0000000Z", End = "2026-12-02T21:00:00.0000000Z", ImportPence = 7.6 }] };

        System.Text.Json.JsonSerializerOptions options = new(System.Text.Json.JsonSerializerDefaults.Web);
        string json = System.Text.Json.JsonSerializer.Serialize(plan, options);
        BatteryPlanDto? back = System.Text.Json.JsonSerializer.Deserialize<BatteryPlanDto>(json, options);

        json.ShouldContain("\"dispatchPrices\"");
        json.ShouldContain("\"importPence\":7.6");
        back!.DispatchPrices.ShouldHaveSingleItem().End.ShouldBe("2026-12-02T21:00:00.0000000Z");
    }
}
