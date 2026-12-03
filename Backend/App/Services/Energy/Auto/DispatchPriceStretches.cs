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
    /// The slots a planned dispatch overlaps and whose price <see cref="AutoPlanService.BuildSlotsWithCar"/> lowered because of it,
    /// touching ones at the same price joined. Not a slot the owner's expected car windows or a charge already running marked as the
    /// car (those keep the slot's own price), and not a dispatch inside the night window, which costs the same as without it.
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
        DateTimeOffset? lastEnd = null;
        double lastPrice = 0;
        foreach (AutoSlot slot in slots)
        {
            DateTimeOffset end = slot.Start.AddHours(slot.Hours);
            if (!dispatches.Any(d => d.Start < end && d.End > slot.Start))
            {
                continue;
            }

            double normal = AutoPlanService.PriceAt(prices, slot.Start, zone, published).Import;
            if (slot.ImportPence >= normal - SamePencePrice)
            {
                continue;
            }

            if (lastEnd.HasValue && Math.Abs((slot.Start - lastEnd.Value).TotalSeconds) <= 1 && Math.Abs(slot.ImportPence - lastPrice) < SamePencePrice)
            {
                stretches[^1].End = end.UtcDateTime.ToString("O");
            }
            else
            {
                stretches.Add(new DispatchPriceDto
                {
                    Start = slot.Start.UtcDateTime.ToString("O"),
                    End = end.UtcDateTime.ToString("O"),
                    ImportPence = Math.Round(slot.ImportPence, 2),
                });
            }

            lastEnd = end;
            lastPrice = slot.ImportPence;
        }

        return stretches;
    }
}
