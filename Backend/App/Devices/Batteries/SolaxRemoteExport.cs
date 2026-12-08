using HomeAssistant.Services;
using NetDaemon.HassModel.Entities;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Devices.Batteries;

/// <summary>An export held to a chosen number of watts, on top of whatever mode the inverter is in.</summary>
public interface IRemoteExport
{
    /// <summary>The house has the remote control entities and the inverter is not locked.</summary>
    bool Available { get; }

    /// <summary><see cref="Available"/>, and it has not recently failed to take.</summary>
    bool CanExport(DateTimeOffset now);

    /// <summary>An export of the app's own is running, or a stop has not been seen to take: look again soon.</summary>
    bool NeedsAttention { get; }

    /// <summary>
    /// Called on each pass while the trim is on, and until a stop is seen to take. A number of watts starts the export at that rate
    /// or keeps it going; null stops what the app started, and, on the first call after a start, whatever an earlier run left on.
    /// </summary>
    Task UpdateAsync(int? watts);
}

/// <summary>
/// The SolaX Modbus integration's remote control, "mode 1", as a grid-control export (owner, 2026-12-08). Facts from its source
/// at 2026.01.2, the version installed (HOME-ASSISTANT.md gotcha 66):
/// <list type="bullet">
/// <item>A negative active power is export; the integration adds the house load and re-sends it on every poll (15 s) while its
/// "autorepeat" runs. With an autorepeat of 0 the command is cancelled at the next poll.</item>
/// <item>The values are held in Home Assistant until the trigger button is pressed, survive restarts, and are all sent.</item>
/// </list>
/// So each command is given <see cref="DurationSeconds"/> on the inverter and <see cref="AutorepeatSeconds"/> of autorepeat, and the
/// trigger is pressed again while the export is still wanted: if the app stops, Home Assistant stops the export within two minutes,
/// and if Home Assistant stops, the inverter does within half a minute. The inverter underneath must be in self-use, so that is what it
/// falls back to. Nothing here goes through the command retry layer: a press repeated later could start an export nobody wants.
/// </summary>
public sealed class SolaxRemoteExport : IRemoteExport
{
    // Mode 1. The "mode_8_9" select offers the same option names with the opposite sign, so these must not be swapped for them.
    internal const string ModeSelect = "select.solax_inverter_remotecontrol_power_control_mode_1";
    internal const string SetTypeSelect = "select.solax_inverter_remotecontrol_set_type_mode_1_9";
    internal const string ActivePowerNumber = "number.solax_inverter_remotecontrol_active_power_mode_1";
    internal const string ReactivePowerNumber = "number.solax_inverter_remotecontrol_reactive_power_mode_1";
    internal const string DurationNumber = "number.solax_inverter_remotecontrol_duration_mode_1_8";
    internal const string AutorepeatNumber = "number.solax_inverter_remotecontrol_autorepeat_duration_mode_1_9";
    internal const string TimeoutNumber = "number.solax_inverter_remotecontrol_timeout_mode_1_9";
    internal const string TriggerButton = "button.solax_inverter_remotecontrol_trigger_mode_1_7";
    internal const string PowerControlSensor = "sensor.solax_inverter_modbus_power_control";
    internal const string AutorepeatRemainingSensor = "sensor.solax_inverter_remotecontrol_autorepeat_remaining";

    /// <summary>The grid meter: positive is export.</summary>
    internal const string MeasuredPowerSensor = "sensor.solax_inverter_measured_power";

    internal const string GridControl = "Enabled Grid Control";
    internal const string Disabled = "Disabled";

    internal const int DurationSeconds = 30;
    internal const int AutorepeatSeconds = 120;

    /// <summary>The trigger is not pressed again sooner than this while nothing changes.</summary>
    internal static readonly TimeSpan PressAgainAfter = TimeSpan.FromSeconds(25);

    /// <summary>How long after a start before the readings are judged: the write, then a poll or two.</summary>
    internal static readonly TimeSpan JudgeAfter = TimeSpan.FromSeconds(45);

    private static readonly TimeSpan BetweenLooks = TimeSpan.FromSeconds(15);

    /// <summary>How long an export that did not take is not tried again: the full-limit export is used instead.</summary>
    internal static readonly TimeSpan FailedFor = TimeSpan.FromMinutes(30);

