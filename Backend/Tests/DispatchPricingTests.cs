using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Vpp;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Tests;

/// <summary>
/// 2026-12-04: a running car charge is not an Octopus dispatch (so it is not priced at the cheap rate), and a planned dispatch counts as
/// cheap only once it is under way or starts within 30 minutes (Octopus moved every daytime window it announced that day, and the plan
/// had force-exported the battery at 12p to buy back in them).
/// </summary>
[TestClass]
public sealed class DispatchPricingTests
{
    private static readonly DateTimeOffset HalfPastOne = new(2026, 12, 4, 13, 30, 0, TimeSpan.Zero);

    private static readonly IReadOnlyDictionary<DateOnly, double?[]> NoPast = new Dictionary<DateOnly, double?[]>();
    private static readonly IReadOnlyDictionary<DateTime, double> NoHours = new Dictionary<DateTime, double>();

    private static readonly AutoBattery Battery = new(20.4, 4.08, 5, 8, 3.68);

    private static DateTimeOffset At(int hour, int minute = 0, int day = 4) => new(2026, 12, day, hour, minute, 0, TimeSpan.Zero);

    /// <summary>Intelligent Octopus Go: 7.6p from 23:30 to 05:30 UTC, 35.6p between, export 12p.</summary>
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

    private static AutoPlanRequest Request(bool carNow = false, double soc = 60, bool carAbsorbsExport = false) =>
        new(HalfPastOne, soc, AutoAction.SelfUse, 20, IogPrices(HalfPastOne, 2), [], _ => new SlotRule.Free(), carNow, 20.4, 3680, 5, 8,
            CarAbsorbsExport: carAbsorbsExport);

    private static List<AutoSlot> Slots(AutoPlanRequest request, IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> dispatches) =>
        AutoPlanService.BuildSlots(request, TimeZoneInfo.Utc, 2, NoPast, NoPast, NoHours, NoHours, dispatches);

    private static AutoPlan Plan(AutoPlanRequest request, List<AutoSlot> slots) =>
        AutoPlanner.Plan(slots, Battery, request.CapacityKwh * request.SocPercent / 100, request.CurrentAction, TimeZoneInfo.Utc);

    // ----- Fix 1: a running charge is not a dispatch -----

    [TestMethod]
    public void ARunningCharge_WithNoDispatch_KeepsTheDayRate_ButStillHoldsTheBattery()
    {
        List<AutoSlot> slots = Slots(Request(carNow: true), []);

        slots[0].CarCharging.ShouldBeTrue();
        slots[0].ImportPence.ShouldBe(35.6);
        slots[0].OctopusDispatch.ShouldBeFalse();
        slots[1].CarCharging.ShouldBeFalse();
    }

    [TestMethod]
    public void ARunningCharge_WithADispatchCoveringNow_IsAtTheCheapRate()
    {
        List<AutoSlot> slots = Slots(Request(carNow: true), [(At(13, 0), At(14, 30))]);

        slots[0].CarCharging.ShouldBeTrue();
        slots[0].ImportPence.ShouldBe(7.6);
        slots[0].OctopusDispatch.ShouldBeTrue();
        slots[1].ImportPence.ShouldBe(7.6);
    }

    [TestMethod]
    public void ARunningCharge_AtTheCheapRateAlready_IsStillAtThatRate()
    {
        // The live rate is the cheap one (the night window): nothing lowers it and nothing raises it.
        AutoPlanRequest night = Request(carNow: true) with { Now = At(1, 10), Prices = IogPrices(At(0), 2) };
        List<AutoSlot> slots = Slots(night, []);

        slots[0].CarCharging.ShouldBeTrue();
        slots[0].ImportPence.ShouldBe(7.6);
    }

    [TestMethod]
    public void ARunningCharge_WithNoDispatch_IsNeverAnOctopusChargeInThePlansReason()
    {
        // At the (true) 35.6p the plan holds, and says the car, not Octopus.
        AutoPlanRequest request = Request(carNow: true);
        AutoPlan plan = Plan(request, Slots(request, [(At(15, 30), At(18))]));

        plan.First!.Action.ShouldBe(AutoAction.Hold);
        plan.First.Reason.ShouldNotContain("Octopus");
    }

    [TestMethod]
    public void TheReason_NamesOctopus_OnlyWhereADispatchCoversTheSlot()
    {
        AutoPlanRequest request = Request(carNow: true, soc: 21);
        List<AutoSlot> slots = Slots(request, [(At(13, 0), At(14, 0))]);
        AutoPlan plan = Plan(request, slots);

        // A dispatch under way: charging at the cheap rate is Octopus's.
        plan.First!.Action.ShouldBe(AutoAction.Charge);
        plan.First.Reason.ShouldContain("while Octopus charges the car");
    }

    // ----- Fix 4: a planned dispatch is cheap only once it has started or is within 30 minutes -----

