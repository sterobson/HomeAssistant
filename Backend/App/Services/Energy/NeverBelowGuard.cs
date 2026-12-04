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
