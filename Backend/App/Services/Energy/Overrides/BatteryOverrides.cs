using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Shared;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace HomeAssistant.Services.Energy.Overrides;

// NAMING: the code calls the action kinds of battery boost (charge, hold, discharge, don't export, and since 2026-12-15 level) "overrides",
// their first name. The owner's word, and the page's, was "battery boost" (2026-12-02: "these should be merged with the boosts") and is now
// "battery action" for the level kind; the decision cause is still "boost".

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

    /// <summary>
    /// The one battery action (owner, 2026-12-15): a target level and four flags (<see cref="BatteryOverride.ChargeUp"/>,
    /// <see cref="BatteryOverride.DischargeDown"/>, <see cref="BatteryOverride.Hold"/>, <see cref="BatteryOverride.NoExport"/>), at least one set.
    /// The four older kinds are kept exactly as they were; they are not read as levels.
    /// </summary>
    Level,
}

/// <summary>
/// A quick battery override: for a limited time it wins over the zones, the Auto plan, a VPP export event and the car-charging
/// stop (except that a charge stops at its target and a discharge at its floor). Pure. The four flags are for
/// <see cref="BatteryOverrideKind.Level"/> only and false for the older kinds.
/// </summary>
public sealed record BatteryOverride(string Id, BatteryOverrideKind Kind, DateTimeOffset Start, DateTimeOffset End, double? TargetPercent,
    DateTimeOffset Created, bool ChargeUp = false, bool DischargeDown = false, bool Hold = false, bool NoExport = false)
{
    public bool IsActiveAt(DateTimeOffset at) => Start <= at && at < End;

    /// <summary>The override is over: its end has passed.</summary>
    public bool HasEndedAt(DateTimeOffset now) => End <= now;

    /// <summary>A level that charges up or discharges down to its target (so it needs one), as opposed to one that only holds or only forbids export.</summary>
    public bool Moves => Kind == BatteryOverrideKind.Level && (ChargeUp || DischargeDown);

    /// <summary>
    /// A level entry lets a VPP export event export only if it discharges down without forbidding export (owner, 2026-12-15); any other
    /// override over an event wins over it, as hold, charge and don't export always did.
    /// </summary>
    public bool KeepsVppExport => Kind == BatteryOverrideKind.Level ? DischargeDown && !NoExport : Kind == BatteryOverrideKind.Discharge;
}

/// <summary>
/// The overrides in force at one instant. Of the older kinds, charge, hold and discharge are alternatives, so only one
/// <see cref="Mode"/> counts; <see cref="NoExport"/> goes with any of them except discharge. A <see cref="Level"/> entry stands alone:
/// it conflicts with everything else it overlaps, so when one is in force the other two are null. Where two conflict the newer one (by
/// <see cref="BatteryOverride.Created"/>) wins and the other is simply not in the result: nothing is stored or trimmed here.
/// </summary>
public sealed record BatteryOverrideEffect(BatteryOverride? Mode, BatteryOverride? NoExport, BatteryOverride? Level = null)
{
    public static BatteryOverrideEffect None { get; } = new(null, null);

    public bool IsNone => Mode == null && NoExport == null && Level == null;

    /// <summary>
    /// True when this makes a VPP export event not happen: a hold, a charge or a don't-export (as always), or a level that does not
    /// discharge down with export allowed. A discharge still exports into the event.
    /// </summary>
    public bool StopsVppExport =>
        Mode is { Kind: BatteryOverrideKind.Hold or BatteryOverrideKind.Charge } || NoExport != null || (Level != null && !Level.KeepsVppExport);

    /// <summary>
    /// A stable text for what is in force, to tell when it changes (a change is a decision to record). It holds the end and the
    /// level as well as the id, because editing a running override keeps its id but changes what the reason says ("until 16:00").
    /// </summary>
    public string Key => Level == null
        ? string.Create(CultureInfo.InvariantCulture, $"{Mode?.Id}|{Mode?.Kind}|{Mode?.End:O}|{Mode?.TargetPercent}/{NoExport?.Id}|{NoExport?.End:O}")
        : string.Create(CultureInfo.InvariantCulture, $"{Mode?.Id}|{Mode?.Kind}|{Mode?.End:O}|{Mode?.TargetPercent}/{NoExport?.Id}|{NoExport?.End:O}/{Level.Id}|{Level.End:O}|{Level.TargetPercent}|{Level.ChargeUp}{Level.DischargeDown}{Level.Hold}{Level.NoExport}");
}

