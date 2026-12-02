using HomeAssistant.Shared.Energy;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace HomeAssistant.Services.Energy.Auto;

/// <summary>
/// What the planner multiplies its raw forecasts by (owner, 2026-12-02: "make the forecasts tune themselves from how wrong
/// they have been"). <see cref="Use"/> replaces <see cref="AutoPlanner.LoadMargin"/>: the planner multiplies house use by it
/// (so the planner's own number, with its safety margin inside). The solar factor replaces <see cref="AutoPlanner.SolarMargin"/>
/// and depends on how sunny the day is forecast to be, because the model over-forecast the sunny days and under-forecast the
/// dull ones (Mar–Nov 2026: ×0.94 and ×1.07): a day whose raw solar forecast is at least <see cref="SunnyAboveKwh"/> (the
/// median of the recent days' forecasts, so it follows the season) uses <see cref="SolarSunny"/>, any other <see cref="SolarDull"/>.
/// </summary>
public record ForecastFactors(double Use, double SolarSunny, double SolarDull, double SunnyAboveKwh)
{
    /// <summary>The hand-chosen constants, which is what the planner uses with tuning off or before it has enough days.</summary>
    public static ForecastFactors Constants { get; } = new(AutoPlanner.LoadMargin, AutoPlanner.SolarMargin, AutoPlanner.SolarMargin, 0);

    /// <summary>The solar factor for a day whose raw solar forecast is <paramref name="rawDayKwh"/>.</summary>
    public double SolarFor(double rawDayKwh) => rawDayKwh >= SunnyAboveKwh ? SolarSunny : SolarDull;
}

/// <summary>
/// The raw forecasts the planner made the evening before a local day (22:00 or later, before the day began): hour by hour
/// (24 entries, local hours), before any factor and without the car or any usage boost. Kept so the day can be measured
/// against what happened without the factors in force at the time confusing the result.
/// </summary>
public class DayForecastRecord
{
    /// <summary>The local day, 'yyyy-MM-dd'.</summary>
    public string Date { get; set; } = string.Empty;

    /// <summary>When it was made, ISO 8601 UTC.</summary>
    public string MadeAt { get; set; } = string.Empty;

    public double[] Solar { get; set; } = [];

    public double[] Use { get; set; } = [];

    /// <summary>A usage boost the owner had set covered some of the day: real use will include it, the raw forecast does not.</summary>
    public bool HadUsageBoost { get; set; }
}

/// <summary>One measured day: the raw forecast and what really happened, hour by hour (24 local hours each).</summary>
public class TunedDay
{
    public string Date { get; set; } = string.Empty;

    public double[] ForecastSolar { get; set; } = [];

    public double[] ForecastUse { get; set; } = [];

    public double[] ActualSolar { get; set; } = [];

    /// <summary>Real house use without the car.</summary>
    public double[] ActualUse { get; set; } = [];

    /// <summary>Real use is a fair test of the use forecast: the car was taken out from a real charger reading and no usage boost was in it.</summary>
    public bool UseUsable { get; set; }

    public double ForecastSolarKwh => ForecastSolar.Sum();

    public double ActualSolarKwh => ActualSolar.Sum();

    public double ForecastUseKwh => ForecastUse.Sum();

    public double ActualUseKwh => ActualUse.Sum();

    /// <summary>The solar forecast is big enough for its ratio to mean anything (a 1.5 kWh December day at 49% would wreck an average).</summary>
    public bool SolarUsable => ForecastSolarKwh >= ForecastTuning.MinimumSolarDayKwh;

    public bool UseCounts => UseUsable && ForecastUseKwh >= ForecastTuning.MinimumUseDayKwh;
}

/// <summary>What one adjustment did, for the log and the page.</summary>
/// <param name="Next">The factors now in force.</param>
/// <param name="Target">Where the evidence says they should be (bounded, but not step-limited); equal to <see cref="Next"/> when held.</param>
/// <param name="Reasons">One sentence for each factor that moved, or why nothing did.</param>
public record TuningAdjustment(ForecastFactors Next, ForecastFactors Target, IReadOnlyList<string> Reasons, bool Changed);

