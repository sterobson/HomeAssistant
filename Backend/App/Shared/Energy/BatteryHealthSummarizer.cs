using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace HomeAssistant.Shared.Energy;

/// <summary>
/// Works the "Battery health" summary out of the stored daily rows (pure; linked into the Functions project, which
/// calls it when the battery page asks, so the figures follow a change of the house's settings at once).
/// </summary>
public static class BatteryHealthSummarizer
{
    /// <summary>A direction needs this many samples in a month before the month shows a value for it.</summary>
    public const int MinimumSamplesPerPeriod = 3;

    /// <summary>Both directions need this many samples before the stored-energy estimate is made at all.</summary>
    public const int MinimumSamplesForEstimate = 5;

    /// <summary>The first and last samples must be at least this many days apart before a trend is claimed.</summary>
    public const int MinimumTrendDays = 120;

    /// <summary>The early and late stretches that are compared each span this many days...</summary>
    public const int TrendStretchDays = 60;

    /// <summary>...and each needs at least this many samples of the direction.</summary>
    public const int MinimumSamplesPerStretch = 15;

    /// <summary>A window's efficiency is only worked out from at least this many days.</summary>
    public const int MinimumEfficiencyDays = 7;

    /// <summary>A calendar month shows an efficiency from at least this many days.</summary>
    public const int MinimumEfficiencyMonthDays = 10;

    /// <summary>
    /// A window's efficiency needs at least this much energy charged: with less, a few kWh left in the battery or a bit of
    /// start-up energy swamps the ratio (the owner's first fortnight, with 4 kWh in, read 276%).
    /// </summary>
    public const double MinimumEfficiencyChargedKwh = 50;

    /// <summary>The "last 30 days" window.</summary>
    public const int RecentWindowDays = 30;

