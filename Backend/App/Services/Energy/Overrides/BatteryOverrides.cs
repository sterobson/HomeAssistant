using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Shared;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace HomeAssistant.Services.Energy.Overrides;

// NAMING: the code calls the action kinds of battery boost (charge, hold, discharge, don't export) "overrides", their first name.
// The owner's word, and the page's, is "battery boost" (2026-12-02: "these should be merged with the boosts"), so what they see
// says "battery boost", and the decision cause is "boost".

/// <summary>What an action boost (a "quick battery override" in the code) does (owner, 2026-12-02).</summary>
public enum BatteryOverrideKind
{
    /// <summary>Force charge, up to <see cref="BatteryOverride.TargetPercent"/> (default 100).</summary>
    Charge,

    /// <summary>Stop the battery: it neither charges nor discharges.</summary>
    Hold,

    /// <summary>Force discharge, down to <see cref="BatteryOverride.TargetPercent"/> (default the inverter's minimum).</summary>
    Discharge,

    /// <summary>The battery sends nothing to the grid, and does not run feed-in first. Everything else is as it was.</summary>
    NoExport,
}

/// <summary>
/// A quick battery override: for a limited time it wins over the zones, the Auto plan, a VPP export event and the car-charging
/// stop (except that a charge stops at its target and a discharge at its floor). Pure.
/// </summary>
public sealed record BatteryOverride(string Id, BatteryOverrideKind Kind, DateTimeOffset Start, DateTimeOffset End, double? TargetPercent,
    DateTimeOffset Created)
{
    public bool IsActiveAt(DateTimeOffset at) => Start <= at && at < End;

    /// <summary>The override is over: its end has passed.</summary>
    public bool HasEndedAt(DateTimeOffset now) => End <= now;
}

/// <summary>
/// The overrides in force at one instant. Charge, hold and discharge are alternatives, so only one <see cref="Mode"/> counts;
/// <see cref="NoExport"/> goes with any of them except discharge. Where two conflict the newer one (by
/// <see cref="BatteryOverride.Created"/>) wins and the other is simply not in the result: nothing is stored or trimmed here.
/// </summary>
public sealed record BatteryOverrideEffect(BatteryOverride? Mode, BatteryOverride? NoExport)
{
    public static BatteryOverrideEffect None { get; } = new(null, null);

    public bool IsNone => Mode == null && NoExport == null;

    /// <summary>
    /// A stable text for what is in force, to tell when it changes (a change is a decision to record). It holds the end and the
    /// level as well as the id, because editing a running override keeps its id but changes what the reason says ("until 16:00").
    /// </summary>
    public string Key => string.Create(CultureInfo.InvariantCulture,
        $"{Mode?.Id}|{Mode?.Kind}|{Mode?.End:O}|{Mode?.TargetPercent}/{NoExport?.Id}|{NoExport?.End:O}");
}

/// <summary>Reading the overrides from the device settings, and working out what they ask for at a moment.</summary>
public static class BatteryOverrides
{
    /// <summary>
    /// The action boosts in the one boost list (<c>battery.usageBoosts</c>; usage boosts are read by <see cref="UsageBoosts"/>) that
    /// have not ended at <paramref name="now"/>, soonest first. One that cannot be read (unknown kind, a
    /// time that is not a date, an end not after the start, a target outside 0-100) is skipped rather than failing the pass.
    /// </summary>
    public static List<BatteryOverride> Current(IReadOnlyList<UsageBoostDto>? dtos, DateTimeOffset now)
    {
        List<BatteryOverride> overrides = [];
        if (dtos == null)
        {
            return overrides;
        }

        foreach (UsageBoostDto dto in dtos)
        {
            if (dto == null
                || !TryParseKind(dto.Kind, out BatteryOverrideKind kind)
                || !DateTimeOffset.TryParse(dto.Start, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset start)
                || !DateTimeOffset.TryParse(dto.End, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset end)
                || end <= start)
            {
                continue;
            }

            double? target = dto.TargetPercent;
            if (kind is BatteryOverrideKind.Charge or BatteryOverrideKind.Discharge)
            {
                if (target.HasValue && !(double.IsFinite(target.Value) && target.Value is >= 0 and <= 100))
                {
                    continue;
                }
            }
            else
            {
                target = null;
            }

            DateTimeOffset created = DateTimeOffset.TryParse(dto.Created, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset c)
                ? c.ToUniversalTime()
                : start.ToUniversalTime();
            BatteryOverride item = new(dto.Id ?? string.Empty, kind, start.ToUniversalTime(), end.ToUniversalTime(), target, created);
            if (!item.HasEndedAt(now))
            {
                overrides.Add(item);
            }
        }

        overrides.Sort((x, y) => x.Start.CompareTo(y.Start));
        return overrides;
    }

