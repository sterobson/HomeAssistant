using HomeAssistant.Devices.Meters;
using HomeAssistant.Services;
using HomeAssistantGenerated;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace HomeAssistant.Devices.CarChargers;

public interface ICarCharger
{
    double? ChargerCurrent { get; }

    /// <summary>
    /// When the charger last reported anything: the newest update among its fast-changing sensors (grid, house, CT and EV power, and the
    /// current), which change every few seconds while it is online. Null when that cannot be told (a house without those sensors, or none
    /// reading a value), and the charger's readings are then taken as they always were. Home Assistant keeps an offline Hypervolt's entities at
    /// their last value with no report at all, so a stale reading looks valid (<see cref="CarReadingGuard"/>, 2026-12-06).
    /// </summary>
    DateTimeOffset? LastReportedAt { get; }

    /// <summary>
    /// True when the car reads plugged in, false when not, null when unknown or the house has no such sensor. Read from Home Assistant on
    /// every call, never cached: the battery controller asks on every pass.
    /// </summary>
    bool? IsPluggedIn { get; }

    /// <summary>The charger's charge mode as Home Assistant shows it (Hypervolt "Boost", "Eco", "Super Eco"); null or empty when unknown. Read live on every call.</summary>
    string? ChargeMode { get; }

    /// <summary>
    /// What Home Assistant holds for the plugged-in sensor <b>whether or not the charger is reporting</b>: <see cref="IsPluggedIn"/> reads null while the
    /// charger is stale, and this does not. A plug state and a mode may not change for days, so a quiet charger's last values are the best
    /// there is, and for "would a forced export go into the car" the safe answer to a quiet charger is its last known state, not "no car"
    /// (2026-12-14, HOME-ASSISTANT.md gotcha 68). Null only when the entity is missing or reads unknown or unavailable. Equal to
    /// <see cref="IsPluggedIn"/> while the charger reports.
    /// </summary>
    bool? LastKnownIsPluggedIn { get; }

    /// <summary>The charge mode as Home Assistant holds it, stale or not (see <see cref="LastKnownIsPluggedIn"/>); null or empty when unknown.</summary>
    string? LastKnownChargeMode { get; }

    Task<IReadOnlyList<NumericHistoryEntry>> GetChargerCurrentHistoryEntriesAsync(DateTime from, DateTime to);

    /// <summary>
    /// Raised when the windows Octopus has planned for smart charging (the intelligent dispatching sensors' <c>planned_dispatches</c>) are not
    /// the ones last seen: one added, moved or withdrawn. Not raised for any other change to those sensors. Octopus re-plans at about :28
    /// and :58 each half hour, and a plan made from the old windows is wrong from that moment (2026-12-04).
    /// </summary>
    event Func<Task>? PlannedDispatchesChanged;

    void OnChargerCurrentChanged(Func<ValueChange<double?, NumericSensorEntity>, Task> action);
}