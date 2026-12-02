using HomeAssistant.Shared;
using HomeAssistant.Shared.Climate;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace HomeAssistant.Services.Energy.Auto;

/// <summary>
/// The owner's expected car charging (2026-12-02) laid out in real time: each recurring window of
/// <see cref="CarChargerSettingsDto.ExpectedCharging"/> becomes a concrete <see cref="Session"/> on each day it applies to.
/// Used only by the 7-day projection, to put the car into the slots; the live controller never reads it. Pure.
///
/// Windows are on the house's local wall clock at both ends, so "23:30" to "05:30" is those hours before and after a
/// clock change (and is an hour longer or shorter on the night of one), as Intelligent Octopus Go's cheap window is.
/// </summary>
internal static class ExpectedCarCharging
{
    /// <summary>
    /// The rate when a window gives none: a Hypervolt Home 3 Pro on a 32 A supply is rated 7.4 kW; 7 kW is a little under,
    /// as a real session rarely holds the maximum. (The charger's own current is only read live, and the car's own limit
    /// may be lower, so a window can give the rate its car really takes.)
    /// </summary>
    internal const double DefaultKw = 7.0;

    /// <summary>One charge: at <paramref name="Kw"/> from <paramref name="Start"/> until <paramref name="End"/>, or until <paramref name="Kwh"/> has gone in.</summary>
    internal readonly record struct Session(DateTimeOffset Start, DateTimeOffset End, double Kw, double? Kwh)
    {
        /// <summary>When charging stops: the end of the window, or sooner if the energy is delivered first.</summary>
        internal DateTimeOffset ChargingEnd => Kwh is { } energy ? Min(End, Start.AddHours(energy / Kw)) : End;

        /// <summary>Energy delivered in [<paramref name="from"/>, <paramref name="to"/>).</summary>
        internal double KwhBetween(DateTimeOffset from, DateTimeOffset to)
        {
            DateTimeOffset a = from > Start ? from : Start;
            DateTimeOffset b = to < ChargingEnd ? to : ChargingEnd;
            return b > a ? (b - a).TotalHours * Kw : 0;
        }

        private static DateTimeOffset Min(DateTimeOffset x, DateTimeOffset y) => x < y ? x : y;
    }

    /// <summary>
    /// The sessions that overlap [<paramref name="from"/>, <paramref name="to"/>), oldest first. A window that cannot be read
    /// (a bad time, no days, the same start and end) is skipped rather than failing the projection.
    /// </summary>
    internal static List<Session> Expand(IReadOnlyList<ExpectedCarChargeDto>? windows, TimeZoneInfo zone, DateTimeOffset from, DateTimeOffset to)
    {
        List<Session> sessions = [];
        if (windows == null || windows.Count == 0)
        {
            return sessions;
        }

        // A window started yesterday can still be running at `from`, so begin a day early.
        DateTime firstDay = TimeZoneInfo.ConvertTime(from, zone).Date.AddDays(-1);
        DateTime lastDay = TimeZoneInfo.ConvertTime(to, zone).Date;

        foreach (ExpectedCarChargeDto window in windows)
        {
            if (!TimeOnly.TryParseExact(window.Start, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out TimeOnly startTime)
                || !TimeOnly.TryParseExact(window.End, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out TimeOnly endTime)
                || startTime == endTime || window.Days == Days.Unspecified)
            {
                continue;
            }

            double kw = window.Kw is > 0 ? window.Kw.Value : DefaultKw;
            double? kwh = window.Kwh is > 0 ? window.Kwh : null;
            int endDayOffset = endTime > startTime ? 0 : 1;

            for (DateTime day = firstDay; day <= lastDay; day = day.AddDays(1))
            {
                if (!window.Days.HasFlag(DayFlag(day.DayOfWeek)))
                {
                    continue;
                }

                Session session = new(ToInstant(day.Add(startTime.ToTimeSpan()), zone), ToInstant(day.AddDays(endDayOffset).Add(endTime.ToTimeSpan()), zone), kw, kwh);
                if (session.ChargingEnd > from && session.Start < to)
                {
                    sessions.Add(session);
                }
            }
        }

        sessions.Sort((x, y) => x.Start.CompareTo(y.Start));
        return sessions;
    }

    /// <summary>
    /// A local wall-clock time as an instant. In the hour that does not exist (the clocks went forward over it) it is the
    /// end of that hour; in the hour that happens twice (they went back) it is the first time round, in summer time.
    /// </summary>
    private static DateTimeOffset ToInstant(DateTime local, TimeZoneInfo zone)
    {
        if (zone.IsInvalidTime(local))
        {
            local = local.AddHours(1);
        }

        TimeSpan offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    private static Days DayFlag(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => Days.Monday,
        DayOfWeek.Tuesday => Days.Tuesday,
        DayOfWeek.Wednesday => Days.Wednesday,
        DayOfWeek.Thursday => Days.Thursday,
        DayOfWeek.Friday => Days.Friday,
        DayOfWeek.Saturday => Days.Saturday,
        _ => Days.Sunday,
    };
}
