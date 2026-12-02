using HomeAssistant.Functions.Services;
using HomeAssistant.Services;
using HomeAssistant.Services.Energy.Health;
using HomeAssistant.Shared;
using HomeAssistant.Shared.Energy;
using Shouldly;
using System.Globalization;

namespace HomeAssistant.Tests;

/// <summary>
/// Battery health (2026-12-02): the cycle maths, the efficiency correction, which swings count towards the capacity
/// estimate (and which are refused as shallow, noisy or at the BMS's unreliable ends), and that capacity is read per house.
/// The shared FakeTimeProvider is GMT only, so the clock-change cases use the real Europe/London zone.
/// </summary>
[TestClass]
public sealed class BatteryHealthTests
{
    private static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");
    private static readonly DateTime Midnight = new(2026, 11, 10, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>One hour per entry from <paramref name="start"/>, each with that net kWh (positive = charging), read only as a net.</summary>
    private static List<HourlyBatteryEnergy> Net(DateTime start, params double[] netKwh) =>
        [.. netKwh.Select((kwh, i) => HourlyBatteryEnergy.FromNet(start.AddHours(i), kwh))];

    /// <summary>Readings on the hour boundaries from <paramref name="start"/>.</summary>
    private static List<SocReading> Soc(DateTime start, params double[] percents) =>
        [.. percents.Select((p, i) => new SocReading(start.AddHours(i), p))];

    /// <summary>
    /// A swing of <paramref name="hours"/> steady hours from <paramref name="from"/> percent to <paramref name="to"/>, with an idle
    /// hour before it and one after (so it is seen to begin and to end), for a battery of <paramref name="kwhPer100"/> kWh per 100%.
    /// The idle hour is at <paramref name="start"/> and the swing starts an hour later.
    /// </summary>
    private static (List<HourlyBatteryEnergy> Hours, List<SocReading> Soc) Swing(DateTime start, double from, double to, int hours, double kwhPer100)
    {
        double step = (to - from) / hours;
        double kwh = Math.Abs(step) * kwhPer100 / 100 * Math.Sign(step);
        List<double> net = [0, .. Enumerable.Repeat(kwh, hours), 0];
        List<double> soc = [from, .. Enumerable.Range(0, hours + 1).Select(i => from + i * step), to];
        return (Net(start, [.. net]), Soc(start, [.. soc]));
    }

    // ---------- Cycles ----------

    [TestMethod]
    public void FullCycles_AreEnergyDischargedOverUsableCapacity()
    {
        BatteryHealthCalculator.FullCycles(20, 20).ShouldBe(1);
        BatteryHealthCalculator.FullCycles(10, 20).ShouldBe(0.5);
        BatteryHealthCalculator.FullCycles(20, 15).ShouldBe(20.0 / 15, 1e-9);
    }

    [TestMethod]
    public void FullCycles_AreZeroWhenTheCapacityIsNotKnown()
    {
        BatteryHealthCalculator.FullCycles(20, 0).ShouldBe(0);
    }

    [TestMethod]
    public void Capacity_IsReadPerHouse_UsableBeatsNominalAndNothingIsAssumed()
    {
        // The owner's battery and Kevin's: the same code gives each its own divisor
        BatteryHealthCalculator.CapacityForCycles(new BatterySettingsDto { BatteryCapacityKwh = 20.4 }).ShouldBe(20.4);
        BatteryHealthCalculator.CapacityForCycles(new BatterySettingsDto { BatteryCapacityKwh = 15 }).ShouldBe(15);
        BatteryHealthCalculator.CapacityForCycles(new BatterySettingsDto { BatteryCapacityKwh = 20.4, BatteryUsableCapacityKwh = 19.69 }).ShouldBe(19.69);
        BatteryHealthCalculator.CapacityForCycles(new BatterySettingsDto()).ShouldBe(0);
        BatteryHealthCalculator.CapacityForCycles(null).ShouldBe(0);
    }

    [TestMethod]
    public void TheSameDischarge_IsMoreCyclesOnASmallerBattery()
    {
        DateTime start = Midnight;
        List<HourlyBatteryEnergy> hours = Net(start, [.. Enumerable.Repeat(-1.0, 15)]);

        BatteryHealthDayDto owner = BatteryHealthCalculator.ComputeDay(new DateOnly(2026, 11, 10), London, hours, [], 20.4, "history", start);
        BatteryHealthDayDto kevin = BatteryHealthCalculator.ComputeDay(new DateOnly(2026, 11, 10), London, hours, [], 15, "history", start);

        owner.DischargedKwh.ShouldBe(15);
        owner.FullCycles.ShouldBe(15 / 20.4, 1e-3);
        kevin.FullCycles.ShouldBe(1.0, 1e-3);
        kevin.CapacityKwh.ShouldBe(15);
    }

    // ---------- Energy in and out ----------

    [TestMethod]
    public void HourlyFromPower_SeparatesChargeFromDischargeInsideAnHour()
    {
        // +3.6 kW for the first half hour, then -1.8 kW: the net is +0.9, but 1.8 kWh went in and 0.9 came out
        List<NumericHistoryEntry> power =
        [
            new() { LastChanged = Midnight, State = 3600 },
            new() { LastChanged = Midnight.AddMinutes(30), State = -1800 },
        ];

        List<HourlyBatteryEnergy> hours = BatteryHealthCalculator.HourlyFromPower(power, Midnight, Midnight.AddHours(1));

        hours.Count.ShouldBe(1);
        hours[0].ChargedKwh.ShouldBe(1.8, 1e-9);
        hours[0].DischargedKwh.ShouldBe(0.9, 1e-9);
        hours[0].NetKwh.ShouldBe(0.9, 1e-9);
        hours[0].Exact.ShouldBeTrue();
    }

    [TestMethod]
    public void HourlyFromPower_HoldsAReadingAcrossHours()
    {
        List<NumericHistoryEntry> power = [new() { LastChanged = Midnight.AddMinutes(30), State = -2000 }];

        List<HourlyBatteryEnergy> hours = BatteryHealthCalculator.HourlyFromPower(power, Midnight, Midnight.AddHours(3));

        hours.Select(h => h.DischargedKwh).ShouldBe([1.0, 2.0, 2.0], 1e-9);
    }

    [TestMethod]
    public void AnHourKnownOnlyByItsNet_LosesEnergyThatWentBothWays()
    {
        HourlyBatteryEnergy fromNet = HourlyBatteryEnergy.FromNet(Midnight, 0.9);

        fromNet.ChargedKwh.ShouldBe(0.9);
        fromNet.DischargedKwh.ShouldBe(0);
        fromNet.Exact.ShouldBeFalse();
    }

    [TestMethod]
    public void ComputeDay_AddsUpOnlyTheLocalDay_AndATwentyThreeHourDayIsTwentyThree()
    {
        // 2026-03-29 is the spring clock change in London: the day has 23 hours, so it ends an hour earlier in UTC
        (DateTime start, DateTime end) = BatteryHealthCalculator.LocalDayBoundsUtc(new DateOnly(2026, 3, 29), London);
        (end - start).TotalHours.ShouldBe(23);

        (DateTime autumnStart, DateTime autumnEnd) = BatteryHealthCalculator.LocalDayBoundsUtc(new DateOnly(2026, 10, 25), London);
        (autumnEnd - autumnStart).TotalHours.ShouldBe(25);

        // Energy outside the day (the hour before it starts and the hour it ends at) is not counted
        List<HourlyBatteryEnergy> hours = [.. Net(start.AddHours(-1), 5), .. Net(start, 1, 1, 1), .. Net(end, 5)];
        BatteryHealthDayDto day = BatteryHealthCalculator.ComputeDay(new DateOnly(2026, 3, 29), London, hours, [], 20, "recorder", end);
        day.ChargedKwh.ShouldBe(3);
    }

    [TestMethod]
    public void ComputeDay_ReadsTheChargeLevelAtTheStartAndEndOfTheDay()
    {
        List<SocReading> soc = Soc(Midnight.AddHours(-1), 40, 40, 50, 60, 70);
        // The day starts at Midnight (GMT) and its end is beyond the readings, so the end is unknown
        BatteryHealthDayDto day = BatteryHealthCalculator.ComputeDay(new DateOnly(2026, 11, 10), London, Net(Midnight, 1, 1), soc, 20, "history", Midnight);

        day.SocStartPercent.ShouldBe(40);
        day.SocEndPercent.ShouldBeNull();
    }

    // ---------- Which swings count ----------

    [TestMethod]
    public void ACleanLargeCharge_IsASample_WithTheEnergyPerHundredPercent()
    {
        (List<HourlyBatteryEnergy> hours, List<SocReading> soc) = Swing(Midnight, 20, 80, 4, kwhPer100: 21);

        List<CapacitySampleDto> samples = BatteryHealthCalculator.FindSamples(hours, soc);

        samples.Count.ShouldBe(1);
        samples[0].Direction.ShouldBe("charge");
        samples[0].SocFrom.ShouldBe(20);
        samples[0].SocTo.ShouldBe(80);
        samples[0].Kwh.ShouldBe(12.6, 1e-6);
        samples[0].KwhPer100.ShouldBe(21, 1e-6);
        samples[0].Hours.ShouldBe(4);
    }

    [TestMethod]
    public void ACleanLargeDischarge_IsASampleOfTheOtherDirection()
    {
        (List<HourlyBatteryEnergy> hours, List<SocReading> soc) = Swing(Midnight, 85, 35, 5, kwhPer100: 17.7);

        List<CapacitySampleDto> samples = BatteryHealthCalculator.FindSamples(hours, soc);

        samples.Count.ShouldBe(1);
        samples[0].Direction.ShouldBe("discharge");
        samples[0].KwhPer100.ShouldBe(17.7, 1e-6);
    }

    [TestMethod]
    public void AShallowSwing_IsRefused()
    {
        // 20% is below the 30% minimum
        (List<HourlyBatteryEnergy> hours, List<SocReading> soc) = Swing(Midnight, 40, 60, 4, kwhPer100: 21);

        BatteryHealthCalculator.FindSamples(hours, soc).ShouldBeEmpty();
    }

    [TestMethod]
    public void TheEndsWhereTheBmsIsUnreliable_AreTrimmedOff()
    {
        // A full 0 to 100% charge in 8 hours: only the hours wholly inside 12% to 93% count, which is 12.5% to 87.5%
        (List<HourlyBatteryEnergy> hours, List<SocReading> soc) = Swing(Midnight, 0, 100, 8, kwhPer100: 21);

        List<CapacitySampleDto> samples = BatteryHealthCalculator.FindSamples(hours, soc);

        samples.Count.ShouldBe(1);
        samples[0].SocFrom.ShouldBe(12.5);
        samples[0].SocTo.ShouldBe(87.5);
        samples[0].Hours.ShouldBe(6);
        samples[0].KwhPer100.ShouldBe(21, 1e-6);
    }

    [TestMethod]
    public void ASwingThatIsOnlyBigBecauseOfItsEnds_IsRefusedOnceTheyAreTrimmed()
    {
        // 5% to 100% is 95 points, but only 12.5% to 87.5% is inside the band in 4 steps of ~25: still 75. Squeeze it: 2 hours, 50 points each
        (List<HourlyBatteryEnergy> hours, List<SocReading> soc) = Swing(Midnight, 0, 100, 2, kwhPer100: 21);

        // Each hour spans 50 points and neither lies inside the band, so nothing is left
        BatteryHealthCalculator.FindSamples(hours, soc).ShouldBeEmpty();
    }

    [TestMethod]
    public void ANoisySwing_IsRefused_WhereHoursDisagreeAboutWhatAPercentCosts()
    {
        // Steps of 15% at 1, 5, 1 and 5 kWh: a percent costs 6.7 and 33 kWh per 100% in alternate hours, like the owner's evening discharges
        List<HourlyBatteryEnergy> hours = Net(Midnight, -1, -5, -1, -5, 0);
        List<SocReading> soc = Soc(Midnight, 85, 70, 55, 40, 25, 25);

        BatteryHealthCalculator.FindSamples(hours, soc).ShouldBeEmpty();
    }

    [TestMethod]
    public void ASteadySwingWithMildScatter_IsStillAccepted()
    {
        // Hours of 3.0, 3.3, 3.1, 3.2 kWh for 15% steps: within the 30% tolerance
        List<HourlyBatteryEnergy> hours = Net(Midnight, 0, 3.0, 3.3, 3.1, 3.2, 0);
        List<SocReading> soc = Soc(Midnight, 20, 20, 35, 50, 65, 80, 80);

        BatteryHealthCalculator.FindSamples(hours, soc).Count.ShouldBe(1);
    }

    [TestMethod]
    public void ChargeAndDischarge_AreNeverJoinedIntoOneSwing()
    {
        // 5 hours charging 20 to 70, then 5 hours discharging 70 to 20, back to back with no idle hour between
        List<HourlyBatteryEnergy> hours = Net(Midnight, [0, .. Enumerable.Repeat(2.0, 5), .. Enumerable.Repeat(-2.0, 5), 0]);
        List<SocReading> soc = Soc(Midnight, 20, 20, 30, 40, 50, 60, 70, 60, 50, 40, 30, 20, 20);

        List<CapacitySampleDto> samples = BatteryHealthCalculator.FindSamples(hours, soc);

        samples.Select(s => s.Direction).ShouldBe(["charge", "discharge"]);
    }

    [TestMethod]
    public void WhereTheChargeLevelDoesNotFollowTheEnergy_TheSwingIsBroken()
    {
        // Charging, but the level falls 5 points in the fourth hour: that hour is refused and the two halves (20 and 15 points) are too short
        List<HourlyBatteryEnergy> hours = Net(Midnight, 0, 2, 2, 2, 2, 2, 0);
        List<SocReading> soc = Soc(Midnight, 20, 20, 30, 40, 35, 45, 50, 50);

        BatteryHealthCalculator.FindSamples(hours, soc).ShouldBeEmpty();
    }

    [TestMethod]
    public void AGapInTheChargeReadings_IsNotInterpolatedAcross()
    {
        // The readings jump from 20% to 80% over 4 hours with nothing between (the gap is over the 3 hour limit)
        List<HourlyBatteryEnergy> hours = Net(Midnight, 3, 3, 3, 3, 0);
        List<SocReading> soc = [new(Midnight, 20), new(Midnight.AddHours(4), 80), new(Midnight.AddHours(5), 80)];

        BatteryHealthCalculator.FindSamples(hours, soc).ShouldBeEmpty();
    }

    [TestMethod]
    public void TheSameSwing_IsPickedWhetherItsHoursAreReadExactlyOrOnlyByTheirNet()
    {
        // Every hour netted +2 kWh, but read exactly 0.5 kWh of it went back out. The recorder's rows (exact) and the stored
        // history's (net only) must select the same swings, or the trend would compare two selections
        List<HourlyBatteryEnergy> exact =
        [
            new(Midnight, 0, 0, Exact: true),
            .. Enumerable.Range(1, 5).Select(i => new HourlyBatteryEnergy(Midnight.AddHours(i), 2.5, 0.5, Exact: true)),
            new(Midnight.AddHours(6), 0, 0, Exact: true),
        ];
        List<HourlyBatteryEnergy> netted = [.. exact.Select(h => HourlyBatteryEnergy.FromNet(h.HourStartUtc, h.NetKwh))];
        List<SocReading> soc = Soc(Midnight, 20, 20, 30, 40, 50, 60, 70, 70);

        List<CapacitySampleDto> fromExact = BatteryHealthCalculator.FindSamples(exact, soc);
        List<CapacitySampleDto> fromNet = BatteryHealthCalculator.FindSamples(netted, soc);

        fromExact.Count.ShouldBe(1);
        fromNet.Count.ShouldBe(1);
        fromExact[0].Kwh.ShouldBe(fromNet[0].Kwh);
        fromExact[0].KwhPer100.ShouldBe(fromNet[0].KwhPer100);
    }

    [TestMethod]
    public void ADayOfZeroBatteryEnergy_IsNotADay_EvenWhileTheChargeLevelSwings()
    {
        // The owner's stored history before 2026-02-28: 24 hours of exactly 0 kWh while the percentage went 20 to 100 every day
        StoredHistoryDay zeros = new();
        for (int hour = 0; hour < 24; hour++)
        {
            zeros.NetKwhByHour[hour] = 0;
        }

        zeros.Soc.AddRange(Soc(new DateTime(2026, 2, 20, 0, 0, 0, DateTimeKind.Utc), 20, 40, 60, 80, 100, 100));
        Dictionary<DateOnly, StoredHistoryDay> stored = new() { [new DateOnly(2026, 2, 20)] = zeros };

        zeros.HasEnergy.ShouldBeFalse();
        BatteryHealthBackfill.ComputeDay(new DateOnly(2026, 2, 20), stored, London, 20, DateTime.UtcNow).ShouldBeNull();

        // A day that moved energy is one
        StoredHistoryDay active = new();
        active.NetKwhByHour[3] = 2.4;
        active.Soc.AddRange(Soc(new DateTime(2026, 2, 28, 0, 0, 0, DateTimeKind.Utc), 20, 20, 20, 20, 30));
        stored[new DateOnly(2026, 2, 28)] = active;
        active.HasEnergy.ShouldBeTrue();
        BatteryHealthBackfill.ComputeDay(new DateOnly(2026, 2, 28), stored, London, 20, DateTime.UtcNow)!.ChargedKwh.ShouldBe(2.4);
    }

    [TestMethod]
    public void ASwingStillGoingWhenTheDataEnds_IsNotCountedYet()
    {
        // The same charge with no idle hour after it: it may have been cut short, so it waits until the next day's pass sees it end
        (List<HourlyBatteryEnergy> hours, List<SocReading> soc) = Swing(Midnight, 20, 80, 4, kwhPer100: 21);
        hours.RemoveAt(hours.Count - 1);

        BatteryHealthCalculator.FindSamples(hours, soc).ShouldBeEmpty();
    }

    [TestMethod]
    public void ASwingThatBeginsAtTheFirstHourGivenIn_IsNotCounted()
    {
        // The data may have started part way through it
        List<HourlyBatteryEnergy> hours = Net(Midnight, 3, 3, 3, 3, 0);
        List<SocReading> soc = Soc(Midnight, 20, 35, 50, 65, 80, 80);

        BatteryHealthCalculator.FindSamples(hours, soc).ShouldBeEmpty();
        // Given an idle hour first, it is whole
        List<HourlyBatteryEnergy> withLead = Net(Midnight.AddHours(-1), [0, 3, 3, 3, 3, 0]);
        BatteryHealthCalculator.FindSamples(withLead, [new SocReading(Midnight.AddHours(-1), 20), .. soc]).Count.ShouldBe(1);
    }

    [TestMethod]
    public void TheEstimate_ScalesWithTheBattery_NotWithAnyBuiltInCapacity()
    {
        // The same swing in percent on a 15 kWh and a 20.4 kWh battery gives each its own energy per 100%
        (List<HourlyBatteryEnergy> small, List<SocReading> smallSoc) = Swing(Midnight, 20, 80, 4, kwhPer100: 15);
        (List<HourlyBatteryEnergy> large, List<SocReading> largeSoc) = Swing(Midnight, 20, 80, 4, kwhPer100: 20.4);

        BatteryHealthCalculator.FindSamples(small, smallSoc).Single().KwhPer100.ShouldBe(15, 1e-6);
        BatteryHealthCalculator.FindSamples(large, largeSoc).Single().KwhPer100.ShouldBe(20.4, 1e-6);
    }

    [TestMethod]
    public void ASwingBelongsToTheDayItEndsIn()
    {
        // Charging 22:00 to 02:00 (GMT): it ends on the 11th, so the 10th has no sample and the 11th has it
        DateTime start = Midnight.AddHours(-3);
        List<HourlyBatteryEnergy> hours = Net(start, [0, .. Enumerable.Repeat(3.0, 4), 0, 0]);
        List<SocReading> soc = Soc(start, 20, 20, 35, 50, 65, 80, 80, 80);
        // The readings place the swing from 22:00 on the 9th... shift: hours[1] starts at 22:00 on the 9th
        BatteryHealthDayDto ninth = BatteryHealthCalculator.ComputeDay(new DateOnly(2026, 11, 9), London, hours, soc, 20, "history", Midnight);
        BatteryHealthDayDto tenth = BatteryHealthCalculator.ComputeDay(new DateOnly(2026, 11, 10), London, hours, soc, 20, "history", Midnight);

        ninth.Samples.ShouldBeEmpty();
        tenth.Samples.Count.ShouldBe(1);
        tenth.Samples[0].Hours.ShouldBe(4);
    }

    // ---------- Summary: efficiency ----------

    private static BatteryHealthDayDto Day(string date, double charged, double discharged, double socStart, double socEnd, string source = "recorder") => new()
    {
        Date = date,
        ChargedKwh = charged,
        DischargedKwh = discharged,
        CapacityKwh = 20,
        FullCycles = discharged / 20,
        SocStartPercent = socStart,
        SocEndPercent = socEnd,
        Source = source,
    };

    private static List<BatteryHealthDayDto> Days(int count, double charged, double discharged, double socStart, double socEnd, string source = "recorder") =>
        [.. Enumerable.Range(0, count).Select(i => Day(new DateOnly(2026, 11, 1).AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), charged, discharged, socStart, socEnd, source))];

