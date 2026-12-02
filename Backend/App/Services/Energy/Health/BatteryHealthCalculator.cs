using HomeAssistant.Shared;
using HomeAssistant.Shared.Energy;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace HomeAssistant.Services.Energy.Health;

/// <summary>The energy that went into and out of the battery in one clock hour, kWh, at the battery terminals.</summary>
/// <param name="HourStartUtc">The start of the hour (UTC).</param>
/// <param name="ChargedKwh">Into the battery. Always at least 0.</param>
/// <param name="DischargedKwh">Out of the battery. Always at least 0.</param>
/// <param name="Exact">True when charge and discharge inside the hour were told apart (the recorder's readings). False when only the
/// hour's net was known (the stored hourly history): then one of the two is 0 and the energy that went both ways inside the hour is lost.</param>
public record HourlyBatteryEnergy(DateTime HourStartUtc, double ChargedKwh, double DischargedKwh, bool Exact)
{
    public double NetKwh => ChargedKwh - DischargedKwh;

    /// <summary>An hour whose net was known and not its parts: positive is charge, negative discharge.</summary>
    public static HourlyBatteryEnergy FromNet(DateTime hourStartUtc, double netKwh) =>
        new(hourStartUtc, Math.Max(0, netKwh), Math.Max(0, -netKwh), Exact: false);
}

/// <summary>A reading of the battery's state of charge, percent.</summary>
public record SocReading(DateTime TimeUtc, double Percent);

/// <summary>
/// Turns a battery's energy and state-of-charge readings into the daily health figures (2026-12-02): energy in and out,
/// full-cycle equivalents, and the "clean, large swings" the capacity estimate is made of. Pure, so it can be tested
/// and replayed against stored history. Nothing here knows the size of any particular battery.
/// </summary>
public static class BatteryHealthCalculator
{
    /// <summary>A swing must change the state of charge by at least this much (percentage points) to count.</summary>
    public const double MinimumSwingPercent = 30;

    /// <summary>
    /// Only the part of a swing between these two charge levels counts. Below the low one the battery is near the inverter's
    /// own floor, and above the high one the BMS tapers the charge and tops up its cells: measured on the owner's battery the
    /// last few percent cost half as much again per percent (33 against 21 kWh per 100%).
    /// </summary>
    public const double BandLowPercent = 12;
    public const double BandHighPercent = 93;

    /// <summary>An hour that moved less than this in either direction breaks a swing (the battery was idle).</summary>
    public const double MinimumHourKwh = 0.15;

    /// <summary>With exact readings, an hour that also went the other way by more than this share of its main direction breaks a swing.</summary>
    public const double MaximumOppositeShare = 0.05;

    /// <summary>The state of charge may creep against the direction of an hour's energy by this much (it is read in whole percent).</summary>
    public const double SocNoisePercent = 0.6;

    /// <summary>Only hours that moved the state of charge by at least this much are used to judge how steady a swing is.</summary>
    public const double MinimumRatioHourPercent = 2.5;

    /// <summary>At least this many such hours are needed to judge a swing.</summary>
    public const int MinimumRatioHours = 3;

    /// <summary>
    /// A swing is noisy, and rejected, when the median absolute deviation of its hours' kWh per 1% is more than this share of
    /// their median. A steady forced charge scatters at 0.05-0.15; the owner's evening discharges that read 6 to 20 kWh per
    /// 100% in different hours scatter far more.
    /// </summary>
    public const double MaximumRatioSpread = 0.3;

    /// <summary>The state of charge is only interpolated between readings this far apart; a longer gap means it is unknown.</summary>
    public static readonly TimeSpan MaximumSocGap = TimeSpan.FromHours(3);

    /// <summary>How far before a day's start the hours handed to <see cref="ComputeDay"/> should reach, so a swing that began the evening before is whole.</summary>
    public static readonly TimeSpan LookBack = TimeSpan.FromHours(12);

    /// <summary>How far after a day's end they should reach, so a swing still going at midnight is seen to end (or not).</summary>
    public static readonly TimeSpan LookAhead = TimeSpan.FromHours(3);

