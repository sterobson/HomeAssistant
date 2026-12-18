using HomeAssistant.Devices.Batteries;
using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Shared.Energy;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace HomeAssistant.Tests;

/// <summary>
/// The second house's 17 December 2026 on Octopus Flux (owner: "the export is supposed to target 20% as a minimum, so any additional usage
/// won't take him below that", and the 97% is "the highest level the battery will get to at all that day, including solar"). It had sold
/// down to 20% at the evening peak and imported the night at 25.6p, held its charge all morning and reached 100% by noon.
/// </summary>
[TestClass]
public sealed class HouseReserveTests
{
    private static readonly DateTimeOffset Midnight = new(2026, 12, 17, 0, 0, 0, TimeSpan.Zero);

    /// <summary>15 kWh, Never below 15%, target 20%, aim no higher than 97%.</summary>
    private static readonly AutoBattery Kevin = new(15, 2.25, 5, 8, 7.6, TargetKwh: 3, MaxKwh: 15 * 0.97);

    private static double Sun(double hour, double peak) => hour < 8.5 || hour > 15.5 ? 0 : peak * Math.Sin(Math.PI * (hour - 8.5) / 7);

    private static List<AutoSlot> Flux(double fromHour, double toHour, double sunPeak = 0, double load = 0.4) =>
        [.. Enumerable.Range(0, (int)((toHour - fromHour) * 2)).Select(i =>
        {
            DateTimeOffset at = Midnight.AddHours(fromHour).AddMinutes(30 * i);
            (double import, double export) = at.Hour switch
            {
                >= 2 and < 5 => (15.473, 4.5162),
                >= 16 and < 19 => (35.7813, 29.0119),
                _ => (25.6271, 10.6377),
            };
            return new AutoSlot(at, 0.5, import, export, Sun(at.TimeOfDay.TotalHours + 0.25, sunPeak), load, false, false, new SlotRule.Free());
        })];

    private static IEnumerable<PlannedSlot> Between(AutoPlan plan, double fromHour, double toHour) =>
        plan.Slots.Where(s => s.Start >= Midnight.AddHours(fromHour) && s.Start < Midnight.AddHours(toHour));

    // ----- The evening: the house's use is not sold -----

    [TestMethod]
    public void OnFlux_ThePeakIsSoldOnlyDownToWhatTheHouseNeedsUntilTheNightRate_SoItStaysAtTheTargetAndImportsNothing()
    {
        AutoPlan plan = AutoPlanner.Plan(Flux(15, 48), Kevin, 15 * 0.95, AutoAction.SelfUse);

        Between(plan, 16, 19).Sum(s => s.ExportKwh).ShouldBeGreaterThan(1.5, "what the house does not need is still sold at the peak");
        Between(plan, 19, 26).Sum(s => s.ImportKwh).ShouldBe(0, 0.01, "nothing is bought at 25.6p before the 15.5p rate at 02:00");
        Between(plan, 16, 26).Min(s => s.SocEndKwh).ShouldBeGreaterThanOrEqualTo(3 - 0.1, "and the house does not take it under the 20% target");
        Between(plan, 25.5, 26).Single().SocEndKwh.ShouldBeLessThan(3.6, "nor is more kept than that");
    }

    [TestMethod]
    public void TheReasonSaysWhatIsKeptAndUntilWhen()
    {
        AutoPlan plan = AutoPlanner.Plan(Flux(15, 48), Kevin, 15 * 0.95, AutoAction.SelfUse);

        Between(plan, 16, 19).Select(s => s.Reason).ShouldContain(r => r.StartsWith("Self-use: keeping ") && r.EndsWith(" kWh for the house until 02:00, when power is cheaper"));
    }

    [TestMethod]
    public void ASlotWithNothingToSell_IsNeverLabelledAnExport()
    {
        foreach (int percent in new[] { 25, 40, 55, 70, 85, 100 })
        {
            AutoPlan plan = AutoPlanner.Plan(Flux(15, 48), Kevin, 15 * percent / 100.0, AutoAction.SelfUse);
            plan.Slots.Where(s => s.Action == AutoAction.Export).ShouldAllBe(s => s.ExportKwh > 0.005, $"from {percent}%: the controller force-discharges on the label");
        }
    }