    public static bool TryParseKind(string? text, out BatteryOverrideKind kind)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case "charge":
                kind = BatteryOverrideKind.Charge;
                return true;
            case "hold":
                kind = BatteryOverrideKind.Hold;
                return true;
            case "discharge":
                kind = BatteryOverrideKind.Discharge;
                return true;
            case "noexport":
                kind = BatteryOverrideKind.NoExport;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    /// <summary>What is in force at <paramref name="at"/>: the newest of charge, hold and discharge, and the newest no-export, the newer of a discharge and a no-export winning where they meet.</summary>
    public static BatteryOverrideEffect At(IReadOnlyList<BatteryOverride>? overrides, DateTimeOffset at)
    {
        if (overrides == null || overrides.Count == 0)
        {
            return BatteryOverrideEffect.None;
        }

        List<BatteryOverride> active = [.. overrides.Where(o => o.IsActiveAt(at))];
        if (active.Count == 0)
        {
            return BatteryOverrideEffect.None;
        }

        BatteryOverride? noExport = Newest(active.Where(o => o.Kind == BatteryOverrideKind.NoExport));
        List<BatteryOverride> modes = [.. active.Where(o => o.Kind != BatteryOverrideKind.NoExport).OrderByDescending(o => o.Created).ThenBy(o => o.Id, StringComparer.Ordinal)];
        BatteryOverride? mode = modes.FirstOrDefault();
        if (mode?.Kind == BatteryOverrideKind.Discharge && noExport != null)
        {
            if (mode.Created >= noExport.Created)
            {
                noExport = null;
            }
            else
            {
                mode = modes.FirstOrDefault(m => m.Kind != BatteryOverrideKind.Discharge);
            }
        }

        return new BatteryOverrideEffect(mode, noExport);
    }

    private static BatteryOverride? Newest(IEnumerable<BatteryOverride> overrides) =>
        overrides.OrderByDescending(o => o.Created).ThenBy(o => o.Id, StringComparer.Ordinal).FirstOrDefault();

    /// <summary>The next moment after <paramref name="after"/> that an override starts or ends, or null: when the controller must look again.</summary>
    public static DateTimeOffset? NextBoundaryAfter(IReadOnlyList<BatteryOverride>? overrides, DateTimeOffset after)
    {
        DateTimeOffset? next = null;
        if (overrides == null)
        {
            return null;
        }

        foreach (BatteryOverride o in overrides)
        {
            foreach (DateTimeOffset boundary in new[] { o.Start, o.End })
            {
                if (boundary > after && (next == null || boundary < next))
                {
                    next = boundary;
                }
            }
        }

        return next;
    }

    /// <summary>A stable text for the overrides in force or still to come, to tell whether they changed.</summary>
    public static string Key(IEnumerable<BatteryOverride> overrides) =>
        string.Join(';', overrides.Select(o => string.Create(CultureInfo.InvariantCulture,
            $"{o.Id}|{o.Kind}|{o.Start:O}|{o.End:O}|{o.TargetPercent}|{o.Created:O}")));

    /// <summary>
    /// The slot rule the planner must follow where the overrides say something, in place of <paramref name="underlying"/> (the
    /// rule the zones give there). Null when no override is in force.
    /// </summary>
    public static SlotRule? RuleFor(BatteryOverrideEffect effect, SlotRule underlying, double capacityKwh, double defaultFloorPercent,
        TimeZoneInfo zone, DateTimeOffset at)
    {
        if (effect.IsNone)
        {
            return null;
        }

        BatteryOverride? mode = effect.Mode;
        SlotRule inner = mode == null ? underlying : mode.Kind switch
        {
            BatteryOverrideKind.Charge => new SlotRule.ChargeTo(capacityKwh * (mode.TargetPercent ?? 100) / 100),
            BatteryOverrideKind.Discharge => new SlotRule.ExportTo(capacityKwh * (mode.TargetPercent ?? defaultFloorPercent) / 100),
            _ => new SlotRule.HoldOnly(),
        };
        BatteryOverride labelled = mode ?? effect.NoExport!;
        return new SlotRule.OwnerOverride(inner, effect.NoExport != null, Reason(labelled, zone, at, live: false), mode != null);
    }

    /// <summary>
    /// Why the battery does what it does under an override, in words for the page: "Charging now: your override until 12:00"
    /// when <paramref name="live"/>, "Charging: your override until 12:00" for a planned slot.
    /// </summary>
    public static string Reason(BatteryOverride item, TimeZoneInfo zone, DateTimeOffset now, bool live)
    {
        string until = Until(item.End, zone, now);
        string what = item.Kind switch
        {
            BatteryOverrideKind.Charge => live ? "Charging now" : "Charging",
            BatteryOverrideKind.Hold => live ? "Holding now" : "Holding",
            BatteryOverrideKind.Discharge => live ? "Discharging now" : "Discharging",
            _ => "No battery export",
        };
        return $"{what}: your battery boost until {until}";
    }

    /// <summary>"12:00", or "tomorrow 12:00", or "Fri 4 Dec 12:00" when the end is not today, in the house's time zone.</summary>
    public static string Until(DateTimeOffset end, TimeZoneInfo zone, DateTimeOffset now)
    {
        DateTime localEnd = TimeZoneInfo.ConvertTime(end, zone).DateTime;
        DateTime localNow = TimeZoneInfo.ConvertTime(now, zone).DateTime;
        string time = localEnd.ToString("HH:mm", CultureInfo.InvariantCulture);
        int days = localEnd.Date.Subtract(localNow.Date).Days;
        if (localEnd.TimeOfDay == TimeSpan.Zero && days == 1)
        {
            // "Don't export today" ends at the midnight that closes today.
            return "midnight";
        }

        return days switch
        {
            0 => time,
            1 => $"tomorrow {time}",
            _ => $"{localEnd.ToString("ddd d MMM", CultureInfo.InvariantCulture)} {time}",
        };
    }
}