    private static readonly TimeSpan SlowStopRetry = TimeSpan.FromMinutes(5);

    private readonly IHaContext _ha;
    private readonly TimeProvider _time;
    private readonly ILogger<SolaxRemoteExport> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationToken _stopping;

    private int? _watts;
    private DateTimeOffset _startedAt;
    private DateTimeOffset _pressedAt;
    private DateTimeOffset _lookedAt;
    private int _badLooks;
    private int _badSends;
    private DateTimeOffset _failedUntil = DateTimeOffset.MinValue;
    private DateTimeOffset? _stopSentAt;
    private int _stopTries;

    // Whether the stop under way is of an export this run made: that one is pursued until it takes.
    private bool _stoppingOwn;
    private bool _startupChecked;

    public SolaxRemoteExport(IHaContext ha, TimeProvider time, IGracefulShutdownService shutdown, ILogger<SolaxRemoteExport> logger)
    {
        _ha = ha;
        _time = time;
        _logger = logger;
        _stopping = shutdown.ShutdownToken;

        // Stopping or restarting for an update: end the export now rather than leave it to run out.
        _stopping.Register(() =>
        {
            if (_watts != null)
            {
                _ = UpdateAsync(null);
            }
        });
    }

    public bool Available =>
        Readable(ModeSelect) && Readable(SetTypeSelect) && Readable(ActivePowerNumber) && Readable(ReactivePowerNumber)
        && Readable(DurationNumber) && Readable(AutorepeatNumber) && Readable(TimeoutNumber) && Readable(PowerControlSensor)
        && _ha.GetState(TriggerButton) is { } button && button.State != "unavailable"
        && Offers(ModeSelect, GridControl)
        && _ha.GetState(SolaxInverter.LockStateEntityId)?.State != "Locked";

    public bool CanExport(DateTimeOffset now) => now >= _failedUntil && Available;

    public bool NeedsAttention => _watts != null || _stopSentAt != null;

