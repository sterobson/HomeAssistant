using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Shared.Energy;
using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Services.Energy.Tariffs;

/// <summary>One stored hour of the energy history, keyed by the local date and hour it was pushed under.</summary>
/// <param name="GridKwh">Net: import - export over the hour. The history holds no gross figures, only costs integrated from them.</param>
public sealed record HistoryHour(DateOnly Date, int Hour, double GridKwh, double BatteryKwh, double SolarKwh, double HouseKwh,
    double ImportCostPence, double ExportCostPence);

/// <summary>
/// A half hour of the month with data behind it. Half the hour's figures: the history is hourly, so each half is the hour's
/// average (a caveat the page lists). <see cref="CarKwh"/> is part of <see cref="HouseKwh"/>. <see cref="ObservedImportPencePerKwh"/> is
/// what the hour's net import really cost per kWh, when it had one.
/// </summary>
public sealed record MonthSlot(DateTimeOffset Start, DateOnly LocalDate, double NetGridKwh, double SolarKwh, double HouseKwh, double CarKwh,
    double ActualImportPence, double ActualExportPence, double? ObservedImportPencePerKwh = null);

/// <summary>A month's history laid out in real time: the half hours that have data, and how much of the month that is.</summary>
public sealed record MonthInputs(DateTimeOffset StartUtc, DateTimeOffset EndUtc, IReadOnlyList<DateOnly> Days, IReadOnlyList<MonthSlot> Slots,
    TariffDataQualityDto Quality);

/// <summary>
/// Turns the stored hourly history for one local month into half-hour slots (pure, so a clock change can be tested). Priced by UTC
/// instant: a stored row covers the hour that starts at its local date and hour, converted to UTC as the hourly push converts it
/// (an ambiguous hour, the repeated one when the clocks go back, as standard time). Real hours with no row are missing: they are
/// counted and left out of every figure, never filled. The 23-hour day has no skipped-hour row and loses nothing; the 25-hour day
/// stores 24 rows, so one real hour of it is reported missing.
/// </summary>
public static class TariffMonth
{
    /// <summary>The history holds no car figure; an hour over this is taken to be the car (as the planner and the backtest do).</summary>
    public const double CarHourKwh = 3;

    /// <summary>What the house itself is taken to use in an hour the car charged in (<see cref="LoadForecaster.DefaultKwhPerHour"/>); the rest is the car.</summary>
    public const double HouseHourKwh = LoadForecaster.DefaultKwhPerHour;

    public static MonthInputs Build(string month, TimeZoneInfo zone, IEnumerable<HistoryHour> hours)
    {
        int year = int.Parse(month[..4]);
        int monthNumber = int.Parse(month[5..]);
        DateOnly first = new(year, monthNumber, 1);
        DateOnly next = first.AddMonths(1);
        DateTimeOffset startUtc = LocalMidnightUtc(first, zone);
        DateTimeOffset endUtc = LocalMidnightUtc(next, zone);
        List<DateOnly> days = [];
        for (DateOnly d = first; d < next; d = d.AddDays(1))
        {
            days.Add(d);
        }

        // The row that covers each real hour of the month (the last one stored wins if a day was written twice).
        Dictionary<DateTimeOffset, HistoryHour> byHour = [];
        foreach (HistoryHour h in hours)
        {
            if (h.Hour is < 0 or > 23)
            {
                continue;
            }

            DateTime local = h.Date.ToDateTime(new TimeOnly(h.Hour, 0));
            if (zone.IsInvalidTime(local))
            {
                continue;
            }

            DateTimeOffset at = new(TimeZoneInfo.ConvertTimeToUtc(local, zone), TimeSpan.Zero);
            if (at >= startUtc && at < endUtc)
            {
                byHour[at] = h;
            }
        }

        List<MonthSlot> slots = [];
        Dictionary<DateOnly, int> missingByDay = days.ToDictionary(d => d, _ => 0);
        Dictionary<DateOnly, int> coveredByDay = days.ToDictionary(d => d, _ => 0);
        int carHours = 0;
        double carKwh = 0;
        for (DateTimeOffset at = startUtc; at < endUtc; at = at.AddHours(1))
        {
            DateOnly date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime);
            if (!byHour.TryGetValue(at, out HistoryHour? h))
            {
                missingByDay[date]++;
                continue;
            }

            coveredByDay[date]++;
            double car = h.HouseKwh > CarHourKwh ? h.HouseKwh - HouseHourKwh : 0;
            if (car > 0)
            {
                carHours++;
                carKwh += car;
            }

            // What the hour's import really cost per kWh, where it was a net import: evidence of the rate it was billed at, which is how a
            // smart-charge dispatch (billed at the night rate whenever it happens) shows up in the history. Hours with no real import say nothing.
            double? observed = h.GridKwh > 0.05 ? h.ImportCostPence / h.GridKwh : null;

            for (int half = 0; half < 2; half++)
            {
                slots.Add(new MonthSlot(at.AddMinutes(30 * half), date, h.GridKwh / 2, h.SolarKwh / 2, h.HouseKwh / 2, car / 2,
                    h.ImportCostPence / 2, h.ExportCostPence / 2, observed));
            }
        }

        int missing = missingByDay.Values.Sum();
        int expected = (int)Math.Round((endUtc - startUtc).TotalHours);
        TariffDataQualityDto quality = new()
        {
            DaysInMonth = days.Count,
            DaysComplete = days.Count(d => missingByDay[d] == 0),
            DaysEmpty = days.Count(d => coveredByDay[d] == 0),
            ExpectedHours = expected,
            CoveredHours = expected - missing,
            MissingHours = missing,
            MissingDays = [.. days.Where(d => missingByDay[d] > 0).Select(d => new TariffMissingDayDto { Date = d.ToString("yyyy-MM-dd"), MissingHours = missingByDay[d] })],
            CarHours = carHours,
            CarKwh = Math.Round(carKwh, 2),
        };
        quality.DaysPartial = quality.DaysInMonth - quality.DaysComplete - quality.DaysEmpty;
        return new MonthInputs(startUtc, endUtc, days, slots, quality);
    }

    /// <summary>The instant a local day begins.</summary>
    public static DateTimeOffset LocalMidnightUtc(DateOnly date, TimeZoneInfo zone) =>
        new(TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(TimeOnly.MinValue), zone), TimeSpan.Zero);
}
