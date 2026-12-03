using HomeAssistant.apps.Energy;
using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Services.Energy;

public class PricingSlot
{
    public int TimeMinutes { get; set; }
    public double ImportPrice { get; set; }
    public double ExportPrice { get; set; }

    public static List<PricingSlot> FromEnergyRatesExact(
        List<EnergyRate> importRates,
        List<EnergyRate> exportRates,
        DateTime localDate)
    {
        DateTime dayStart = localDate.Date;
        TimeZoneInfo localZone = TimeZoneInfo.Local;
        DateTime dayStartUtc = TimeZoneInfo.ConvertTimeToUtc(dayStart, localZone);
        DateTime dayEndUtc = TimeZoneInfo.ConvertTimeToUtc(dayStart.AddDays(1), localZone);

        // Collect all unique rate-change times within the day
        SortedSet<int> changeTimes = [];

        foreach (EnergyRate rate in importRates)
        {
            if (rate.StartTimeUtc >= dayStartUtc && rate.StartTimeUtc < dayEndUtc)
            {
                DateTime localTime = TimeZoneInfo.ConvertTimeFromUtc(rate.StartTimeUtc, localZone);
                int minutes = (int)(localTime - dayStart).TotalMinutes;
                if (minutes >= 0 && minutes < 1440)
                    changeTimes.Add(minutes);
            }
        }

        foreach (EnergyRate rate in exportRates)
        {
            if (rate.StartTimeUtc >= dayStartUtc && rate.StartTimeUtc < dayEndUtc)
            {
                DateTime localTime = TimeZoneInfo.ConvertTimeFromUtc(rate.StartTimeUtc, localZone);
                int minutes = (int)(localTime - dayStart).TotalMinutes;
                if (minutes >= 0 && minutes < 1440)
                    changeTimes.Add(minutes);
            }
        }

        // Always include minute 0
        changeTimes.Add(0);

        List<PricingSlot> slots = [];
        double? lastImport = null;
        double? lastExport = null;

        foreach (int minutes in changeTimes)
        {
            DateTime slotLocalStart = dayStart.AddMinutes(minutes);
            DateTime slotUtcStart = TimeZoneInfo.ConvertTimeToUtc(slotLocalStart, localZone);

            EnergyRate? importRate = importRates
                .FirstOrDefault(r => r.StartTimeUtc <= slotUtcStart && r.EndTimeUtc > slotUtcStart);

            EnergyRate? exportRate = exportRates
                .FirstOrDefault(r => r.StartTimeUtc <= slotUtcStart && r.EndTimeUtc > slotUtcStart);

            // A rate Octopus has not published (or that failed to load) is unknown, never free: a side with no rate at this
            // time carries the last one this day had for it, and a slot is left out while either side has none yet. It used
            // to be priced 0, and 2026-12-02's failed export fetch became 0p export on the page and in the plan.
            double? import = importRate?.RateIncVat ?? lastImport;
            double? export = exportRate?.RateIncVat ?? lastExport;
            lastImport = import;
            lastExport = export;

            if (import == null || export == null)
                continue;

            slots.Add(new PricingSlot
            {
                TimeMinutes = minutes,
                ImportPrice = import.Value,
                ExportPrice = export.Value
            });
        }

        return slots;
    }

    /// <summary>
    /// The first local minute of <paramref name="localDate"/> that Octopus's rates do not reach, for import and for export (null
    /// where a side is covered to the end of the day, or has no rates for the day at all). Octopus publishes some tariffs only a
    /// day or so ahead: Flux is out only to 02:00 the next morning, so "tomorrow" is one record that ends at 02:00. A rate with no
    /// end (<c>valid_to</c> null, <see cref="DateTime.MaxValue"/>) covers the day.
    /// </summary>
    public static (int? Import, int? Export) UncoveredFrom(List<EnergyRate> importRates, List<EnergyRate> exportRates, DateTime localDate) =>
        (UncoveredFrom(importRates, localDate), UncoveredFrom(exportRates, localDate));

    private static int? UncoveredFrom(List<EnergyRate> rates, DateTime localDate)
    {
        DateTime dayStart = localDate.Date;
        TimeZoneInfo localZone = TimeZoneInfo.Local;
        DateTime dayStartUtc = TimeZoneInfo.ConvertTimeToUtc(dayStart, localZone);
        DateTime dayEndUtc = TimeZoneInfo.ConvertTimeToUtc(dayStart.AddDays(1), localZone);

        List<EnergyRate> inDay = [.. rates.Where(r => r.StartTimeUtc < dayEndUtc && r.EndTimeUtc > dayStartUtc)];
        if (inDay.Count == 0)
        {
            return null;
        }

        DateTime coveredUntilUtc = inDay.Max(r => r.EndTimeUtc);
        if (coveredUntilUtc >= dayEndUtc)
        {
            return null;
        }

        int minutes = (int)(TimeZoneInfo.ConvertTimeFromUtc(coveredUntilUtc, localZone) - dayStart).TotalMinutes;
        return minutes is > 0 and < 1440 ? minutes : null;
    }

