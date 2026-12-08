using HomeAssistant.Services.Energy.Vpp;
using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Services.Energy.Octoplus;

/// <summary>An Octopus Power Down (Saving Session) offered for the house's region, as the app remembers it.</summary>
/// <param name="Joined">The house is in it: Octopus lists it as joined, or accepted the app's request to join.</param>
public record PowerDownSession(string Id, DateTimeOffset Start, DateTimeOffset End, int? PointsPerKwh, bool Joined);

/// <summary>A joined session as the planner sees it: when it runs, and what a net kWh saved or exported in it is worth.</summary>
public record PowerDownWindow(DateTimeOffset Start, DateTimeOffset End, double PencePerKwh);

/// <summary>
/// What the battery plan needs to know about Power Downs: the sessions of the last weeks and to come, and how much the export is
/// trimmed by at the times the rules say (0 when the trim is switched off or cannot be applied to this inverter, so the plan and
/// what happens agree).
/// </summary>
public record PowerDownPlan(IReadOnlyList<PowerDownSession> Sessions, double TrimKw)
{
    public static readonly PowerDownPlan None = new([], 0);

    /// <summary>The joined session overlapping the stretch, or null.</summary>
    public PowerDownWindow? JoinedBetween(DateTimeOffset start, DateTimeOffset end)
    {
        PowerDownSession? session = PowerDownRules.JoinedBetween(Sessions, start, end);
        return session == null ? null : new PowerDownWindow(session.Start, session.End, PowerDownRules.PencePerKwh(session.PointsPerKwh));
    }

    /// <summary>
    /// The joined session as it applies to the stretch: none where a VPP export event overlaps it, because a VPP event always comes
    /// first (owner, 2026-12-08) and the session's rules add nothing and take nothing away there.
    /// </summary>
    public PowerDownWindow? JoinedBetween(DateTimeOffset start, DateTimeOffset end, IEnumerable<VppEvent> events) =>
        PowerDownRules.VppExportBetween(events, start, end) ? null : JoinedBetween(start, end);

    /// <summary>How much under the export limit the stretch starting at <paramref name="start"/> exports, in kW.</summary>
    public double TrimKwBetween(DateTimeOffset start, DateTimeOffset end, TimeZoneInfo zone, IEnumerable<VppEvent> events) =>
        TrimKw > 0 && PowerDownRules.TrimApplies(Sessions, events, start, end, zone) ? TrimKw : 0;
}

/// <summary>The owner's rules for Power Downs (2026-12-08). Pure, so they can be tested.</summary>
public static class PowerDownRules
{
    /// <summary>
    /// The export is reduced <b>by</b> this much, never <b>to</b> it (owner, 2026-12-08): a 3680 W export limit becomes 3430 W at times
    /// that have had a Power Down recently.
    /// </summary>
    public const int PowerDownExportTrimW = 250;

    /// <summary>The export limit while trimmed: the full limit less <see cref="PowerDownExportTrimW"/>.</summary>
    public static int TrimmedLimitW(int fullLimitW) => fullLimitW - PowerDownExportTrimW;

    /// <summary>A session counts towards its time of day for this many local days.</summary>
    public const int RememberDays = 30;

    /// <summary>Octoplus points to the penny: "800 Octopoints = £1" (https://octopus.energy/octoplus/, read 2026-12-08).</summary>
    public const double PointsPerPenny = 8;

    public static double PencePerKwh(int? pointsPerKwh) => Math.Max(0, pointsPerKwh ?? 0) / PointsPerPenny;

    /// <summary>Whether an event aimed at <paramref name="targetRegions"/> is for a house in <paramref name="region"/>. No regions named means all.</summary>
    public static bool InRegion(IReadOnlyCollection<string> targetRegions, string? region) =>
        targetRegions.Count == 0 || (region != null && targetRegions.Contains(region));

    public static PowerDownSession? JoinedBetween(IEnumerable<PowerDownSession> sessions, DateTimeOffset start, DateTimeOffset end) =>
        sessions.Where(s => s.Joined && s.Start < end && s.End > start).OrderBy(s => s.Start).FirstOrDefault();

    /// <summary>
    /// Whether the local half hour holding <paramref name="at"/> has had a session (joined or not) on that local date or one of the
    /// <see cref="RememberDays"/> before it. Half hours are compared on the wall clock, so 17:00 stays 17:00 across a clock change.
    /// </summary>
    public static bool HadSessionAtThisTime(IEnumerable<PowerDownSession> sessions, DateTimeOffset at, TimeZoneInfo zone)
    {
        DateTime local = TimeZoneInfo.ConvertTime(at, zone).DateTime;
        int halfHour = HalfHourOf(local);
        int day = DateOnly.FromDateTime(local).DayNumber;
        foreach (PowerDownSession session in sessions)
        {
            DateTime sessionStart = TimeZoneInfo.ConvertTime(session.Start, zone).DateTime;
            int age = day - DateOnly.FromDateTime(sessionStart).DayNumber;
            if (age < 0 || age > RememberDays)
            {
                continue;
            }

            for (DateTimeOffset t = session.Start; t < session.End; t = t.AddMinutes(30))
            {
                if (HalfHourOf(TimeZoneInfo.ConvertTime(t, zone).DateTime) == halfHour)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Whether the export is trimmed over the stretch: its time of day has had a session recently, no joined session overlaps it,
    /// and no VPP export event does (an event always exports at the full limit).
    /// </summary>
    public static bool TrimApplies(IReadOnlyList<PowerDownSession> sessions, IEnumerable<VppEvent> events, DateTimeOffset start,
        DateTimeOffset end, TimeZoneInfo zone) =>
        JoinedBetween(sessions, start, end) == null
        && !VppExportBetween(events, start, end)
        && HadSessionAtThisTime(sessions, start, zone);

    /// <summary>Whether a VPP export event the house is in overlaps the stretch.</summary>
    public static bool VppExportBetween(IEnumerable<VppEvent> events, DateTimeOffset start, DateTimeOffset end) =>
        events.Any(e => e.Direction == VppEventDirection.Export && !e.OptedOut && e.Start < end && e.End > start);

    private static int HalfHourOf(DateTime local) => (local.Hour * 2) + (local.Minute >= 30 ? 1 : 0);
}
