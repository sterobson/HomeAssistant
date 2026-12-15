namespace HomeAssistant.Functions.Models;

public class DeviceSettingsDto
{
    public BatterySettingsDto? Battery { get; set; }
    public CarChargerSettingsDto? CarCharger { get; set; }
    public RealtimePowerSettingsDto? RealtimePower { get; set; }
    public HeatingSettingsDto? Heating { get; set; }

    /// <summary>House-wide push notification settings, read by the NetDaemon app. Mirrors Backend/App/Shared/DeviceSettingsDto.cs — keep the two in step.</summary>
    public NotificationSettingsDto? Notifications { get; set; }
}

/// <summary>Quiet hours and the evening import cost threshold. Mirrors Backend/App/Shared/DeviceSettingsDto.cs.</summary>
public class NotificationSettingsDto
{
    public bool? QuietHoursEnabled { get; set; }
    public string? QuietHoursStart { get; set; }
    public string? QuietHoursEnd { get; set; }
    public double? ImportCostThresholdPence { get; set; }
}

public class RealtimePowerSettingsDto
{
    public string? GridImportPowerSensorId { get; set; }
    public string? GridExportPowerSensorId { get; set; }
    public string? SolarPowerSensorId { get; set; }
    public string? BatteryPowerSensorId { get; set; }
    public string? HousePowerSensorId { get; set; }
}

public class CarChargerSettingsDto
{
    public string? ChargerCurrentSensorId { get; set; }

    /// <summary>
    /// When the car is normally charged, for the 7-day projection. Stored and served as-is: the NetDaemon app reads it.
    /// Mirrors Backend/App/Shared/DeviceSettingsDto.cs — a field missing here is dropped on save, so keep the two in step.
    /// </summary>
    public List<ExpectedCarChargeDto>? ExpectedCharging { get; set; }

    /// <summary>The car charger's on/off switch, which the NetDaemon app pauses during a VPP export event. Stored and served as-is. Mirrors Backend/App/Shared/DeviceSettingsDto.cs.</summary>
    public string? ChargerSwitchId { get; set; }

    /// <summary>The switch that locks the car charger, which the NetDaemon app locks for a VPP export event or a joined Power Down. Stored and served as-is. A field missing here is dropped on save. Mirrors Backend/App/Shared/DeviceSettingsDto.cs.</summary>
    public string? ChargerLockId { get; set; }

    /// <summary>Whether the app pauses the car's charging during a VPP export event; null means yes. A field missing here is dropped on save.</summary>
    public bool? PauseForVpp { get; set; }

    /// <summary>
    /// Whether the app pauses the car's charging for the length of a joined Octopus Power Down (car plugged in), and puts it back after
    /// (owner, 2026-12-15). <c>null</c> means yes. Keep in step with the other copy, or a save drops it.
    /// </summary>
    public bool? PauseForPowerDown { get; set; }

    /// <summary>Whether the app switches the car charger on (in Eco or Super Eco only) to take solar the Auto plan predicts would be wasted; null means yes. A field missing here is dropped on save. Mirrors Backend/App/Shared/DeviceSettingsDto.cs.</summary>
    public bool? ChargeFromWastedSolar { get; set; }

    /// <summary>The car-plugged-in sensor and charge-mode select the NetDaemon app reads to know a surplus-following charger would take a forced export. Stored and served as-is. Mirrors Backend/App/Shared/DeviceSettingsDto.cs; a field missing here is dropped on save.</summary>
    public string? ChargerPluggedSensorId { get; set; }

    /// <summary>See <see cref="ChargerPluggedSensorId"/>.</summary>
    public string? ChargeModeSelectId { get; set; }
}

/// <summary>One recurring window in which the car is expected to charge (local wall clock). Mirrors Backend/App/Shared/DeviceSettingsDto.cs.</summary>
public class ExpectedCarChargeDto
{
    public string Id { get; set; } = string.Empty;

