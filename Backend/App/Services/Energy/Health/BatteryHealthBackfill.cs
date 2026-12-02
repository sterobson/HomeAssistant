using HomeAssistant.Shared.Energy;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace HomeAssistant.Services.Energy.Health;

/// <summary>One local day as the Functions app stored it: the battery's net kWh for each local hour, and its state-of-charge readings.</summary>
public class StoredHistoryDay
{
    /// <summary>Net battery kWh of local hour 0 to 23, positive = charging. Null for an hour that was never stored.</summary>
    public double?[] NetKwhByHour { get; } = new double?[24];

    /// <summary>State-of-charge readings, including the neighbouring days' boundary points the API sends with a day.</summary>
    public List<SocReading> Soc { get; } = [];

    /// <summary>
    /// Whether the battery moved any energy that day. The Functions app stores 24 hours of zeros for days when the battery
    /// energy was not being recorded at all (the owner's, before 2026-02-28, while the battery's percentage swung 20 to 100%
    /// every day): those are not days of data, and must neither become rows nor stop a backfill walking back.
    /// </summary>
    public bool HasEnergy => NetKwhByHour.Sum(v => Math.Abs(v ?? 0)) >= BatteryHealthBackfill.MinimumDayActivityKwh;
}

/// <summary>
/// Works a day's health figures out of what the Functions app stored, for days the recorder no longer holds (it keeps about
/// ten). Marked "history": the hourly figures are net per hour, so energy that went in and out inside one hour cancels and the
/// day's charged and discharged read slightly low. Pure.
/// </summary>
public static class BatteryHealthBackfill
{
    /// <summary>The source written on a row made here.</summary>
    public const string Source = "history";

    /// <summary>A stored day that moved less than this in total (kWh, hourly nets added up without their signs) counts as empty.</summary>
    public const double MinimumDayActivityKwh = 0.05;

    /// <summary>
    /// The day's figures, using its neighbours (a swing can cross midnight, and the state of charge at midnight is
    /// interpolated from readings on both sides). Null when the day itself has nothing stored.
    /// </summary>
    public static BatteryHealthDayDto? ComputeDay(
        DateOnly day, IReadOnlyDictionary<DateOnly, StoredHistoryDay> stored, TimeZoneInfo zone, double capacityKwh, DateTime nowUtc)
    {
        if (!stored.TryGetValue(day, out StoredHistoryDay? today) || !today.HasEnergy)
        {
            return null;
        }

        List<HourlyBatteryEnergy> hours = [];
        List<SocReading> soc = [];
        for (int offset = -1; offset <= 1; offset++)
        {
            DateOnly date = day.AddDays(offset);
            if (!stored.TryGetValue(date, out StoredHistoryDay? neighbour))
            {
                continue;
            }

            hours.AddRange(HoursOf(date, neighbour, zone));
            soc.AddRange(neighbour.Soc);
        }

        return BatteryHealthCalculator.ComputeDay(day, zone, hours, soc, capacityKwh, Source, nowUtc);
    }

    /// <summary>A stored day's hours as UTC hours. An hour that does not exist on the wall clock (the spring clock change) is skipped.</summary>
    public static List<HourlyBatteryEnergy> HoursOf(DateOnly date, StoredHistoryDay day, TimeZoneInfo zone)
    {
        List<HourlyBatteryEnergy> hours = [];
        for (int hour = 0; hour < 24; hour++)
        {
            double? net = day.NetKwhByHour[hour];
            if (net == null)
            {
                continue;
            }

            DateTime local = date.ToDateTime(new TimeOnly(hour, 0));
            if (zone.IsInvalidTime(local))
            {
                continue;
            }

            hours.Add(HourlyBatteryEnergy.FromNet(TimeZoneInfo.ConvertTimeToUtc(local, zone), net.Value));
        }

        return hours;
    }

    /// <summary>Parses the Functions app's battery-history response into readings (its points and the neighbouring days' boundary points).</summary>
    public static List<SocReading> ParseReadings(IEnumerable<(string Timestamp, double Percent)> points)
    {
        List<SocReading> readings = [];
        foreach ((string timestamp, double percent) in points)
        {
            if (DateTimeOffset.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset time))
            {
                readings.Add(new SocReading(time.UtcDateTime, percent));
            }
        }

        return readings;
    }
}