/// <summary>
/// Measures the planner's forecasts against what happened and derives the factors that make it about as likely to over- as
/// under-estimate. Pure, so it can be tested and driven by the replay. Every number that bounds it is here:
///
/// <list type="bullet">
/// <item>Use: the median of the days' real ÷ forecast use (so the plan over- and under-estimates equally often), times
/// <c>1 + <see cref="UseSafetyBias"/></c>. Underestimating use means importing at the peak rate, overestimating means keeping
/// charge that might have earned 12p, so a small lean towards over-estimating is deliberate. One factor for the day, not
/// one per hour: 14–28 days give 14–28 samples of each hour, which is noise.</item>
/// <item>Solar: the ratio of the days' real total to forecast total (ratio of sums, so a dull day cannot dominate), for
/// the sunny and the dull days separately, with no safety bias: the owner chose a plain 1.0 on 2026-12-01 after ×0.9 lost
/// about 50 kWh more solar in the replay.</item>
/// <item>Bounds, a step of at most <see cref="MaximumStepPerDay"/> a day, and nothing at all before <see cref="MinimumDays"/> days.</item>
/// </list>
/// </summary>
public static class ForecastTuning
{
    /// <summary>The days kept and measured (the most recent).</summary>
    public const int WindowDays = 28;

    /// <summary>Nothing changes until this many usable days exist, and a sunny or dull class needs <see cref="MinimumClassDays"/> of its own.</summary>
    public const int MinimumDays = 14;

    public const int MinimumClassDays = 5;

    /// <summary>Each factor moves by at most this much in one local day.</summary>
    public const double MaximumStepPerDay = 0.02;

    public const double UseMinimum = 0.9;
    public const double UseMaximum = 1.4;
    public const double SolarMinimum = 0.6;
    public const double SolarMaximum = 1.3;

    /// <summary>The lean towards over-estimating use on top of the median (see the class summary).</summary>
    public const double UseSafetyBias = 0.05;

    /// <summary>A day with less than this solar forecast is not used for the solar factor; with less use forecast, not for the use factor.</summary>
    public const double MinimumSolarDayKwh = 2;

    public const double MinimumUseDayKwh = 3;

