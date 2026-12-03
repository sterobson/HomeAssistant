using HomeAssistant.Services;
using NetDaemon.HassModel.Entities;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Climate;

/// <summary>
/// Each SONOFF SNZB-02D room thermometer shows a snowflake on its screen while the temperature is below its "comfort
/// temperature min". The owner asked (2026-12-03) for that snowflake to mean "below target": the threshold is the target
/// of the zone that reads the thermometer, less <see cref="HysteresisOffset"/> (the point at which its heating comes on),
/// and where several zones read one thermometer (Ruth's desk and the dining room) the highest of them. A thermometer no
/// zone has a target for this pass (the hallway, one gone silent) is left as it is.
/// <para>
/// The thermometers sleep, and hear a write only in the moment after they report (HOME-ASSISTANT.md gotcha 50). Sent
/// then, a write took in 0.3-0.4 s three times out of three on 2026-12-03; sent on the retry layer's timetable it failed
/// after 16 s, five times running for some, and kept ZHA busy waiting. So each heating pass only works out what each
/// thermometer should show, and the setting is sent when that thermometer next reports (a change of its temperature or
/// humidity), once, with no retries: its next report is the retry. A thermometer that has not taken its value within
/// <see cref="FrostSettingFallbackAfter"/> is sent it from a pass, one per pass.
/// </para>
/// </summary>
internal partial class HeatingControlService
{
    /// <summary>A room thermometer's frost setting, and the entities whose change shows the thermometer has just reported.</summary>
    internal sealed record FrostSetting(string SettingEntityId, IReadOnlyList<string> ReportEntityIds);

    /// <summary>
    /// Each room thermometer's "comfort temperature min" setting in ZHA, on the same device, and its temperature and
    /// humidity sensors (read from Home Assistant's entity registry, 2026-12-03). The upstairs bathroom's SNZB-02P has no
    /// screen and no such setting.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, FrostSetting> ThermometerFrostSettings = new Dictionary<string, FrostSetting>(StringComparer.OrdinalIgnoreCase)
    {
        ["sensor.kitchen_temperature_and_humidity_temperature"] = new("number.kitchen_temperature_and_humidity_comfort_temperature_min",
            ["sensor.kitchen_temperature_and_humidity_temperature", "sensor.kitchen_temperature_and_humidity_humidity"]),
        ["sensor.sonoff_snzb_02d_temperature"] = new("number.sonoff_snzb_02d_comfort_temperature_min",
            ["sensor.sonoff_snzb_02d_temperature", "sensor.sonoff_snzb_02d_humidity"]),
        ["sensor.livingroom_climate_temperature"] = new("number.sonoff_snzb_02d_comfort_temperature_min_2",
            ["sensor.livingroom_climate_temperature", "sensor.livingroom_climate_humidity"]),
        ["sensor.diningroom_temperature"] = new("number.sonoff_snzb_02d_comfort_temperature_min_3",
            ["sensor.diningroom_temperature", "sensor.diningroom_humidity"]),
        ["sensor.bedroom_1_climate_temperature"] = new("number.bedroom_1_climate_comfort_temperature_min",
            ["sensor.bedroom_1_climate_temperature", "sensor.bedroom_1_climate_humidity"]),
        ["sensor.bedroom_2_climate_temperature"] = new("number.bedroom_2_climate_comfort_temperature_min",
            ["sensor.bedroom_2_climate_temperature", "sensor.bedroom_2_climate_humidity"]),
        ["sensor.bedroom_3_climate_temperature"] = new("number.bedroom_3_climate_comfort_temperature_min",
            ["sensor.bedroom_3_climate_temperature", "sensor.bedroom_3_climate_humidity"]),
        ["sensor.den_climate_temperature"] = new("number.den_climate_comfort_temperature_min",
            ["sensor.den_climate_temperature", "sensor.den_climate_humidity"]),
        ["sensor.hallway_climate_temperature"] = new("number.hallway_climate_comfort_temperature_min",
            ["sensor.hallway_climate_temperature", "sensor.hallway_climate_humidity"]),
    };

    /// <summary>A setting not taken up this long after it was last sent is sent from a heating pass instead of waiting for a report.</summary>
    internal static readonly TimeSpan FrostSettingFallbackAfter = TimeSpan.FromMinutes(30);

    /// <summary>Two reports this close together (temperature and humidity arrive together) send the setting once.</summary>
    internal static readonly TimeSpan FrostSettingReportGap = TimeSpan.FromSeconds(20);

    /// <summary>Which thermometer frost settings to drive. Tests replace it, as their thermometers have made-up entity IDs.</summary>
    internal IReadOnlyDictionary<string, FrostSetting> FrostSettings { get; set; } = ThermometerFrostSettings;

