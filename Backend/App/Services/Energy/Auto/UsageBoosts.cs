using HomeAssistant.Shared;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace HomeAssistant.Services.Energy.Auto;

/// <summary>
/// A usage boost (owner, 2026-12-02): "I'll be using 4 kWh between 16:00 and 18:00": <see cref="Kwh"/> used evenly between
/// <see cref="Start"/> and <see cref="End"/>, on top of the forecast house use. The planner adds it to the slots it covers,
/// and the VPP event planner counts it as house draw. Pure.
/// </summary>
/// <remarks>
/// The owner now calls it planned usage (2026-12-14) and may name it ("Oven", at most <see cref="UsageBoostName.MaxLength"/> characters,
/// <see cref="Name"/>); the plan's reasons use the name, or say "planned usage" when there is none. The code keeps the old name.
/// </remarks>
public readonly record struct UsageBoost(DateTimeOffset Start, DateTimeOffset End, double Kwh, string? Name = null)
{
    /// <summary>
    /// The energy used in [<paramref name="from"/>, <paramref name="to"/>): the boost's share of the time they overlap. A
    /// boost already part way through is therefore counted only for what is left of it from <paramref name="from"/>.
    /// </summary>
    public double KwhBetween(DateTimeOffset from, DateTimeOffset to)
    {
        DateTimeOffset a = from > Start ? from : Start;
        DateTimeOffset b = to < End ? to : End;
        return b > a ? Kwh * ((b - a).TotalHours / (End - Start).TotalHours) : 0;
    }

    /// <summary>The boost is over: its end has passed.</summary>
    public bool HasEndedAt(DateTimeOffset now) => End <= now;
}

/// <summary>One planned usage inside a slot, for the plan's reasons: its optional name and its whole size in kWh.</summary>
public readonly record struct UsageBoostPart(string? Name, double Kwh);

/// <summary>Reading the owner's boosts from the device settings, and adding them up over a stretch of time.</summary>
public static class UsageBoosts
{
    /// <summary>
    /// The boosts that have not ended at <paramref name="now"/>, soonest first. One that cannot be read (a time that is not a
    /// date, an end that is not after the start, no energy) is skipped rather than failing the plan.
    /// </summary>
    public static List<UsageBoost> Current(IReadOnlyList<UsageBoostDto>? dtos, DateTimeOffset now)
    {
        List<UsageBoost> boosts = [];
        if (dtos == null)
        {
            return boosts;
        }

        foreach (UsageBoostDto dto in dtos)
        {
            // The list also holds the action boosts (charge, hold, discharge, no export), which use no energy of their own: those are
            // read by BatteryOverrides. A missing kind is a usage boost, as every boost saved before there were kinds is.
            if (dto != null
                && IsUsage(dto.Kind)
                && double.IsFinite(dto.Kwh) && dto.Kwh > 0
                && DateTimeOffset.TryParse(dto.Start, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset start)
                && DateTimeOffset.TryParse(dto.End, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset end)
                && end > start)
            {
                UsageBoost boost = new(start.ToUniversalTime(), end.ToUniversalTime(), dto.Kwh, UsageBoostName.Normalize(dto.Name));
                if (!boost.HasEndedAt(now))
                {
                    boosts.Add(boost);
                }
            }
        }

        boosts.Sort((x, y) => x.Start.CompareTo(y.Start));
        return boosts;
    }

    /// <summary>Whether a stored kind is the usage boost: missing, empty or "usage".</summary>
    public static bool IsUsage(string? kind) => string.IsNullOrWhiteSpace(kind) || string.Equals(kind.Trim(), "usage", StringComparison.OrdinalIgnoreCase);

    /// <summary>The energy all <paramref name="boosts"/> use in [<paramref name="from"/>, <paramref name="to"/>).</summary>
    public static double KwhBetween(IReadOnlyList<UsageBoost>? boosts, DateTimeOffset from, DateTimeOffset to) =>
        boosts == null ? 0 : boosts.Sum(b => b.KwhBetween(from, to));

    /// <summary>
    /// The whole size of the boosts that use any energy in [<paramref name="from"/>, <paramref name="to"/>), for the planner's
    /// reasons ("your 4 kWh of planned usage"): summed, when more than one overlaps.
    /// </summary>
    public static double TotalKwhOfThoseBetween(IReadOnlyList<UsageBoost>? boosts, DateTimeOffset from, DateTimeOffset to) =>
        boosts == null ? 0 : boosts.Where(b => b.KwhBetween(from, to) > 0).Sum(b => b.Kwh);

    /// <summary>
    /// Each usage using energy in [<paramref name="from"/>, <paramref name="to"/>) with its name and whole size, soonest first, for the
    /// planner's reasons. Empty when none does.
    /// </summary>
    public static List<UsageBoostPart> PartsBetween(IReadOnlyList<UsageBoost>? boosts, DateTimeOffset from, DateTimeOffset to) =>
        boosts == null
            ? []
            : [.. boosts.Where(b => b.KwhBetween(from, to) > 0).OrderBy(b => b.Start).ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase).ThenBy(b => b.Kwh).Select(b => new UsageBoostPart(b.Name, b.Kwh))];

    /// <summary>A stable text for the boosts, to tell whether they changed. The name is in it: a rename changes the plan's reasons.</summary>
    public static string Key(IEnumerable<UsageBoost> boosts) =>
        string.Join(';', boosts.Select(b => string.Create(CultureInfo.InvariantCulture, $"{b.Start:O}|{b.End:O}|{b.Kwh}|{b.Name}")));
}