    [TestMethod]
    public void ASalePayingADecentProfitOverBuyingBack_IsStillMade()
    {
        // 50p at the peak against 25.6p straight after it: 24p a kWh, the sort of trade the owner called definitely worth it.
        List<AutoSlot> slots = [.. Flux(15, 48).Select(s => s.Start.Hour is >= 16 and < 19 ? s with { ExportPence = 50 } : s)];
        AutoPlanner.WithHouseReserve(slots, Kevin).ShouldAllBe(s => s.KeepForHouseKwh == 0);
    }

    [TestMethod]
    public void OnIntelligentGo_AndOnOnePrice_NothingIsKeptBack_SoThePlanIsUnchanged()
    {
        // 12p export never beats the 35.6p day, so the plan already keeps the house's use; and its evening sale against the 7.6p night stands.
        List<AutoSlot> go = [.. Flux(0, 48).Select(s =>
        {
            double minute = s.Start.TimeOfDay.TotalMinutes;
            return s with { ImportPence = minute is < 330 or >= 1410 ? 7.6 : 35.6, ExportPence = 12 };
        })];
        List<AutoSlot> flat = [.. Flux(0, 48).Select(s => s with { ImportPence = 25, ExportPence = 12 })];

        AutoPlanner.WithHouseReserve(go, Kevin).ShouldBeSameAs(go);
        AutoPlanner.WithHouseReserve(flat, Kevin).ShouldBeSameAs(flat);
    }

    [TestMethod]
    public void AVppEvent_IsNotHeldBack()
    {
        List<AutoSlot> slots = [.. Flux(15, 48).Select(s => s.Start.Hour == 17 ? s with { IsVppExport = true } : s)];

        IReadOnlyList<AutoSlot> kept = AutoPlanner.WithHouseReserve(slots, Kevin);

        kept.Where(s => s.IsVppExport).ShouldAllBe(s => s.KeepForHouseKwh == 0);
        kept.Single(s => s.Start == Midnight.AddHours(16)).KeepForHouseKwh.ShouldBeGreaterThan(0, "an ordinary sale beside it still is");
    }

    [TestMethod]
    public void SunBeforeTheUse_PaysForIt()
    {
        List<AutoSlot> dark = Flux(9, 48);
        List<AutoSlot> bright = Flux(9, 48, sunPeak: 1.5);
        List<AutoSlot> dearMorning = [.. dark.Select(s => s.Start.Hour == 9 ? s with { ExportPence = 29 } : s)];
        List<AutoSlot> brightDearMorning = [.. bright.Select(s => s.Start.Hour == 9 ? s with { ExportPence = 29 } : s)];

        double without = AutoPlanner.WithHouseReserve(dearMorning, Kevin)[0].KeepForHouseKwh;
        double with = AutoPlanner.WithHouseReserve(brightDearMorning, Kevin)[0].KeepForHouseKwh;

        with.ShouldBeLessThan(without - 3);
    }

    // ----- The day's highest charge, sun included -----

    [TestMethod]
    [DataRow(0.5)]
    [DataRow(0.8)]
    [DataRow(1.2)]
    [DataRow(1.5)]
    public void ThePlannedPeakOfTheDay_SunIncluded_IsAtOrUnderTheLevel(double sunPeak)
    {
        List<AutoSlot> slots = Flux(0, 24, sunPeak);
        AutoPlan plan = AutoPlanner.Plan(slots, Kevin, 3, AutoAction.SelfUse);

        plan.Slots.Max(s => s.SocEndKwh).ShouldBeLessThanOrEqualTo((15 * 0.97) + 0.1);
        plan.Slots.Where(s => s.Action == AutoAction.Charge).ShouldAllBe(s => s.Start.Hour >= 2 && s.Start.Hour < 5, "nothing is topped up at the day rate");
    }

    [TestMethod]
    public void CarriedOutOnADayJustAsForecast_WithNoSafetyMarginOnTheUse_ThePeakIsStillAtTheLevel()
    {
        // The plan's use is padded by 10%, so a day that goes exactly as forecast uses less and ends higher than the plan says.
        List<AutoSlot> slots = Flux(0, 24, sunPeak: 1.5);
        double soc = 3;
        double peak = 0;
        AutoAction last = AutoAction.SelfUse;
        for (int i = 0; i < slots.Count; i++)
        {
            PlannedSlot now = AutoPlanner.Plan([.. slots.Skip(i)], Kevin, soc, last).First!;
            (AutoAction action, double socEnd, _, _, _, _) = AutoPlanner.Execute(slots[i] with { ChargeCapKwh = now.AimCapKwh }, Kevin, soc, now.Action);
            last = action;
            soc = socEnd;
            peak = Math.Max(peak, soc);
        }

        peak.ShouldBeLessThanOrEqualTo((15 * 0.97) + 0.25);
    }