    [TestMethod]
    public void Efficiency_IsEnergyOutOverEnergyIn_WhenTheChargeLevelIsUnchanged()
    {
        EfficiencyDto? efficiency = BatteryHealthSummarizer.Efficiency(Days(10, 10, 9, 50, 50), kwhPer100: 18, minimumDays: 7);

        efficiency.ShouldNotBeNull();
        efficiency.Percent.ShouldBe(90);
        efficiency.StoredChangeKwh.ShouldBe(0);
    }

    [TestMethod]
    public void Efficiency_CreditsEnergyStillStoredAtTheEnd()
    {
        // 100 kWh in, 80 out, and the battery ends 20 points fuller: that 20% (3.6 kWh at 18 per 100) is not lost
        List<BatteryHealthDayDto> days = Days(10, 10, 8, 50, 52);

        EfficiencyDto? efficiency = BatteryHealthSummarizer.Efficiency(days, kwhPer100: 18, minimumDays: 7);

        efficiency.ShouldNotBeNull();
        efficiency.SocChangePercent.ShouldBe(20);
        efficiency.StoredChangeKwh.ShouldBe(3.6, 1e-9);
        efficiency.Percent.ShouldBe(83.6, 1e-9);
    }

    [TestMethod]
    public void Efficiency_DoesNotCreditEnergyTheBatteryStartedWith()
    {
        // 100 kWh in, 105 out, the battery ends 20 points emptier: the extra 3.6 kWh out was never put in during the window
        List<BatteryHealthDayDto> days = Days(10, 10, 10.5, 60, 58);

        EfficiencyDto? efficiency = BatteryHealthSummarizer.Efficiency(days, kwhPer100: 18, minimumDays: 7);

        efficiency.ShouldNotBeNull();
        efficiency.StoredChangeKwh.ShouldBe(-3.6, 1e-9);
        efficiency.Percent.ShouldBe(101.4, 1e-9);
    }

