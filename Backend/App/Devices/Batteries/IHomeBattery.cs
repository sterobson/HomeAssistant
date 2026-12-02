using HomeAssistant.Devices.Meters;
using HomeAssistant.Services;
using HomeAssistantGenerated;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace HomeAssistant.Devices.Batteries;

public enum BatteryState
{
    NormalTOU,
    ForceCharging,
    ForceDischarging,
    Stopped,

    /// <summary>
    /// SolaX "Feedin Priority": solar serves the house, then the grid up to the export limit, and only the excess
    /// charges the battery. Used by Auto zones on big solar days so the battery isn't full by noon (2026-12-01).
    /// </summary>
    FeedInPriority,
    Unknown
}

public interface IHomeBattery
{
    double? CurrentChargePercent { get; }
    double BatteryCapacitykWh { get; }
    double MaximumExportRateW { get; }
    BatteryState GetHomeBatteryState();
    void OnBatteryChargePercentChanged(Func<ValueChange<double?, NumericSensorEntity>, Task> action);
    void OnBatteryUseModeChanged(Func<Task> action);
    void SetHomeBatteryState(BatteryState desiredHomeBatteryState);
    void SetMaxChargeCurrentHeadroom(int headroom);
    Task<IReadOnlyList<NumericHistoryEntry>> GetTotalBatteryPowerChargeHistoryEntriesAsync(DateTime from, DateTime to);
    Task<IReadOnlyList<HistoryEntry<BatteryState>>> GetBatteryStateHistoryEntriesAsync(DateTime from, DateTime to);
}

public interface ISolarPanels
{
    Task<IReadOnlyList<NumericHistoryEntry>> GetTotalSolarPanelPowerHistoryEntriesAsync(DateTime from, DateTime to);
}