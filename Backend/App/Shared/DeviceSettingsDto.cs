using System.Collections.Generic;

namespace HomeAssistant.Shared;

public class DeviceSettingsDto
{
    public BatterySettingsDto? Battery { get; set; }
    public CarChargerSettingsDto? CarCharger { get; set; }
    public RealtimePowerSettingsDto? RealtimePower { get; set; }
    public HeatingSettingsDto? Heating { get; set; }

    /// <summary>House-wide push notification settings (owner, 2026-12-02). Keep in step with the copy in the Functions project.</summary>
    public NotificationSettingsDto? Notifications { get; set; }
}

/// <summary>
/// What the NetDaemon app needs to know to decide when to notify: quiet hours and the evening import cost threshold.
/// Which types each device receives is stored per device in the Functions app (push subscriptions), not here.
/// <c>null</c> (never saved) means the defaults: quiet hours on from 23:00 to 07:00, threshold 200p. Keep in step with
/// the copy in the Functions project, or a save drops it.
/// </summary>
public class NotificationSettingsDto
{
    /// <summary>Whether notifications wait while it is quiet. Default true.</summary>
    public bool? QuietHoursEnabled { get; set; }

    /// <summary>Local time, "HH:mm". May be later than the end (quiet across midnight). Default "23:00".</summary>
    public string? QuietHoursStart { get; set; }

    /// <summary>Local time, "HH:mm". Default "07:00".</summary>
    public string? QuietHoursEnd { get; set; }

    /// <summary>Notify when tonight's predicted grid import costs at least this many pence. Default 200.</summary>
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
    /// When the car is normally charged (owner, 2026-12-02), so the 7-day projection can include it. Used only by the
    /// projection: the live battery controller never reads it. <c>null</c> or empty means the projection leaves the car
    /// out, as before. Keep in step with the copy in the Functions project.
    /// </summary>
    public List<ExpectedCarChargeDto>? ExpectedCharging { get; set; }

    /// <summary>
    /// The switch that starts and stops the car charger (<c>switch.hypervolt_charging</c> on the owner's Hypervolt), which the app turns
    /// off for the length of a VPP export event so the battery's export reaches the grid instead of the car (owner, 2026-12-03). Unset
    /// means <c>switch.hypervolt_charging</c> if Home Assistant has it, and otherwise the app has nothing to pause. Keep in step with the
    /// copy in the Functions project.
    /// </summary>
    public string? ChargerSwitchId { get; set; }

    /// <summary>
    /// The switch that locks the car charger (<c>switch.hypervolt_lock_state</c> on the owner's Hypervolt; on is locked). The app locks it
    /// for a VPP export event or a joined Power Down, so a charger in Super Eco cannot follow the export into the car, and unlocks it after
    /// (owner, 2026-12-15). Unset means <c>switch.hypervolt_lock_state</c> if Home Assistant has it, and otherwise the app has nothing to
    /// pause. Keep in step with the copy in the Functions project, or a save drops it.
    /// </summary>
    public string? ChargerLockId { get; set; }

    /// <summary>
    /// Whether the app pauses the car's charging during a VPP export event and puts it back after. <c>null</c> means yes. Keep in step
    /// with the copy in the Functions project, or a save drops it.
    /// </summary>
    public bool? PauseForVpp { get; set; }

    /// <summary>
    /// Whether the app pauses the car's charging for the length of a joined Octopus Power Down (car plugged in), and puts it back after
    /// (owner, 2026-12-15). <c>null</c> means yes. Keep in step with the other copy, or a save drops it.
    /// </summary>
    public bool? PauseForPowerDown { get; set; }

    /// <summary>
    /// Whether the app switches the car charger on to take solar the Auto plan predicts would be wasted (clipped, or sold for less than
    /// charging the car later would cost), while the charger's mode is Eco or Super Eco so it takes only surplus (owner, 2026-12-14).
    /// <c>null</c> means yes. A house without the charger's switch, plugged-in sensor and mode select does nothing. Keep in step with the
    /// copy in the Functions project, or a save drops it.
    /// </summary>
    public bool? ChargeFromWastedSolar { get; set; }

    /// <summary>
    /// The sensor that says the car is plugged in (<c>binary_sensor.hypervolt_car_plugged</c> on the owner's Hypervolt), and the select that
    /// holds the charger's charge mode (<c>select.hypervolt_charge_mode</c>). While the car is plugged in and the mode follows surplus (Eco,
    /// Super Eco) the battery's forced export would go into the car, so the Auto plan and the controller do not force one (2026-12-04).
    /// Unset means those Hypervolt entities if Home Assistant has them, and otherwise nothing is read and the battery behaves as before.
    /// Keep in step with the copy in the Functions project, or a save drops them.
    /// </summary>
    public string? ChargerPluggedSensorId { get; set; }