    [TestMethod]
    public void Efficiency_IsNotClaimedFromTooFewDaysOrTooLittleEnergy()
    {
        BatteryHealthSummarizer.Efficiency(Days(6, 10, 9, 50, 50), 18, minimumDays: 7).ShouldBeNull();
        // 14 days but only 4.4 kWh in, like the owner's first fortnight, which read 276%
        BatteryHealthSummarizer.Efficiency(Days(14, 0.3, 1, 50, 45), 18, minimumDays: 7).ShouldBeNull();
    }

    [TestMethod]
    public void Efficiency_SaysHowManyOfItsDaysAreFromTheHourlyHistory()
    {
        List<BatteryHealthDayDto> days = [.. Days(5, 10, 9, 50, 50, "recorder"), .. Days(5, 10, 9, 50, 50, "history").Select(d => { d.Date = "2026-10-" + d.Date[^2..]; return d; })];

        EfficiencyDto? efficiency = BatteryHealthSummarizer.Efficiency(days, 18, minimumDays: 7);

        efficiency.ShouldNotBeNull();
        efficiency.ApproximateDays.ShouldBe(5);
        efficiency.Days.ShouldBe(10);
    }

    // ---------- Summary: throughput and cycles ----------

    [TestMethod]
    public void Throughput_IsTheSumOfStoredDays_AndSaysFromWhen_WithoutAnInverterCounter()
    {
        BatteryHealthSummaryDto summary = BatteryHealthSummarizer.Summarize(Days(10, 10, 9, 50, 50), 20, 19.69, 63_600)!;

        summary.ThroughputSource.ShouldBe("stored-history");
        summary.ThroughputSince.ShouldBe("2026-11-01");
        summary.ThroughputKwh.ShouldBe(90);
        summary.WarrantyPercent!.Value.ShouldBe(0.1, 1e-9);
        summary.CyclesTotal.ShouldBe(4.6, 1e-9);
    }