    [TestMethod]
    public void ADispatchTwoHoursAway_IsNotPricedCheap_ButStillHoldsTheBattery()
    {
        List<AutoSlot> slots = Slots(Request(), [(At(15, 30), At(18))]);

        AutoSlot dispatchSlot = slots.Single(s => s.Start == At(15, 30));
        dispatchSlot.ImportPence.ShouldBe(35.6);
        dispatchSlot.CarCharging.ShouldBeTrue();
        dispatchSlot.OctopusDispatch.ShouldBeTrue();
    }

    [TestMethod]
    public void ADispatchStartingWithinHalfAnHour_IsPricedCheap()
    {
        List<AutoSlot> slots = Slots(Request(), [(At(13, 50), At(15, 30))]);

        slots.Single(s => s.Start == At(13, 30)).ImportPence.ShouldBe(7.6);
        slots.Single(s => s.Start == At(14, 0)).ImportPence.ShouldBe(7.6);
        slots.Single(s => s.Start == At(15, 0)).ImportPence.ShouldBe(7.6);
        slots.Single(s => s.Start == At(15, 30)).ImportPence.ShouldBe(35.6);
    }

    [TestMethod]
    public void ADispatchStartingJustOverHalfAnHourAway_IsNot()
    {
        List<AutoSlot> slots = Slots(Request(), [(At(14, 1), At(15, 0))]);

        slots.Single(s => s.Start == At(14, 0)).ImportPence.ShouldBe(35.6);
    }

    [TestMethod]
    public void ADispatchUnderWay_IsCheapThroughoutItsWindow()
    {
        AutoPlanRequest request = Request() with { Now = At(15, 35) };
        List<AutoSlot> slots = Slots(request, [(At(15, 30), At(18))]);

        slots.Where(s => s.Start >= At(15, 30) && s.Start < At(18)).ShouldAllBe(s => s.ImportPence == 7.6);
        slots.Single(s => s.Start == At(18)).ImportPence.ShouldBe(35.6);
    }

    [TestMethod]
    public void WithADispatchAt1530_ThePlanDoesNotExportBeforeItToBuyBack()
    {
        // The 2026-12-04 plan: 35.6p day, 12p export, 7.6p "from 15:30": it exported now, "it can be bought back at 7.6p".
        AutoPlanRequest request = Request(soc: 70);
        AutoPlan plan = Plan(request, Slots(request, [(At(15, 30), At(18))]));

        plan.Slots.Where(s => s.Start < At(15, 30)).ShouldAllBe(s => s.Action != AutoAction.Export);
        plan.Slots.Where(s => s.Start < At(15, 30)).ShouldAllBe(s => s.ExportKwh < 0.01);
    }

    [TestMethod]
    public void TheSameDispatch_StartingAt1350_IsPricedCheap_AndThePlanMayCountOnIt()
    {
        AutoPlanRequest request = Request(soc: 70);
        List<AutoSlot> slots = Slots(request, [(At(13, 50), At(18))]);

        slots.Where(s => s.Start >= At(13, 30) && s.Start < At(18)).ShouldAllBe(s => s.ImportPence == 7.6);
        AutoPlan plan = Plan(request, slots);
        plan.Slots.Where(s => s.Start >= At(13, 50) && s.Start < At(18)).ShouldAllBe(s => s.Action != AutoAction.Export);
    }

    [TestMethod]
    public void TheEveningExportAgainstTheNightWindow_StillHappens_WithADispatchFarAway()
    {
        // The night window is in the published rates, not a dispatch: the owner's 12p evening export against 7.6p overnight stands.
        AutoPlanRequest request = Request(soc: 90);
        AutoPlan plan = Plan(request, Slots(request, [(At(15, 30), At(18))]));
        AutoPlan without = Plan(request, Slots(request, []));

        without.Slots.Any(s => s.Action == AutoAction.Export && s.Start >= At(17) && s.Start < At(23, 30)).ShouldBeTrue();
        plan.Slots.Any(s => s.Action == AutoAction.Export && s.Start >= At(18) && s.Start < At(23, 30)).ShouldBeTrue();
    }

    [TestMethod]
    public void ThePageStillShowsAFarDispatchAtTheCheapRate()
    {
        AutoPlanRequest request = Request();
        IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> dispatches = [(At(15, 30), At(18))];
        List<AutoSlot> slots = Slots(request, dispatches);

        List<HomeAssistant.Shared.Energy.DispatchPriceDto> stretches = DispatchPriceStretches.From(request, TimeZoneInfo.Utc, slots, dispatches);

        HomeAssistant.Shared.Energy.DispatchPriceDto stretch = stretches.ShouldHaveSingleItem();
        stretch.ImportPence.ShouldBe(7.6);
        stretch.Start.ShouldBe(At(15, 30).UtcDateTime.ToString("O"));
    }
}