    [TestMethod]
    public void TheOwnersExample_TenInTheBattery_FourToBeUsedAndSixOfSunByMidday_ChargesToAboutEighteenForATargetOfTwenty()
    {
        // Owner, 2026-12-17: "the battery is on 10kWh and currently charging because it's cheap. We expect to use 4kWh and solar of 6kWh by
        // midday, so if the target is 20kWh then we charge to 18kWh". The use comes before the sun, and 5% is lost each way, so 18.5 here.
        AutoBattery battery = new(20.6, 3, 5, 8, 7.6, TargetKwh: 4, MaxKwh: 20);
        List<AutoSlot> slots = [.. Flux(2, 48).Select(s =>
        {
            double hour = (s.Start - Midnight).TotalHours;
            return s with
            {
                LoadKwh = hour < 5 ? 0 : hour < 12 ? 4.0 / 14 : 0.5,
                SolarKwh = hour is >= 9 and < 12 ? 1 : hour is >= 12 and < 15 ? 0.5 : 0,
            };
        })];
        IReadOnlyList<AutoSlot> marked = AutoPlanner.WithMorningSelfUse(slots, hour => hour is >= 9 and < 15 ? 2 : 0, TimeZoneInfo.Utc);

        AutoPlan plan = AutoPlanner.Plan(marked, battery, 10, AutoAction.SelfUse);

        double endOfCheapRate = Between(plan, 4.5, 5).Single().SocEndKwh;
        double midday = Between(plan, 11.5, 12).Single().SocEndKwh;
        Console.WriteLine($"05:00 {endOfCheapRate:F2}, midday {midday:F2}, peak {Between(plan, 2, 24).Max(s => s.SocEndKwh):F2}");
        endOfCheapRate.ShouldBeInRange(17.9, 18.8);
        midday.ShouldBeInRange(19, 20.1);
        Between(plan, 2, 24).Max(s => s.SocEndKwh).ShouldBeLessThanOrEqualTo(20.1);
    }

    [TestMethod]
    public void EveryPlanOfTheNight_StopsChargingWhereTheSunStillFits_HoweverMuchIsInItAlready()
    {
        // Found in the replay (7 October, 04:30): the cap was worked out from a plan with no margin on the use, and where that one stayed under
        // the level there was no cap, so the plan carried out, which pads the use, charged another 2.4 kWh and the day peaked at 100%.
        // Whatever is in the battery, a charge must leave room for the sun of a day just as forecast.
        List<string> over = [];
        foreach (double fromHour in new[] { 4.5 })
        {
            for (double sunPeak = 1.0; sunPeak < 1.45; sunPeak += 0.1)
            {
                List<AutoSlot> slots = [.. AutoPlanner.WithMorningSelfUse(Flux(fromHour, 48, sunPeak), hour => 2 * Sun(hour + 0.5, sunPeak), TimeZoneInfo.Utc)];
                double path = 0;
                double sunToCome = 0;
                foreach (AutoSlot later in slots.Skip(1).TakeWhile(s => s.Start < Midnight.AddHours(24)))
                {
                    double net = later.SolarKwh - later.LoadKwh;
                    path += net > 0 ? net * 0.95 : net / 0.95;
                    sunToCome = Math.Max(sunToCome, path);
                }

                for (double soc = 3.5; soc <= 14.5; soc += 1)
                {
                    PlannedSlot now = AutoPlanner.Plan(slots, Kevin, soc, AutoAction.SelfUse).First!;
                    if (now.Action == AutoAction.Charge && now.SocEndKwh + sunToCome > (15 * 0.97) + 0.25)
                    {
                        over.Add($"{fromHour}h, sun {sunPeak:F1}, {soc} kWh: charges to {now.SocEndKwh:F1} with {sunToCome:F1} to come");
                    }
                }
            }
        }

        over.ShouldBeEmpty(string.Join("; ", over));
    }