    [TestMethod]
    public void Cycles_FollowTheCapacityInTheSettingsNow_NotTheOneTheRowsWereWrittenWith()
    {
        // The first backfill ran with the nominal 20.4 (each row says so); the owner then entered 19.69
        List<BatteryHealthDayDto> days = Days(10, 10, 9, 50, 50);
        days.ForEach(d => { d.CapacityKwh = 20.4; d.FullCycles = d.DischargedKwh / 20.4; });

        BatteryHealthSummaryDto before = BatteryHealthSummarizer.Summarize(days, 20.4, null, null)!;
        BatteryHealthSummaryDto after = BatteryHealthSummarizer.Summarize(days, 20.4, 19.69, null)!;

        before.CyclesTotal.ShouldBe(Math.Round(90 / 20.4, 1), 1e-9);
        after.CyclesTotal.ShouldBe(Math.Round(90 / 19.69, 1), 1e-9);
        after.CyclesTotal.ShouldBeGreaterThan(before.CyclesTotal);
    }

    [TestMethod]
    public void Throughput_SeedsFromTheInvertersLifetimeCounter_WhenThereIsOne()
    {
        List<BatteryHealthDayDto> days = Days(10, 10, 9, 50, 50);
        days[^1].LifetimeDischargedKwh = 5400;

        BatteryHealthSummaryDto summary = BatteryHealthSummarizer.Summarize(days, 20.4, 19.69, 63_600)!;

        summary.ThroughputSource.ShouldBe("inverter-counter");
        summary.ThroughputSince.ShouldBeNull();
        summary.ThroughputKwh.ShouldBe(5400);
        summary.CyclesTotal.ShouldBe(5400 / 19.69, 0.1);
        summary.WarrantyPercent!.Value.ShouldBe(8.5, 0.05);
    }

