namespace HomeAssistant.Services.Energy;

/// <summary>
/// What the battery does at the top of its charge, in one place, so the planner and the "not charging" alert agree about it.
///
/// Measured from the recorder (HOME-ASSISTANT.md gotchas 51 and 61): the charge slows to a stop near the top. In Feed-in Priority it
/// averaged 6.4 kW at 90%, 4.8 kW at 94%, 3.2 kW at 97% and about 0 at 99%; under Force Charge the battery drew 0 W for 29 minutes at 99%
/// on 2026-12-05 and 06 while the inverter obeyed the command. A battery that is held at 100% also drifts to 99% within about an hour. What
/// happens under Force Charge at 98% is not measured.
/// </summary>
public static class ChargeTaper
{
    /// <summary>
    /// The planner treats a battery at or above this share of its capacity as full for charging: "charge" is not offered, so it holds
    /// or self-uses rather than sending Force Charge to a battery that will not take it (before 2026-12-06 only exactly 100% was full,
    /// and 99% looked like 0.2 kWh of room worth a top-up in the last cheap slot).
    /// </summary>
    public const double FullForChargingPercent = 98.5;

    /// <summary>
    /// A charge that starts at or above this is within the taper, where a rise of a whole point in 20 minutes is not to be expected
    /// (3.2 kW at 97% is still a point every few minutes, but the last points are slow and then stop), so the "not charging" alert does
    /// not accuse the inverter. Lower than <see cref="FullForChargingPercent"/> on purpose: the alert errs towards staying quiet, the
    /// planner towards not charging, and a real stall at 96% or lower still alerts.
    /// </summary>
    public const double NoStallAlertFromPercent = 97;
}