    public async Task UpdateAsync(int? watts)
    {
        await _gate.WaitAsync();
        try
        {
            DateTimeOffset now = _time.GetUtcNow();
            if (watts is { } wanted && !_stopping.IsCancellationRequested && CanExport(now))
            {
                _startupChecked = true;
                await ExportAsync(wanted, now);
                return;
            }

            await StopOrConfirmAsync(now);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error handling the inverter's remote control");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ExportAsync(int watts, DateTimeOffset now)
    {
        bool starting = _watts == null;
        if (!starting && _watts == watts && now - _startedAt >= JudgeAfter && now - _lookedAt >= BetweenLooks)
        {
            _lookedAt = now;
            _badLooks = Taking(watts) ? 0 : _badLooks + 1;
            if (_badLooks >= 2)
            {
                _logger.LogWarning(
                    "The inverter did not take the {Watts} W export by remote control (power control reads {Mode}, the grid meter {Grid} W): stopping it and exporting at the full limit for {Minutes} minutes",
                    watts, _ha.GetState(PowerControlSensor)?.State, Number(MeasuredPowerSensor), FailedFor.TotalMinutes);
                _failedUntil = now + FailedFor;
                await StopOrConfirmAsync(now);
                return;
            }
        }

        if (!starting && _watts == watts && now - _pressedAt < PressAgainAfter)
        {
            return;
        }

        // Marked as running before anything is sent, so that a half-sent command is still stopped.
        if (starting || _watts != watts)
        {
            _watts = watts;
            _startedAt = now;
            _lookedAt = DateTimeOffset.MinValue;
            _badLooks = 0;
        }

        _stopSentAt = null;
        _stopTries = 0;

        bool sent = await SelectAsync(ModeSelect, GridControl)
            && await SelectAsync(SetTypeSelect, "Set")
            && await SetAsync(ActivePowerNumber, -watts)
            && await SetAsync(ReactivePowerNumber, 0)
            && await SetAsync(DurationNumber, DurationSeconds)
            && await SetAsync(AutorepeatNumber, AutorepeatSeconds)
            && await SetAsync(TimeoutNumber, 0)
            && await CallAsync("button", "press", TriggerButton, null);

        if (sent)
        {
            _badSends = 0;
            _pressedAt = now;
            if (starting)
            {
                _logger.LogInformation("Exporting {Watts} W by remote control", watts);
            }

            return;
        }

        _badSends++;
        _logger.LogWarning("Home Assistant did not accept the remote control export of {Watts} W (try {Try})", watts, _badSends);
        if (_badSends >= 3)
        {
            _badSends = 0;
            _failedUntil = now + FailedFor;
            await StopOrConfirmAsync(now);
        }
    }

    /// <summary>Grid control is written to the inverter as power control, and the meter should show most of what was asked for.</summary>
    private bool Taking(int watts) =>
        _ha.GetState(PowerControlSensor)?.State is { } mode && mode != Disabled
        && (Number(MeasuredPowerSensor) is not { } grid || grid >= watts / 2.0);

    private async Task StopOrConfirmAsync(DateTimeOffset now)
    {
        if (_watts != null)
        {
            _logger.LogInformation("Stopping the remote control export");
            _stoppingOwn = true;
            await SendStopAsync(now);
            return;
        }

        if (_stopSentAt is { } sentAt)
        {
            if (now - sentAt >= BetweenLooks && Stopped())
            {
                _logger.LogInformation("The inverter's remote control is off");
                _stopSentAt = null;
                _stopTries = 0;
            }
            else if (!_stoppingOwn && _stopTries >= 3 && now - sentAt >= JudgeAfter)
            {
                // Not an export this run made, and it will not go: say so and leave it, rather than press for ever.
                _logger.LogError("The inverter's remote control could not be switched off (power control {Mode}): check it in Home Assistant",
                    _ha.GetState(PowerControlSensor)?.State);
                _stopSentAt = null;
                _stopTries = 0;
            }
            else if (now - sentAt >= (_stopTries < 3 ? JudgeAfter : SlowStopRetry))
            {
                _logger.LogWarning("The inverter's remote control still reads on (power control {Mode}, autorepeat {Remaining} s): stopping it again",
                    _ha.GetState(PowerControlSensor)?.State, Number(AutorepeatRemainingSensor));
                await SendStopAsync(now);
            }

            return;
        }

        if (_startupChecked || !Readable(PowerControlSensor) || !Readable(ModeSelect))
        {
            return;
        }

        _startupChecked = true;
        if (!Stopped() || _ha.GetState(ModeSelect)?.State != Disabled)
        {
            _logger.LogWarning("The inverter's remote control was left on: switching it off");
            _stoppingOwn = false;
            await SendStopAsync(now);
        }
    }

    private async Task SendStopAsync(DateTimeOffset now)
    {
        // The press sends whatever the select holds, so it is only made once the select has taken "Disabled".
        bool selected = await SelectAsync(ModeSelect, Disabled);
        if (selected)
        {
            await SetAsync(AutorepeatNumber, 0);
            await CallAsync("button", "press", TriggerButton, null);
        }

        _watts = null;
        _stopSentAt = now;
        _stopTries++;
    }

    private bool Stopped() =>
        _ha.GetState(PowerControlSensor)?.State == Disabled && Number(AutorepeatRemainingSensor) is not > 0;

    private bool Readable(string entityId) => _ha.GetState(entityId)?.State is { } state && state is not ("unavailable" or "unknown");

    private bool Offers(string entityId, string option) =>
        _ha.GetState(entityId)?.AttributesJson is { ValueKind: JsonValueKind.Object } attributes
        && attributes.TryGetProperty("options", out JsonElement options) && options.ValueKind == JsonValueKind.Array
        && options.EnumerateArray().Any(o => o.GetString() == option);

    private double? Number(string entityId) =>
        double.TryParse(_ha.GetState(entityId)?.State, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : null;

    private Task<bool> SelectAsync(string entityId, string option) =>
        _ha.GetState(entityId)?.State == option
            ? Task.FromResult(true)
            : CallAsync("select", "select_option", entityId, new { option });

    private Task<bool> SetAsync(string entityId, int value) =>
        Number(entityId) is { } current && Math.Abs(current - value) < 0.5
            ? Task.FromResult(true)
            : CallAsync("number", "set_value", entityId, new { value });

    private async Task<bool> CallAsync(string domain, string service, string entityId, object? data)
    {
        if (_ha is IConfirmedServiceCaller caller)
        {
            return await caller.CallServiceConfirmedAsync(domain, service, ServiceTarget.FromEntity(entityId), data);
        }

        _ha.CallService(domain, service, ServiceTarget.FromEntity(entityId), data);
        return true;
    }
}
