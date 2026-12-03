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

/// <summary>
/// The inverter's live power flows in watts, as Home Assistant last read them (null: a sensor is not configured or has no number).
/// <paramref name="BatteryChargeW"/> is positive while charging and negative while discharging.
/// </summary>
public record LivePowerReading(double? SolarW, double? BatteryChargeW, double? GridImportW, double? GridExportW);

public interface IHomeBattery
{
    /// <summary>The live solar, battery and grid power, or null when the device cannot say. Used to keep feed-in priority from importing at the peak rate.</summary>
    LivePowerReading? LivePower { get; }

    double? CurrentChargePercent { get; }
    double BatteryCapacitykWh { get; }
    double MaximumExportRateW { get; }
    BatteryState GetHomeBatteryState();
    void OnBatteryChargePercentChanged(Func<ValueChange<double?, NumericSensorEntity>, Task> action);
    void OnBatteryUseModeChanged(Func<Task> action);

    /// <summary>
    /// The inverter's lock state as it reports it ("Locked", "Unlocked", "Unlocked - Advanced"), or null/empty when unknown.
    /// While it reads "Locked" the inverter accepts mode writes and reverts them about 13 s later (2026-12-01).
    /// Anything other than "Locked", including null, means no known problem.
    /// </summary>
    string? LockState { get; }

    void OnLockStateChanged(Func<Task> action);
    void SetHomeBatteryState(BatteryState desiredHomeBatteryState);
    void SetMaxChargeCurrentHeadroom(int headroom);
    Task<IReadOnlyList<NumericHistoryEntry>> GetTotalBatteryPowerChargeHistoryEntriesAsync(DateTime from, DateTime to);
    Task<IReadOnlyList<HistoryEntry<BatteryState>>> GetBatteryStateHistoryEntriesAsync(DateTime from, DateTime to);
}

public interface ISolarPanels
{
    Task<IReadOnlyList<NumericHistoryEntry>> GetTotalSolarPanelPowerHistoryEntriesAsync(DateTime from, DateTime to);
}