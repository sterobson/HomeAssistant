using HomeAssistant.Devices.Meters;
using HomeAssistant.Services.Energy.Auto;
using NetDaemon.HassModel.Entities;
using HomeAssistant.Services;
using HomeAssistant.Shared;
using HomeAssistantGenerated;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Devices.CarChargers;

internal class HypervoltPro3 : ICarCharger, ICarChargerControl, IDisposable
{
    private readonly IHaContext _ha;
    private readonly HistoryService _historyService;
    private readonly IDeviceSettingsPersistenceService _settingsPersistence;
    private readonly ILogger<HypervoltPro3> _logger;

    /// <summary>The owner's charging switch, used when the settings name none and Home Assistant has it.</summary>
    internal const string FallbackSwitchEntityId = "switch.hypervolt_charging";

    /// <summary>The owner's charger lock (on is locked), used when the settings name none and Home Assistant has it.</summary>
    internal const string FallbackLockEntityId = "switch.hypervolt_lock_state";

    /// <summary>The owner's plugged-in sensor and charge-mode select, used when the settings name none and Home Assistant has them.</summary>
    internal const string FallbackPluggedEntityId = "binary_sensor.hypervolt_car_plugged";
    internal const string FallbackModeEntityId = "select.hypervolt_charge_mode";

    private string? _configuredSwitchId;
    private string? _configuredLockId;
    private string? _configuredPluggedId;
    private string? _configuredModeId;
    private NumericSensorEntity? _chargerCurrentSensor;
    private Func<ValueChange<double?, NumericSensorEntity>, Task>? _chargerCurrentCallback;
    private List<IDisposable> _subscriptions = [];
    private readonly SemaphoreSlim _rebindLock = new(1, 1);

    /// <summary>
    /// The charger's sensors that change every few seconds while it is online (recorder, 2026-11-26 to 12-06: a change every 1 s at the median and
    /// 12 s at the 99.9th percentile). Used only to tell when it has gone quiet; the current is added to them, and a house without any of them
    /// has no freshness to judge. Not the voltage, the session energy or the switch, which can hold one value for hours.
    /// </summary>
    internal static readonly string[] FreshnessEntityIds =
    [
        "sensor.hypervolt_grid_power", "sensor.hypervolt_house_power", "sensor.hypervolt_ct_power", "sensor.hypervolt_ev_power",
    ];

    private readonly TimeProvider _time;

    public double? ChargerCurrent => _chargerCurrentSensor?.State;

    /// <summary>
    /// The newest update among the fast-changing sensors that hold a value (an unknown or unavailable one proves nothing about the charger,
    /// and one just reloaded reads fresh); null when no companion sensor has one, so a house without them is judged as before.
    /// </summary>
    public DateTimeOffset? LastReportedAt
    {
        get
        {
            DateTimeOffset? newest = null;
            bool companion = false;
            foreach (string id in _chargerCurrentSensor == null ? FreshnessEntityIds : [.. FreshnessEntityIds, _chargerCurrentSensor.EntityId])
            {
                EntityState? state = _ha.GetState(id);
                if (state == null || state.State is null or "unknown" or "unavailable" || state.LastUpdated is not { } updated)
                {
                    continue;
                }

                companion |= id != _chargerCurrentSensor?.EntityId;
                DateTimeOffset at = new(DateTime.SpecifyKind(updated, updated.Kind == DateTimeKind.Unspecified ? DateTimeKind.Utc : updated.Kind));
                if (newest == null || at > newest)
                {
                    newest = at;
                }
            }

            return companion ? newest : null;
        }
    }

    /// <summary>True when the charger has gone quiet, so what its other entities say (plugged in, mode, switch) is as old as its current.</summary>
    private bool IsStale => CarReadingGuard.IsStale(_time.GetUtcNow(), LastReportedAt);

    public event Func<Task>? PlannedDispatchesChanged;

    // What each dispatching sensor's planned windows looked like when last seen, to tell a real change of plan from any other change to the sensor.
    private readonly Dictionary<string, string> _dispatchKeys = [];
    private readonly object _dispatchLock = new();
    private IDisposable? _dispatchWatch;

    public HypervoltPro3(IHaContext ha, HistoryService historyService, IDeviceSettingsPersistenceService settingsPersistence, ILogger<HypervoltPro3> logger,
        TimeProvider time)
    {
        _time = time;
        _ha = ha;
        _historyService = historyService;
        _settingsPersistence = settingsPersistence;
        _logger = logger;

        BindEntities(settingsPersistence.GetSettingsAsync().GetAwaiter().GetResult());
        WatchPlannedDispatches();

        settingsPersistence.SettingsUpdated += async () =>
        {
            try
            {
                await RebindEntitiesAsync();
            }
            catch (ObjectDisposedException)
            {
                _logger.LogDebug("Ignoring SettingsUpdated callback - app context has been disposed");
            }
        };
    }

