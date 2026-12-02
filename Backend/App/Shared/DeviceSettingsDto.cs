using System.Collections.Generic;

namespace HomeAssistant.Shared;

public class DeviceSettingsDto
{
    public BatterySettingsDto? Battery { get; set; }
    public CarChargerSettingsDto? CarCharger { get; set; }
    public RealtimePowerSettingsDto? RealtimePower { get; set; }
    public HeatingSettingsDto? Heating { get; set; }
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
    public int? MaxChargeCurrentAmps { get; set; }
    public int? BatteryFullPercent { get; set; }
    public int? MinDischargePercent { get; set; }

    /// <summary>
    /// The owner's "usage boosts" (2026-12-02): extra electricity they will use at a known time ("4 kWh between 16:00 and
    /// 18:00 today"), which the Auto plan and the 7-day projection add to the house's use and the VPP event planner counts
    /// as house draw. One-offs: a boost that has ended is ignored by the app and the page removes it soon after. <c>null</c>
    /// or empty means none. Delivered by the existing device-settings change event. Keep in step with the copy in the
    /// Functions project, or a save drops them.
    /// </summary>
    public List<UsageBoostDto>? UsageBoosts { get; set; }

    /// <summary>
    /// The owner's quick battery overrides (2026-12-02): charge now, hold, discharge, or don't export, each for a limited
    /// time. They win over zones, Auto and VPP events while they last. One-offs: an ended one is ignored by the app and dropped
    /// by the Functions app. <c>null</c> or empty means none. Delivered by the device-settings change event. Keep in step with
    /// the Functions copy, or a save drops them.
    /// </summary>
    public List<BatteryOverrideDto>? Overrides { get; set; }
}

/// <summary>One usage boost: <see cref="Kwh"/> used evenly between <see cref="Start"/> and <see cref="End"/>. Keep in step with the Functions copy.</summary>
public class UsageBoostDto
{
    public string Id { get; set; } = string.Empty;

    /// <summary>Energy used over the whole window, kWh, above the house's usual use. Greater than 0.</summary>
    public double Kwh { get; set; }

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

/// <summary>
/// One quick battery override (owner, 2026-12-02): "Charge now for an hour", "Hold until 16:00", "Don't export today". It
/// wins over the zones, the Auto plan and a VPP event between <see cref="Start"/> and <see cref="End"/>, and then ends by
/// itself. Keep in step with the Functions copy, or a save drops it.
/// </summary>
public class BatteryOverrideDto
{
    public string Id { get; set; } = string.Empty;

    /// <summary><c>charge</c>, <c>hold</c>, <c>discharge</c> or <c>noExport</c>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>When it starts, ISO 8601 (an instant; the page writes UTC).</summary>
    public string Start { get; set; } = string.Empty;

    /// <summary>When it ends, ISO 8601, later than the start. The override expires by itself then.</summary>
    public string End { get; set; } = string.Empty;

    /// <summary>Charge: the level to charge up to (default 100). Discharge: the level to discharge down to (default the inverter's minimum). Unused by the others.</summary>
    public double? TargetPercent { get; set; }

    /// <summary>When it was made or last changed, ISO 8601. Of two that conflict in time, the newer wins.</summary>
    public string Created { get; set; } = string.Empty;
}