    [TestMethod]
    public void ABatteryAlreadyOverTheLevel_IsUsedForTheHouse_NotHeldForTheEveningSale()
    {
        // 13:20 that day: on 100% with the level at 97%, the plan held from 14:00 to 16:00 and imported for the house.
        AutoPlan plan = AutoPlanner.Plan(Flux(14, 48), Kevin, 15, AutoAction.SelfUse);

        plan.Slots[0].Action.ShouldBe(AutoAction.SelfUse);
        plan.Slots[0].ImportKwh.ShouldBe(0, 0.001);
        plan.Slots[0].Reason.ShouldBe("Self-use: the battery covers the house, making room for the sun (aim no higher than 97%)");
    }

    // ----- The plan's line (owner, 2026-12-17 and 18): the night's charge leaves room for the day's sun under the level, so the sun is stored,
    // never sold at the low export price while the battery has room; and never under the target unless the day used more than was planned for -----

    /// <summary>What is wrong with a plan against the level: a day it charged from the grid and still planned over it, or sun sold cheaply with room left.</summary>
    private static List<string> AgainstTheLevel(IReadOnlyList<PlannedSlot> slots, IReadOnlyList<AutoSlot> prices)
    {
        List<string> wrong = [];
        foreach (IGrouping<DateTime, (PlannedSlot Slot, AutoSlot Price)> day in slots.Zip(prices).GroupBy(p => p.First.Start.Date))
        {
            List<(PlannedSlot Slot, AutoSlot Price)> list = [.. day];
            int peakAt = list.FindIndex(p => p.Slot.SocEndKwh == list.Max(q => q.Slot.SocEndKwh));
            int lastCharge = list.FindLastIndex(peakAt, p => p.Slot.Action == AutoAction.Charge);
            double bought = list.Take(peakAt + 1).Where(p => p.Slot.Action == AutoAction.Charge).Sum(p => p.Slot.ImportKwh);
            double lowestAfter = lastCharge < 0 ? 0 : list.Skip(lastCharge).Take(peakAt - lastCharge + 1).Min(p => p.Slot.SocEndKwh);
            if (list[peakAt].Slot.SocEndKwh > Kevin.MaxKwh + 0.1 && bought > 0.05 && lowestAfter > Kevin.TargetKwh + 0.3)
            {
                wrong.Add($"{day.Key:dd}: charged {bought:F2} kWh from the grid and peaked at {list[peakAt].Slot.SocEndKwh:F2}");
            }

            foreach ((PlannedSlot slot, AutoSlot price) in list)
            {
                if (price.ExportPence < 15 && slot.Action != AutoAction.Export && slot.ExportKwh > 0.01 && slot.SocEndKwh < (15 * 0.985) - 1e-6
                    && price.SolarKwh - price.LoadKwh < Kevin.ChargeKw * price.Hours / Kevin.ChargeEfficiency)
                {
                    wrong.Add($"{slot.Start:dd HH:mm}: sold {slot.ExportKwh:F2} kWh at {price.ExportPence}p with the battery on {slot.SocEndKwh:F2} ({slot.Action})");
                }
            }
        }

        return wrong;
    }

    [TestMethod]
    [DataRow(0.0)]
    [DataRow(0.6)]
    [DataRow(1.2)]
    [DataRow(2.0)]
    [DataRow(3.5)]
    public void ThePlansLine_LeavesRoomForTheSun_AndStaysOverTwentyPercent(double sunPeak)
    {
        foreach (double load in new[] { 0.1, 0.2 })
        {
            foreach (double fromHour in new[] { 2.0, 5.0, 12.0, 19.0 })
            {
                foreach (double soc in fromHour == 2 ? new[] { 3.0, 4.6, 14.0 } : new[] { 14.0 })
                {
                    IReadOnlyList<AutoSlot> slots = AutoPlanner.WithMorningSelfUse(Flux(fromHour, 72, sunPeak, load), hour => 2 * Sun(hour + 0.5, sunPeak), TimeZoneInfo.Utc);
                    AutoPlan plan = AutoPlanner.Plan(slots, Kevin, soc, AutoAction.SelfUse);

                    string from = $"from {fromHour}h on {soc} kWh, {load} kWh a half hour";
                    AgainstTheLevel(plan.Slots, slots).ShouldBeEmpty(from);
                    plan.Slots.Min(s => s.SocEndKwh).ShouldBeGreaterThanOrEqualTo(3 - 0.051, from);
                }
            }
        }
    }

