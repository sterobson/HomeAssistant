using System;
using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Shared.Energy;

/// <summary>
/// Which stored battery readings survive when a backfill saves a day from Home Assistant's recorder (pure; linked into the Functions
/// project, whose <c>battery-history-replace</c> uses it, and tested from <c>Backend/Tests</c>).
///
/// The recorder holds only <b>changes</b> of the charge, and the app also stores a reading every ten minutes while the charge
/// sits still (<c>BatteryHistoryPushService</c>). The endpoint used to delete every stored point of the day and write the recorder's,
/// so every restart of the app or of Home Assistant wiped the day's ten-minute readings, and the page drew a straight line, or
/// nothing new, from the last change to the next one: on 2026-12-03 the Supervisor restarted at 17:35 and the stored day went from
/// 16:45 straight to 17:45 (HOME-ASSISTANT.md gotcha 57).
///
/// Now a stored point is kept unless the replacement says otherwise. The replacement is the recorder's changes (a step:
/// the level holds until the next change) or, for a day the app thinned on request, a simplified line. A stored reading is
/// <b>contradicted</b>, and dropped, only when it fits neither reading of the replacement. It is dropped as <b>redundant</b> when
/// the replacement has the same level within a few seconds (the push the app made when the charge changed, a moment after
/// the recorder noted it). Everything else stays, so a backfill can add detail to a stored day but never leave it with less,
/// which is the rule <c>StoredHistoryRules</c> states for the app side.
/// </summary>
public static class BatteryHistoryMerge
{
    /// <summary>A stored level this close to the level the replacement holds at that time agrees with it. The sensor reports whole percents.</summary>
    public const double StepTolerance = 0.5;

    /// <summary>
    /// A stored level this close to the line between the replacement's neighbouring points agrees with it. It is the tolerance
    /// the simplifier uses (<c>BatteryHistorySimplifier</c>), so a simplified replacement keeps what it was meant to represent.
    /// </summary>
    public const double LineTolerance = 1.0;

    /// <summary>A stored point with the same level this close to a replacement point is the same reading twice.</summary>
    public static readonly TimeSpan DuplicateWindow = TimeSpan.FromSeconds(10);

    /// <summary>A level and the time it was read.</summary>
    public readonly record struct Reading(DateTimeOffset At, double Percent);

    /// <summary>
    /// The indexes (into <paramref name="stored"/>) of the stored points to delete before the replacement is saved. None when the
    /// replacement is empty, so an empty or failed read can never blank a day.
    /// </summary>
    public static IReadOnlyList<int> StoredPointsToDelete(IReadOnlyList<Reading> stored, IReadOnlyList<Reading> replacement)
    {
        if (replacement.Count == 0 || stored.Count == 0)
        {
            return [];
        }

        Reading[] points = [.. replacement.OrderBy(r => r.At)];
        List<int> delete = [];

        for (int i = 0; i < stored.Count; i++)
        {
            Reading reading = stored[i];

            if (IsRedundant(reading, points) || IsContradicted(reading, points))
            {
                delete.Add(i);
            }
        }

        return delete;
    }

    private static bool IsRedundant(Reading reading, Reading[] points)
    {
        foreach (Reading point in points)
        {
            if (Math.Abs((point.At - reading.At).TotalSeconds) <= DuplicateWindow.TotalSeconds
                && Math.Abs(point.Percent - reading.Percent) < 0.05)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsContradicted(Reading reading, Reading[] points)
    {
        // Before the replacement's first point it says nothing about the day: keep the stored reading.
        if (reading.At < points[0].At)
        {
            return false;
        }

        // The last point at or before the reading: the level the replacement holds there.
        int before = 0;
        for (int i = 0; i < points.Length && points[i].At <= reading.At; i++)
        {
            before = i;
        }

        if (Math.Abs(reading.Percent - points[before].Percent) <= StepTolerance)
        {
            return false;
        }

        // Between two points a simplified replacement is a line, not a step.
        if (before + 1 < points.Length)
        {
            Reading from = points[before];
            Reading to = points[before + 1];
            double span = (to.At - from.At).TotalSeconds;
            if (span > 0)
            {
                double along = (reading.At - from.At).TotalSeconds / span;
                double line = from.Percent + (to.Percent - from.Percent) * along;
                if (Math.Abs(reading.Percent - line) <= LineTolerance)
                {
                    return false;
                }
            }
        }

        return true;
    }
}
