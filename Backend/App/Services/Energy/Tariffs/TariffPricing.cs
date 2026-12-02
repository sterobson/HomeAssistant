using HomeAssistant.Shared.Energy;
using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Services.Energy.Tariffs;

/// <summary>An import tariff with its export, as published for the month.</summary>
public sealed record PricedTariff(TariffRates Import, TariffRates Export);

/// <summary>
/// How Intelligent Go's smart-charge dispatches are priced when repricing: Octopus bills the whole house at the night rate whenever it
/// smart-charges the car, and the published rates do not contain those dispatches.
/// </summary>
public enum DispatchBilling
{
    /// <summary>Not an Intelligent Go row: the published rates as they are.</summary>
    None,

    /// <summary>Hours the car is taken to have charged in are priced at the tariff's night rate.</summary>
    CarHours,

    /// <summary>
    /// For a house that really is on Intelligent Go: each hour's real cost per kWh (from the stored costs) says how much of it was billed at the
    /// night rate, which finds the dispatches the car estimate misses (the battery charging, a part hour of the car) and clears the hours that
    /// are not.
    /// </summary>
    Observed,
}

/// <summary>What a month's energy costs on a tariff when nothing about the energy changes.</summary>
public sealed record RepriceResult(TariffCostDto Cost, IReadOnlyDictionary<DateOnly, double> DailyPence);

/// <summary>
/// Prices half hours at a tariff's published rates (pure). Everything is priced by UTC instant, so a clock change needs no special
/// handling: Octopus publishes its rates in UTC instants and the slots are UTC instants.
/// </summary>
public static class TariffPricing
{
    /// <summary>
    /// Why a tariff cannot price the month, or null when it can: some part of the month has no unit rate (import or export) or no
    /// standing charge. An empty or partial series is never read as 0p.
    /// </summary>
    public static string? CoverageProblem(PricedTariff tariff, DateTimeOffset startUtc, DateTimeOffset endUtc, TimeZoneInfo zone)
    {
        foreach ((string what, RateSeries series) in new[] { ("import rates", tariff.Import.Unit), ("export rates", tariff.Export.Unit), ("standing charge", tariff.Import.Standing) })
        {
            if (series.IsEmpty)
            {
                return $"Octopus has no {what} for this month";
            }

            DateTimeOffset? gap = series.FirstGap(startUtc, endUtc);
            if (gap != null)
            {
                string from = TimeZoneInfo.ConvertTime(gap.Value, zone).ToString("d MMM");
                return gap.Value <= startUtc
                    ? $"Octopus has no {what} for the start of this month"
                    : $"Octopus's {what} stop covering this month from {from}";
            }
        }

        return null;
    }

    /// <summary>The standing charge of one local day, in pence (the rate in force when the day begins).</summary>
    public static double StandingForDay(RateSeries standing, DateOnly day, TimeZoneInfo zone) =>
        standing.At(TariffMonth.LocalMidnightUtc(day, zone)) ?? 0;

    /// <summary>The import rate of each slot on this tariff, in pence per kWh, with dispatches priced as <paramref name="billing"/> says.</summary>
    public static double[] ImportRates(IReadOnlyList<MonthSlot> slots, PricedTariff tariff, DispatchBilling billing, DateTimeOffset startUtc, DateTimeOffset endUtc)
    {
        (double Min, double Max)? range = billing == DispatchBilling.None ? null : tariff.Import.Unit.Range(startUtc, endUtc);
        double? night = range?.Min;
        double day = range?.Max ?? 0;
        double[] rates = new double[slots.Count];
        for (int i = 0; i < slots.Count; i++)
        {
            double rate = tariff.Import.Unit.At(slots[i].Start) ?? throw new InvalidOperationException("A slot has no import rate: check CoverageProblem first");
            if (night != null && day > night.Value)
            {
                double? observed = billing == DispatchBilling.Observed ? slots[i].ObservedImportPencePerKwh : null;
                if (observed != null)
                {
                    // The share of the hour's import that cost the night rate: all of it if the hour cost no more, none if it cost the day rate.
                    double share = Math.Clamp((day - observed.Value) / (day - night.Value), 0, 1);
                    rate = Math.Min(rate, (share * night.Value) + ((1 - share) * day));
                }
                else if (slots[i].CarKwh > 0)
                {
                    rate = Math.Min(rate, night.Value);
                }
            }

            rates[i] = rate;
        }

        return rates;
    }