    /// <summary>
    /// A measured day from a day-ahead record and the real hours, or null (with why in <paramref name="ignoredBecause"/>)
    /// when the day is no fair test and is ignored altogether: the record is not a whole day made before it began, or the
    /// real history has a gap (an outage or an app restart shows up as missing hours). Real use that cannot be trusted as
    /// the house alone (the car's energy guessed rather than read, or a usage boost in it) still counts for solar, not for use.
    /// </summary>
    public static TunedDay? Measure(DayForecastRecord record, IReadOnlyList<double?> actualSolar, IReadOnlyList<double?> actualUse,
        bool carMeasured, TimeZoneInfo zone, out string? ignoredBecause)
    {
        ignoredBecause = null;
        if (record.Solar.Length != 24 || record.Use.Length != 24)
        {
            ignoredBecause = "the forecast did not cover the whole day";
            return null;
        }

        if (!DateOnly.TryParseExact(record.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day)
            || !DateTimeOffset.TryParse(record.MadeAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset madeAt)
            || madeAt >= new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue), zone), TimeSpan.Zero))
        {
            ignoredBecause = "the forecast was not made before the day began";
            return null;
        }

        if (actualSolar.Count != 24 || actualUse.Count != 24 || actualSolar.Any(v => v == null) || actualUse.Any(v => v == null))
        {
            ignoredBecause = "the energy history has gaps";
            return null;
        }

        return new TunedDay
        {
            Date = record.Date,
            ForecastSolar = [.. record.Solar],
            ForecastUse = [.. record.Use],
            ActualSolar = [.. actualSolar.Select(v => v!.Value)],
            ActualUse = [.. actualUse.Select(v => v!.Value)],
            UseUsable = carMeasured && !record.HadUsageBoost,
        };
    }

    /// <summary>The most recent <see cref="WindowDays"/> of <paramref name="days"/>, oldest first, one per date (a later copy replaces an earlier).</summary>
    public static List<TunedDay> Window(IEnumerable<TunedDay> days) =>
        [.. days.GroupBy(d => d.Date).Select(g => g.Last()).OrderBy(d => d.Date, StringComparer.Ordinal).TakeLast(WindowDays)];

    /// <summary>
    /// Where the evidence puts each factor now, bounded but not step-limited, and whether there is enough of it. A factor
    /// with too few days is left at <paramref name="current"/>.
    /// </summary>
    public static (ForecastFactors Target, string UseWhy, string SolarWhy) Target(ForecastFactors current, IReadOnlyList<TunedDay> window, double useSafetyBias = UseSafetyBias)
    {
        List<TunedDay> useDays = [.. window.Where(d => d.UseCounts)];
        double use = current.Use;
        string useWhy;
        if (useDays.Count < MinimumDays)
        {
            useWhy = $"waiting for {MinimumDays} usable days to tune house use (have {useDays.Count})";
        }
        else
        {
            double median = Median(useDays.Select(d => d.ActualUseKwh / d.ForecastUseKwh));
            use = Math.Clamp(Round(median * (1 + useSafetyBias)), UseMinimum, UseMaximum);
            useWhy = $"the median of {useDays.Count} days' real ÷ forecast use is {median:F2}, plus {useSafetyBias * 100:F0}% safety";
        }

        List<TunedDay> solarDays = [.. window.Where(d => d.SolarUsable)];
        double sunny = current.SolarSunny, dull = current.SolarDull, threshold = current.SunnyAboveKwh;
        string solarWhy;
        if (solarDays.Count < MinimumDays)
        {
            solarWhy = $"waiting for {MinimumDays} usable days to tune solar (have {solarDays.Count})";
        }
        else
        {
            threshold = Round(Median(solarDays.Select(d => d.ForecastSolarKwh)));
            List<TunedDay> sunnyDays = [.. solarDays.Where(d => d.ForecastSolarKwh >= threshold)];
            List<TunedDay> dullDays = [.. solarDays.Where(d => d.ForecastSolarKwh < threshold)];
            double all = Ratio(solarDays);
            double sunnyRatio = sunnyDays.Count >= MinimumClassDays ? Ratio(sunnyDays) : all;
            double dullRatio = dullDays.Count >= MinimumClassDays ? Ratio(dullDays) : all;
            sunny = Math.Clamp(Round(sunnyRatio), SolarMinimum, SolarMaximum);
            dull = Math.Clamp(Round(dullRatio), SolarMinimum, SolarMaximum);
            solarWhy = $"real ÷ forecast solar was {sunnyRatio:F2} over {sunnyDays.Count} sunny days and {dullRatio:F2} over {dullDays.Count} dull ones";
        }

        return (new ForecastFactors(use, sunny, dull, threshold), useWhy, solarWhy);
    }

    /// <summary>
    /// One adjustment from the window: each factor moves towards its target by at most <see cref="MaximumStepPerDay"/>,
    /// and stays inside its bounds. Call once per local day. Changes nothing (and says why) while there are too few days.
    /// </summary>
    public static TuningAdjustment Adjust(ForecastFactors current, IReadOnlyList<TunedDay> window, double useSafetyBias = UseSafetyBias)
    {
        (ForecastFactors target, string useWhy, string solarWhy) = Target(current, window, useSafetyBias);
        double use = Step(current.Use, target.Use, UseMinimum, UseMaximum);
        double sunny = Step(current.SolarSunny, target.SolarSunny, SolarMinimum, SolarMaximum);
        double dull = Step(current.SolarDull, target.SolarDull, SolarMinimum, SolarMaximum);
        ForecastFactors next = new(use, sunny, dull, target.SunnyAboveKwh);

        List<string> reasons = [];
        if (use != current.Use)
        {
            reasons.Add($"Use factor {current.Use:F2} → {use:F2}: {useWhy}" + (use != target.Use ? $", heading for {target.Use:F2}" : string.Empty));
        }

        if (sunny != current.SolarSunny || dull != current.SolarDull)
        {
            reasons.Add($"Solar factor, sunny days {current.SolarSunny:F2} → {sunny:F2}, dull days {current.SolarDull:F2} → {dull:F2}: {solarWhy}");
        }

        if (reasons.Count == 0)
        {
            reasons.Add($"No change: {useWhy}; {solarWhy}");
        }

        bool changed = next != current;
        return new TuningAdjustment(next, target, reasons, changed);
    }

    /// <summary>Moves <paramref name="current"/> towards <paramref name="target"/> by at most one step, inside the bounds.</summary>
    internal static double Step(double current, double target, double minimum, double maximum)
    {
        double moved = current + Math.Clamp(target - current, -MaximumStepPerDay, MaximumStepPerDay);
        return Math.Clamp(Round(moved), minimum, maximum);
    }

    /// <summary>The errors behind the factors, for the page: how far the raw forecasts were from the window's real figures.</summary>
    public static ForecastTuningDto Status(ForecastFactors factors, IReadOnlyList<TunedDay> window, ForecastFactors target, bool enabled,
        IReadOnlyList<TuningChangeDto> changes)
    {
        List<TunedDay> useDays = [.. window.Where(d => d.UseCounts)];
        List<TunedDay> solarDays = [.. window.Where(d => d.SolarUsable)];
        List<TunedDay> sunny = [.. solarDays.Where(d => d.ForecastSolarKwh >= factors.SunnyAboveKwh)];
        List<TunedDay> dull = [.. solarDays.Where(d => d.ForecastSolarKwh < factors.SunnyAboveKwh)];
        bool tuned = useDays.Count >= MinimumDays || solarDays.Count >= MinimumDays;
        return new ForecastTuningDto
        {
            Enabled = enabled,
            Tuned = enabled && tuned,
            UseFactor = factors.Use,
            SolarSunnyFactor = factors.SolarSunny,
            SolarDullFactor = factors.SolarDull,
            SunnyAboveKwh = factors.SunnyAboveKwh,
            UseTarget = target.Use,
            SolarSunnyTarget = target.SolarSunny,
            SolarDullTarget = target.SolarDull,
            Days = window.Count,
            UseDays = useDays.Count,
            SolarDays = solarDays.Count,
            MinimumDays = MinimumDays,
            WindowDays = WindowDays,
            Use = Errors(useDays, d => d.ForecastUse, d => d.ActualUse, factors.Use),
            Solar = Errors(solarDays, d => d.ForecastSolar, d => d.ActualSolar, null),
            SolarSunny = Errors(sunny, d => d.ForecastSolar, d => d.ActualSolar, factors.SolarSunny),
            SolarDull = Errors(dull, d => d.ForecastSolar, d => d.ActualSolar, factors.SolarDull),
            Changes = [.. changes],
        };
    }

    /// <param name="factor">The factor in force: with it, the share of days the plan came out at or above what happened.</param>
    private static ForecastErrorDto Errors(List<TunedDay> days, Func<TunedDay, double[]> forecast, Func<TunedDay, double[]> actual, double? factor)
    {
        if (days.Count == 0)
        {
            return new ForecastErrorDto();
        }

        double forecastTotal = days.Sum(d => forecast(d).Sum());
        double actualTotal = days.Sum(d => actual(d).Sum());
        double dailyError = days.Average(d => Math.Abs(actual(d).Sum() - forecast(d).Sum()));
        double hourlyError = days.Average(d => forecast(d).Zip(actual(d), (f, a) => Math.Abs(a - f)).Average());
        return new ForecastErrorDto
        {
            Days = days.Count,
            BiasPercent = forecastTotal > 0 ? Math.Round((actualTotal - forecastTotal) / forecastTotal * 100, 1) : 0,
            DailyErrorKwh = Math.Round(dailyError, 2),
            HourlyErrorKwh = Math.Round(hourlyError, 3),
            PlanAtOrAbovePercent = factor == null ? null
                : Math.Round(days.Count(d => forecast(d).Sum() * factor.Value >= actual(d).Sum()) * 100.0 / days.Count, 0),
        };
    }

    private static double Ratio(List<TunedDay> days) => days.Sum(d => d.ActualSolarKwh) / days.Sum(d => d.ForecastSolarKwh);

    private static double Median(IEnumerable<double> values)
    {
        double[] sorted = [.. values.OrderBy(v => v)];
        int middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }

    private static double Round(double value) => Math.Round(value, 3);
}