/// <summary>Reading the overrides from the device settings, and working out what they ask for at a moment.</summary>
public static class BatteryOverrides
{
    /// <summary>
    /// The action boosts in the one boost list (<c>battery.usageBoosts</c>; usage boosts are read by <see cref="UsageBoosts"/>) that
    /// have not ended at <paramref name="now"/>, soonest first, however far ahead they start (an entry may be planned up to a year ahead,
    /// owner 2026-12-15: the planner counts one only once its slots are inside the horizon, and the controller only while it is in force).
    /// A past one, kept for a year as history, is never returned. One that cannot be read (unknown kind, a
    /// time that is not a date, an end not after the start, a target outside 0-100, a level with no flag or with no target where one is needed)
    /// is skipped rather than failing the pass.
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
            bool chargeUp = false;
            bool dischargeDown = false;
            bool hold = false;
            bool noExport = false;
            if (kind == BatteryOverrideKind.Level)
            {
                chargeUp = dto.ChargeUp == true;
                dischargeDown = dto.DischargeDown == true;
                hold = dto.Hold == true;
                noExport = dto.NoExport == true;
                if (!(chargeUp || dischargeDown || hold || noExport))
                {
                    continue;
                }

                if (chargeUp || dischargeDown)
                {
                    // A level to move to needs one; hold with a direction needs it too (it holds there).
                    if (!target.HasValue || !(double.IsFinite(target.Value) && target.Value is >= 0 and <= 100))
                    {
                        continue;
                    }
                }
                else
                {
                    // Only hold and/or don't export: no level is used, whatever the page sent.
                    target = null;
                }
            }
            else if (kind is BatteryOverrideKind.Charge or BatteryOverrideKind.Discharge)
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
            BatteryOverride item = new(dto.Id ?? string.Empty, kind, start.ToUniversalTime(), end.ToUniversalTime(), target, created,
                chargeUp, dischargeDown, hold, noExport);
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
            case "level":
                kind = BatteryOverrideKind.Level;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    /// <summary>
    /// What is in force at <paramref name="at"/>. Any two actions that overlap conflict and the newest by <c>Created</c> wins (owner,
    /// 2026-12-15): a level entry stands alone, so when the newest in force is one, it is the whole result, and an older level or older older-kind
    /// entry is not in it. Among the older kinds the rule is as it was: the newest of charge, hold and discharge, and the newest no-export,
    /// the newer of a discharge and a no-export winning where they meet.
    /// </summary>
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

        BatteryOverride? level = Newest(active.Where(o => o.Kind == BatteryOverrideKind.Level));
        List<BatteryOverride> older = [.. active.Where(o => o.Kind != BatteryOverrideKind.Level)];
        if (level != null)
        {
            BatteryOverride? newestOlder = Newest(older);
            if (newestOlder == null || level.Created > newestOlder.Created
                || (level.Created == newestOlder.Created && string.CompareOrdinal(level.Id, newestOlder.Id) <= 0))
            {
                return new BatteryOverrideEffect(null, null, level);
            }
        }