    [TestMethod]
    public void AtTheLevelWithSunToSpare_TheSunIsStored_NotSold()
    {
        // Owner, 2026-12-18: "The whole point is so solar doesn't make us export when we have the low export rate."
        AutoPlan plan = AutoPlanner.Plan(Flux(11.5, 48, sunPeak: 3.5, load: 0.2), Kevin, 15 * 0.97, AutoAction.SelfUse);

        plan.Slots[0].Action.ShouldBe(AutoAction.SelfUse);
        plan.Slots[0].SocEndKwh.ShouldBeGreaterThan(15 * 0.97);
        plan.Slots.TakeWhile(s => s.SocEndKwh < 15 * 0.985).ShouldAllBe(s => s.ExportKwh < 0.01);
    }

    [TestMethod]
    public void WithAVppEventAhead_TheSunMayFillItPastTheLevel()
    {
        List<AutoSlot> slots = [.. Flux(9, 48, sunPeak: 2, load: 0.2).Select(s => s.Start >= Midnight.AddHours(17) && s.Start < Midnight.AddHours(18) ? s with { IsVppExport = true } : s)];

        AutoPlanner.Plan(slots, Kevin, 12, AutoAction.SelfUse).Slots.Max(s => s.SocEndKwh).ShouldBeGreaterThan(15 * 0.975, "the event comes first");
    }

    [TestMethod]
    public void WhenTheEveningUsesMoreThanPlanned_TheBatteryCarriesOnUnderTheTarget_AndNothingIsBoughtToStayOverIt()
    {
        // 21:00 on 22%, with 4 kWh still to be used before the 02:00 rate.
        AutoPlan plan = AutoPlanner.Plan(Flux(21, 48), Kevin, 15 * 0.22, AutoAction.SelfUse);

        Between(plan, 21, 26).ShouldAllBe(s => s.Action == AutoAction.SelfUse);
        Between(plan, 21, 26).Min(s => s.SocEndKwh).ShouldBe(2.25, 0.03, "down to Never below, and no lower");
        Between(plan, 21, 22).Sum(s => s.ImportKwh).ShouldBe(0, 0.01, "not imported for until then");
    }

    [TestMethod]
    [DataRow(0.0, 0.2)]
    [DataRow(0.6, 0.2)]
    [DataRow(1.2, 0.25)]
    [DataRow(2.0, 0.3)]
    [DataRow(3.5, 0.25)]
    public void CarriedOut_ReplanningEveryHalfHour_TwoDaysAsForecastStayBetweenTheTwo(double sunPeak, double load)
    {
        // Each plan on its own can look right while the next one gives way: at 04:30 the plan imported for the morning to stay over 20%, and at 05:00
        // it ran the battery down instead. From Never below at the start of the cheap rate, as after an evening that used too much. The sun
        // is up from 06:30 to 18:30, so some of it falls in the 29p peak, where it is sold.
        double LongSun(double hour) => hour is < 6.5 or > 18.5 ? 0 : sunPeak * Math.Sin(Math.PI * (hour - 6.5) / 12);
        List<AutoSlot> slots = [.. AutoPlanner.WithMorningSelfUse(
            [.. Flux(2, 72, load: load).Select(s => s with { SolarKwh = LongSun(s.Start.TimeOfDay.TotalHours + 0.25) })], hour => 2 * LongSun(hour + 0.5), TimeZoneInfo.Utc)];
        double soc = 2.25;
        double boughtToday = 0;
        double lowestSinceCharge = soc;
        AutoAction last = AutoAction.SelfUse;
        List<string> outside = [];
        for (int i = 0; i < 96; i++)
        {
            PlannedSlot now = AutoPlanner.Plan([.. slots.Skip(i).Take(72)], Kevin, soc, last).First!;
            // As the controller does by planning again every minute: an export stops at what is kept for the house.
            double keep = AutoPlanner.WithHouseReserve([.. slots.Skip(i)], Kevin)[0].KeepForHouseKwh;
            double before = soc;
            double export;
            (last, soc, _, export, _, _) = AutoPlanner.Execute(
                slots[i] with { ChargeCapKwh = now.Action == AutoAction.Charge ? now.SocEndKwh : now.AimCapKwh, KeepForHouseKwh = keep, BandClosed = slots[i].ImportPence < 16 }, Kevin, soc, now.Action);
            boughtToday = slots[i].Start.TimeOfDay == TimeSpan.Zero ? 0 : boughtToday;
            boughtToday += now.Action == AutoAction.Charge ? Math.Max(0, soc - before) : 0;
            lowestSinceCharge = slots[i].Start.TimeOfDay == TimeSpan.Zero || now.Action == AutoAction.Charge ? soc : Math.Min(lowestSinceCharge, soc);
            if (soc < 3 - 0.11 || (soc > Kevin.MaxKwh + 0.1 && boughtToday > 0.05 && lowestSinceCharge > Kevin.TargetKwh + 0.3))
            {
                outside.Add($"{slots[i].Start:dd HH:mm} {now.Action} {soc:F2}");
            }

            if (slots[i].ExportPence < 15 && now.Action != AutoAction.Export && soc < (15 * 0.985) - 1e-6 && export > 0.01
                && slots[i].SolarKwh - slots[i].LoadKwh < Kevin.ChargeKw * slots[i].Hours / Kevin.ChargeEfficiency)
            {
                outside.Add($"{slots[i].Start:dd HH:mm} sold {export:F2} kWh of sun at {slots[i].ExportPence}p on {soc:F2}");
            }
        }

        outside.ShouldBeEmpty(string.Join("; ", outside));
    }

