using System.Collections.Generic;
using System.Threading.Tasks;

namespace HomeAssistant.Devices.CarChargers;

/// <summary>
/// What the app needs of the car charger to pause it during a VPP export event (owner, 2026-12-03): the switch that starts and stops
/// charging, and Octopus's planned dispatches, which say whether a charge is expected. Separate from <see cref="ICarCharger"/>, which
/// only reads the charger's current, so that a house with no such switch has nothing to implement.
/// </summary>
public interface ICarChargerControl
{
    /// <summary>
    /// The charging switch's entity ID: the one in the device settings, else <c>switch.hypervolt_charging</c> when Home Assistant has that
    /// entity, else null (a house without one: the pause does nothing).
    /// </summary>
    string? SwitchEntityId { get; }

    /// <summary>True when the switch reads on, false when off, null when it reads unavailable or unknown (or there is no switch).</summary>
    bool? IsSwitchOn { get; }

    /// <summary>
    /// Sends turn_on or turn_off, waits for Home Assistant's answer and says whether it reported success (false also when there is no switch).
    /// Never retried, and a success proves nothing about the charger: read <see cref="IsSwitchOn"/> afterwards.
    /// </summary>
    Task<bool> SetSwitchAsync(bool on);

    /// <summary>
    /// The charger's lock entity ID: the one in the device settings, else <c>switch.hypervolt_lock_state</c> when Home Assistant has that
    /// entity, else null (a house without one: nothing is paused). Locking is how the app keeps the car out of an export: in Super Eco the
    /// Hypervolt turns its charging switch back on by itself within seconds of seeing an export (HOME-ASSISTANT.md gotcha 59), so switching
    /// charging off cannot hold (2026-12-15).
    /// </summary>
    string? LockEntityId { get; }

    /// <summary>True when the lock reads locked (a switch's "on", a lock's "locked"), false when unlocked, null when unreadable, unknown, or the charger has gone quiet (a stale reading proves nothing).</summary>
    bool? IsLocked { get; }

    /// <summary>
    /// Locks or unlocks the charger, waits for Home Assistant's answer and says whether it reported success (false also when there is no lock).
    /// Never retried, and a success proves nothing about the charger: read <see cref="IsLocked"/> afterwards.
    /// </summary>
    Task<bool> SetLockAsync(bool locked);

    /// <summary>Octopus's planned dispatches (start, end), from the intelligent dispatching sensors; empty when there are none.</summary>
    IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> PlannedDispatches();
}