    /// <summary>See <see cref="ChargerPluggedSensorId"/>.</summary>
    public string? ChargeModeSelectId { get; set; }
}

/// <summary>
/// One recurring window in which the car is expected to charge, on the house's local wall clock (Europe/London), so
/// "23:30" stays 23:30 across a clock change. Keep in step with the copy in the Functions project.
/// </summary>
public class ExpectedCarChargeDto
{
    public string Id { get; set; } = string.Empty;

    /// <summary>The days the window starts on (the Days flags used by schedules; a window past midnight belongs to its start day).</summary>
    public HomeAssistant.Shared.Climate.Days Days { get; set; } = HomeAssistant.Shared.Climate.Days.Everyday;

    /// <summary>Local start time, "HH:mm".</summary>
    public string Start { get; set; } = "23:30";

    /// <summary>
    /// Local end time, "HH:mm", on the day after the start when it is not later than the start ("23:30" to "05:30" is
    /// overnight). On the wall clock like the start, so a window across a clock change is an hour longer or shorter, as
    /// the cheap rate's own hours are.
    /// </summary>
    public string End { get; set; } = "03:30";

    /// <summary>The charge rate in kW. Unset means the charger's typical rate.</summary>
    public double? Kw { get; set; }

    /// <summary>The most energy one window adds, in kWh: charging stops when it is reached. Unset means the whole window at the rate.</summary>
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
    /// Battery health (2026-12-02), all optional and read per house. The usable capacity the maker quotes, kWh (a battery's
    /// usable energy is a little under its nominal): full-cycle equivalents are counted against it and the capacity
    /// estimate is compared with it. Unset means <see cref="BatteryCapacityKwh"/> is used. Keep in step with the Functions copy.
    /// </summary>
    public double? BatteryUsableCapacityKwh { get; set; }

    /// <summary>The warranty's limit on energy through the battery, kWh (counted as energy discharged). Unset: the page shows no warranty bar.</summary>
    public double? BatteryWarrantyThroughputKwh { get; set; }

    /// <summary>
    /// Optional entities the inverter or BMS may expose: lifetime energy into and out of the battery (kWh), and its state of
    /// health (%). Unset means the SolaX integration's usual IDs are tried. An entity that does not exist, is disabled in
    /// Home Assistant or has no number reads as "not there"; the health figures then come from the stored history.
    /// </summary>
    public string? BatteryLifetimeChargeEnergySensorId { get; set; }
    public string? BatteryLifetimeDischargeEnergySensorId { get; set; }
    public string? BatteryStateOfHealthSensorId { get; set; }

    public int? MaxChargeCurrentAmps { get; set; }
    public int? BatteryFullPercent { get; set; }
    public int? MinDischargePercent { get; set; }

    /// <summary>
    /// The owner's "usage boosts" (2026-12-02): extra electricity they will use at a known time ("4 kWh between 16:00 and
    /// 18:00 today"), which the Auto plan and the 7-day projection add to the house's use and the VPP event planner counts
    /// as house draw. One-offs: a boost that has ended is ignored by the app and the page removes it soon after. <c>null</c>
    /// or empty means none. Delivered by the existing device-settings change event. Keep in step with the copy in the
    /// Functions project, or a save drops them.
    ///
    /// The one list holds every kind of battery boost (owner, 2026-12-02: "these should be merged with the boosts"): the usage boost,
    /// and the action boosts that take over the battery for a while (charge, hold, discharge, don't export). See
    /// <see cref="UsageBoostDto.Kind"/>. The name stays from when it held only the first; entries saved before there were kinds
    /// have none, which means usage.
    /// </summary>
    public List<UsageBoostDto>? UsageBoosts { get; set; }

    /// <summary>
    /// Whether the planner tunes its use and solar forecasts from how wrong they have been (2026-12-02). <c>null</c> (never
    /// set) and <c>true</c> mean on; <c>false</c> makes the planner use its constants (use ×1.1, solar ×1.0). Keep in step
    /// with the copy in the Functions project, or a save drops it.
    /// </summary>
    public bool? ForecastTuning { get; set; }

    /// <summary>
    /// Whether the tuned solar factors are used too (2026-12-02). <c>null</c> and <c>false</c>: solar stays as forecast, only house use is
    /// tuned. The replay found tuned solar earns about £3 more over Mar–Nov but loses 16 kWh more solar, so it is the owner's call. Keep in step
    /// with the Functions copy.
    /// </summary>
    public bool? ForecastTuningSolar { get; set; }
}

