using HomeAssistant.Devices.Batteries;

namespace HomeAssistant.Services.Energy.Overrides;

/// <summary>What the overrides made of the state the zones, Auto and the VPP plan wanted.</summary>
/// <param name="State">The state to command.</param>
/// <param name="Changed">True when an override is the reason for <paramref name="State"/> (a mode override is in force, or no-export changed it).</param>
/// <param name="Activity">For a level entry, what it is doing now, to word the decision; <see cref="BatteryOverrides.LevelActivity.None"/> otherwise.</param>
internal readonly record struct OverrideApplication(BatteryState State, bool Changed, BatteryOverrides.LevelActivity Activity = BatteryOverrides.LevelActivity.None);

/// <summary>
/// Lays the owner's overrides over the state everything else decided (owner, 2026-12-02): they win over zones, Auto, a VPP
/// event and the car-charging stop. Pure apart from <c>reachedId</c>, which remembers that a charge or discharge got to its
/// level, so that it is not started again until the level has slipped by the hysteresis, as a zone is not.
/// </summary>
internal static class BatteryOverrideRules
{
    /// <summary>
    /// How near a level a charge counts as at it, for a hold: readings are whole percents, so 0.5 covers rounding without holding a battery
    /// that is really a point off.
    /// </summary>
    private const double NearPercent = 0.5;

    public static OverrideApplication Apply(BatteryOverrideEffect effect, BatteryState state, BatteryState current, double? soc,
        bool isCarCharging, double defaultFloorPercent, ref string? reachedId, bool vppExportEvent = false, bool autoPlanDecided = false)
    {
        if (effect.IsNone)
        {
            reachedId = null;
            return new OverrideApplication(state, false);
        }

        if (effect.Level != null)
        {
            return ApplyLevel(effect.Level, state, current, soc, isCarCharging, vppExportEvent, autoPlanDecided, ref reachedId);
        }

        // The car-charging stop, when there is nothing to charge or discharge: the battery does not feed the car.
        BatteryState idle = isCarCharging ? BatteryState.Stopped : BatteryState.NormalTOU;
        BatteryOverride? mode = effect.Mode;
        if (mode == null)
        {
            // Only "don't export": whatever else decided stands, minus anything that sends the battery to the grid.
            bool exporting = state is BatteryState.ForceDischarging or BatteryState.FeedInPriority;
            return exporting ? new OverrideApplication(idle, true) : new OverrideApplication(state, false);
        }

        switch (mode.Kind)
        {
            case BatteryOverrideKind.Hold:
                return new OverrideApplication(BatteryState.Stopped, true);

            case BatteryOverrideKind.Charge:
            {
                double target = mode.TargetPercent ?? 100;
                if (!soc.HasValue)
                {
                    // No reading: as a charge zone does, never start blind, but keep a charge that is already running.
                    return new OverrideApplication(current == BatteryState.ForceCharging ? BatteryState.ForceCharging : idle, true);
                }

                if (soc.Value >= target)
                {
                    reachedId = mode.Id;
                    return new OverrideApplication(idle, true);
                }

                bool start = current == BatteryState.ForceCharging || reachedId != mode.Id
                    || soc.Value <= target - BatteryControlService.HysteresisPercent;
                return new OverrideApplication(start ? BatteryState.ForceCharging : idle, true);
            }

            default:
            {
                // Discharge. Never blind (no reading, no discharge), and never into the car.
                double floor = mode.TargetPercent ?? defaultFloorPercent;
                if (!soc.HasValue)
                {
                    return new OverrideApplication(idle, true);
                }

                if (soc.Value <= floor)
                {
                    reachedId = mode.Id;
                    return new OverrideApplication(idle, true);
                }

                bool start = current == BatteryState.ForceDischarging || reachedId != mode.Id
                    || soc.Value >= floor + BatteryControlService.HysteresisPercent;
                return new OverrideApplication(start && !isCarCharging ? BatteryState.ForceDischarging : idle, true);
            }
        }
    }