    /// <summary>
    /// The capacity cycles are counted against: the house's usable capacity when set, else its nominal capacity, else 0 (no
    /// cycles). Read per house, never assumed.
    /// </summary>
    public static double CapacityForCycles(BatterySettingsDto? battery)
    {
        if (battery?.BatteryUsableCapacityKwh is > 0)
        {
            return battery.BatteryUsableCapacityKwh.Value;
        }

        return battery?.BatteryCapacityKwh is > 0 ? battery.BatteryCapacityKwh.Value : 0;
    }

    /// <summary>Full-cycle equivalents: the energy discharged divided by the usable capacity. 0 when the capacity is not known.</summary>
    public static double FullCycles(double dischargedKwh, double capacityKwh) =>
        capacityKwh > 0 ? dischargedKwh / capacityKwh : 0;

    /// <summary>
    /// The day's figures. <paramref name="hours"/> and <paramref name="soc"/> should cover the day plus <see cref="LookBack"/>
    /// before it and <see cref="LookAhead"/> after it (what is missing is simply not used). A swing counts for the day it ends in.
    /// </summary>
    public static BatteryHealthDayDto ComputeDay(
        DateOnly day, TimeZoneInfo zone, IReadOnlyList<HourlyBatteryEnergy> hours, IReadOnlyList<SocReading> soc,
        double capacityKwh, string source, DateTime nowUtc)
    {
        (DateTime dayStart, DateTime dayEnd) = LocalDayBoundsUtc(day, zone);
        List<HourlyBatteryEnergy> sorted = [.. hours.OrderBy(h => h.HourStartUtc)];
        List<HourlyBatteryEnergy> inDay = [.. sorted.Where(h => h.HourStartUtc >= dayStart && h.HourStartUtc < dayEnd)];
        List<SocReading> readings = Sorted(soc);

        double charged = inDay.Sum(h => h.ChargedKwh);
        double discharged = inDay.Sum(h => h.DischargedKwh);

        List<CapacitySampleDto> samples = [.. FindSamples(sorted, readings)
            .Where(s => DateTime.Parse(s.End, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind) is DateTime end && end > dayStart && end <= dayEnd)];

        return new BatteryHealthDayDto
        {
            Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ChargedKwh = Math.Round(charged, 3),
            DischargedKwh = Math.Round(discharged, 3),
            CapacityKwh = capacityKwh,
            FullCycles = Math.Round(FullCycles(discharged, capacityKwh), 4),
            SocStartPercent = RoundOrNull(InterpolateSoc(readings, dayStart)),
            SocEndPercent = RoundOrNull(InterpolateSoc(readings, dayEnd)),
            Source = source,
            Samples = samples,
            MadeAt = nowUtc.ToString("O", CultureInfo.InvariantCulture)
        };
    }

