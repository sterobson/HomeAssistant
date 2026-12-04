using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Services.Energy;

/// <summary>
/// When a backfill may replace a day that is already stored (owner, 2026-12-03: "historic data that's verified to be good shouldn't be
/// wiped"). A backfill reads what Home Assistant's recorder (about ten days) and Octopus (a week) still hold, so for an old day it can see
/// less than was stored when the day was live, and the Functions app's replace endpoints do what they are told: the price one deletes the
/// day and saves the new points, the battery one deletes every point of the day first. The old month price backfill used exactly that to
/// turn the owner's and Kevin's 1-22 November price slots, and every earlier month back to February, into one flat point each
/// (HOME-ASSISTANT.md gotcha 55).
///
/// The rule: **a fetch that finds less than is stored never replaces it.** A backfill may fill a gap (nothing stored), correct a day that is
/// known to be bad, or replace with at least as much detail. It never blanks a day, drops points, or replaces a day it could not read.
/// Energy history is already per-hour and non-destructive (Functions <c>ReplaceHistoryAsync</c> upserts only the hours it is given, and the
/// backfill leaves out an hour with no sensor data or no rate), so it needs no rule here.
/// </summary>
internal static class StoredHistoryRules
{
    /// <summary>How much later than the stored day's first point a replacement may start and still count as covering it.</summary>
    internal static readonly TimeSpan BatteryHistoryStartTolerance = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Whether <paramref name="rebuilt"/> may replace the stored price slots of a day.
    /// <paramref name="stored"/> is null when what is stored could not be read: nothing is replaced then, because nothing can be said to be lost.
    /// A stored day is replaceable when it is empty, when it holds a price of exactly 0 (gotcha 36's 0p slot; a failed fetch priced as free),
    /// or when the rebuilt day has at least as many points. A stored day with more points than the rebuilt one is kept: its extra points are
    /// price changes (a smart-charge dispatch, a cheap window) the rebuilt day could not see.
    /// </summary>
    internal static bool PricingMayReplace(IReadOnlyList<PricingSlot>? stored, IReadOnlyList<PricingSlot> rebuilt, out string reason)
    {
        if (stored == null)
        {
            reason = "what is stored could not be read";
            return false;
        }

        if (stored.Count == 0)
        {
            reason = "nothing is stored";
            return true;
        }

        if (stored.Any(s => s.ImportPrice == 0 || s.ExportPrice == 0 || double.IsNaN(s.ImportPrice) || double.IsNaN(s.ExportPrice)))
        {
            reason = "the stored day holds a price of 0";
            return true;
        }

        if (rebuilt.Count >= stored.Count)
        {
            reason = "the rebuilt day has at least as many points";
            return true;
        }

        reason = $"the stored day has {stored.Count} points and the rebuilt one only {rebuilt.Count}";
        return false;
    }

    /// <summary>
    /// Whether a battery history built from the recorder may be saved over the stored day (the Functions endpoint merges: it drops only the
    /// stored points the replacement repeats or contradicts, <c>BatteryHistoryMerge</c>, so the app's ten-minute readings survive).
    /// <paramref name="storedTimes"/> is null when it could not be read. The replacement must reach back to where the stored day begins (within
    /// <see cref="BatteryHistoryStartTolerance"/>): a recorder that has lost the start of a day (it keeps about ten days) would otherwise
    /// replace a whole day with its tail. Where the replacement ends is not judged: the charge only changes now and then, so the recorder's last
    /// change can be hours before the last point the app pushed while the level stayed the same.
    /// </summary>
    internal static bool BatteryHistoryMayReplace(IReadOnlyList<DateTimeOffset>? storedTimes, IReadOnlyList<DateTimeOffset> newTimes, out string reason)
    {
        if (storedTimes == null)
        {
            reason = "what is stored could not be read";
            return false;
        }

        if (storedTimes.Count == 0)
        {
            reason = "nothing is stored";
            return true;
        }

        if (newTimes.Count == 0)
        {
            reason = "the replacement has no points";
            return false;
        }

        if (newTimes.Min() <= storedTimes.Min() + BatteryHistoryStartTolerance)
        {
            reason = "the replacement covers the start of the stored day";
            return true;
        }

        reason = $"the replacement starts at {newTimes.Min():HH:mm}, after the stored day's first point at {storedTimes.Min():HH:mm}";
        return false;
    }
}