    [TestMethod]
    public void TheWarrantyBar_IsHiddenWhenTheHouseHasNoLimit()
    {
        BatteryHealthSummaryDto summary = BatteryHealthSummarizer.Summarize(Days(10, 10, 9, 50, 50), 15, null, null)!;

        summary.WarrantyThroughputKwh.ShouldBeNull();
        summary.WarrantyPercent.ShouldBeNull();
        summary.UsableCapacityKwh.ShouldBe(15);
        summary.UsableCapacityEntered.ShouldBeFalse();
    }

    [TestMethod]
    public void NoDays_GiveNoSummary()
    {
        BatteryHealthSummarizer.Summarize([], 20, null, null).ShouldBeNull();
    }

    [TestMethod]
    public void TheInvertersOwnStateOfHealth_IsCarriedThroughWhenItHasOne()
    {
        List<BatteryHealthDayDto> days = Days(10, 10, 9, 50, 50);
        days[3].InverterStateOfHealthPercent = 99;
        days[8].InverterStateOfHealthPercent = 98;

        BatteryHealthSummaryDto summary = BatteryHealthSummarizer.Summarize(days, 20, null, null)!;

        summary.InverterStateOfHealthPercent.ShouldBe(98);
        summary.InverterStateOfHealthDate.ShouldBe("2026-11-09");
    }