    /// <summary>The Days flags used by schedules (Mon = 1 ... Sun = 64).</summary>
    public HomeAssistant.Shared.Climate.Days Days { get; set; } = HomeAssistant.Shared.Climate.Days.Everyday;

    public string Start { get; set; } = "23:30";

    /// <summary>Local end time "HH:mm"; the day after the start when not later than it.</summary>
    public string End { get; set; } = "03:30";

    public double? Kw { get; set; }

    public double? Kwh { get; set; }
}

public class BatterySettingsDto
{
    /// <summary>
    /// Octopus Power Downs (owner, 2026-12-08): join every session offered for the house's region, and treat a joined one specially.
    /// <c>null</c> means on; off switches the whole feature off, the export trim included. Keep in step with the other copy of this
    /// DTO, or a save drops it.
    /// </summary>
    public bool? PowerDownEnabled { get; set; }

    /// <summary>Also join a Saving Session offered under an id of its own. <c>null</c> means yes.</summary>
    public bool? PowerDownSavingSessions { get; set; }

    /// <summary>
    /// Export 250 W under the inverter's limit at times of day that have had a Power Down in the last 30 days, by SolaX Modbus remote
    /// control. <c>null</c> means no: it is switched on once the supervised test has been watched.
    /// </summary>
    public bool? PowerDownExportTrim { get; set; }

    /// <summary>
    /// In each half hour of a joined Power Down, force-discharge briefly (full export limit, a minute or two) so the half hour's net grid
    /// import ends under Octopus's baseline (owner, 2026-12-15). <c>null</c> means yes. Keep in step with the other copy, or a save drops it.
    /// </summary>
    public bool? PowerDownTopUp { get; set; }

    /// <summary>Book Octoplus weekend Happy Hours when there are tokens for one. Unset means on. Keep in step with the other copy.</summary>
    public bool? HappyHourBooking { get; set; }

    public string? BatteryChargePercentSensorId { get; set; }
    public string? ChargerUseModeSelectorId { get; set; }
    public string? ManualModeSelectorId { get; set; }
    public string? BatteryChargeMaxCurrentNumberId { get; set; }
    public string? TotalBatteryPowerChargeSensorId { get; set; }
    public string? TotalPvPowerSensorId { get; set; }
    public string? ExportLimitNumberId { get; set; }
    public string? ElectricityRateSensorId { get; set; }
    public string? ExportRateSensorId { get; set; }
    public double? BatteryCapacityKwh { get; set; }

    /// <summary>
    /// Battery health: usable capacity the maker quotes (kWh), warranty throughput limit (kWh) and the optional lifetime-energy
    /// and state-of-health entities. Stored and served as-is. Mirrors Backend/App/Shared/DeviceSettingsDto.cs — a field
    /// missing here is dropped on save, so keep the two in step.
    /// </summary>
    public double? BatteryUsableCapacityKwh { get; set; }
    public double? BatteryWarrantyThroughputKwh { get; set; }
    public string? BatteryLifetimeChargeEnergySensorId { get; set; }
    public string? BatteryLifetimeDischargeEnergySensorId { get; set; }
    public string? BatteryStateOfHealthSensorId { get; set; }

    public int? MaxChargeCurrentAmps { get; set; }
    public int? BatteryFullPercent { get; set; }
    public int? MinDischargePercent { get; set; }

    /// <summary>
    /// The owner's one-off "usage boosts" (extra energy used in a window), for the Auto plan and the 7-day projection.
    /// Stored and served as-is: the NetDaemon app reads it. Mirrors Backend/App/Shared/DeviceSettingsDto.cs — a field
    /// missing here is dropped on save, so keep the two in step.
    /// </summary>
    public List<UsageBoostDto>? UsageBoosts { get; set; }

    /// <summary>Whether the planner tunes its forecasts from how wrong they have been (null and true: on). Mirrors Backend/App/Shared/DeviceSettingsDto.cs.</summary>
    public bool? ForecastTuning { get; set; }

