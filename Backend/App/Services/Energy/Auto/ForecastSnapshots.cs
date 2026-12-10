using HomeAssistant.Shared.Energy;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace HomeAssistant.Services.Energy.Auto;

/// <summary>
/// The day-ahead prediction kept for each local day (owner, 2026-12-02), so the battery page can show, on a past day,
/// what was predicted beside what happened. The live projection is overwritten every 15 minutes, so without this nothing
/// of it is kept. Pure: which days to snapshot, and which of the projection's hours belong to one.
///
/// A snapshot of local day D holds the projection's hourly points that fall on D and start at or after the moment the
/// projection was made: the hour that was already part gone then is left out, because its energy is only what was left of
/// it (<see cref="ProjectionPoints.Hourly"/>), and comparing that with the whole real hour would be wrong. So the
/// day-ahead snapshot is taken in the evening before (<see cref="SnapshotHour"/>), when all 24 hours of tomorrow are
/// still to come, and one made late (the app was down) simply holds fewer hours.
/// </summary>
internal static class ForecastSnapshots
{
    /// <summary>The local hour from which tomorrow's snapshot is taken: prices for it are known, and all its hours are in the future.</summary>
    internal const int SnapshotHour = 22;

    /// <summary>A projection older than this is not snapshotted: the controller has failed to refresh it, wait for a fresh one.</summary>
    internal static readonly TimeSpan MaximumProjectionAge = TimeSpan.FromMinutes(30);

    /// <summary>How long a failed upload waits before the next try.</summary>
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(5);

    /// <summary>'yyyy-MM-dd', the date the Functions app keys a snapshot by.</summary>
    internal static string DateKey(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>
    /// The local days to snapshot now, those not already <paramref name="done"/>: today (whatever is left of it, so a
    /// restart mid-day still records something) and, from <see cref="SnapshotHour"/>, tomorrow.
    /// </summary>
    internal static List<DateOnly> DaysDue(DateTimeOffset now, TimeZoneInfo timeZone, IReadOnlySet<DateOnly> done)
    {
        DateTime local = TimeZoneInfo.ConvertTime(now, timeZone).DateTime;
        DateOnly today = DateOnly.FromDateTime(local);
        List<DateOnly> due = [];
        if (!done.Contains(today))
        {
            due.Add(today);
        }

        DateOnly tomorrow = today.AddDays(1);
        if (local.Hour >= SnapshotHour && !done.Contains(tomorrow))
        {
            due.Add(tomorrow);
        }

        return due;
    }

    /// <summary>
    /// The snapshot of one local day from a projection's hourly points, or null when none of its hours is both on that day
    /// and wholly after <paramref name="madeAt"/>. Points are copied as they are, in order.
    /// </summary>
    internal static ForecastSnapshotDto? Build(DateOnly day, IEnumerable<BatteryProjectionPointDto> points, DateTimeOffset madeAt, TimeZoneInfo timeZone,
        SunlightFetch? sunlight = null)
    {
        List<BatteryProjectionPointDto> inDay = [];
        foreach (BatteryProjectionPointDto point in points)
        {
            if (!DateTimeOffset.TryParse(point.At, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset start))
            {
                continue;
            }

            if (start < madeAt || DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, timeZone).DateTime) != day)
            {
                continue;
            }

            inDay.Add(point);
        }

        if (inDay.Count == 0)
        {
            return null;
        }

        return new ForecastSnapshotDto
        {
            Date = DateKey(day),
            MadeAt = madeAt.UtcDateTime.ToString("O"),
            Points = [.. inDay.OrderBy(p => p.At, StringComparer.Ordinal)],
            Sunlight = SunlightFor(day, sunlight, madeAt, timeZone),
        };
    }

    /// <summary>
    /// The part of a sunlight read that the day's solar was worked out from: the past week before the forecast was made (what
    /// the recent solar is measured against) through to the end of <paramref name="day"/>. Null when it has none of those hours.
    /// </summary>
    internal static ForecastSunlightDto? SunlightFor(DateOnly day, SunlightFetch? fetch, DateTimeOffset madeAt, TimeZoneInfo timeZone)
    {
        if (fetch == null)
        {
            return null;
        }

        DateOnly madeOn = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(madeAt, timeZone).DateTime);
        DateTime from = TimeZoneInfo.ConvertTimeToUtc(madeOn.AddDays(-7).ToDateTime(TimeOnly.MinValue), timeZone);
        DateTime to = TimeZoneInfo.ConvertTimeToUtc(day.AddDays(1).ToDateTime(TimeOnly.MinValue), timeZone);
        List<DateTime> held = [.. fetch.Hours.Keys.Where(h => h >= from && h < to).Order()];
        if (held.Count == 0)
        {
            return null;
        }

        List<double?> values = [];
        for (DateTime hour = held[0]; hour <= held[^1]; hour = hour.AddHours(1))
        {
            values.Add(fetch.Hours.TryGetValue(hour, out double value) ? value : null);
        }

        return new ForecastSunlightDto
        {
            FetchedAt = fetch.FetchedAt.UtcDateTime.ToString("O"),
            Latitude = fetch.Latitude,
            Longitude = fetch.Longitude,
            From = DateTime.SpecifyKind(held[0], DateTimeKind.Utc).ToString("O"),
            Wm2 = values,
        };
    }
}
