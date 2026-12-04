using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared.Energy;
using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Services.Energy.Auto;

/// <summary>
/// Where the plan prices the house below the published rate because Octopus has planned a smart charge (2026-12-03): on
/// Intelligent Octopus Go the whole house is billed at the night rate while the car charges. The stored prices the battery page
/// draws only gain such a dip once the live rate sensor flips, so the plan's own prices are published beside them. Pure.
/// </summary>
internal static class DispatchPriceStretches
{
    /// <summary>A price within this of the published one is the same price (it is not a dip).</summary>
    private const double SamePencePrice = 0.05;

    /// <summary>
    /// The slots a planned dispatch overlaps, at the cheapest import (what Octopus bills while it charges the car), touching ones at the
    /// same price joined. Not a charge running with no dispatch (billed at the day rate), and not a dispatch inside the night window,
    /// which costs the same as without it. This is every dispatch Octopus has planned, near or far, although the plan itself counts only
    /// one that is under way or starts within <see cref="AutoPlanService.DispatchCheapLead"/> as cheap.
    /// </summary>
    internal static List<DispatchPriceDto> From(AutoPlanRequest request, TimeZoneInfo zone, IReadOnlyList<AutoSlot> slots,
        IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> dispatches)
    {
        List<DispatchPriceDto> stretches = [];
        if (dispatches.Count == 0 || slots.Count == 0)
        {
            return stretches;
        }

        List<PricePoint> prices = [.. request.Prices.OrderBy(p => p.At)];
        List<PricePoint>? published = request.PublishedPrices == null ? null : [.. request.PublishedPrices.OrderBy(p => p.At)];
        double cheapest = prices.Count > 0 ? prices.Min(p => p.ImportPence) : 0;
        DateTimeOffset? lastEnd = null;
        double lastPrice = 0;
        foreach (AutoSlot slot in slots)
        {
            DateTimeOffset end = slot.Start.AddHours(slot.Hours);
            if (!dispatches.Any(d => d.Start < end && d.End > slot.Start))
            {
                continue;
            }

            // The price Octopus would bill if the dispatch happens, not what the plan prices: the plan counts a dispatch as cheap only once
            // it is under way or about to start (<see cref="AutoPlanService.DispatchCheapLead"/>), but the page shows every one Octopus has
            // planned, since they are Octopus's plan (and disappear within seconds when Octopus withdraws them).
            double normal = AutoPlanService.PriceAt(prices, slot.Start, zone, published).Import;
            double dispatchPrice = Math.Min(slot.ImportPence, Math.Min(normal, cheapest));
            if (dispatchPrice >= normal - SamePencePrice)
            {
                continue;
            }

            if (lastEnd.HasValue && Math.Abs((slot.Start - lastEnd.Value).TotalSeconds) <= 1 && Math.Abs(dispatchPrice - lastPrice) < SamePencePrice)
            {
                stretches[^1].End = end.UtcDateTime.ToString("O");
            }
            else
            {
                stretches.Add(new DispatchPriceDto
                {
                    Start = slot.Start.UtcDateTime.ToString("O"),
                    End = end.UtcDateTime.ToString("O"),
                    ImportPence = Math.Round(dispatchPrice, 2),
                });
            }

            lastEnd = end;
            lastPrice = dispatchPrice;
        }

        return stretches;
    }
}
