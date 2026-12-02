using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Services.Energy.Auto;

/// <summary>
/// Next hours' solar, hour by hour (owner, 2026-12-01). The model won the backtest in tools/ha/solar-backtest.cjs
/// (Mar–Nov 2026: 5.0 kWh a day of error, against 7.0 for last week's average alone and 3.65 with perfect weather):
/// for each hour of the day, the house's own solar per unit of sunlight over the last week (yesterday weighing most),
/// times the sunlight forecast for that hour. That learns the panels' orientation, shading and the sun's angle from
/// their own output, so it needs no panel data and works in any house. Pure, so it can be tested.
/// </summary>
public static class SolarForecaster
{
    public const int WindowDays = 7;
    public const double Decay = 0.8;

    /// <summary>Below this much sunlight (W/m²) an hour's ratio means nothing, and last week's average is used.</summary>
    public const double MinRadiation = 15;

    /// <param name="today">The house's local date.</param>
    /// <param name="pastSolar">Each past local day's solar per hour (kWh, 24 entries, null where unknown).</param>
    /// <param name="radiation">Sunlight (W/m²) by local hour start: observed for past hours, forecast for future ones.</param>
    /// <param name="hours">The local hour starts to forecast.</param>
    /// <param name="todaySoFar">Solar made so far today by local hour start, for a correction of the rest of today.</param>
    public static Dictionary<DateTime, double> Forecast(DateOnly today, IReadOnlyDictionary<DateOnly, double?[]> pastSolar,
        IReadOnlyDictionary<DateTime, double> radiation, IEnumerable<DateTime> hours, IReadOnlyDictionary<DateTime, double>? todaySoFar = null)
    {
        List<(DateOnly Day, double Weight)> days = RecentDays(today, pastSolar);
        Dictionary<DateTime, double> result = [];
        if (days.Count == 0)
        {
            foreach (DateTime hour in hours)
            {
                result[hour] = 0;
            }

            return result;
        }

        double[] best = new double[24];
        foreach ((DateOnly day, double _) in RecentDays(today, pastSolar, WindowDays * 2))
        {
            for (int h = 0; h < 24; h++)
            {
                best[h] = Math.Max(best[h], pastSolar[day][h] ?? 0);
            }
        }

        double Model(DateTime hour)
        {
            int h = hour.Hour;
            double solarSum = 0, radSum = 0, weightSum = 0, radWeight = 0;
            foreach ((DateOnly day, double weight) in days)
            {
                double? solar = pastSolar[day][h];
                if (solar == null)
                {
                    continue;
                }

                solarSum += solar.Value * weight;
                weightSum += weight;
                if (radiation.TryGetValue(day.ToDateTime(new TimeOnly(h, 0)), out double rad))
                {
                    radSum += rad * weight;
                    radWeight += weight;
                }
            }

            if (weightSum == 0)
            {
                return 0;
            }

            double average = solarSum / weightSum;
            if (radWeight == 0 || radSum / radWeight < MinRadiation || !radiation.TryGetValue(hour, out double forecast))
            {
                return average;
            }

            // Solar per unit of sunlight over the window, times the sunlight forecast for this hour.
            double perUnit = solarSum / weightSum / (radSum / radWeight);
            return Math.Min(best[h] * 1.1 + 0.05, perUnit * forecast);
        }

        // Today's correction: how today's actual output so far compares with what the model says for the same hours
        // (their sunlight is observed by now, so this catches what the weather data can't, such as haze or frost).
        double correction = 1;
        if (todaySoFar != null)
        {
            double actual = 0, modelled = 0;
            foreach ((DateTime hour, double kwh) in todaySoFar)
            {
                if (DateOnly.FromDateTime(hour) != today)
                {
                    continue;
                }

                actual += kwh;
                modelled += Model(hour);
            }

            if (modelled >= 1)
            {
                correction = 1 + (0.5 * (Math.Clamp(actual / modelled, 0.6, 1.4) - 1));
            }
        }

        foreach (DateTime hour in hours)
        {
            double value = Model(hour);
            result[hour] = DateOnly.FromDateTime(hour) == today ? value * correction : value;
        }

        return result;
    }

    internal static List<(DateOnly Day, double Weight)> RecentDays(DateOnly today, IReadOnlyDictionary<DateOnly, double?[]> past, int window = WindowDays)
    {
        List<(DateOnly, double)> days = [];
        for (int k = 1; k <= window + 10 && days.Count < window; k++)
        {
            DateOnly day = today.AddDays(-k);
            if (past.TryGetValue(day, out double?[]? values) && values.Count(v => v != null) >= 20)
            {
                days.Add((day, Math.Pow(Decay, days.Count)));
            }
        }

        return days;
    }
}

/// <summary>
/// The house's use, hour by hour, without the car: for each hour of the day, the last week's average, yesterday
/// weighing most. The backtest put it within 2.9 kWh a day (house use ~12.5 kWh a day, Mar–Nov 2026). The car is left
/// out because Octopus plans its charging and the battery stops while it runs.
/// </summary>
public static class LoadForecaster
{
    /// <summary>What an hour is assumed to use when nothing is known.</summary>
    public const double DefaultKwhPerHour = 0.6;

    public static Dictionary<DateTime, double> Forecast(DateOnly today, IReadOnlyDictionary<DateOnly, double?[]> pastUse, IEnumerable<DateTime> hours)
    {
        List<(DateOnly Day, double Weight)> days = SolarForecaster.RecentDays(today, pastUse);
        Dictionary<DateTime, double> result = [];
        foreach (DateTime hour in hours)
        {
            double sum = 0, weight = 0;
            foreach ((DateOnly day, double w) in days)
            {
                double? use = pastUse[day][hour.Hour];
                if (use != null)
                {
                    sum += use.Value * w;
                    weight += w;
                }
            }

            result[hour] = weight > 0 ? sum / weight : DefaultKwhPerHour;
        }

        return result;
    }
}