    /// <summary>The export rate of each slot on this tariff, in pence per kWh.</summary>
    public static double[] ExportRates(IReadOnlyList<MonthSlot> slots, PricedTariff tariff)
    {
        double[] rates = new double[slots.Count];
        for (int i = 0; i < slots.Count; i++)
        {
            rates[i] = tariff.Export.Unit.At(slots[i].Start) ?? throw new InvalidOperationException("A slot has no export rate: check CoverageProblem first");
        }

        return rates;
    }

    /// <summary>
    /// "Repriced, as it happened": each half hour's net grid energy (the history is net per hour, import - export) priced at this tariff,
    /// import where it is positive and export where it is negative. Netting inside an hour hides some gross import and export, so this is
    /// not exact; the page says so. The standing charge is added for every day of the month.
    /// </summary>
    public static RepriceResult Reprice(MonthInputs month, PricedTariff tariff, DispatchBilling billing, TimeZoneInfo zone)
    {
        double[] import = ImportRates(month.Slots, tariff, billing, month.StartUtc, month.EndUtc);
        double[] export = ExportRates(month.Slots, tariff);
        TariffCostDto cost = new();
        Dictionary<DateOnly, double> daily = [];
        for (int i = 0; i < month.Slots.Count; i++)
        {
            MonthSlot s = month.Slots[i];
            double imported = Math.Max(s.NetGridKwh, 0);
            double exported = Math.Max(-s.NetGridKwh, 0);
            double importPence = imported * import[i];
            double exportPence = exported * export[i];
            cost.ImportPence += importPence;
            cost.ExportPence += exportPence;
            cost.ImportKwh += imported;
            cost.ExportKwh += exported;
            cost.CarPence += s.CarKwh * import[i];
            daily[s.LocalDate] = daily.GetValueOrDefault(s.LocalDate) + importPence - exportPence;
        }

        cost.StandingPence = AddStanding(month, tariff.Import.Standing, zone, daily);
        cost.TotalPence = cost.ImportPence - cost.ExportPence + cost.StandingPence;
        return new RepriceResult(Round(cost), daily);
    }

    /// <summary>Adds each day's standing charge to the days that have data, returns the charge for every day of the month.</summary>
    public static double AddStanding(MonthInputs month, RateSeries standing, TimeZoneInfo zone, Dictionary<DateOnly, double> daily)
    {
        double total = 0;
        foreach (DateOnly day in month.Days)
        {
            double charge = StandingForDay(standing, day, zone);
            total += charge;
            if (daily.ContainsKey(day))
            {
                daily[day] += charge;
            }
        }

        return total;
    }

    public static TariffCostDto Round(TariffCostDto c)
    {
        c.ImportPence = Math.Round(c.ImportPence, 2);
        c.ExportPence = Math.Round(c.ExportPence, 2);
        c.StandingPence = Math.Round(c.StandingPence, 2);
        c.CarPence = Math.Round(c.CarPence, 2);
        c.ChargeAdjustmentPence = Math.Round(c.ChargeAdjustmentPence, 2);
        c.TotalPence = Math.Round(c.TotalPence, 2);
        c.ImportKwh = Math.Round(c.ImportKwh, 3);
        c.ExportKwh = Math.Round(c.ExportKwh, 3);
        c.ClippedKwh = Math.Round(c.ClippedKwh, 3);
        c.StartChargePercent = Math.Round(c.StartChargePercent, 1);
        c.EndChargePercent = Math.Round(c.EndChargePercent, 1);
        return c;
    }

    /// <summary>The days as the page draws them: a day with no data has no figure.</summary>
    public static List<TariffDayDto> DayRows(MonthInputs month, IReadOnlyDictionary<DateOnly, double>? repriced, IReadOnlyDictionary<DateOnly, double>? planned) =>
    [
        .. month.Days.Select(d => new TariffDayDto
        {
            Date = d.ToString("yyyy-MM-dd"),
            RepricedPence = repriced != null && repriced.TryGetValue(d, out double r) ? Math.Round(r, 2) : null,
            PlannedPence = planned != null && planned.TryGetValue(d, out double p) ? Math.Round(p, 2) : null,
        })
    ];
}