    /// <summary>
    /// A level entry (owner, 2026-12-15). With a target T and the charge S: charge-up and S below T force charges (latched: after reaching T
    /// it is not started again until 2% below, as a zone is not); discharge-down and S above T force discharges to T (with no-export, self-use
    /// instead, so the house uses the battery down); hold stops the battery once it is at T, from whichever side the flags say; otherwise whatever
    /// the zones, Auto and the VPP plan decided stands. No-export then takes any force discharge or feed-in first out of the result, and so does a
    /// VPP export event the entry does not let through (see <see cref="BatteryOverride.KeepsVppExport"/>). The car-charging stop yields only to an
    /// active charge-up: a discharge never feeds the car.
    /// </summary>
    /// <param name="autoPlanDecided">
    /// <paramref name="state"/> is what the Auto plan said. The plan is made with the level in it, so just inside the level's band (reached, not yet 2% off)
    /// it still says charge below the level or export above it, which is the level echoed back: left alone it would restart a charge at 1% under the
    /// level instead of 2%. In that band such a state is replaced by self-use. A manual zone's own charge or export is not an echo and stands.
    /// </param>
    private static OverrideApplication ApplyLevel(BatteryOverride level, BatteryState state, BatteryState current, double? soc, bool isCarCharging,
        bool vppExportEvent, bool autoPlanDecided, ref string? reachedId)
    {
        BatteryState idle = isCarCharging ? BatteryState.Stopped : BatteryState.NormalTOU;
        bool filterExport = level.NoExport || (vppExportEvent && !level.DischargeDown);

        OverrideApplication StandingWith(BatteryState standing, bool changed)
        {
            bool exporting = filterExport && standing is BatteryState.ForceDischarging or BatteryState.FeedInPriority;
            return exporting ? new OverrideApplication(idle, true) : new OverrideApplication(standing, changed);
        }

        OverrideApplication Standing() => StandingWith(state, false);

        if (!level.Moves)
        {
            // Only hold and/or no-export: a hold stops the battery whatever its charge, and no-export is the old don't-export.
            return level.Hold ? new OverrideApplication(BatteryState.Stopped, true, BatteryOverrides.LevelActivity.Holding) : Standing();
        }

        double target = level.TargetPercent ?? 0;
        if (!soc.HasValue)
        {
            // No reading: never start blind, but keep a charge that is already running.
            return level.ChargeUp && current == BatteryState.ForceCharging
                ? new OverrideApplication(BatteryState.ForceCharging, true, BatteryOverrides.LevelActivity.Charging)
                : Standing();
        }

        double charge = soc.Value;
        bool wantCharge = level.ChargeUp && charge < target
            && (current == BatteryState.ForceCharging || reachedId != level.Id || charge <= target - BatteryControlService.HysteresisPercent);
        bool wantDischarge = level.DischargeDown && charge > target
            && (current == BatteryState.ForceDischarging || reachedId != level.Id || charge >= target + BatteryControlService.HysteresisPercent);

        if (wantCharge)
        {
            return new OverrideApplication(BatteryState.ForceCharging, true, BatteryOverrides.LevelActivity.Charging);
        }

        if (wantDischarge)
        {
            return level.NoExport
                ? new OverrideApplication(idle, true, BatteryOverrides.LevelActivity.UsingDown)
                : new OverrideApplication(isCarCharging ? idle : BatteryState.ForceDischarging, true, BatteryOverrides.LevelActivity.Discharging);
        }

        // Neither: the battery is at the level (or in the band after it), or on the side the entry does not act on.
        reachedId = level.Id;
        bool holdNow = level.Hold
            && ((level.ChargeUp && level.DischargeDown)
                || (level.ChargeUp && charge <= target + NearPercent)
                || (level.DischargeDown && charge >= target - NearPercent));
        if (holdNow)
        {
            return new OverrideApplication(BatteryState.Stopped, true, BatteryOverrides.LevelActivity.Holding);
        }

        // Inside the band after reaching the level, the Auto plan's force charge (below) or force discharge (above, and not a VPP event's)
        // is the level echoed back: the latch decides, so it is self-use until the charge is 2% off.
        bool echo = autoPlanDecided
            && ((level.ChargeUp && charge < target && state == BatteryState.ForceCharging)
                || (level.DischargeDown && charge > target && state == BatteryState.ForceDischarging && !vppExportEvent));
        return echo ? StandingWith(idle, true) : Standing();
    }
}