    /// <summary>
    /// A day whose rates stop part way (<paramref name="uncoveredFrom"/>, from <see cref="UncoveredFrom"/>) with the rest taken from
    /// the same local time on <paramref name="previousDay"/>, side by side: what Octopus has published stands, and the tariff's
    /// daily pattern fills only what is not out yet. Without this the last published rate was held to the end of the day and every
    /// day the planner projects after it, so Flux's 02:00 cheap window and its 16:00 peak vanished from tomorrow on, and the plan
    /// bought at the day rate (Kevin, 3 December 2026). A day that is wholly covered, or has nothing to copy from, is returned as it is.
    /// </summary>
    public static List<PricingSlot> CompleteFromPreviousDay(List<PricingSlot> day, List<PricingSlot> previousDay, (int? Import, int? Export) uncoveredFrom)
    {
        if ((uncoveredFrom.Import == null && uncoveredFrom.Export == null) || day.Count == 0 || previousDay.Count == 0)
        {
            return day;
        }

        List<PricingSlot> own = [.. day.OrderBy(s => s.TimeMinutes)];
        List<PricingSlot> previous = [.. previousDay.OrderBy(s => s.TimeMinutes)];
        int first = Math.Min(uncoveredFrom.Import ?? int.MaxValue, uncoveredFrom.Export ?? int.MaxValue);

        SortedSet<int> minutes = [.. own.Select(s => s.TimeMinutes)];
        if (uncoveredFrom.Import is int importFrom)
        {
            minutes.Add(importFrom);
        }

        if (uncoveredFrom.Export is int exportFrom)
        {
            minutes.Add(exportFrom);
        }

        foreach (PricingSlot slot in previous.Where(s => s.TimeMinutes > first))
        {
            minutes.Add(slot.TimeMinutes);
        }

        List<PricingSlot> completed = [];
        foreach (int minute in minutes)
        {
            PricingSlot ownHere = own.LastOrDefault(s => s.TimeMinutes <= minute) ?? own[0];
            PricingSlot? previousHere = previous.LastOrDefault(s => s.TimeMinutes <= minute);

            double import = uncoveredFrom.Import is int i && minute >= i && previousHere != null ? previousHere.ImportPrice : ownHere.ImportPrice;
            double export = uncoveredFrom.Export is int e && minute >= e && previousHere != null ? previousHere.ExportPrice : ownHere.ExportPrice;

            if (completed.Count > 0 && completed[^1].ImportPrice == import && completed[^1].ExportPrice == export)
            {
                continue;
            }

            completed.Add(new PricingSlot { TimeMinutes = minute, ImportPrice = import, ExportPrice = export });
        }

        return completed;
    }

    /// <summary>Independent copies: <c>BatteryControlService.ApplyRateOverride</c> changes slots in place.</summary>
    public static List<PricingSlot> CopyOf(List<PricingSlot> slots) =>
        [.. slots.Select(s => new PricingSlot { TimeMinutes = s.TimeMinutes, ImportPrice = s.ImportPrice, ExportPrice = s.ExportPrice })];

    public static List<PricingSlot> ExtendWithPreviousDay(
        List<PricingSlot> today, List<PricingSlot> yesterday)
    {
        List<PricingSlot> extended = [];

        foreach (PricingSlot slot in yesterday)
        {
            extended.Add(new PricingSlot
            {
                TimeMinutes = slot.TimeMinutes - 1440,
                ImportPrice = slot.ImportPrice,
                ExportPrice = slot.ExportPrice
            });
        }

        extended.AddRange(today.Select(s => new PricingSlot
        {
            TimeMinutes = s.TimeMinutes,
            ImportPrice = s.ImportPrice,
            ExportPrice = s.ExportPrice
        }));

        return extended;
    }

    public static List<PricingSlot> ExtendWithNextDay(
        List<PricingSlot> today, List<PricingSlot> tomorrow)
    {
        List<PricingSlot> extended = today.Select(s => new PricingSlot
        {
            TimeMinutes = s.TimeMinutes,
            ImportPrice = s.ImportPrice,
            ExportPrice = s.ExportPrice
        }).ToList();

        foreach (PricingSlot slot in tomorrow)
        {
            extended.Add(new PricingSlot
            {
                TimeMinutes = slot.TimeMinutes + 1440,
                ImportPrice = slot.ImportPrice,
                ExportPrice = slot.ExportPrice
            });
        }

        return extended;
    }
}