    // ---------- Summary: the capacity estimate ----------

    private static CapacitySampleDto Sample(string direction, double per100) => new()
    {
        Direction = direction,
        KwhPer100 = per100,
        Kwh = per100 / 2,
        SocFrom = 20,
        SocTo = 70,
        Hours = 4,
        Start = "2026-11-01T00:00:00Z",
        End = "2026-11-01T04:00:00Z",
    };

    private static BatteryHealthDayDto WithSamples(string date, params CapacitySampleDto[] samples)
    {
        BatteryHealthDayDto day = Day(date, 10, 9, 50, 50);
        day.Samples = [.. samples];
        return day;
    }

    [TestMethod]
    public void TheEstimate_KeepsChargeAndDischargeApart_AndReportsTheirSpread()
    {
        List<BatteryHealthDayDto> days = [];
        for (int i = 0; i < 6; i++)
        {
            days.Add(WithSamples($"2026-11-0{i + 1}", Sample("charge", 21 + i * 0.2), Sample("discharge", 17 + i * 0.4)));
        }

        CapacityEstimateDto estimate = BatteryHealthSummarizer.Summarize(days, 20.4, 19.69, null)!.Capacity;

        estimate.SampleCount.ShouldBe(12);
        estimate.Charge!.Count.ShouldBe(6);
        estimate.Charge.Median.ShouldBe(21.5, 1e-9);
        estimate.Charge.P25.ShouldBeLessThan(estimate.Charge.Median);
        estimate.Charge.P75.ShouldBeGreaterThan(estimate.Charge.Median);
        estimate.Discharge!.Median.ShouldBe(18, 1e-9);
        // The stored energy is the geometric mean of the two medians: a figure between them, not an average of mixed samples
        estimate.StoredKwh!.Median.ShouldBe(Math.Sqrt(21.5 * 18), 0.01);
        estimate.StoredKwh.Low.ShouldBeLessThan(estimate.StoredKwh.Median);
        estimate.StoredKwh.High.ShouldBeGreaterThan(estimate.StoredKwh.Median);
        estimate.PercentOfUsable!.Value.ShouldBe(estimate.StoredKwh.Median / 19.69 * 100, 0.1);
    }

