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
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Concurrency;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Tests;

/// <summary>
/// The owner's usage boosts (2026-12-02): "I'll be using 4 kWh between 16:00 and 18:00". Extra use added to the slots it
/// covers, in the Auto plan and the 7-day projection alike, counted as house draw by the VPP planner, and ignored once over.
/// </summary>
[TestClass]
public sealed class UsageBoostTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 2, 12, 10, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset FourPm = new(2026, 12, 2, 16, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset SixPm = new(2026, 12, 2, 18, 0, 0, TimeSpan.Zero);

    private static readonly IReadOnlyDictionary<DateOnly, double?[]> NoPast = new Dictionary<DateOnly, double?[]>();
    private static readonly IReadOnlyDictionary<DateTime, double> NoHours = new Dictionary<DateTime, double>();

    private static UsageBoost FourKwhFourToSix => new(FourPm, SixPm, 4);

    /// <summary>Intelligent Octopus Go in winter: 7.6p from 23:30 to 05:30 UTC, 35.6p between, export 12p.</summary>
    private static List<PricePoint> IogPrices(DateTimeOffset from, int days, double exportPence = 12)
    {
        List<PricePoint> prices = [];
        for (int d = 0; d < days; d++)
        {
            DateTimeOffset day = new DateTimeOffset(from.Year, from.Month, from.Day, 0, 0, 0, TimeSpan.Zero).AddDays(d);
            prices.Add(new PricePoint(day, 7.6, exportPence));
            prices.Add(new PricePoint(day.AddHours(5.5), 35.6, exportPence));
            prices.Add(new PricePoint(day.AddHours(23.5), 7.6, exportPence));
        }

        return prices;
    }

    private static AutoPlanRequest Request(DateTimeOffset now, double soc = 50, double exportPence = 12) =>
        new(now, soc, AutoAction.SelfUse, 20, IogPrices(now, 2, exportPence), [], _ => new SlotRule.Free(), false, 20.4, 3680, 5, 8);

    private static List<AutoSlot> Build(DateTimeOffset now, IReadOnlyList<UsageBoost>? boosts, int days = 2, double soc = 50,
        IReadOnlyDictionary<DateOnly, double?[]>? pastUse = null, double exportPence = 12) =>
        AutoPlanService.BuildSlots(Request(now, soc, exportPence), TimeZoneInfo.Utc, days, NoPast, pastUse ?? NoPast, NoHours, NoHours, [], null, boosts);

    /// <summary>A quiet house, 0.15 kWh an hour for the past week, so the day's peak use is well within the battery and a boost makes the difference.</summary>
    private static readonly IReadOnlyDictionary<DateOnly, double?[]> QuietWeek = Enumerable.Range(1, 8)
        .ToDictionary(k => DateOnly.FromDateTime(new DateTime(2026, 12, 2)).AddDays(-k), _ => Enumerable.Repeat<double?>(0.15, 24).ToArray());

    private static UsageBoostDto Dto(string start, string end, double kwh) => new() { Id = Guid.NewGuid().ToString(), Start = start, End = end, Kwh = kwh };

    // ----- Reading and adding up -----

    [TestMethod]
    public void ABoostIsSpreadEvenly_AndAPartWayThroughOneHasOnlyItsRemainingShare()
    {
        UsageBoost boost = FourKwhFourToSix;

        boost.KwhBetween(FourPm, SixPm).ShouldBe(4, 1e-9);
        boost.KwhBetween(FourPm, FourPm.AddMinutes(30)).ShouldBe(1, 1e-9);
        // From 17:10 there are 50 of the 120 minutes left.
        boost.KwhBetween(FourPm.AddMinutes(70), SixPm).ShouldBe(4 * 50.0 / 120, 1e-9);
        boost.KwhBetween(FourPm.AddHours(-3), FourPm).ShouldBe(0);
        boost.KwhBetween(SixPm, SixPm.AddHours(3)).ShouldBe(0);
        boost.HasEndedAt(SixPm).ShouldBeTrue();
        boost.HasEndedAt(SixPm.AddTicks(-1)).ShouldBeFalse();
    }

    [TestMethod]
    public void CurrentBoosts_LeaveOutThoseThatHaveEnded_AndThoseThatCannotBeRead()
    {
        List<UsageBoostDto> dtos =
        [
            Dto("2026-12-02T16:00:00.0000000Z", "2026-12-02T18:00:00.0000000Z", 4),
            Dto("2026-12-02T08:00:00.0000000Z", "2026-12-02T10:00:00.0000000Z", 3),   // ended
            Dto("2026-12-02T09:00:00.0000000Z", "2026-12-02T14:00:00.0000000Z", 5),   // under way
            Dto("not a time", "2026-12-02T18:00:00.0000000Z", 1),
            Dto("2026-12-02T18:00:00.0000000Z", "2026-12-02T17:00:00.0000000Z", 1),   // ends before it starts
            Dto("2026-12-02T20:00:00.0000000Z", "2026-12-02T21:00:00.0000000Z", 0),   // no energy
            Dto("2026-12-02T20:00:00.0000000Z", "2026-12-02T21:00:00.0000000Z", -2),
        ];

        List<UsageBoost> current = UsageBoosts.Current(dtos, Noon);

        current.Select(b => b.Kwh).ShouldBe([5, 4]);
        UsageBoosts.Current(null, Noon).ShouldBeEmpty();
        UsageBoosts.Current([], Noon).ShouldBeEmpty();
    }

    [TestMethod]
    public void ATimeWithAnOffset_IsTheSameInstant()
    {
        List<UsageBoost> current = UsageBoosts.Current([Dto("2027-07-01T17:00:00+01:00", "2027-07-01T19:00:00+01:00", 2)], new DateTimeOffset(2027, 7, 1, 12, 0, 0, TimeSpan.Zero));

        current.Single().Start.ShouldBe(new DateTimeOffset(2027, 7, 1, 16, 0, 0, TimeSpan.Zero));
        current.Single().End.ShouldBe(new DateTimeOffset(2027, 7, 1, 18, 0, 0, TimeSpan.Zero));
    }

    // ----- In the slots -----

    [TestMethod]
    public void ABoost_RaisesTheLoadInExactlyTheSlotsItCovers_AndNowhereElse()
    {
        List<AutoSlot> without = Build(Noon, null);
        List<AutoSlot> with = Build(Noon, [FourKwhFourToSix]);

        with.Count.ShouldBe(without.Count);
        with.Sum(s => s.BoostKwh).ShouldBe(4, 1e-9);
        for (int i = 0; i < with.Count; i++)
        {
            bool covered = with[i].Start >= FourPm && with[i].Start < SixPm;
            with[i].BoostKwh.ShouldBe(covered ? 1 : 0, 1e-9);
            with[i].BoostTotalKwh.ShouldBe(covered ? 4 : 0);
            // The planner multiplies use by its margin, so what it sees is exactly the boost on top.
            (with[i].LoadKwh - without[i].LoadKwh).ShouldBe(with[i].BoostKwh / AutoPlanner.LoadMargin, 1e-9);
            (with[i].LoadKwh * AutoPlanner.LoadMargin - without[i].LoadKwh * AutoPlanner.LoadMargin).ShouldBe(covered ? 1 : 0, 1e-9);
            with[i].ImportPence.ShouldBe(without[i].ImportPence);
            with[i].SolarKwh.ShouldBe(without[i].SolarKwh);
            with[i].CarCharging.ShouldBe(without[i].CarCharging);
        }
    }

    [TestMethod]
    public void ABoostAlreadyPartWayThrough_CountsOnlyWhatIsLeftOfIt()
    {
        DateTimeOffset now = new(2026, 12, 2, 17, 10, 0, TimeSpan.Zero);

        List<AutoSlot> slots = Build(now, [FourKwhFourToSix]);

        // 50 of the 120 minutes remain: 17:10 to 17:30 in the first slot, then 17:30 to 18:00.
        slots[0].BoostKwh.ShouldBe(4 * 20.0 / 120, 1e-9);
        slots[1].BoostKwh.ShouldBe(1, 1e-9);
        slots.Sum(s => s.BoostKwh).ShouldBe(4 * 50.0 / 120, 1e-9);
        slots.Count(s => s.BoostKwh > 0).ShouldBe(2);
    }

    [TestMethod]
    public void ABoostThatHasEnded_AddsNothing_AndSeveralAddUp()
    {
        UsageBoost over = new(Noon.AddHours(-5), Noon.AddHours(-1), 6);

        Build(Noon, [over]).Sum(s => s.BoostKwh).ShouldBe(0);
        List<AutoSlot> plain = Build(Noon, null);
        Build(Noon, [over]).Select(s => s.LoadKwh).ShouldBe(plain.Select(s => s.LoadKwh));

        // Two overlapping boosts: their energy adds, and the reason names both.
        List<AutoSlot> two = Build(Noon, [FourKwhFourToSix, new UsageBoost(FourPm, FourPm.AddHours(1), 1)]);
        two.Sum(s => s.BoostKwh).ShouldBe(5, 1e-9);
        two.First(s => s.Start == FourPm).BoostKwh.ShouldBe(1 + 0.5, 1e-9);
        two.First(s => s.Start == FourPm).BoostTotalKwh.ShouldBe(5);
    }

    [TestMethod]
    public void WithNoBoosts_BuildSlotsIsExactlyWhatItWas()
    {
        Build(Noon, []).ShouldBe(Build(Noon, null));
    }

    [TestMethod]
    public void TheHourlyPoints_CarryTheBoost_InsideTheUse()
    {
        List<AutoSlot> slots = Build(Noon, [FourKwhFourToSix]);
        AutoPlan plan = AutoPlanner.Plan(slots, new AutoBattery(20.4, 4.08, 5, 8, 3.68), 10.2);
        AutoProjection projection = new(slots, plan, Noon);

        List<BatteryProjectionPointDto> points = ProjectionPoints.Hourly(projection, 20.4);

        points.Sum(p => p.BoostKwh).ShouldBe(4, 0.01);
        points.Single(p => p.At == "2026-12-02T16:00:00.0000000Z").BoostKwh.ShouldBe(2, 1e-9);
        points.Single(p => p.At == "2026-12-02T17:00:00.0000000Z").BoostKwh.ShouldBe(2, 1e-9);
        points.Single(p => p.At == "2026-12-02T17:00:00.0000000Z").LoadKwh.ShouldBeGreaterThan(2);
        points.Single(p => p.At == "2026-12-02T18:00:00.0000000Z").BoostKwh.ShouldBe(0);
    }

    // ----- In the plan -----

    /// <summary>The cheap overnight import before the day's peak (export pays 5p, under the 7.6p night rate, so there is no point buying to sell): how much the plan buys, and how full it is when the peak starts.</summary>
    private static (double CheapImportKwh, double SocAtPeak, AutoPlan Plan) PlanOvernight(IReadOnlyList<UsageBoost>? boosts)
    {
        // Just after the cheap window opens on the 2nd; the peak (35.6p) begins at 05:30 on the 3rd.
        DateTimeOffset now = new(2026, 12, 2, 23, 40, 0, TimeSpan.Zero);
        List<AutoSlot> slots = Build(now, boosts, soc: 30, pastUse: QuietWeek, exportPence: 5);
        AutoBattery battery = new(20.4, 4.08, 5, 8, 3.68);
        AutoPlan plan = AutoPlanner.Plan(slots, battery, 20.4 * 0.30, AutoAction.SelfUse, TimeZoneInfo.Utc);

        DateTimeOffset peak = new(2026, 12, 3, 5, 30, 0, TimeSpan.Zero);
        double cheapImport = plan.Slots.Where(s => s.Start < peak).Sum(s => s.ImportKwh);
        double socAtPeak = plan.Slots.Last(s => s.Start < peak).SocEndKwh;
        return (cheapImport, socAtPeak, plan);
    }

    [TestMethod]
    public void ABoostBeforeAPeak_MakesThePlanBuyCharge_ItOtherwiseWouldNot()
    {
        UsageBoost boost = new(new DateTimeOffset(2026, 12, 3, 16, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 3, 18, 0, 0, TimeSpan.Zero), 6);

        (double plainImport, double plainSoc, _) = PlanOvernight(null);
        (double boostImport, double boostSoc, AutoPlan plan) = PlanOvernight([boost]);

        // The 6 kWh would otherwise be bought at 35.6p at tea time; the plan buys it overnight at 7.6p instead.
        boostImport.ShouldBeGreaterThan(plainImport + 1);
        boostSoc.ShouldBeGreaterThan(plainSoc);
        plan.Slots.First(s => s.Start >= new DateTimeOffset(2026, 12, 3, 16, 0, 0, TimeSpan.Zero)).LoadKwh.ShouldBeGreaterThan(1.5);
    }

    [TestMethod]
    public void TheReasonForChargingForABoost_NamesTheBoostAndItsTime()
    {
        UsageBoost boost = new(new DateTimeOffset(2026, 12, 3, 16, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 3, 18, 0, 0, TimeSpan.Zero), 6);

        (_, _, AutoPlan plan) = PlanOvernight([boost]);

        PlannedSlot charging = plan.Slots.First(s => s.Action == AutoAction.Charge);
        charging.Reason.ShouldBe("Charging at 7.6p for your 6 kWh of planned usage at 16:00, when power costs 35.6p");
        PlanOvernight(null).Plan.Slots.Where(s => s.Action == AutoAction.Charge).ShouldAllBe(s => !s.Reason.Contains("planned usage"));
    }

    private static readonly DateTimeOffset FourPmOnThe3rd = new(2026, 12, 3, 16, 0, 0, TimeSpan.Zero);

    private static string ChargeReason(params UsageBoost[] boosts) =>
        PlanOvernight(boosts).Plan.Slots.First(s => s.Action == AutoAction.Charge).Reason;

    [TestMethod]
    public void ANamedPlannedUsage_IsNamedInTheReason_WithItsSizeAfterTheTime()
    {
        ChargeReason(new UsageBoost(FourPmOnThe3rd, FourPmOnThe3rd.AddHours(2), 6, "Oven"))
            .ShouldBe("Charging at 7.6p for Oven at 16:00 (6 kWh), when power costs 35.6p");
        ChargeReason(new UsageBoost(FourPmOnThe3rd, FourPmOnThe3rd.AddHours(2), 2.5, "Oven"))
            .ShouldBe("Charging at 7.6p for Oven at 16:00 (2.5 kWh), when power costs 35.6p");
    }

    [TestMethod]
    public void AnUnnamedPlannedUsage_IsCalledPlannedUsage_AndANameOfSpacesIsNone()
    {
        ChargeReason(new UsageBoost(FourPmOnThe3rd, FourPmOnThe3rd.AddHours(2), 2.5))
            .ShouldBe("Charging at 7.6p for your 2.5 kWh of planned usage at 16:00, when power costs 35.6p");
        // Through the settings reader, a name of white space is none, so the same words.
        UsageBoostDto blank = Dto("2026-12-03T16:00:00Z", "2026-12-03T18:00:00Z", 6);
        blank.Name = "   ";
        ChargeReason(UsageBoosts.Current([blank], Noon).ToArray())
            .ShouldBe("Charging at 7.6p for your 6 kWh of planned usage at 16:00, when power costs 35.6p");
    }

    [TestMethod]
    public void SeveralPlannedUsagesAtOnce_AreNamedTogether_AndStayReadable()
    {
        DateTimeOffset end = FourPmOnThe3rd.AddHours(2);

        // Two named: both names, the sum.
        ChargeReason(new UsageBoost(FourPmOnThe3rd, end, 6, "Oven"), new UsageBoost(FourPmOnThe3rd, end, 2, "Kettle"))
            .ShouldBe("Charging at 7.6p for Kettle and Oven at 16:00 (8 kWh), when power costs 35.6p");
        // Three named.
        ChargeReason(new UsageBoost(FourPmOnThe3rd, end, 3, "Oven"), new UsageBoost(FourPmOnThe3rd, end, 2, "Kettle"), new UsageBoost(FourPmOnThe3rd, end, 1, "Iron"))
            .ShouldBe("Charging at 7.6p for Iron, Kettle and Oven at 16:00 (6 kWh), when power costs 35.6p");
        // Five named: the first two and a count.
        ChargeReason(Enumerable.Range(1, 5).Select(i => new UsageBoost(FourPmOnThe3rd, end, 1, $"Item {i}")).ToArray())
            .ShouldBe("Charging at 7.6p for Item 1, Item 2 and 3 more at 16:00 (5 kWh), when power costs 35.6p");
        // One named, one not.
        ChargeReason(new UsageBoost(FourPmOnThe3rd, end, 4, "Oven"), new UsageBoost(FourPmOnThe3rd, end, 2))
            .ShouldBe("Charging at 7.6p for Oven and 1 other planned usage at 16:00 (6 kWh), when power costs 35.6p");
        // Neither named: one total, in the owner's words.
        ChargeReason(new UsageBoost(FourPmOnThe3rd, end, 4), new UsageBoost(FourPmOnThe3rd, end, 2))
            .ShouldBe("Charging at 7.6p for your 6 kWh of planned usage at 16:00, when power costs 35.6p");
    }

    [TestMethod]
    public void TheSelfUseReason_NamesThePlannedUsage_OrSaysPlannedUsage()
    {
        string Reason(params UsageBoost[] boosts)
        {
            List<AutoSlot> slots = Build(Noon, boosts, soc: 90, pastUse: QuietWeek);
            AutoPlan plan = AutoPlanner.Plan(slots, new AutoBattery(20.4, 4.08, 5, 8, 3.68), 20.4 * 0.9, AutoAction.SelfUse, TimeZoneInfo.Utc);
            return plan.Slots.First(s => s.Start == FourPm).Reason;
        }

        Reason(new UsageBoost(FourPm, SixPm, 4, "Oven")).ShouldBe("Self-use: the battery covers the house and Oven (4 kWh)");
        Reason(new UsageBoost(FourPm, SixPm, 4)).ShouldBe("Self-use: the battery covers the house and your 4 kWh of planned usage");
    }

    [TestMethod]
    public void TheNameIsReadFromTheSettings_Trimmed_AndCutAtTwentyCharacters()
    {
        UsageBoostDto named = Dto("2026-12-02T16:00:00Z", "2026-12-02T18:00:00Z", 4);
        named.Name = "  Oven  ";
        UsageBoostDto tooLong = Dto("2026-12-02T17:00:00Z", "2026-12-02T18:00:00Z", 1);
        tooLong.Name = "Washing machine and tumble dryer";
        UsageBoostDto none = Dto("2026-12-02T18:00:00Z", "2026-12-02T19:00:00Z", 1);

        List<UsageBoost> current = UsageBoosts.Current([named, tooLong, none], Noon);

        current.Select(b => b.Name).ShouldBe(["Oven", "Washing machine and", null]);
        UsageBoostName.Normalize("12345678901234567890").ShouldBe("12345678901234567890");
        UsageBoostName.Normalize("123456789012345678901").ShouldBe("12345678901234567890");
        UsageBoostName.Normalize("").ShouldBeNull();
        UsageBoostName.Normalize(null).ShouldBeNull();
        // Twenty characters as a person counts them, with an emoji that is two UTF-16 units: kept whole, never split.
        UsageBoostName.Normalize("Oven \U0001F525 for tea abcd").ShouldBe("Oven \U0001F525 for tea abcd");
        UsageBoostName.Normalize(new string('a', 19) + "\U0001F525\U0001F525").ShouldBe(new string('a', 19) + "\U0001F525");
    }

    [TestMethod]
    public void ARename_ChangesTheBoostsKey_SoThePlanIsMadeAgain()
    {
        UsageBoost oven = new(FourPm, SixPm, 4, "Oven");

        UsageBoosts.Key([oven]).ShouldNotBe(UsageBoosts.Key([oven with { Name = "Grill" }]));
        UsageBoosts.Key([oven]).ShouldNotBe(UsageBoosts.Key([oven with { Name = null }]));
        UsageBoosts.Key([oven]).ShouldBe(UsageBoosts.Key([new UsageBoost(FourPm, SixPm, 4, "Oven")]));
    }

    [TestMethod]
    public void ABoostThatHasEnded_ChangesNothingInThePlan()
    {
        UsageBoost over = new(new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero), 9);

        (double plainImport, double plainSoc, _) = PlanOvernight(null);
        (double overImport, double overSoc, _) = PlanOvernight([over]);

        overImport.ShouldBe(plainImport, 1e-9);
        overSoc.ShouldBe(plainSoc, 1e-9);
    }

    [TestMethod]
    public void WithoutAnAutoZone_ABoostCannotChangeWhatTheBatteryDoes_ButIsStillInTheUse()
    {
        // A manual rule everywhere: self-use only. The boost raises the use but the action cannot change.
        AutoPlanRequest request = new(Noon, 50, AutoAction.SelfUse, 20, IogPrices(Noon, 2), [], _ => new SlotRule.SelfUseOnly(), false, 20.4, 3680, 5, 8);
        List<AutoSlot> plain = AutoPlanService.BuildSlots(request, TimeZoneInfo.Utc, 2, NoPast, NoPast, NoHours, NoHours, []);
        List<AutoSlot> boosted = AutoPlanService.BuildSlots(request, TimeZoneInfo.Utc, 2, NoPast, NoPast, NoHours, NoHours, [], null, [FourKwhFourToSix]);
        AutoBattery battery = new(20.4, 4.08, 5, 8, 3.68);

        AutoPlan plainPlan = AutoPlanner.Plan(plain, battery, 10.2);
        AutoPlan boostedPlan = AutoPlanner.Plan(boosted, battery, 10.2);

        boostedPlan.Slots.Select(s => s.Action).ShouldBe(plainPlan.Slots.Select(s => s.Action));
        boostedPlan.Slots.ShouldAllBe(s => s.Action == AutoAction.SelfUse);
        boostedPlan.Slots.Sum(s => s.LoadKwh).ShouldBeGreaterThan(plainPlan.Slots.Sum(s => s.LoadKwh) + 3.9);
        boostedPlan.Slots.Sum(s => s.Reason.Contains("Following the battery rule") ? 1 : 0).ShouldBe(boostedPlan.Slots.Count);
    }

    // ----- At the owner's real prices (12p export, 7.6p night, 35.6p day) -----

    /// <summary>A day with a dearer peak: 7.6p from 23:30 to 05:30, 33p, then 35.6p from 16:00 to 19:00, export 12p. (The peak is only a little dearer, so keeping charge for it pays but charging for it from the grid, at 33p over the round trip, does not.)</summary>
    private static List<PricePoint> PeakAfternoonPrices(DateTimeOffset from, int days)
    {
        List<PricePoint> prices = [];
        for (int d = 0; d < days; d++)
        {
            DateTimeOffset day = new DateTimeOffset(from.Year, from.Month, from.Day, 0, 0, 0, TimeSpan.Zero).AddDays(d);
            prices.Add(new PricePoint(day, 7.6, 12));
            prices.Add(new PricePoint(day.AddHours(5.5), 33, 12));
            prices.Add(new PricePoint(day.AddHours(16), 35.6, 12));
            prices.Add(new PricePoint(day.AddHours(19), 33, 12));
            prices.Add(new PricePoint(day.AddHours(23.5), 7.6, 12));
        }

        return prices;
    }

    /// <summary>Midday on the 2nd with 35% charge in a quiet house: what the plan does before 16:00, with and without a 6 kWh boost from 16:00 to 18:00, when power costs more than before.</summary>
    private static AutoPlan PlanFromMiddayBeforeADearPeak(IReadOnlyList<UsageBoost>? boosts)
    {
        DateTimeOffset now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        AutoPlanRequest request = new(now, 35, AutoAction.SelfUse, 20, PeakAfternoonPrices(now, 2), [], _ => new SlotRule.Free(), false, 20.4, 3680, 5, 8);
        List<AutoSlot> slots = AutoPlanService.BuildSlots(request, TimeZoneInfo.Utc, 2, NoPast, QuietWeek, NoHours, NoHours, [], null, boosts);
        return AutoPlanner.Plan(slots, new AutoBattery(20.4, 4.08, 5, 8, 3.68), 20.4 * 0.35, AutoAction.SelfUse, TimeZoneInfo.Utc);
    }

    [TestMethod]
    public void BeforeADearerPeak_ABoostMakesThePlanKeepCharge_AndSaysSo()
    {
        UsageBoost boost = new(new DateTimeOffset(2026, 12, 2, 16, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 2, 18, 0, 0, TimeSpan.Zero), 6);

        AutoPlan plain = PlanFromMiddayBeforeADearPeak(null);
        AutoPlan boosted = PlanFromMiddayBeforeADearPeak([boost]);

        // Without it the battery just covers the house until 16:00. With it the plan stops using the battery for the house
        // (it imports at 33p instead) so more is left for the boost, when power costs 35.6p. (On Intelligent Go's own prices
        // the price is 35.6p all day, so keeping charge for a boost gains nothing there and the plan simply self-uses: the
        // test that expected a hold there was catching a rounding tie, until 2026-12-03.)
        double plainSoc = plain.Slots.Last(s => s.Start < boost.Start).SocEndKwh;
        double boostedSoc = boosted.Slots.Last(s => s.Start < boost.Start).SocEndKwh;
        boostedSoc.ShouldBeGreaterThan(plainSoc + 0.5);
        PlannedSlot[] holds = [.. boosted.Slots.Where(s => s.Start < boost.Start && s.Action == AutoAction.Hold)];
        holds.ShouldNotBeEmpty();
        // And it says why where it did it
        holds.ShouldAllBe(s => s.Reason == "Keeping charge for your 6 kWh of planned usage at 16:00, when power costs 35.6p");
        plain.Slots.ShouldAllBe(s => !s.Reason.Contains("planned usage"));
    }

    [TestMethod]
    public void AtTheRealPrices_ABoostWhenPowerCostsTheSameAllDay_DoesNotChangeWhenTheBatteryIsUsed()
    {
        // Intelligent Go's day rate is one price from 05:30 to 23:30, so a kWh the battery gives the house now saves what it would save
        // at 16:00: keeping it for the boost is a tie, never a gain, and the plan must not invent a reason to hold.
        UsageBoost boost = new(new DateTimeOffset(2026, 12, 2, 16, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 2, 18, 0, 0, TimeSpan.Zero), 6);
        DateTimeOffset now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        List<AutoSlot> slots = Build(now, [boost], soc: 35, pastUse: QuietWeek);

        AutoPlan plan = AutoPlanner.Plan(slots, new AutoBattery(20.4, 4.08, 5, 8, 3.68), 20.4 * 0.35, AutoAction.SelfUse, TimeZoneInfo.Utc);

        plan.Slots.Where(s => s.Start < boost.Start).ShouldAllBe(s => s.Action == AutoAction.SelfUse);
    }

    [TestMethod]
    public void ACharge_SeveralDaysBeforeABoost_DoesNotCiteIt()
    {
        // 9 December 16:00 is a week away: tonight's cheap charging is for tomorrow's peak, not for it.
        UsageBoost far = new(new DateTimeOffset(2026, 12, 9, 16, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 9, 18, 0, 0, TimeSpan.Zero), 6);
        DateTimeOffset now = new(2026, 12, 2, 23, 40, 0, TimeSpan.Zero);
        List<AutoSlot> slots = AutoPlanService.BuildSlots(Request(now, 30, 5), TimeZoneInfo.Utc, AutoPlanService.ProjectionDays, NoPast, QuietWeek, NoHours, NoHours, [], null, [far]);

        AutoPlan plan = AutoPlanner.Plan(slots, new AutoBattery(20.4, 4.08, 5, 8, 3.68), 20.4 * 0.30, AutoAction.SelfUse, TimeZoneInfo.Utc);

        plan.Slots.Where(s => s.Start < far.Start.AddHours(-24)).ShouldAllBe(s => !s.Reason.Contains("planned usage"));
        // But within the day before it, a charge or hold that is for it may say so.
        slots.Count(s => s.BoostKwh > 0).ShouldBe(4);
    }

    // ----- The VPP event planner -----

    private static readonly DateTimeOffset Today = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

    private static DateTimeOffset At(int hour, int minute = 0) => Today.AddHours(hour).AddMinutes(minute);

    private static VppEvent ExportEvent(DateTimeOffset start, double hours = 1) => new(start, start.AddHours(hours), VppEventDirection.Export, false);

    private static List<PricePoint> VppPrices()
    {
        List<PricePoint> prices = [];
        for (int day = -1; day <= 2; day++)
        {
            prices.Add(new PricePoint(At(5, 30).AddDays(day), 25, 12));
            prices.Add(new PricePoint(At(23, 30).AddDays(day), 7, 12));
        }

        return prices;
    }

    private static VppBatteryFacts Facts(params UsageBoost[] boosts) => new(20.4, 3680, 20, 1.0, 5.0, boosts);

    [TestMethod]
    public void ABoostOverAnEvent_RaisesWhatTheEventNeeds_AndSoTheReserve()
    {
        VppEvent vppEvent = ExportEvent(At(17));
        // 3 kWh over 17:00 to 18:00: the whole of it is inside the event.
        UsageBoost overEvent = new(At(17), At(18), 3);

        double plain = VppEventPlanner.RequiredAtStartPercent(vppEvent, Facts());
        double boosted = VppEventPlanner.RequiredAtStartPercent(vppEvent, Facts(overEvent));

        // 3 kWh / 0.95 more, as a share of 20.4 kWh.
        (boosted - plain).ShouldBe(3 / 0.95 / 20.4 * 100, 1e-6);

        VppPlan before = VppEventPlanner.Plan(At(10), vppEvent, 60, VppPrices(), Facts());
        VppPlan after = VppEventPlanner.Plan(At(10), vppEvent, 60, VppPrices(), Facts(overEvent));
        after.ReservePercent.ShouldBeGreaterThan(before.ReservePercent + 10);
        after.HoldPercent.ShouldBeGreaterThan(before.HoldPercent + 10);
    }

    [TestMethod]
    public void OnlyTheShareOfABoostInsideTheEvent_CountsAsTheEventsDraw()
    {
        VppEvent vppEvent = ExportEvent(At(17));
        // 17:30 to 18:30, 4 kWh: half of it, 2 kWh, is inside the event.
        UsageBoost straddling = new(At(17, 30), At(18, 30), 4);

        double extra = VppEventPlanner.EventEnergyKwh(vppEvent, Facts(straddling)) - VppEventPlanner.EventEnergyKwh(vppEvent, Facts());

        extra.ShouldBe(2 / 0.95, 1e-9);
    }

    [TestMethod]
    public void ABoostInTheLeadUp_RaisesTheReserve_ButNotWhatTheEventItselfNeeds()
    {
        VppEvent vppEvent = ExportEvent(At(17));
        UsageBoost leadUp = new(At(12), At(14), 3);

        VppEventPlanner.RequiredAtStartPercent(vppEvent, Facts(leadUp)).ShouldBe(VppEventPlanner.RequiredAtStartPercent(vppEvent, Facts()));
        VppPlan before = VppEventPlanner.Plan(At(10), vppEvent, 60, VppPrices(), Facts());
        VppPlan after = VppEventPlanner.Plan(At(10), vppEvent, 60, VppPrices(), Facts(leadUp));

        // The house draws the boost from the battery before the event, so the reserve is higher by what it takes (3 kWh = 14.7%).
        after.ReservePercent.ShouldBe(before.ReservePercent + 3 / 20.4 * 100, 0.01);
        // A stopped battery feeds the house nothing, so the hold level, which is what the event alone needs, does not move.
        after.HoldPercent.ShouldBe(before.HoldPercent, 1e-9);
    }

    [TestMethod]
    public void ABoostAfterTheEvent_OrOneThatHasEnded_ChangesNothing()
    {
        VppEvent vppEvent = ExportEvent(At(17));
        VppPlan plain = VppEventPlanner.Plan(At(10), vppEvent, 60, VppPrices(), Facts());

        VppPlan after = VppEventPlanner.Plan(At(10), vppEvent, 60, VppPrices(), Facts(new UsageBoost(At(19), At(21), 5)));
        VppPlan ended = VppEventPlanner.Plan(At(10), vppEvent, 60, VppPrices(), new VppBatteryFacts(20.4, 3680, 20, 1.0, 5.0,
            UsageBoosts.Current([Dto("2026-12-02T06:00:00Z", "2026-12-02T08:00:00Z", 5)], At(10))));

        after.ReservePercent.ShouldBe(plain.ReservePercent);
        ended.ReservePercent.ShouldBe(plain.ReservePercent);
    }

    [TestMethod]
    public void TheChartsReserveLine_RisesWithTheBoost()
    {
        VppEvent vppEvent = ExportEvent(At(17));
        List<PricePoint> prices = VppPrices();

        double plain = VppEventPlanner.Forecast(At(10), vppEvent, prices, Facts(), TimeSpan.FromMinutes(15)).First().ReservePercent;
        double boosted = VppEventPlanner.Forecast(At(10), vppEvent, prices, Facts(new UsageBoost(At(12), At(14), 3)), TimeSpan.FromMinutes(15)).First().ReservePercent;

        boosted.ShouldBeGreaterThan(plain + 10);
    }

    // ----- The service, and the setting as it travels -----

    private static AutoPlanService MakeService(List<UsageBoostDto>? boosts)
    {
        ISunlightForecast sunlight = Substitute.For<ISunlightForecast>();
        sunlight.GetAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyDictionary<DateTime, double>?>(null));
        IDeviceSettingsPersistenceService settings = Substitute.For<IDeviceSettingsPersistenceService>();
        settings.GetSettingsAsync().Returns(Task.FromResult(new DeviceSettingsDto { Battery = new BatterySettingsDto { UsageBoosts = boosts } }));
        FakeTimeProvider time = new();
        time.SetSpecificDateTime(Noon);
        return new AutoPlanService(sunlight, Substitute.For<IEnergyHistoryApiClient>(),
            new HistoryService(new HomeAssistantConfiguration(), Substitute.For<ILogger<HistoryService>>()),
            Substitute.For<IHaContext>(), settings, new WebSynchronisationConfiguration(), time, Substitute.For<ILogger<AutoPlanService>>());
    }

    [TestMethod]
    public async Task BothThePlanAndTheProjection_IncludeTheBoost_AndIgnoreOneThatHasEnded()
    {
        List<UsageBoostDto> boosts =
        [
            Dto("2026-12-02T16:00:00.0000000Z", "2026-12-02T18:00:00.0000000Z", 4),
            Dto("2026-12-02T06:00:00.0000000Z", "2026-12-02T09:00:00.0000000Z", 8),
        ];
        AutoPlanService withBoosts = MakeService(boosts);
        AutoPlanService without = MakeService(null);

        AutoPlan? plan = await withBoosts.GetPlanAsync(Request(Noon), force: true);
        AutoPlan? barePlan = await without.GetPlanAsync(Request(Noon), force: true);
        AutoProjection? projection = await withBoosts.GetProjectionAsync(Request(Noon), force: true);
        AutoProjection? bare = await without.GetProjectionAsync(Request(Noon), force: true);

        // Exactly the one that has not ended: 4 kWh, which the planner sees as its use plus 4 kWh.
        (plan!.Slots.Sum(s => s.LoadKwh) - barePlan!.Slots.Sum(s => s.LoadKwh)).ShouldBe(4, 1e-9);
        projection!.Slots.Sum(s => s.BoostKwh).ShouldBe(4, 1e-9);
        bare!.Slots.Sum(s => s.BoostKwh).ShouldBe(0);
        (projection.Plan.Slots.Sum(s => s.LoadKwh) - bare.Plan.Slots.Sum(s => s.LoadKwh)).ShouldBe(4, 1e-9);
    }

    [TestMethod]
    public void TheBoosts_SurviveTheFunctionsAppAndReachTheNetDaemonApp()
    {
        // As the frontend sends it: camelCase.
        const string fromBrowser = """
            { "battery": { "batteryCapacityKwh": 20.4, "usageBoosts": [
              { "id": "a1", "kwh": 4, "start": "2026-12-02T16:00:00.000Z", "end": "2026-12-02T18:00:00.000Z" },
              { "id": "b2", "kwh": 1.5, "start": "2026-12-03T07:00:00.000Z", "end": "2026-12-03T07:30:00.000Z" } ] } }
            """;

        HomeAssistant.Functions.Models.DeviceSettingsDto? stored = System.Text.Json.JsonSerializer.Deserialize<HomeAssistant.Functions.Models.DeviceSettingsDto>(
            fromBrowser, HomeAssistant.Functions.JsonConfiguration.CreateOptions());
        stored!.Battery!.UsageBoosts!.Count.ShouldBe(2);
        string saved = System.Text.Json.JsonSerializer.Serialize(stored, HomeAssistant.Functions.JsonConfiguration.CreateOptions());

        DeviceSettingsDto? read = System.Text.Json.JsonSerializer.Deserialize<DeviceSettingsDto>(saved,
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        List<UsageBoost> boosts = UsageBoosts.Current(read!.Battery!.UsageBoosts, Noon);
        read.Battery.BatteryCapacityKwh.ShouldBe(20.4);
        boosts.Count.ShouldBe(2);
        boosts[0].Kwh.ShouldBe(4);
        boosts[0].Start.ShouldBe(FourPm);
        boosts[1].Kwh.ShouldBe(1.5);
    }

    // ----- The controller re-plans at once -----

    private static async Task<bool> WaitFor(Func<bool> condition)
    {
        for (int i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(20);
        }

        return condition();
    }

    [TestMethod]
    public async Task ChangingTheBoosts_ReplansAtOnce_ButAnotherSettingChangeDoesNot()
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
        DeviceSettingsDto current = new() { Battery = new BatterySettingsDto() };
        settings.GetSettingsAsync().Returns(_ => Task.FromResult(current));
        services.AddSingleton(settings);
        services.AddSingleton(Substitute.For<IGracefulShutdownService>());
        services.AddSingleton(Substitute.For<IVppEventSource>());
        services.AddSingleton(Substitute.For<IBatteryDecisionApiClient>());
        services.AddSingleton(Substitute.For<IAutoPlanService>());
        services.AddSingleton(new WebSynchronisationConfiguration { HouseId = "TEST" });
        services.AddSingleton<FakeTimeProvider>();
        services.AddSingleton<TimeProvider>(provider => provider.GetRequiredService<FakeTimeProvider>());
        services.AddSingleton<BatteryControlService>();
        ServiceProvider provider = services.BuildServiceProvider();
        provider.GetRequiredService<FakeTimeProvider>().SetSpecificDateTime(Noon);
        IHomeBattery battery = provider.GetRequiredService<IHomeBattery>();
        battery.CurrentChargePercent.Returns(50.0);
        battery.GetHomeBatteryState().Returns(BatteryState.NormalTOU);
        battery.BatteryCapacitykWh.Returns(20.4);
        battery.MaximumExportRateW.Returns(3680);
        IAutoPlanService plans = provider.GetRequiredService<IAutoPlanService>();
        AutoProjection projection = new([], new AutoPlan([], 0), Noon);
        plans.GetProjectionAsync(Arg.Any<AutoPlanRequest>(), Arg.Any<bool>()).Returns(projection);
        plans.LatestProjection.Returns(projection);
        IBatteryDecisionApiClient decisions = provider.GetRequiredService<IBatteryDecisionApiClient>();
        decisions.PostPlanAsync(Arg.Any<string>(), Arg.Any<BatteryPlanDto>()).Returns(true);
        decisions.PostDecisionsAsync(Arg.Any<string>(), Arg.Any<List<BatteryDecisionDto>>()).Returns(true);

        BatteryControlService sut = provider.GetRequiredService<BatteryControlService>();
        sut.MarkAsInitialized();
        sut.SetCurrentRules(new BatteryZoneRules { Rules = [] });
        sut.Start();

        // Another setting changes: nothing is re-planned.
        current.Battery!.MinDischargePercent = 25;
        settings.SettingsUpdated += Raise.Event<Func<Task>>();
        await Task.Delay(300);
        await plans.DidNotReceive().GetProjectionAsync(Arg.Any<AutoPlanRequest>(), Arg.Any<bool>());

        // A boost is added: the projection is re-made at once, forced.
        current.Battery.UsageBoosts = [Dto("2026-12-02T16:00:00.0000000Z", "2026-12-02T18:00:00.0000000Z", 4)];
        settings.SettingsUpdated += Raise.Event<Func<Task>>();
        (await WaitFor(() => plans.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IAutoPlanService.GetProjectionAsync)
            && c.GetArguments()[1] is true))).ShouldBeTrue();

        // The same boosts again: nothing new.
        plans.ClearReceivedCalls();
        settings.SettingsUpdated += Raise.Event<Func<Task>>();
        await Task.Delay(300);
        await plans.DidNotReceive().GetProjectionAsync(Arg.Any<AutoPlanRequest>(), true);

        // One is cancelled: re-planned again.
        current.Battery.UsageBoosts = [];
        settings.SettingsUpdated += Raise.Event<Func<Task>>();
        (await WaitFor(() => plans.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IAutoPlanService.GetProjectionAsync)
            && c.GetArguments()[1] is true))).ShouldBeTrue();
    }
}
