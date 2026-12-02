using HomeAssistant.apps.Energy.Octopus;
using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Services.Energy.Tariffs;

/// <summary>
/// A tariff's rates over time (pence per kWh including VAT, or pence per day for a standing charge): the records Octopus
/// publishes, each valid from an instant to the next record or open-ended. Priced by UTC instant, so a clock change needs no
/// special care here. A rate that Octopus did not publish is <c>null</c>, never 0p: an empty or partial series makes its tariff
/// unavailable rather than free.
/// </summary>
public sealed class RateSeries
{
    private readonly record struct Entry(DateTimeOffset From, DateTimeOffset? To, double Pence);

    private readonly List<Entry> _entries;

    /// <param name="paymentMethod">Octopus lists some products (Flexible) once per payment method; only these rows are kept (and rows with none).</param>
    public RateSeries(IEnumerable<OctopusTariffRate> rates, string paymentMethod = "DIRECT_DEBIT")
    {
        _entries =
        [
            .. rates
                .Where(r => string.IsNullOrEmpty(r.PaymentMethod) || string.Equals(r.PaymentMethod, paymentMethod, StringComparison.OrdinalIgnoreCase))
                .Select(r => new Entry(new DateTimeOffset(r.ValidFrom.ToUniversalTime(), TimeSpan.Zero),
                    r.ValidTo == null ? null : new DateTimeOffset(r.ValidTo.Value.ToUniversalTime(), TimeSpan.Zero), (double)r.ValueIncVat))
                .OrderBy(e => e.From)
        ];
    }

    public bool IsEmpty => _entries.Count == 0;

    /// <summary>The rate in force at <paramref name="at"/>, or null when no record covers it. Where records overlap the latest to have started wins.</summary>
    public double? At(DateTimeOffset at)
    {
        double? found = null;
        foreach (Entry e in _entries)
        {
            if (e.From > at)
            {
                break;
            }

            if (e.To == null || e.To > at)
            {
                found = e.Pence;
            }
        }

        return found;
    }

    /// <summary>True when every instant in [<paramref name="from"/>, <paramref name="to"/>) has a rate.</summary>
    public bool Covers(DateTimeOffset from, DateTimeOffset to) => FirstGap(from, to) == null;

    /// <summary>The first instant in [<paramref name="from"/>, <paramref name="to"/>) with no rate, or null when there is none.</summary>
    public DateTimeOffset? FirstGap(DateTimeOffset from, DateTimeOffset to)
    {
        DateTimeOffset cursor = from;
        foreach (Entry e in _entries)
        {
            if (cursor >= to)
            {
                return null;
            }

            if (e.To != null && e.To <= cursor)
            {
                continue;
            }

            if (e.From > cursor)
            {
                return cursor;
            }

            cursor = e.To == null ? DateTimeOffset.MaxValue : (e.To.Value > cursor ? e.To.Value : cursor);
        }

        return cursor >= to ? null : cursor;
    }

    /// <summary>The lowest and highest rate in force at some point in [<paramref name="from"/>, <paramref name="to"/>).</summary>
    public (double Min, double Max)? Range(DateTimeOffset from, DateTimeOffset to)
    {
        List<double> inside = [.. _entries.Where(e => e.From < to && (e.To == null || e.To > from)).Select(e => e.Pence)];
        return inside.Count == 0 ? null : (inside.Min(), inside.Max());
    }
}