    [TestMethod]
    public void TheStoredEstimate_NeedsEnoughSamplesInBothDirections()
    {
        List<BatteryHealthDayDto> days = [.. Enumerable.Range(1, 6).Select(i => WithSamples($"2026-11-0{i}", Sample("charge", 21)))];
        days.Add(WithSamples("2026-11-07", Sample("discharge", 18)));

        CapacityEstimateDto estimate = BatteryHealthSummarizer.Summarize(days, 20.4, null, null)!.Capacity;

        estimate.Charge!.Count.ShouldBe(6);
        estimate.Discharge!.Count.ShouldBe(1);
        estimate.StoredKwh.ShouldBeNull();
        estimate.PercentOfUsable.ShouldBeNull();
    }

    [TestMethod]
    public void TheTrend_HasOnePointPerMonth_AndWithholdsAThinMonth()
    {
        List<BatteryHealthDayDto> days =
        [
            WithSamples("2026-10-01", Sample("charge", 21), Sample("discharge", 18)),
            WithSamples("2026-10-02", Sample("charge", 21), Sample("discharge", 18)),
            WithSamples("2026-10-03", Sample("charge", 21), Sample("discharge", 18)),
            WithSamples("2026-11-01", Sample("charge", 20), Sample("discharge", 17)),
        ];

        List<CapacityPeriodDto> trend = BatteryHealthSummarizer.Summarize(days, 20.4, null, null)!.Capacity.Trend;

        trend.Select(p => p.Month).ShouldBe(["2026-10", "2026-11"]);
        trend[0].Stored.ShouldNotBeNull();
        trend[1].Charge.ShouldBeNull();
        trend[1].Stored.ShouldBeNull();
    }

