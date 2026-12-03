using HomeAssistant.Devices.Meters;
using HomeAssistant.Services.Energy.Auto;
using NetDaemon.HassModel.Entities;
using HomeAssistant.Services;
using HomeAssistant.Shared;
using HomeAssistantGenerated;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Devices.CarChargers;

internal class HypervoltPro3 : ICarCharger, ICarChargerControl
{
    private readonly IHaContext _ha;
    private readonly HistoryService _historyService;
    private readonly IDeviceSettingsPersistenceService _settingsPersistence;
    private readonly ILogger<HypervoltPro3> _logger;

    /// <summary>The owner's charging switch, used when the settings name none and Home Assistant has it.</summary>
    internal const string FallbackSwitchEntityId = "switch.hypervolt_charging";

    private string? _configuredSwitchId;
    private NumericSensorEntity? _chargerCurrentSensor;
    private Func<ValueChange<double?, NumericSensorEntity>, Task>? _chargerCurrentCallback;
    private List<IDisposable> _subscriptions = [];
    private readonly SemaphoreSlim _rebindLock = new(1, 1);

    public double? ChargerCurrent => _chargerCurrentSensor?.State;

    public HypervoltPro3(IHaContext ha, HistoryService historyService, IDeviceSettingsPersistenceService settingsPersistence, ILogger<HypervoltPro3> logger)
    {
        _ha = ha;
        _historyService = historyService;
        _settingsPersistence = settingsPersistence;
        _logger = logger;

        BindEntities(settingsPersistence.GetSettingsAsync().GetAwaiter().GetResult());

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

    private void BindEntities(DeviceSettingsDto settings)
    {
        CarChargerSettingsDto? carCharger = settings.CarCharger;
        _configuredSwitchId = string.IsNullOrWhiteSpace(carCharger?.ChargerSwitchId) ? null : carCharger.ChargerSwitchId.Trim();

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

    public string? SwitchEntityId =>
        _configuredSwitchId ?? (_ha.GetState(FallbackSwitchEntityId) != null ? FallbackSwitchEntityId : null);

    public bool? IsSwitchOn
    {
        get
        {
            string? id = SwitchEntityId;
            return id == null ? null : _ha.GetState(id)?.State switch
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