    /// <summary>The start and end (UTC) of a local calendar day. A day across a clock change is 23 or 25 hours long.</summary>
    public static (DateTime StartUtc, DateTime EndUtc) LocalDayBoundsUtc(DateOnly day, TimeZoneInfo zone)
    {
        DateTime start = TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue), zone);
        DateTime end = TimeZoneInfo.ConvertTimeToUtc(day.AddDays(1).ToDateTime(TimeOnly.MinValue), zone);
        return (start, end);
    }

    /// <summary>
    /// The clean, large swings in the readings, each with the energy that moved across it. A swing is a run of whole hours
    /// in which the battery only charged or only discharged and the state of charge moved the same way; it is trimmed to
    /// the band the BMS can be trusted in, must still span <see cref="MinimumSwingPercent"/>, and must be steady (the hours
    /// agree about how much energy a percent is). A run that touches the first or last hour handed in is dropped, since the
    /// data may have cut it short.
    /// </summary>
    public static List<CapacitySampleDto> FindSamples(IReadOnlyList<HourlyBatteryEnergy> hours, IReadOnlyList<SocReading> soc)
    {
        List<SocReading> readings = Sorted(soc);
        List<HourlyBatteryEnergy> sorted = [.. hours.OrderBy(h => h.HourStartUtc)];
        List<CapacitySampleDto> samples = [];
        List<SwingHour> run = [];
        int direction = 0;

        void Flush(bool touchesEnd)
        {
            if (run.Count > 0)
            {
                CapacitySampleDto? sample = RunToSample(run, direction, touchesEnd);
                if (sample != null)
                {
                    samples.Add(sample);
                }
            }

            run = [];
            direction = 0;
        }

        for (int i = 0; i < sorted.Count; i++)
        {
            HourlyBatteryEnergy hour = sorted[i];
            if (run.Count > 0 && hour.HourStartUtc != run[^1].Start.AddHours(1))
            {
                Flush(touchesEnd: false);
            }

            double? s0 = InterpolateSoc(readings, hour.HourStartUtc);
            double? s1 = InterpolateSoc(readings, hour.HourStartUtc.AddHours(1));
            int hourDirection = hour.NetKwh >= MinimumHourKwh ? 1 : hour.NetKwh <= -MinimumHourKwh ? -1 : 0;
            bool usable = s0 != null && s1 != null && hourDirection != 0;
            if (usable)
            {
                double opposite = hourDirection > 0 ? hour.DischargedKwh : hour.ChargedKwh;
                if (hour.Exact && opposite > MaximumOppositeShare * Math.Abs(hour.NetKwh))
                {
                    usable = false;
                }

                double change = s1!.Value - s0!.Value;
                if (hourDirection > 0 ? change < -SocNoisePercent : change > SocNoisePercent)
                {
                    usable = false;
                }
            }

            if (!usable)
            {
                Flush(touchesEnd: false);
                continue;
            }

            if (run.Count > 0 && hourDirection != direction)
            {
                Flush(touchesEnd: false);
            }

            if (run.Count == 0)
            {
                direction = hourDirection;
            }

            run.Add(new SwingHour(hour.HourStartUtc, hour.NetKwh, s0!.Value, s1!.Value, StartsAtData: i == 0));
            if (i == sorted.Count - 1)
            {
                Flush(touchesEnd: true);
            }
        }

        return samples;
    }

    private static CapacitySampleDto? RunToSample(List<SwingHour> run, int direction, bool touchesEnd)
    {
        if (touchesEnd || run[0].StartsAtData)
        {
            return null;
        }

        // Trim the ends to the band the BMS can be trusted in. Each hour spans two readings, and both must be inside it.
        int first = 0;
        int last = run.Count - 1;
        while (first <= last && !InBand(run[first]))
        {
            first++;
        }

        while (last >= first && !InBand(run[last]))
        {
            last--;
        }

        if (first > last)
        {
            return null;
        }

        List<SwingHour> rows = run.GetRange(first, last - first + 1);
        double socFrom = rows[0].SocFrom;
        double socTo = rows[^1].SocTo;
        double swing = Math.Abs(socTo - socFrom);
        if (swing < MinimumSwingPercent)
        {
            return null;
        }

        // Steady: hours that moved the state of charge appreciably must agree about what a percent costs
        List<double> ratios = [.. rows
            .Where(r => Math.Abs(r.SocTo - r.SocFrom) >= MinimumRatioHourPercent)
            .Select(r => Math.Abs(r.NetKwh) / Math.Abs(r.SocTo - r.SocFrom) * 100)
            .Order()];
        if (ratios.Count < MinimumRatioHours)
        {
            return null;
        }

        double median = BatteryHealthSummarizer.Percentile(ratios, 0.5);
        List<double> deviations = [.. ratios.Select(r => Math.Abs(r - median)).Order()];
        double spread = median > 0 ? BatteryHealthSummarizer.Percentile(deviations, 0.5) / median : double.MaxValue;
        if (spread > MaximumRatioSpread)
        {
            return null;
        }

        double kwh = rows.Sum(r => Math.Abs(r.NetKwh));
        return new CapacitySampleDto
        {
            Direction = direction > 0 ? "charge" : "discharge",
            Start = rows[0].Start.ToString("O", CultureInfo.InvariantCulture),
            End = rows[^1].Start.AddHours(1).ToString("O", CultureInfo.InvariantCulture),
            SocFrom = Math.Round(socFrom, 1),
            SocTo = Math.Round(socTo, 1),
            Kwh = Math.Round(kwh, 3),
            Hours = rows.Count,
            KwhPer100 = Math.Round(kwh / swing * 100, 2)
        };
    }

    private static bool InBand(SwingHour hour) =>
        hour.SocFrom >= BandLowPercent && hour.SocFrom <= BandHighPercent && hour.SocTo >= BandLowPercent && hour.SocTo <= BandHighPercent;

    private sealed record SwingHour(DateTime Start, double NetKwh, double SocFrom, double SocTo, bool StartsAtData);

    /// <summary>
    /// The state of charge at <paramref name="timeUtc"/>, interpolated between the readings either side. Null when it is outside
    /// the readings, or the two readings are more than <see cref="MaximumSocGap"/> apart (an idle battery reports nothing, and
    /// nothing is known about what it did).
    /// </summary>
    public static double? InterpolateSoc(IReadOnlyList<SocReading> sortedReadings, DateTime timeUtc)
    {
        if (sortedReadings.Count == 0 || timeUtc < sortedReadings[0].TimeUtc || timeUtc > sortedReadings[^1].TimeUtc)
        {
            return null;
        }

        int low = 0;
        int high = sortedReadings.Count - 1;
        while (high - low > 1)
        {
            int middle = (low + high) / 2;
            if (sortedReadings[middle].TimeUtc <= timeUtc)
            {
                low = middle;
            }
            else
            {
                high = middle;
            }
        }

        SocReading a = sortedReadings[low];
        SocReading b = sortedReadings[high];
        if (a.TimeUtc == timeUtc)
        {
            return a.Percent;
        }

        if (b.TimeUtc == timeUtc)
        {
            return b.Percent;
        }

        if (b.TimeUtc - a.TimeUtc > MaximumSocGap)
        {
            return null;
        }

        double fraction = (timeUtc - a.TimeUtc).TotalSeconds / (b.TimeUtc - a.TimeUtc).TotalSeconds;
        return a.Percent + (b.Percent - a.Percent) * fraction;
    }

    /// <summary>
    /// Splits a power history (watts, positive = charging) into whole clock hours of charge and discharge, kWh, exactly: each
    /// reading holds until the next. <paramref name="fromUtc"/> and <paramref name="toUtc"/> are rounded to whole hours; only hours
    /// that end by <paramref name="toUtc"/> are returned.
    /// </summary>
    public static List<HourlyBatteryEnergy> HourlyFromPower(IReadOnlyList<NumericHistoryEntry> power, DateTime fromUtc, DateTime toUtc)
    {
        DateTime start = FloorToHour(fromUtc);
        DateTime end = FloorToHour(toUtc);
        int count = (int)(end - start).TotalHours;
        if (count <= 0)
        {
            return [];
        }

        double[] charged = new double[count];
        double[] discharged = new double[count];
        List<NumericHistoryEntry> entries = [.. power.OrderBy(p => p.LastChanged)];

        for (int i = 0; i < entries.Count; i++)
        {
            DateTime from = entries[i].LastChanged.ToUniversalTime();
            DateTime to = i + 1 < entries.Count ? entries[i + 1].LastChanged.ToUniversalTime() : end;
            if (from < start)
            {
                from = start;
            }

            if (to > end)
            {
                to = end;
            }

            double watts = entries[i].State;
            while (from < to)
            {
                int index = (int)Math.Floor((from - start).TotalHours);
                DateTime hourEnd = start.AddHours(index + 1);
                DateTime segmentEnd = to < hourEnd ? to : hourEnd;
                double kwh = watts * (segmentEnd - from).TotalSeconds / 3_600_000.0;
                if (kwh > 0)
                {
                    charged[index] += kwh;
                }
                else
                {
                    discharged[index] += -kwh;
                }

                from = segmentEnd;
            }
        }

        List<HourlyBatteryEnergy> hours = [];
        for (int i = 0; i < count; i++)
        {
            hours.Add(new HourlyBatteryEnergy(start.AddHours(i), charged[i], discharged[i], Exact: true));
        }

        return hours;
    }

    /// <summary>The state-of-charge readings in time order, one per instant (a later one at the same instant wins).</summary>
    public static List<SocReading> Sorted(IEnumerable<SocReading> readings) =>
        [.. readings.GroupBy(r => r.TimeUtc).Select(g => g.Last()).OrderBy(r => r.TimeUtc)];

    private static DateTime FloorToHour(DateTime utc)
    {
        DateTime value = utc.ToUniversalTime();
        return new DateTime(value.Year, value.Month, value.Day, value.Hour, 0, 0, DateTimeKind.Utc);
    }

    private static double? RoundOrNull(double? value) => value == null ? null : Math.Round(value.Value, 1);
}