    private readonly object _frostLock = new();
    // What each thermometer (by entity ID) should show, from the last heating pass.
    private readonly Dictionary<string, double> _frostWanted = new(StringComparer.OrdinalIgnoreCase);
    // When each thermometer's present value became wanted.
    private readonly Dictionary<string, DateTimeOffset> _frostWantedSince = new(StringComparer.OrdinalIgnoreCase);
    // The last value sent to each frost setting, and when.
    private readonly Dictionary<string, (double Value, DateTimeOffset At)> _frostSettingsSent = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The frost threshold for each thermometer: the highest target among the zones that read it, less the hysteresis,
    /// to the 0.1 °C the setting takes.
    /// </summary>
    internal static Dictionary<string, double> FrostThresholds(IEnumerable<(string ThermometerEntityId, double Target)> zoneTargets)
    {
        return zoneTargets
            .GroupBy(zone => zone.ThermometerEntityId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => Math.Round(group.Max(zone => zone.Target) - HysteresisOffset, 1, MidpointRounding.AwayFromZero),
                StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Sends each thermometer its frost setting just after it reports (see the class summary). Called from <see cref="Start"/>.</summary>
    private void SubscribeToThermometerReports()
    {
        foreach ((string thermometerId, FrostSetting setting) in FrostSettings)
        {
            foreach (string reportEntityId in setting.ReportEntityIds)
            {
                new Entity(_ha, reportEntityId).StateAllChanges().SubscribeAsync(async _ => await OnThermometerReportedAsync(thermometerId));
            }
        }
    }

    /// <summary>
    /// Works out what each thermometer should show from this pass's targets. A setting that has waited
    /// <see cref="FrostSettingFallbackAfter"/> without being taken is sent now, one per pass.
    /// </summary>
    private void UpdateThermometerFrostSettings(RoomSchedules schedules, IReadOnlyDictionary<int, RoomTarget> targets)
    {
        try
        {
            List<(string ThermometerEntityId, double Target)> zoneTargets = [];
            foreach (RoomSchedule room in schedules.Rooms)
            {
                if (targets.ContainsKey(room.Id)
                    && GetThermometerForRoom(room) is { } thermometer
                    && _roomStates.TryGetValue(room.Id, out RoomState? state)
                    && state.TargetTemperature is double target)
                {
                    zoneTargets.Add((thermometer.EntityId, target));
                }
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            (string SettingId, double Value)? fallback = null;
            lock (_frostLock)
            {
                foreach ((string thermometerId, double threshold) in FrostThresholds(zoneTargets).OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
                {
                    if (!FrostSettings.TryGetValue(thermometerId, out FrostSetting? setting))
                    {
                        continue;
                    }

                    bool shown = ShowsAlready(setting.SettingEntityId, threshold);
                    if (!_frostWanted.TryGetValue(thermometerId, out double before) || Math.Abs(before - threshold) >= 0.05)
                    {
                        _frostWanted[thermometerId] = threshold;
                        _frostWantedSince[thermometerId] = now;
                        if (!shown)
                        {
                            _logger.LogInformation(
                                "Thermometer {Thermometer} should show its frost icon below {Threshold:F1}°C, {Offset}°C under its zone's target; sent when it next reports",
                                thermometerId, threshold, HysteresisOffset);
                        }
                    }

                    if (fallback != null || shown)
                    {
                        continue;
                    }

                    // Waiting since the value was wanted, or since it was last sent, whichever is later.
                    DateTimeOffset waitingSince = _frostWantedSince[thermometerId];
                    if (_frostSettingsSent.TryGetValue(setting.SettingEntityId, out (double Value, DateTimeOffset At) sent) && sent.At > waitingSince)
                    {
                        waitingSince = sent.At;
                    }

                    if (now - waitingSince >= FrostSettingFallbackAfter)
                    {
                        fallback = (setting.SettingEntityId, threshold);
                        _frostSettingsSent[setting.SettingEntityId] = (threshold, now);
                    }
                }
            }

            if (fallback is { } send)
            {
                _ = SendFrostSettingAsync(send.SettingId, send.Value, "fallback");
            }
        }
        catch (Exception ex)
        {
            // An icon on a screen must never stop the heating.
            _logger.LogWarning(ex, "Could not update the thermometers' frost icon thresholds");
        }
    }

    /// <summary>A thermometer has just reported: if its frost setting is not yet what it should be, send it now, while it listens.</summary>
    internal async Task OnThermometerReportedAsync(string thermometerEntityId)
    {
        try
        {
            string settingId;
            double threshold;
            lock (_frostLock)
            {
                if (!FrostSettings.TryGetValue(thermometerEntityId, out FrostSetting? setting)
                    || !_frostWanted.TryGetValue(thermometerEntityId, out threshold)
                    || ShowsAlready(setting.SettingEntityId, threshold))
                {
                    return;
                }

                DateTimeOffset now = _timeProvider.GetUtcNow();
                if (_frostSettingsSent.TryGetValue(setting.SettingEntityId, out (double Value, DateTimeOffset At) sent)
                    && Math.Abs(sent.Value - threshold) < 0.05
                    && now - sent.At < FrostSettingReportGap)
                {
                    return;
                }

                settingId = setting.SettingEntityId;
                _frostSettingsSent[settingId] = (threshold, now);
            }

            await SendFrostSettingAsync(settingId, threshold, "report");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not send a thermometer its frost icon threshold");
        }
    }

    /// <summary>
    /// Sends one frost setting once, with no retries (the next report is the retry), and logs whether it took. Without a
    /// confirming context (tests) it is a plain service call.
    /// </summary>
    private async Task SendFrostSettingAsync(string settingId, double value, string when)
    {
        try
        {
            if (_ha is IConfirmedServiceCaller confirmed)
            {
                bool took = await confirmed.CallServiceConfirmedAsync("number", "set_value", ServiceTarget.FromEntity(settingId), new { value });
                if (took)
                {
                    _logger.LogInformation("{Setting} set to {Value:F1}°C (sent on {When})", settingId, value, when);
                }
                else
                {
                    _logger.LogDebug("{Setting} did not take {Value:F1}°C (sent on {When}); it is sent again when its thermometer next reports", settingId, value, when);
                }
            }
            else
            {
                _ha.CallService("number", "set_value", ServiceTarget.FromEntity(settingId), new { value });
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not send {Setting} its frost icon threshold", settingId);
        }
    }

    private bool ShowsAlready(string settingId, double threshold) => ReadNumber(settingId) is double shown && Math.Abs(shown - threshold) < 0.05;

    private double? ReadNumber(string entityId)
    {
        string? state = _ha.GetState(entityId)?.State;
        return double.TryParse(state, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : null;
    }
}