    // ----- The controller: stopped at Never below, so self-use does not take it under and set off a charge at the day rate -----

    private static BatteryZoneRules AutoGaps()
    {
        BatteryZoneRules rules = DefaultBehaviourTests.Rules(BatteryDefaultBehaviour.Auto, 20);
        rules.DefaultAutoNeverBelowPercent = 15;
        return rules;
    }

    private static AutoPlan SelfUse(double solarKwh) =>
        new([new PlannedSlot(DefaultBehaviourTests.At(22), 0.5, AutoAction.SelfUse, 3.06, 3.06, solarKwh, 0.5, 0.5, 0, 0, 12.8, "Self-use: the battery covers the house")], 12.8);

    [TestMethod]
    public async Task AtNeverBelow_TheBatteryIsStopped_RatherThanLeftToSelfUseUnderIt()
    {
        (BatteryControlService sut, IHomeBattery battery, _, IBatteryDecisionApiClient decisions) = DefaultBehaviourTests.Create(
            DefaultBehaviourTests.At(22), BatteryState.NormalTOU, 15, false, SelfUse(0), AutoGaps());

        await sut.SetBatteryState("unit test");

        battery.Received(1).SetHomeBatteryState(BatteryState.Stopped);
        await decisions.Received(1).PostDecisionsAsync("TEST", Arg.Is<List<BatteryDecisionDto>>(d =>
            d[0].Reason == "Holding at 15%: the battery is down to its Never below 15%, so the house uses the grid"));
    }

    [TestMethod]
    [DataRow(16.0, 0.0, DisplayName = "above the level")]
    [DataRow(15.0, 0.9, DisplayName = "the sun covers the house, which is how it charges again")]
    public async Task OtherwiseSelfUseStands(double percent, double solarKwh)
    {
        (BatteryControlService sut, IHomeBattery battery, _, _) = DefaultBehaviourTests.Create(
            DefaultBehaviourTests.At(22), BatteryState.NormalTOU, percent, false, SelfUse(solarKwh), AutoGaps());

        await sut.SetBatteryState("unit test");

        battery.DidNotReceive().SetHomeBatteryState(BatteryState.Stopped);
    }

    [TestMethod]
    public void OnceStopped_ItStaysStoppedUntilTwoPercentOver()
    {
        NeverBelowGuard.ShouldHoldAtLevel(16, 15, false).ShouldBeFalse();
        NeverBelowGuard.ShouldHoldAtLevel(15, 15, false).ShouldBeTrue();
        NeverBelowGuard.ShouldHoldAtLevel(16, 15, true).ShouldBeTrue();
        NeverBelowGuard.ShouldHoldAtLevel(17, 15, true).ShouldBeFalse();
        NeverBelowGuard.ShouldHoldAtLevel(5, 0, true).ShouldBeFalse("a level of 0 is off");
    }
}
