using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace HomeAssistant.Services.Notifications;

/// <summary>One price the battery plans with: from <paramref name="Minutes"/> after local midnight until the next slot, in pence per kWh.</summary>
public record PriceSlot(int Minutes, double Import, double Export);

/// <param name="Today">The cached slots for today, as the battery controller holds them.</param>
/// <param name="Tomorrow">The cached slots for tomorrow; empty before they are published.</param>
public record PriceFacts(IReadOnlyList<PriceSlot> Today, IReadOnlyList<PriceSlot> Tomorrow);

/// <summary>Where the battery controller says what prices it is planning with (implemented by <c>BatteryControlService</c>).</summary>
internal interface IPriceHealthSource
{
    PriceFacts GetPriceFacts();
}

/// <summary>What is wrong with the prices, and whether it is the import side (which the cheap-window charge depends on).</summary>
public record PriceProblem(string Day, bool Import, bool Export, string Description);

/// <summary>
/// Is the battery planning with usable prices (owner, 2026-12-02: "a notification if we don't have import or export prices,
/// so they are zero, or null, or NaN")? Pure. The battery controller builds its price slots from Octopus's rates. Until 2026-12-03 a rate
/// that was missing became a slot priced <c>0</c>, so "missing" and "zero" looked alike by the time they were here (the 21:15 UTC
/// alert on 2026-12-02 was a failed export fetch); now a missing side is carried or left out, so it shows up as no slots, or a
/// slot starting late. The zero checks stay as the guard for a rate Octopus itself publishes as 0.
///
/// What counts as bad, and what does not:
/// <list type="bullet">
/// <item>No slots for today, or for tomorrow once it is due (after 17:00, an hour past when Octopus publishes the next day's
/// Agile rates; fixed tariffs have them far earlier).</item>
/// <item>A price that is NaN or infinite; or impossible: over 200p/kWh, or below -100p (Octopus Agile goes negative, but
/// not that far).</item>
/// <item>Every price on a side zero or below for the rest of the day (a whole day free to import, or exporting for nothing, is
/// a lost price, not a tariff).</item>
/// <item>A price of exactly zero for two hours or more in a row. Agile does go to zero and below in a slot or two, and
/// <b>negative prices are genuine</b>: a run of -3p is a real plunge and is never flagged. An exact 0.00 held for hours is
/// what a missing rate looks like.</item>
/// <item>Nothing covering the present (the first slot starts after now), or tomorrow's first slot starting after 00:30.</item>
/// </list>
/// An isolated zero or a handful of negative slots are fine.
/// </summary>
public static class PriceHealth
{
    /// <summary>Tomorrow's prices are expected from this local hour.</summary>
    public const int TomorrowDueHour = 17;

    public const double MaxPencePerKwh = 200;

    public const double MinPencePerKwh = -100;

    /// <summary>An exact zero for this long in a row is a missing price, not a tariff.</summary>
    public static readonly TimeSpan ZeroStretch = TimeSpan.FromHours(2);

    /// <summary>With less of today than this left, "every price is zero" proves nothing.</summary>
    public static readonly TimeSpan MinWindowForAllZero = TimeSpan.FromHours(2);

    public static List<PriceProblem> Assess(PriceFacts facts, int nowLocalMinutes, bool tomorrowDue)
    {
        List<PriceProblem> problems = [];
        problems.AddRange(AssessDay("today", facts.Today, nowLocalMinutes));
        if (tomorrowDue)
        {
            problems.AddRange(AssessDay("tomorrow", facts.Tomorrow, 0));
        }

        return problems;
    }

    /// <summary>Whether tomorrow's prices should be there by <paramref name="nowLocalHour"/>.</summary>
    public static bool IsTomorrowDue(int nowLocalHour) => nowLocalHour >= TomorrowDueHour;

    private static List<PriceProblem> AssessDay(string day, IReadOnlyList<PriceSlot> slots, int fromMinute)
    {
        if (slots.Count == 0)
        {
            return [new PriceProblem(day, true, true, day == "today"
                ? "There are no import or export prices for today"
                : "There are no import or export prices for tomorrow yet")];
        }

        List<PriceSlot> ordered = [.. slots.OrderBy(s => s.Minutes)];
        List<PriceProblem> problems = [];

        // The slots that still matter: from the one in force at fromMinute to the end of the day.
        List<(int Start, int End, PriceSlot Slot)> intervals = [];
        for (int i = 0; i < ordered.Count; i++)
        {
            int end = i + 1 < ordered.Count ? ordered[i + 1].Minutes : 1440;
            if (end > fromMinute)
            {
                intervals.Add((Math.Max(ordered[i].Minutes, fromMinute), end, ordered[i]));
            }
        }

        bool coversStart = ordered[0].Minutes <= (day == "today" ? fromMinute : 30);
        if (!coversStart)
        {
            problems.Add(new PriceProblem(day, true, true, day == "today"
                ? $"There is no price for now (the first one today starts at {Clock(ordered[0].Minutes)})"
                : $"Tomorrow's prices only start at {Clock(ordered[0].Minutes)}"));
        }

        foreach ((bool import, string side) in new[] { (true, "import"), (false, "export") })
        {
            double ValueOf(PriceSlot slot) => import ? slot.Import : slot.Export;
            List<(int Start, int End, PriceSlot Slot)> relevant = intervals;
            if (relevant.Count == 0)
            {
                continue;
            }

            if (relevant.Any(r => double.IsNaN(ValueOf(r.Slot)) || double.IsInfinity(ValueOf(r.Slot))))
            {
                problems.Add(new PriceProblem(day, import, !import, $"The {side} prices for {day} include one that is not a number"));
                continue;
            }

            if (relevant.Any(r => ValueOf(r.Slot) > MaxPencePerKwh || ValueOf(r.Slot) < MinPencePerKwh))
            {
                problems.Add(new PriceProblem(day, import, !import, $"The {side} prices for {day} include an impossible one"));
                continue;
            }

            int minutes = relevant.Sum(r => r.End - r.Start);
            if (minutes >= MinWindowForAllZero.TotalMinutes && relevant.All(r => ValueOf(r.Slot) <= 0))
            {
                problems.Add(new PriceProblem(day, import, !import, $"Every {side} price for {day} is zero or less"));
                continue;
            }

            if (LongestExactZeroMinutes(relevant.Select(r => (r.Start, r.End, ValueOf(r.Slot))).ToList()) >= ZeroStretch.TotalMinutes)
            {
                problems.Add(new PriceProblem(day, import, !import, $"The {side} price for {day} is exactly zero for {ZeroStretch.TotalHours:F0} hours or more"));
            }
        }

        return problems;
    }

    private static int LongestExactZeroMinutes(List<(int Start, int End, double Value)> intervals)
    {
        int longest = 0;
        int run = 0;
        foreach ((int start, int end, double value) in intervals)
        {
            run = value == 0 ? run + (end - start) : 0;
            longest = Math.Max(longest, run);
        }

        return longest;
    }

    private static string Clock(int minutes) => $"{minutes / 60:00}:{minutes % 60:00}".ToString(CultureInfo.InvariantCulture);
}
