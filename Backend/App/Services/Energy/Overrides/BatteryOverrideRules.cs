using HomeAssistant.Devices.Batteries;

namespace HomeAssistant.Services.Energy.Overrides;

/// <summary>What the overrides made of the state the zones, Auto and the VPP plan wanted.</summary>
/// <param name="State">The state to command.</param>
/// <param name="Changed">True when an override is the reason for <paramref name="State"/> (a mode override is in force, or no-export changed it).</param>
internal readonly record struct OverrideApplication(BatteryState State, bool Changed);

/// <summary>
/// Lays the owner's overrides over the state everything else decided (owner, 2026-12-02): they win over zones, Auto, a VPP
/// event and the car-charging stop. Pure apart from <c>reachedId</c>, which remembers that a charge or discharge got to its
/// level, so that it is not started again until the level has slipped by the hysteresis, as a zone is not.
/// </summary>
internal static class BatteryOverrideRules
{
    public static OverrideApplication Apply(BatteryOverrideEffect effect, BatteryState state, BatteryState current, double? soc,
        bool isCarCharging, double defaultFloorPercent, ref string? reachedId)
    {
        if (effect.IsNone)
        {
            reachedId = null;
            return new OverrideApplication(state, false);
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
}