    /// <summary>
    /// The summary of <paramref name="days"/>. <paramref name="ratedCapacityKwh"/>, <paramref name="usableCapacityKwh"/> and
    /// <paramref name="warrantyThroughputKwh"/> are the house's own settings (null when not set). Returns null with no days.
    /// </summary>
    public static BatteryHealthSummaryDto? Summarize(
        IReadOnlyList<BatteryHealthDayDto> days, double? ratedCapacityKwh, double? usableCapacityKwh, double? warrantyThroughputKwh)
    {
        if (days.Count == 0)
        {
            return null;
        }

        List<BatteryHealthDayDto> ordered = [.. days.OrderBy(d => d.Date, StringComparer.Ordinal)];
        bool usableEntered = usableCapacityKwh is > 0;
        double? usable = usableEntered ? usableCapacityKwh : (ratedCapacityKwh is > 0 ? ratedCapacityKwh : null);

        BatteryHealthSummaryDto summary = new()
        {
            FirstDay = ordered[0].Date,
            LastDay = ordered[^1].Date,
            DayCount = ordered.Count,
            RecorderDays = ordered.Count(d => d.Source == "recorder"),
            HistoryDays = ordered.Count(d => d.Source != "recorder"),
            RatedCapacityKwh = ratedCapacityKwh is > 0 ? ratedCapacityKwh : null,
            UsableCapacityKwh = usable,
            UsableCapacityEntered = usableEntered,
            ChargedTotalKwh = Round(ordered.Sum(d => d.ChargedKwh), 1),
            DischargedTotalKwh = Round(ordered.Sum(d => d.DischargedKwh), 1),
            WarrantyThroughputKwh = warrantyThroughputKwh is > 0 ? warrantyThroughputKwh : null,
            Capacity = EstimateCapacity(ordered, usable)
        };

        // Throughput: the inverter's own lifetime counter beats the sum of the days we stored, since the battery is
        // older than the stored history.
        BatteryHealthDayDto? withCounter = ordered.LastOrDefault(d => d.LifetimeDischargedKwh is > 0);
        if (withCounter != null)
        {
            summary.ThroughputKwh = Round(withCounter.LifetimeDischargedKwh!.Value, 1);
            summary.ThroughputSource = "inverter-counter";
            summary.ThroughputSince = null;
        }
        else
        {
            summary.ThroughputKwh = summary.DischargedTotalKwh;
            summary.ThroughputSource = "stored-history";
            summary.ThroughputSince = ordered[0].Date;
        }

        // Cycles follow the capacity in the house's settings *now* (the page names it beside the figure), not the one each row was
        // written with: the first backfill may run before anyone enters the maker's usable figure. A row's own FullCycles is what
        // it was at the time; only with no capacity at all are those added up.
        summary.CyclesTotal = usable is > 0 ? Round(summary.ThroughputKwh / usable.Value, 1) : Round(ordered.Sum(d => d.FullCycles), 1);

        if (summary.WarrantyThroughputKwh is > 0)
        {
            summary.WarrantyPercent = Round(summary.ThroughputKwh / summary.WarrantyThroughputKwh.Value * 100, 1);
        }

        // The correction in the efficiency values a change of charge at what a kWh of charge delivers: the discharge side's
        // median when there is one, else the usable capacity.
        double per100 = summary.Capacity.Discharge?.Median ?? usable ?? 0;

        List<BatteryHealthDayDto> withSoc = [.. ordered.Where(d => d.SocStartPercent != null && d.SocEndPercent != null)];
        summary.EfficiencyAllTime = Efficiency(withSoc, per100, MinimumEfficiencyDays);

        DateOnly last = DateOnly.ParseExact(summary.LastDay, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        string recentFrom = last.AddDays(-(RecentWindowDays - 1)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        summary.EfficiencyLast30Days = Efficiency([.. withSoc.Where(d => string.CompareOrdinal(d.Date, recentFrom) >= 0)], per100, MinimumEfficiencyDays);

        foreach (IGrouping<string, BatteryHealthDayDto> month in withSoc.GroupBy(d => d.Date[..7]).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            EfficiencyDto? monthly = Efficiency([.. month], per100, MinimumEfficiencyMonthDays);
            if (monthly != null)
            {
                summary.EfficiencyByMonth.Add(monthly);
            }
        }

        BatteryHealthDayDto? withHealth = ordered.LastOrDefault(d => d.InverterStateOfHealthPercent is > 0);
        if (withHealth != null)
        {
            summary.InverterStateOfHealthPercent = Round(withHealth.InverterStateOfHealthPercent!.Value, 1);
            summary.InverterStateOfHealthDate = withHealth.Date;
        }

        return summary;
    }

    /// <summary>
    /// Round-trip efficiency over <paramref name="days"/>: (out + change in stored energy) ÷ in. The change in the state of
    /// charge is worth <paramref name="kwhPer100"/> per 100%, so a battery that ends the window fuller than it began gets
    /// credit for the energy it still holds, and one that ends emptier is not credited for energy it started with. Null
    /// with fewer than <paramref name="minimumDays"/> days or less than <see cref="MinimumEfficiencyChargedKwh"/> charged. Only days whose state of charge is known should be passed.
    /// </summary>
    public static EfficiencyDto? Efficiency(IReadOnlyList<BatteryHealthDayDto> days, double kwhPer100, int minimumDays)
    {
        if (days.Count < minimumDays)
        {
            return null;
        }

        double charged = days.Sum(d => d.ChargedKwh);
        double discharged = days.Sum(d => d.DischargedKwh);
        if (charged < MinimumEfficiencyChargedKwh)
        {
            return null;
        }

        // The sum of each day's change, which is the window's change when the days are consecutive and the best available when not
        double socChange = days.Sum(d => (d.SocEndPercent ?? 0) - (d.SocStartPercent ?? 0));
        double stored = socChange / 100 * kwhPer100;
        List<BatteryHealthDayDto> sorted = [.. days.OrderBy(d => d.Date, StringComparer.Ordinal)];

        return new EfficiencyDto
        {
            Percent = Round((discharged + stored) / charged * 100, 1),
            ChargedKwh = Round(charged, 1),
            DischargedKwh = Round(discharged, 1),
            SocChangePercent = Round(socChange, 1),
            StoredChangeKwh = Round(stored, 2),
            Days = days.Count,
            ApproximateDays = days.Count(d => d.Source != "recorder"),
            From = sorted[0].Date,
            To = sorted[^1].Date
        };
    }

    /// <summary>The capacity estimate from every day's samples. Charge and discharge are kept apart throughout.</summary>
    public static CapacityEstimateDto EstimateCapacity(IReadOnlyList<BatteryHealthDayDto> days, double? usableCapacityKwh)
    {
        List<(string Day, CapacitySampleDto Sample)> all = [.. days.SelectMany(d => d.Samples.Select(s => (d.Date, s)))];
        List<(string Day, CapacitySampleDto Sample)> charge = [.. all.Where(x => x.Sample.Direction == "charge")];
        List<(string Day, CapacitySampleDto Sample)> discharge = [.. all.Where(x => x.Sample.Direction != "charge")];

        CapacityEstimateDto estimate = new()
        {
            SampleCount = all.Count,
            Charge = Stats(charge.Select(x => x.Sample.KwhPer100)),
            Discharge = Stats(discharge.Select(x => x.Sample.KwhPer100))
        };

        if (estimate.Charge?.Count >= MinimumSamplesForEstimate && estimate.Discharge?.Count >= MinimumSamplesForEstimate)
        {
            estimate.StoredKwh = GeometricMean(
                new SpreadDto { Median = estimate.Charge.Median, Low = estimate.Charge.P25, High = estimate.Charge.P75 },
                new SpreadDto { Median = estimate.Discharge.Median, Low = estimate.Discharge.P25, High = estimate.Discharge.P75 });
            if (usableCapacityKwh is > 0)
            {
                estimate.PercentOfUsable = Round(estimate.StoredKwh.Median / usableCapacityKwh.Value * 100, 1);
            }
        }

        foreach (IGrouping<string, (string Day, CapacitySampleDto Sample)> month in all.GroupBy(x => x.Day[..7]).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            List<double> monthCharge = [.. month.Where(x => x.Sample.Direction == "charge").Select(x => x.Sample.KwhPer100)];
            List<double> monthDischarge = [.. month.Where(x => x.Sample.Direction != "charge").Select(x => x.Sample.KwhPer100)];
            CapacityPeriodDto period = new()
            {
                Month = month.Key,
                ChargeCount = monthCharge.Count,
                DischargeCount = monthDischarge.Count,
                Charge = monthCharge.Count >= MinimumSamplesPerPeriod ? Quartiles(monthCharge) : null,
                Discharge = monthDischarge.Count >= MinimumSamplesPerPeriod ? Quartiles(monthDischarge) : null
            };
            if (period.Charge != null && period.Discharge != null)
            {
                period.Stored = GeometricMean(period.Charge, period.Discharge);
            }

            estimate.Trend.Add(period);
        }

        estimate.Change = Change(charge, discharge);
        return estimate;
    }

    private static CapacityChangeDto Change(List<(string Day, CapacitySampleDto Sample)> charge, List<(string Day, CapacitySampleDto Sample)> discharge)
    {
        List<string> days = [.. charge.Concat(discharge).Select(x => x.Day).Order(StringComparer.Ordinal)];
        CapacityChangeDto change = new();
        if (days.Count == 0)
        {
            change.Reason = "No samples yet";
            return change;
        }

        DateOnly first = DateOnly.ParseExact(days[0], "yyyy-MM-dd", CultureInfo.InvariantCulture);
        DateOnly last = DateOnly.ParseExact(days[^1], "yyyy-MM-dd", CultureInfo.InvariantCulture);
        change.EarlyFrom = first.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        change.EarlyTo = first.AddDays(TrendStretchDays - 1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        change.LateFrom = last.AddDays(-(TrendStretchDays - 1)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        change.LateTo = last.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        int span = last.DayNumber - first.DayNumber;
        if (span < MinimumTrendDays)
        {
            change.Reason = $"The samples span {span} days; a trend needs {MinimumTrendDays}";
            return change;
        }

        (double? chargeChange, bool chargeSignificant) = ChangeOf(charge, change);
        (double? dischargeChange, bool dischargeSignificant) = ChangeOf(discharge, change);
        change.ChargeChangePercent = chargeChange;
        change.DischargeChangePercent = dischargeChange;
        change.ChargeSignificant = chargeSignificant;
        change.DischargeSignificant = dischargeSignificant;
        change.Known = chargeChange != null || dischargeChange != null;
        if (!change.Known)
        {
            change.Reason = $"Fewer than {MinimumSamplesPerStretch} samples in the first or the last {TrendStretchDays} days";
        }

        return change;
    }

    private static (double? Percent, bool Significant) ChangeOf(List<(string Day, CapacitySampleDto Sample)> samples, CapacityChangeDto stretches)
    {
        List<double> early = [.. samples.Where(x => string.CompareOrdinal(x.Day, stretches.EarlyTo) <= 0).Select(x => x.Sample.KwhPer100)];
        List<double> late = [.. samples.Where(x => string.CompareOrdinal(x.Day, stretches.LateFrom) >= 0).Select(x => x.Sample.KwhPer100)];
        if (early.Count < MinimumSamplesPerStretch || late.Count < MinimumSamplesPerStretch)
        {
            return (null, false);
        }

        SpreadDto early25 = Quartiles(early);
        SpreadDto late25 = Quartiles(late);
        if (early25.Median <= 0)
        {
            return (null, false);
        }

        double difference = late25.Median - early25.Median;
        double combinedError = Math.Sqrt(Math.Pow(StandardErrorOfMedian(early25, early.Count), 2) + Math.Pow(StandardErrorOfMedian(late25, late.Count), 2));
        return (Round(difference / early25.Median * 100, 1), Math.Abs(difference) > 2 * combinedError);
    }

    // For a roughly normal spread, the standard deviation is the interquartile range ÷ 1.349 and the median's standard error is 1.2533 × that ÷ √n.
    private static double StandardErrorOfMedian(SpreadDto spread, int count) =>
        1.2533 * ((spread.High - spread.Low) / 1.349) / Math.Sqrt(count);

    private static SpreadDto GeometricMean(SpreadDto a, SpreadDto b) => new()
    {
        Median = Round(Math.Sqrt(a.Median * b.Median), 2),
        Low = Round(Math.Sqrt(a.Low * b.Low), 2),
        High = Round(Math.Sqrt(a.High * b.High), 2)
    };

    private static SpreadDto Quartiles(IReadOnlyCollection<double> values)
    {
        List<double> sorted = [.. values.Order()];
        return new SpreadDto
        {
            Median = Round(Percentile(sorted, 0.5), 2),
            Low = Round(Percentile(sorted, 0.25), 2),
            High = Round(Percentile(sorted, 0.75), 2)
        };
    }

    private static DirectionStatsDto? Stats(IEnumerable<double> values)
    {
        List<double> sorted = [.. values.Order()];
        if (sorted.Count == 0)
        {
            return null;
        }

        return new DirectionStatsDto
        {
            Count = sorted.Count,
            Median = Round(Percentile(sorted, 0.5), 2),
            P10 = Round(Percentile(sorted, 0.1), 2),
            P25 = Round(Percentile(sorted, 0.25), 2),
            P75 = Round(Percentile(sorted, 0.75), 2),
            P90 = Round(Percentile(sorted, 0.9), 2),
            Min = Round(sorted[0], 2),
            Max = Round(sorted[^1], 2)
        };
    }

    /// <summary>The <paramref name="fraction"/> percentile (0 to 1) of an ascending list, interpolating between neighbours.</summary>
    public static double Percentile(IReadOnlyList<double> sortedAscending, double fraction)
    {
        if (sortedAscending.Count == 1)
        {
            return sortedAscending[0];
        }

        double position = fraction * (sortedAscending.Count - 1);
        int below = (int)Math.Floor(position);
        int above = Math.Min(below + 1, sortedAscending.Count - 1);
        return sortedAscending[below] + (sortedAscending[above] - sortedAscending[below]) * (position - below);
    }

    private static double Round(double value, int digits) => Math.Round(value, digits, MidpointRounding.AwayFromZero);
}
