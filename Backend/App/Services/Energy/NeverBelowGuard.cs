namespace HomeAssistant.Services.Energy;

/// <summary>
/// Stops a planned Auto grid charge at the level the plan gave its slot because of "Aim no higher than" (owner, 2026-12-14). Pure.
/// </summary>
internal static class AimNoHigherGuard
{
    /// <summary>
    /// Whether the charge should be held at <paramref name="capPercent"/>: from the moment the battery is there, and, once held, until it has
    /// fallen <see cref="BatteryControlService.HysteresisPercent"/> below it, so the command does not flap around the level.
    /// </summary>
    internal static bool ShouldHold(double chargePercent, double capPercent, bool alreadyHolding) =>
        alreadyHolding ? chargePercent > capPercent - BatteryControlService.HysteresisPercent : chargePercent >= capPercent - 1e-6;

    internal static string Reason(double capPercent, int maxPercent) =>
        $"Holding at {capPercent:0.#}%: leaving room for more sun than forecast (aim no higher than {maxPercent}%)";
}

/// <summary>
/// The "Never below" level of an Auto zone (owner, 2026-12-04): if the battery's charge falls under it, the battery is charged from the
/// grid, at any price, back up to the zone's target, whatever the plan says. A safety net under the plan, not part of it. Pure.
/// </summary>
internal static class NeverBelowGuard
{
    /// <summary>
    /// The charge the guard charges back up to: the zone's target, but never less than a hysteresis band above the level that set it
    /// off (a target at or under "never below" would otherwise start and stop the charge at the same charge), and never more than 100.
    /// </summary>
    internal static double RecoverToPercent(int targetPercent, int neverBelowPercent) =>
        Math.Min(100, Math.Max(targetPercent, neverBelowPercent + BatteryControlService.HysteresisPercent));

    /// <summary>
    /// The two levels the Auto plan works with (owner, 2026-12-04: "the target is just what it aims for, it is allowed to dip below if there's
    /// no alternative"): the hard floor it may never plan under, and the soft target it aims to stay at or above. "Never below" is the floor;
    /// with it off (0) the target is the floor and there is no band, as before. A "never below" at or over the target is the floor and the
    /// target is the same (the guard charges under it whatever the plan says, so planning lower would only be undone). The target is null when
    /// there is no band between them.
    /// </summary>
    internal static (double FloorPercent, double? TargetPercent) PlanLevels(double targetPercent, int neverBelowPercent)
    {
        if (neverBelowPercent <= 0 || neverBelowPercent >= targetPercent)
        {
            return (Math.Max(targetPercent, Math.Max(0, neverBelowPercent)), null);
        }

        return (neverBelowPercent, targetPercent);
    }

    /// <summary>
    /// The "Aim no higher than" level the plan works with (owner, 2026-12-14), as a percentage, or null for no limit: 100 or more is no
    /// limit, and so is a level at or under the plan's target (or its floor, where there is no band), since the plan could not aim lower
    /// than what it keeps. <paramref name="floorPercent"/> and <paramref name="softTargetPercent"/> are <see cref="PlanLevels"/>'s.
    /// </summary>
    internal static double? PlanMaxPercent(int maxPercent, double floorPercent, double? softTargetPercent) =>
        maxPercent >= 100 || maxPercent <= Math.Max(floorPercent, softTargetPercent ?? floorPercent) ? null : maxPercent;

    /// <summary>
    /// Whether a battery covering the house should be stopped because it is down to <paramref name="neverBelowPercent"/> (2026-12-17): from the
    /// moment it is there, and, once stopped, until it is <see cref="BatteryControlService.HysteresisPercent"/> above it, so a reading that
    /// creeps back up a point does not start it again. A level of 0 or less switches it off.
    /// </summary>
    internal static bool ShouldHoldAtLevel(double chargePercent, int neverBelowPercent, bool alreadyHolding) =>
        neverBelowPercent > 0 && (alreadyHolding
            ? chargePercent < neverBelowPercent + BatteryControlService.HysteresisPercent
            : chargePercent <= neverBelowPercent);

    /// <summary>
    /// Whether the guard wants the battery charged now. It starts when the charge is below <paramref name="neverBelowPercent"/> and, once
    /// charging, carries on until the charge reaches <see cref="RecoverToPercent"/>. A level of 0 or less switches it off.
    /// </summary>
    internal static bool ShouldCharge(double chargePercent, int targetPercent, int neverBelowPercent, bool alreadyCharging)
    {
        if (neverBelowPercent <= 0)
        {
            return false;
        }

        return alreadyCharging
            ? chargePercent < RecoverToPercent(targetPercent, neverBelowPercent)
            : chargePercent < neverBelowPercent;
    }
}