    /// <summary>Whether the tuned solar factors are used too (null and false: no, solar stays as forecast). Mirrors Backend/App/Shared/DeviceSettingsDto.cs.</summary>
    public bool? ForecastTuningSolar { get; set; }
}

/// <summary>One battery boost: a usage boost (Kwh used evenly between Start and End, ISO 8601) or an action boost. Mirrors Backend/App/Shared/DeviceSettingsDto.cs.</summary>
public class UsageBoostDto
{
    public string Id { get; set; } = string.Empty;

    /// <summary>usage (or missing), level (since 2026-12-15), or the older charge, hold, discharge or noExport. The one list holds every kind of battery boost.</summary>
    public string? Kind { get; set; }

    /// <summary>Optional short name of a planned usage (usage kind only), at most 20 characters; see <see cref="HomeAssistant.Shared.UsageBoostName"/>. Trimmed and cut on save.</summary>
    public string? Name { get; set; }

    public double Kwh { get; set; }

    public double? TargetPercent { get; set; }

    /// <summary>Level only: charge up to <see cref="TargetPercent"/> if lower. Missing means false.</summary>
    public bool? ChargeUp { get; set; }

    /// <summary>Level only: discharge down to <see cref="TargetPercent"/> if higher. Missing means false.</summary>
    public bool? DischargeDown { get; set; }

    /// <summary>Level only: hold once at the level (or, with neither direction, hold outright). Missing means false.</summary>
    public bool? Hold { get; set; }

    /// <summary>Level only: no battery energy to the grid. Missing means false.</summary>
    public bool? NoExport { get; set; }

    public string? Created { get; set; }

    public string Start { get; set; } = string.Empty;

    public string End { get; set; } = string.Empty;
}

public class HeatingSettingsDto
{
    /// <summary>
    /// Whether the app runs the boiler through its relay, or leaves it to the boiler thermostat (the default).
    /// Unrelated to the heating-config stack's BoilerControlMode, which describes how a boiler switch is actuated.
    /// </summary>
    public BoilerControlPath BoilerControlPath { get; set; } = BoilerControlPath.BoilerThermostat;

    /// <summary>
    /// Per-device heating rules keyed by entity ID; null = never configured. Stored and served as-is:
    /// the NetDaemon app evaluates them. Mirrors Backend/App/Shared/DeviceSettingsDto.cs — a field
    /// missing here is dropped on save, so keep the two in step.
    /// </summary>
    public Dictionary<string, HomeAssistant.Shared.Climate.DeviceRulesDto>? DeviceRules { get; set; }

    /// <summary>
    /// Presence detector ids per zone (canonical name); null = never configured. Stored and served as-is: the
    /// NetDaemon app evaluates them. Mirrors Backend/App/Shared/DeviceSettingsDto.cs — keep the two in step.
    /// </summary>
    public Dictionary<string, List<string>>? ZoneOccupancy { get; set; }

    /// <summary>
    /// Where the web UI shows battery devices outside any zone's heating, by Home Assistant area name:
    /// <c>"room:{id}"</c> or <c>"group:{id}"</c>. Presentation only. Mirrors Backend/App/Shared/DeviceSettingsDto.cs
    /// — keep the two in step.
    /// </summary>
    public Dictionary<string, string>? AreaPlacement { get; set; }
}

/// <summary>
/// Who runs the boiler. Stored as a number; keep the values. Mirrors Backend/App/Shared/DeviceSettingsDto.cs.
/// </summary>
public enum BoilerControlPath
{
    /// <summary>Run by hand with the boiler thermostat; the app leaves the boiler alone. The default.</summary>
    BoilerThermostat = 0,

    /// <summary>The app runs the boiler through its relay (was the fingerbot until 2026-10-31).</summary>
    Relay = 1
}