    [TestMethod]
    public void TheChange_IsNotKnownUntilThereAreMonthsOfSamples()
    {
        List<BatteryHealthDayDto> days = [.. Enumerable.Range(1, 20).Select(i => WithSamples(new DateOnly(2026, 11, 1).AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Sample("charge", 21)))];

        CapacityChangeDto change = BatteryHealthSummarizer.Summarize(days, 20.4, null, null)!.Capacity.Change;

        change.Known.ShouldBeFalse();
        change.Reason.ShouldNotBeNull();
    }

    private static List<BatteryHealthDayDto> SamplesOverSixMonths(double earlyCharge, double lateCharge)
    {
        // Every second day for 190 days: 3 samples a day early on, and a different level in the last stretch
        DateOnly first = new(2026, 3, 1);
        List<BatteryHealthDayDto> days = [];
        for (int i = 0; i < 190; i += 2)
        {
            double level = i < 100 ? earlyCharge : lateCharge;
            double jitter = (i % 6 - 2.5) * 0.1;
            days.Add(WithSamples(first.AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Sample("charge", level + jitter), Sample("charge", level - jitter), Sample("discharge", 18 + jitter)));
        }

        return days;
    }

    [TestMethod]
    public void ARealDrop_IsReportedAsKnownAndSignificant()
    {
        CapacityChangeDto change = BatteryHealthSummarizer.Summarize(SamplesOverSixMonths(21, 19.5), 20.4, null, null)!.Capacity.Change;

        change.Known.ShouldBeTrue();
        change.ChargeChangePercent!.Value.ShouldBe(-7.1, 0.3);
        change.ChargeSignificant.ShouldBeTrue();
    }

    [TestMethod]
    public void NoChange_IsKnown_ButNotSignificant()
    {
        CapacityChangeDto change = BatteryHealthSummarizer.Summarize(SamplesOverSixMonths(21, 21), 20.4, null, null)!.Capacity.Change;

        change.Known.ShouldBeTrue();
        change.ChargeSignificant.ShouldBeFalse();
        Math.Abs(change.ChargeChangePercent!.Value).ShouldBeLessThan(1);
    }

    // ---------- Storage and scheduling ----------

    [TestMethod]
    public void ADayRow_SurvivesTheStorageRecord_SamplesIncluded()
    {
        BatteryHealthDayDto day = WithSamples("2026-11-01", Sample("charge", 21), Sample("discharge", 18));
        day.LifetimeChargedKwh = 6000;
        day.MadeAt = "2026-11-02T03:00:00.0000000Z";

        BatteryHealthDayDto back = BatteryHealthStorageService.ToDto(BatteryHealthStorageService.ToRecord("house", day), indexOnly: false);

        back.Date.ShouldBe("2026-11-01");
        back.Samples.Select(s => (s.Direction, s.KwhPer100)).ShouldBe([("charge", 21.0), ("discharge", 18.0)]);
        back.LifetimeChargedKwh.ShouldBe(6000);
        back.LifetimeDischargedKwh.ShouldBeNull();
        BatteryHealthStorageService.ToDto(BatteryHealthStorageService.ToRecord("house", day), indexOnly: true).Samples.ShouldBeEmpty();
    }

    [TestMethod]
    public void TheDailyPass_RunsAtThreeInTheMorning()
    {
        DateTime evening = new(2026, 11, 10, 21, 0, 0);
        DateTime twoAm = new(2026, 11, 10, 2, 0, 0);

        BatteryHealthService.DelayUntilNextRun(evening).ShouldBe(TimeSpan.FromHours(6));
        BatteryHealthService.DelayUntilNextRun(twoAm).ShouldBe(TimeSpan.FromHours(1));
    }

    [TestMethod]
    public void AnEntityTheHouseDidNotName_FallsBackToTheSolaxOne()
    {
        BatteryHealthService.Id(null, BatteryHealthService.DefaultLifetimeChargeId).ShouldBe("sensor.solax_inverter_battery_input_energy_total");
        BatteryHealthService.Id("  ", BatteryHealthService.DefaultStateOfHealthId).ShouldBe("sensor.solax_inverter_battery_state_of_health");
        BatteryHealthService.Id("sensor.other_battery_soh", BatteryHealthService.DefaultStateOfHealthId).ShouldBe("sensor.other_battery_soh");
    }
}
