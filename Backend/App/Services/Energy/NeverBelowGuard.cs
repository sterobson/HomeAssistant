namespace HomeAssistant.Services.Energy;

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
