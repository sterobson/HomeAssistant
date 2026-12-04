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
    /// True when the car reads plugged in, false when not, null when unknown or the house has no such sensor. Read from Home Assistant on
    /// every call, never cached: the battery controller asks on every pass.
    /// </summary>
    bool? IsPluggedIn { get; }

    /// <summary>The charger's charge mode as Home Assistant shows it (Hypervolt "Boost", "Eco", "Super Eco"); null or empty when unknown. Read live on every call.</summary>
    string? ChargeMode { get; }

    Task<IReadOnlyList<NumericHistoryEntry>> GetChargerCurrentHistoryEntriesAsync(DateTime from, DateTime to);

    /// <summary>
    /// Raised when the windows Octopus has planned for smart charging (the intelligent dispatching sensors' <c>planned_dispatches</c>) are not
    /// the ones last seen: one added, moved or withdrawn. Not raised for any other change to those sensors. Octopus re-plans at about :28
    /// and :58 each half hour, and a plan made from the old windows is wrong from that moment (2026-12-04).
    /// </summary>
    event Func<Task>? PlannedDispatchesChanged;

    void OnChargerCurrentChanged(Func<ValueChange<double?, NumericSensorEntity>, Task> action);
}