    /// <summary>
    /// Watches every Octopus intelligent dispatching sensor's state and attributes and raises <see cref="PlannedDispatchesChanged"/> when its
    /// planned windows differ from the last seen. On 2026-12-04 Home Assistant cleared the dispatches 0.5 s after the plan that priced
    /// them was published, and the battery page kept showing them for another 15 minutes.
    /// </summary>
    private void WatchPlannedDispatches()
    {
        try
        {
            foreach (Entity entity in _ha.GetAllEntities().Where(e => OctopusDispatches.IsDispatchingSensor(e.EntityId)))
            {
                _dispatchKeys[entity.EntityId] = OctopusDispatches.Key(OctopusDispatches.PlannedIn(entity.EntityState));
            }

            _dispatchWatch = _ha.StateAllChanges()
                .Where(change => OctopusDispatches.IsDispatchingSensor(change.Entity.EntityId))
                .SubscribeAsync(async change => await OnDispatchSensorChangedAsync(change.Entity.EntityId, change.New));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not watch Octopus's planned dispatches; the plan will notice a change at its next check");
        }
    }

    private async Task OnDispatchSensorChangedAsync(string entityId, EntityState? state)
    {
        string key = OctopusDispatches.Key(OctopusDispatches.PlannedIn(state));
        lock (_dispatchLock)
        {
            if (_dispatchKeys.TryGetValue(entityId, out string? last) && last == key)
            {
                return;
            }

            // A sensor never seen before that reads no windows is no change either.
            if (last == null && key.Length == 0)
            {
                _dispatchKeys[entityId] = key;
                return;
            }

            _dispatchKeys[entityId] = key;
        }

        try
        {
            _logger.LogInformation("Octopus's planned dispatches changed ({Sensor}): now {Windows}", entityId, key.Length == 0 ? "none" : key);
            Func<Task>? handler = PlannedDispatchesChanged;
            if (handler != null)
            {
                await handler();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling a change to Octopus's planned dispatches");
        }
    }

    public void Dispose()
    {
        _dispatchWatch?.Dispose();
        foreach (IDisposable subscription in _subscriptions)
        {
            subscription.Dispose();
        }

        _subscriptions = [];
    }

    private void BindEntities(DeviceSettingsDto settings)
    {
        CarChargerSettingsDto? carCharger = settings.CarCharger;
        _configuredSwitchId = string.IsNullOrWhiteSpace(carCharger?.ChargerSwitchId) ? null : carCharger.ChargerSwitchId.Trim();
        _configuredLockId = string.IsNullOrWhiteSpace(carCharger?.ChargerLockId) ? null : carCharger.ChargerLockId.Trim();
        _configuredPluggedId = string.IsNullOrWhiteSpace(carCharger?.ChargerPluggedSensorId) ? null : carCharger.ChargerPluggedSensorId.Trim();
        _configuredModeId = string.IsNullOrWhiteSpace(carCharger?.ChargeModeSelectId) ? null : carCharger.ChargeModeSelectId.Trim();

        if (!string.IsNullOrEmpty(carCharger?.ChargerCurrentSensorId))
        {
            _chargerCurrentSensor = new NumericSensorEntity(_ha, carCharger.ChargerCurrentSensorId);
        }
        else
        {
            _chargerCurrentSensor = null;
            _logger.LogWarning("Car charger current sensor not configured in device settings");
        }
    }

    /// <summary>The plugged-in sensor: the one in the settings, else the Hypervolt's own when Home Assistant has it, else null (nothing to read).</summary>
    internal string? PluggedEntityId =>
        _configuredPluggedId ?? (_ha.GetState(FallbackPluggedEntityId) != null ? FallbackPluggedEntityId : null);

    /// <summary>The charge-mode select: the one in the settings, else the Hypervolt's own when Home Assistant has it, else null.</summary>
    internal string? ModeEntityId =>
        _configuredModeId ?? (_ha.GetState(FallbackModeEntityId) != null ? FallbackModeEntityId : null);

    // IsPluggedIn, ChargeMode and IsSwitchOn read null while the charger has gone quiet: an offline Hypervolt keeps every entity at its last
    // value (2026-12-06), and their own timestamps prove nothing (a plug and a mode may not change for days). Null is "unknown" to
    // HappyHourService (no car energy counted in a forecast) and VppCarPause (no "off" sent to a charger that cannot hear it, and no pause
    // claimed on a switch that cannot be read back). CarSurplusMode's caller does NOT use these two while stale: it reads LastKnown* below,
    // since for it "unknown" meant "no car" and let a diverted export through on 2026-12-14.
    public bool? IsPluggedIn => IsStale ? null : LastKnownIsPluggedIn;

    public string? ChargeMode => IsStale ? null : LastKnownChargeMode;

    // These two ignore staleness on purpose: they are what Home Assistant still holds, which for a plug state and a mode (they may not change
    // for days) is the best answer there is. The export guard uses them, because "stale = unknown = no car" let a forced export drain 7 kWh
    // into a car on 2026-12-14 (gotcha 68). Anything else that acts on the charger itself (the VPP pause) keeps the stale-is-null reading above.
    public bool? LastKnownIsPluggedIn
    {
        get
        {
            string? id = PluggedEntityId;
            return id == null ? null : _ha.GetState(id)?.State switch
            {
                "on" => true,
                "off" => false,
                _ => null,
            };
        }
    }

    public string? LastKnownChargeMode
    {
        get
        {
            string? id = ModeEntityId;
            string? state = id == null ? null : _ha.GetState(id)?.State;
            return state is null or "unavailable" or "unknown" ? null : state;
        }
    }

    public string? SwitchEntityId =>
        _configuredSwitchId ?? (_ha.GetState(FallbackSwitchEntityId) != null ? FallbackSwitchEntityId : null);

    public bool? IsSwitchOn
    {
        get
        {
            string? id = SwitchEntityId;
            return id == null || IsStale ? null : _ha.GetState(id)?.State switch
            {
                "on" => true,
                "off" => false,
                _ => null,
            };
        }
    }

    public async Task<bool> SetSwitchAsync(bool on)
    {
        string? id = SwitchEntityId;
        if (id == null)
        {
            return false;
        }

        string service = on ? "turn_on" : "turn_off";
        if (_ha is IConfirmedServiceCaller caller)
        {
            return await caller.CallServiceConfirmedAsync("switch", service, ServiceTarget.FromEntity(id));
        }

        // Only without the retrying context (AddServiceCallRetries), where nothing can say whether it worked.
        _ha.CallService("switch", service, ServiceTarget.FromEntity(id));
        return true;
    }

    public string? LockEntityId =>
        _configuredLockId ?? (_ha.GetState(FallbackLockEntityId) != null ? FallbackLockEntityId : null);

    // Null while the charger has gone quiet, as IsSwitchOn is: a lock that cannot be read back is not one the app can claim.
    public bool? IsLocked
    {
        get
        {
            string? id = LockEntityId;
            return id == null || IsStale ? null : _ha.GetState(id)?.State switch
            {
                "on" or "locked" => true,
                "off" or "unlocked" => false,
                _ => null,
            };
        }
    }

    public async Task<bool> SetLockAsync(bool locked)
    {
        string? id = LockEntityId;
        if (id == null)
        {
            return false;
        }

        // The Hypervolt's lock is a switch (on is locked); a house that names a lock entity gets lock.lock / lock.unlock.
        bool isLockDomain = id.StartsWith("lock.", StringComparison.Ordinal);
        string domain = isLockDomain ? "lock" : "switch";
        string service = isLockDomain ? (locked ? "lock" : "unlock") : (locked ? "turn_on" : "turn_off");
        if (_ha is IConfirmedServiceCaller caller)
        {
            return await caller.CallServiceConfirmedAsync(domain, service, ServiceTarget.FromEntity(id));
        }

        // Only without the retrying context (AddServiceCallRetries), where nothing can say whether it worked.
        _ha.CallService(domain, service, ServiceTarget.FromEntity(id));
        return true;
    }

    public IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> PlannedDispatches() =>
        OctopusDispatches.ReadPlanned(_ha, _logger);

    public void OnChargerCurrentChanged(Func<ValueChange<double?, NumericSensorEntity>, Task> action)
    {
        _chargerCurrentCallback = action;
        SubscribeToChargerCurrent();
    }

    private void SubscribeToChargerCurrent()
    {
        if (_chargerCurrentCallback == null || _chargerCurrentSensor == null) return;

        NumericSensorEntity sensor = _chargerCurrentSensor;
        Func<ValueChange<double?, NumericSensorEntity>, Task> callback = _chargerCurrentCallback;
        IDisposable subscription = sensor.StateChanges().SubscribeAsync(async value =>
        {
            try
            {
                ValueChange<double?, NumericSensorEntity> valueChange = new(value.Old?.State, value.New?.State, sensor);
                await callback(valueChange);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in charger current change callback");
            }
        });
        _subscriptions.Add(subscription);
    }

    private async Task RebindEntitiesAsync()
    {
        await _rebindLock.WaitAsync();
        try
        {
            foreach (IDisposable subscription in _subscriptions)
            {
                subscription.Dispose();
            }
            _subscriptions = [];

            DeviceSettingsDto settings = await _settingsPersistence.GetSettingsAsync();
            BindEntities(settings);

            SubscribeToChargerCurrent();
        }
        finally
        {
            _rebindLock.Release();
        }
    }

    public async Task<IReadOnlyList<NumericHistoryEntry>> GetChargerCurrentHistoryEntriesAsync(DateTime from, DateTime to)
    {
        if (_chargerCurrentSensor == null) return [];

        return await _historyService.GetEntityNumericHistory(_chargerCurrentSensor.EntityId, from, to);
    }
}