        BatteryOverride? noExport = Newest(older.Where(o => o.Kind == BatteryOverrideKind.NoExport));
        List<BatteryOverride> modes = [.. older.Where(o => o.Kind != BatteryOverrideKind.NoExport).OrderByDescending(o => o.Created).ThenBy(o => o.Id, StringComparer.Ordinal)];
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
            $"{o.Id}|{o.Kind}|{o.Start:O}|{o.End:O}|{o.TargetPercent}|{o.Created:O}|{o.ChargeUp}{o.DischargeDown}{o.Hold}{o.NoExport}")));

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

        if (effect.Level is { } level)
        {
            if (!level.Moves)
            {
                // Only hold and/or don't export: a hold is the old hold, and don't export is the old don't export.
                return new SlotRule.OwnerOverride(level.Hold ? new SlotRule.HoldOnly() : underlying, level.NoExport, Reason(level, zone, at, live: false), level.Hold);
            }

            SlotRule.Level inner = new(capacityKwh * (level.TargetPercent ?? 0) / 100, level.ChargeUp, level.DischargeDown, level.Hold, underlying);
            return new SlotRule.OwnerOverride(inner, level.NoExport, ActionTail(level, zone, at), true);
        }

        BatteryOverride? mode = effect.Mode;
        SlotRule rule = mode == null ? underlying : mode.Kind switch
        {
            BatteryOverrideKind.Charge => new SlotRule.ChargeTo(capacityKwh * (mode.TargetPercent ?? 100) / 100),
            BatteryOverrideKind.Discharge => new SlotRule.ExportTo(capacityKwh * (mode.TargetPercent ?? defaultFloorPercent) / 100),
            _ => new SlotRule.HoldOnly(),
        };
        BatteryOverride labelled = mode ?? effect.NoExport!;
        return new SlotRule.OwnerOverride(rule, effect.NoExport != null, Reason(labelled, zone, at, live: false), mode != null);
    }

    /// <summary>
    /// Why the battery does what it does under an override, in words for the page: "Charging now: your override until 12:00"
    /// when <paramref name="live"/>, "Charging: your override until 12:00" for a planned slot. A level that only holds or only forbids
    /// export says "Holding" or "No battery export" and "your battery action"; a level that moves is worded by what it is doing (see
    /// <see cref="LevelReason"/>).
    /// </summary>
    public static string Reason(BatteryOverride item, TimeZoneInfo zone, DateTimeOffset now, bool live)
    {
        string until = Until(item.End, zone, now);
        if (item.Kind == BatteryOverrideKind.Level)
        {
            return item.Moves
                ? LevelReason(item, LevelActivity.None, until)
                : item.Hold ? $"Holding: your battery action until {until}" : $"No battery export: your battery action until {until}";
        }

        string what = item.Kind switch
        {
            BatteryOverrideKind.Charge => live ? "Charging now" : "Charging",
            BatteryOverrideKind.Hold => live ? "Holding now" : "Holding",
            BatteryOverrideKind.Discharge => live ? "Discharging now" : "Discharging",
            _ => "No battery export",
        };
        return $"{what}: your battery boost until {until}";
    }

    /// <summary>"your battery action until 19:00": what follows the colon in a level's reasons.</summary>
    public static string ActionTail(BatteryOverride level, TimeZoneInfo zone, DateTimeOffset at) =>
        $"your battery action until {Until(level.End, zone, at)}";

    /// <summary>What a level that moves is doing, to word the decision.</summary>
    public enum LevelActivity
    {
        /// <summary>Nothing is known (a plan's generic wording) or it is waiting.</summary>
        None,

        Charging,
        Discharging,

        /// <summary>Discharging down to the level with no export: self-use, so the house uses the battery.</summary>
        UsingDown,

        Holding,
    }

    /// <summary>
    /// A level's decision in words: "Charging to 80%: your battery action until 19:00", "Discharging to 30%: ...",
    /// "Using the battery down to 30% with no export: ...", "Holding at 80%: ...". With nothing to do now it says what the entry waits for.
    /// </summary>
    public static string LevelReason(BatteryOverride level, LevelActivity activity, string until)
    {
        string target = $"{level.TargetPercent?.ToString("0.#", CultureInfo.InvariantCulture)}%";
        string tail = $"your battery action until {until}";
        return activity switch
        {
            LevelActivity.Charging => $"Charging to {target}: {tail}",
            LevelActivity.Discharging => $"Discharging to {target}: {tail}",
            LevelActivity.UsingDown => $"Using the battery down to {target} with no export: {tail}",
            LevelActivity.Holding => $"Holding at {target}: {tail}",
            _ => level.ChargeUp && level.DischargeDown ? $"Keeping to {target} when it is outside it: {tail}"
                : level.ChargeUp ? $"Charging to {target} if it is lower: {tail}"
                : $"Discharging to {target} if it is higher: {tail}",
        };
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