/// <summary>
/// One battery boost. A <c>usage</c> boost (the default) is <see cref="Kwh"/> used evenly between <see cref="Start"/> and
/// <see cref="End"/>. An action boost (<c>charge</c>, <c>hold</c>, <c>discharge</c>, <c>noExport</c>) takes over the battery between
/// them and wins over the zones, Auto and a VPP event. Keep in step with the Functions copy.
/// </summary>
public class UsageBoostDto
{
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// <c>usage</c>, <c>level</c> (since 2026-12-15: a target level and the flags <see cref="ChargeUp"/>, <see cref="DischargeDown"/>,
    /// <see cref="Hold"/> and <see cref="NoExport"/>, at least one set), or the older <c>charge</c>, <c>hold</c>, <c>discharge</c> and
    /// <c>noExport</c>, which keep working. Missing (null or empty) means <c>usage</c>, so boosts saved before there were kinds keep working.
    /// </summary>
    public string? Kind { get; set; }

    /// <summary>
    /// Usage only (the owner calls these "planned usage", 2026-12-14): an optional short name, "Oven", shown on the battery chart and
    /// used in the plan's reasons. Trimmed; empty means none; at most <see cref="UsageBoostName.MaxLength"/> characters (the Functions
    /// app cuts a longer one). Entries without one keep working.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>Usage only: energy used over the whole window, kWh, above the house's usual use. Greater than 0. Not used by the action kinds.</summary>
    public double Kwh { get; set; }

    /// <summary>Charge: the level to charge up to (default 100). Discharge: the level to discharge down to (default the inverter's minimum). Unused by the others.</summary>
    public double? TargetPercent { get; set; }

    /// <summary>
    /// Level only (owner, 2026-12-15, the one "battery action"): charge up to <see cref="TargetPercent"/> if the battery is lower. Missing means false.
    /// </summary>
    public bool? ChargeUp { get; set; }

    /// <summary>Level only: discharge down to <see cref="TargetPercent"/> if the battery is higher (self-use only with <see cref="NoExport"/>). Missing means false.</summary>
    public bool? DischargeDown { get; set; }

    /// <summary>
    /// Level only: hold the battery (stopped) once it is at the level. With neither <see cref="ChargeUp"/> nor <see cref="DischargeDown"/> it
    /// holds whatever the charge is, like the old <c>hold</c> kind. Missing means false.
    /// </summary>
    public bool? Hold { get; set; }

    /// <summary>Level only: no battery energy goes to the grid (no force discharge, no feed-in first). Missing means false.</summary>
    public bool? NoExport { get; set; }

    /// <summary>When it was made or last changed, ISO 8601. Of two action boosts that conflict in time, the newer wins. Missing means the start.</summary>
    public string? Created { get; set; }

    /// <summary>When it starts, ISO 8601 (an instant; the page writes UTC).</summary>
    public string Start { get; set; } = string.Empty;

    /// <summary>When it ends, ISO 8601, later than the start. The boost expires by itself then.</summary>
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
    /// Extra rules for individual heating devices (heater plugs and radiator valves), keyed by the
    /// device's Home Assistant entity ID. A device runs only while its zone calls for heat AND its
    /// rules allow it. <c>null</c> means never configured, and the app falls back to its built-in
    /// defaults (DefaultDeviceRules); once saved from the UI this map is authoritative and a device
    /// with no entry has no rules. Keep in step with the copy in the Functions project.
    /// </summary>
    public Dictionary<string, HomeAssistant.Shared.Climate.DeviceRulesDto>? DeviceRules { get; set; }

    /// <summary>
    /// Which presence detectors count for each zone, keyed by the zone's canonical name, each a list of detector
    /// ids (PresenceService). A zone is in use while any of its detectors is. <c>null</c> means never configured:
    /// the built-in defaults apply. Once saved it is authoritative and a zone with no entry has no presence.
    /// Keep in step with the copy in the Functions project.
    /// </summary>
    public Dictionary<string, List<string>>? ZoneOccupancy { get; set; }

    /// <summary>
    /// Where the web UI shows battery devices that are not part of any zone's heating (buttons, motion and flood
    /// sensors), by their Home Assistant area name: <c>"room:{id}"</c> for a zone or <c>"group:{id}"</c> for a
    /// layout group (owner, 2026-10-20). Presentation only; the NetDaemon app never reads it. An area with no
    /// entry, or a device with no area, shows at the top of the heating page. Keep in step with the copy in the
    /// Functions project.
    /// </summary>
    public Dictionary<string, string>? AreaPlacement { get; set; }
}

/// <summary>
/// Who runs the boiler. Stored as a number; keep the values.
/// </summary>
public enum BoilerControlPath
{
    /// <summary>
    /// Run by hand with the boiler thermostat (portable, normally in the kitchen). The app leaves the boiler, and its
    /// relay, alone, and only controls radiator valves and heater plugs. This is the default.
    /// </summary>
    BoilerThermostat = 0,

    /// <summary>
    /// The app runs the boiler through its relay (<c>switch.den_boiler_relay</c>, since 2026-10-31). Until then this was
    /// the fingerbot pressing the boiler's button; the relay replaced it, so a saved 1 now means the relay.
    /// </summary>
    Relay = 1
}
