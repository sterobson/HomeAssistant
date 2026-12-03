using HomeAssistant.Devices.CarChargers;
using HomeAssistant.Services;
using HomeAssistant.Shared;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Energy.Vpp;

/// <summary>
/// What the app did to the car charger for an export event, kept in the cache folder so it survives a restart (owner, 2026-12-03). Its
/// existence is the proof that the app paused the charger itself: only then does the app put it back.
/// </summary>
public sealed class CarPauseRecord
{
    public DateTimeOffset EventStart { get; set; }

    public DateTimeOffset EventEnd { get; set; }

    /// <summary>The switch that was turned off, so it is the one turned on again even if the setting has changed since.</summary>
    public string EntityId { get; set; } = string.Empty;

    public DateTimeOffset PausedAt { get; set; }

    /// <summary>When the app last sent the switch a command: nothing is judged from the switch until a grace period after it.</summary>
    public DateTimeOffset LastCommandAt { get; set; }

    /// <summary>
    /// An Octopus dispatch covered the moment it was paused, so the charge was Octopus's. When the dispatch is over by the end of the event
    /// the charger is left off (it is what the Hypervolt does itself between dispatches), because switching it on would start a charge at the
    /// day rate that nothing stops. A charge that was not Octopus's (the owner's, in the Hypervolt app) is put back.
    /// </summary>
    public bool InDispatch { get; set; }

    /// <summary>How many times the app turned it off again after it was switched back on during the event.</summary>
    public int Reasserts { get; set; }

    /// <summary>The charger was switched on again after the one re-assert: the app leaves it alone for the rest of the event.</summary>
    public bool GaveUp { get; set; }

    /// <summary>How many times the app has sent "on" to put it back.</summary>
    public int ResumeAttempts { get; set; }
}

public enum CarPauseKind
{
    Nothing,
    /// <summary>Turn the charger off for the event.</summary>
    Pause,
    /// <summary>It was switched back on during the event: turn it off once more.</summary>
    Reassert,
    /// <summary>Stop trying for this event: it was switched back on again.</summary>
    GiveUp,
    /// <summary>Turn the charger back on.</summary>
    Resume,
    /// <summary>Forget the pause without sending anything (the charger is already on, or is better left off).</summary>
    Release,
}

public sealed record CarPauseStep(CarPauseKind Kind, string Reason, TimeSpan? CheckAgainIn = null);

/// <param name="Event">The export event running now, per the battery plan (Discharge); null when none is.</param>
/// <param name="BoostStopsExport">A battery boost (hold, charge or "don't export") is in force: the event does not export, so pausing the car would gain nothing.</param>
/// <param name="BatteryHasEnergy">The battery is above the event's floor, so there is something to export.</param>
/// <param name="CarCharging">The charger is delivering current.</param>
/// <param name="DispatchCoversNow">An Octopus dispatch covers this moment.</param>
public sealed record CarPauseFacts(DateTimeOffset Now, bool Enabled, bool HasSwitch, bool? SwitchOn, VppEvent? Event, bool BoostStopsExport,
    bool BatteryHasEnergy, bool CarCharging, bool DispatchCoversNow);

/// <summary>
/// Pausing the car's charging for a VPP export event (owner, 2026-12-03). An Octopus dispatch (12:30-16:00 on 2026-12-03) covered a whole
/// 15:00-16:00 event: the car took 6.3 kW of the inverter's 8, so about 50p reached the grid instead of about £4.10. The app turns the
/// charger's switch off for the event and back on after, and puts it back only if it paused it itself. Pure, so every rule is a test.
/// </summary>
public static class VppCarPause
{
    /// <summary>How long after a command the switch is left to settle before it is judged. The Hypervolt answers through the cloud.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(30);

    /// <summary>How many times the app turns the charger off again after it was switched back on. It cannot tell a person (the Hypervolt app) from Octopus's smart control, so once, then it leaves it.</summary>
    public const int MaxReasserts = 1;

    /// <summary>How many times it sends "on" to put the charger back before it gives up and says so.</summary>
    public const int MaxResumeAttempts = 3;

    /// <summary>A charger the app cannot read for this long after the event is released: nothing is sent blind.</summary>
    public static readonly TimeSpan GiveUpReadingAfter = TimeSpan.FromMinutes(30);

    public static CarPauseStep Decide(CarPauseFacts f, CarPauseRecord? record)
    {
        bool wants = f.Enabled && f.HasSwitch && f.Event != null && !f.BoostStopsExport;

        if (record != null)
        {
            bool sameEvent = f.Event != null && f.Event.Start == record.EventStart;
            if (!wants || !sameEvent || f.Now >= record.EventEnd)
            {
                return DecideResume(f, record);
            }

            // During the event, with the charger paused by us.
            if (f.SwitchOn != true || record.GaveUp)
            {
                return Nothing("The car's charging stays paused for the event");
            }

            TimeSpan sinceCommand = f.Now - record.LastCommandAt;
            if (sinceCommand < Settle)
            {
                return new CarPauseStep(CarPauseKind.Nothing, "Waiting to see whether the charger took the last command", Settle - sinceCommand);
            }

            if (record.Reasserts < MaxReasserts)
            {
                return new CarPauseStep(CarPauseKind.Reassert,
                    "The car charger was switched back on during the event (Octopus's smart control or a person; they look the same): pausing it once more", Settle);
            }

            return new CarPauseStep(CarPauseKind.GiveUp, "The car charger was switched on again after one re-assert: leaving it alone for the rest of the event");
        }

        if (!wants)
        {
            return Nothing(f.Event == null ? "No VPP export event is running" : "The car pause does not apply");
        }

        if (f.SwitchOn != true)
        {
            // Off, or unreadable: not ours to touch, and nothing to stop.
            return Nothing("The car charger is not on");
        }

        if (!f.BatteryHasEnergy)
        {
            return Nothing("The battery has nothing above its floor to export, so the car keeps charging");
        }

        if (!f.CarCharging && !f.DispatchCoversNow)
        {
            return Nothing("The car is not charging and no Octopus dispatch covers the event");
        }

        return new CarPauseStep(CarPauseKind.Pause, "Pausing the car's charging for the VPP export event so the battery's export reaches the grid", Settle);
    }

    private static CarPauseStep DecideResume(CarPauseFacts f, CarPauseRecord record)
    {
        string why = !f.Enabled ? "the car pause was switched off"
            : f.BoostStopsExport && f.Event != null ? "a battery boost stops the event exporting"
            : "the VPP export event is over";

        if (f.SwitchOn == true)
        {
            return new CarPauseStep(CarPauseKind.Release, $"The car charger is on again ({why}): nothing to turn on");
        }

        if (f.SwitchOn == null)
        {
            return f.Now - record.EventEnd > GiveUpReadingAfter
                ? new CarPauseStep(CarPauseKind.Release, $"The car charger cannot be read ({why}): not sending anything blind, leaving it as it is")
                : new CarPauseStep(CarPauseKind.Nothing, "The car charger cannot be read yet: not putting it back blind", TimeSpan.FromMinutes(1));
        }

        // The switch is off. Is a charge wanted?
        bool chargeWanted = f.DispatchCoversNow || !record.InDispatch;
        if (!chargeWanted)
        {
            return new CarPauseStep(CarPauseKind.Release,
                $"No Octopus dispatch covers now ({why}): leaving the car charger off, as it is between dispatches; Octopus switches it on for the next");
        }

        TimeSpan since = f.Now - record.LastCommandAt;
        if (since < Settle)
        {
            return new CarPauseStep(CarPauseKind.Nothing, "Waiting to see whether the charger took the last command", Settle - since);
        }

        if (record.ResumeAttempts >= MaxResumeAttempts)
        {
            return new CarPauseStep(CarPauseKind.Release, $"The car charger would not switch back on after {record.ResumeAttempts} tries ({why}): it needs switching on by hand");
        }

        return new CarPauseStep(CarPauseKind.Resume, $"Putting the car's charging back ({why})", Settle);
    }

    private static CarPauseStep Nothing(string reason) => new(CarPauseKind.Nothing, reason);
}

/// <summary>What <see cref="ICarChargerVppPause.EvaluateAsync"/> decided, and the command it sent (not awaited by the battery pass).</summary>
/// <param name="Note">A sentence for the battery decision while the car is paused for the event, else null.</param>
/// <param name="CheckAgainIn">When to look again (a command was just sent, or the switch could not be read).</param>
/// <param name="Command">The switch command in flight, or a completed task when none was needed. Tests await it; the controller does not.</param>
public sealed record CarPauseOutcome(CarPauseStep Step, string? Note, TimeSpan? CheckAgainIn, Task Command)
{
    public static CarPauseOutcome Idle { get; } = new(new CarPauseStep(CarPauseKind.Nothing, "Not applicable"), null, null, Task.CompletedTask);
}

public interface ICarChargerVppPause
{
    /// <summary>The pause is switched on in the settings and the house has a charger switch: the plan then treats event slots as car-free.</summary>
    Task<bool> IsActiveAsync();

    /// <summary>
    /// Looks at the event, the battery, the car and the switch, decides and sends any command without waiting for it to land. Cheap: the
    /// battery pass awaits only the decision. Must run on every pass, so a pause is always lifted.
    /// </summary>
    Task<CarPauseOutcome> EvaluateAsync(VppPlan plan, bool batteryHasEnergy, bool carCharging, bool boostStopsExport);
}

/// <summary>Runs <see cref="VppCarPause"/> against the charger and keeps its record in the cache folder.</summary>
public sealed class CarChargerVppPause : ICarChargerVppPause
{
    internal const string FileName = "car-pause.json";

    private static readonly JsonSerializerOptions _json = new() { WriteIndented = true };

    private readonly ICarChargerControl _charger;
    private readonly IDeviceSettingsPersistenceService _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<CarChargerVppPause> _logger;
    private readonly string? _path;
    private readonly object _lock = new();
    private CarPauseRecord? _record;
    private DateTimeOffset _failedAt = DateTimeOffset.MinValue;
    private string? _lastReasonLogged;

    public CarChargerVppPause(ICarChargerControl charger, IDeviceSettingsPersistenceService settings, TimeProvider time, ILogger<CarChargerVppPause> logger)
        : this(charger, settings, time, logger, Path.Combine(LocalStorageFolder.Resolve(), FileName))
    {
    }

    /// <summary>For tests: <paramref name="path"/> null keeps nothing on disk.</summary>
    internal CarChargerVppPause(ICarChargerControl charger, IDeviceSettingsPersistenceService settings, TimeProvider time, ILogger<CarChargerVppPause> logger,
        string? path)
    {
        _charger = charger;
        _settings = settings;
        _time = time;
        _logger = logger;
        _path = path;
        _record = Load();
    }

    /// <summary>The record, for tests and the status of the pause.</summary>
    internal CarPauseRecord? Record
    {
        get
        {
            lock (_lock)
            {
                return _record;
            }
        }
    }

    public async Task<bool> IsActiveAsync() => await IsEnabledAsync() && _charger.SwitchEntityId != null;

    private async Task<bool> IsEnabledAsync()
    {
        try
        {
            DeviceSettingsDto settings = await _settings.GetSettingsAsync();
            return settings.CarCharger?.PauseForVpp ?? true;
        }
        catch (Exception ex)
        {
            // Unreadable settings: the default, on. A pause that is already in place is lifted by its own rules whatever this says.
            _logger.LogDebug(ex, "Could not read the car pause setting; taking it as on");
            return true;
        }
    }

    public async Task<CarPauseOutcome> EvaluateAsync(VppPlan plan, bool batteryHasEnergy, bool carCharging, bool boostStopsExport)
    {
        bool enabled = await IsEnabledAsync();
        DateTimeOffset now = _time.GetUtcNow();
        VppEvent? running = plan.Action == VppPlanAction.Discharge ? plan.Event : null;
        string? entity = _charger.SwitchEntityId;

        CarPauseRecord? record;
        lock (_lock)
        {
            record = _record;
        }

        // With nothing paused and nothing to pause for, there is nothing to read.
        if (record == null && running == null)
        {
            return CarPauseOutcome.Idle;
        }

        bool? switchOn = _charger.IsSwitchOn;
        bool dispatchCovers = false;
        if (running != null || record != null)
        {
            dispatchCovers = _charger.PlannedDispatches().Any(d => d.Start <= now && now < d.End);
        }

        CarPauseFacts facts = new(now, enabled, entity != null, switchOn, running, boostStopsExport, batteryHasEnergy, carCharging, dispatchCovers);

        CarPauseStep step;
        Task command = Task.CompletedTask;
        string? note = null;
        lock (_lock)
        {
            record = _record;
            if (record == null && now - _failedAt < VppCarPause.Settle)
            {
                return CarPauseOutcome.Idle;
            }

            step = VppCarPause.Decide(facts, record);
            switch (step.Kind)
            {
                case CarPauseKind.Pause:
                    record = new CarPauseRecord
                    {
                        EventStart = running!.Start,
                        EventEnd = running.End,
                        EntityId = entity!,
                        PausedAt = now,
                        LastCommandAt = now,
                        InDispatch = dispatchCovers,
                    };
                    _record = record;
                    Save();
                    _logger.LogInformation("{Reason}: {Entity} off until {End:HH:mm}{Dispatch}", step.Reason, entity, running.End,
                        dispatchCovers ? " (an Octopus dispatch covers it)" : " (the car is charging outside any dispatch)");
                    command = SendAsync(record.EntityId, false, "pausing the car for the VPP export event", rollBackOnFailure: record);
                    break;

                case CarPauseKind.Reassert:
                    record!.Reasserts++;
                    record.LastCommandAt = now;
                    Save();
                    _logger.LogWarning("{Reason} ({Entity})", step.Reason, record.EntityId);
                    command = SendAsync(record.EntityId, false, "pausing the car again", rollBackOnFailure: null);
                    break;

                case CarPauseKind.GiveUp:
                    record!.GaveUp = true;
                    Save();
                    _logger.LogWarning("{Reason}", step.Reason);
                    break;

                case CarPauseKind.Resume:
                    record!.ResumeAttempts++;
                    record.LastCommandAt = now;
                    Save();
                    _logger.LogInformation("{Reason}: {Entity} on (try {Try})", step.Reason, record.EntityId, record.ResumeAttempts);
                    command = SendAsync(record.EntityId, true, "putting the car's charging back", rollBackOnFailure: null);
                    break;

                case CarPauseKind.Release:
                    _logger.Log(step.Reason.Contains("would not switch back on") ? LogLevel.Error : LogLevel.Information, "{Reason}", step.Reason);
                    _record = null;
                    Save();
                    break;

                default:
                    if (step.Reason != _lastReasonLogged && record != null)
                    {
                        _lastReasonLogged = step.Reason;
                        _logger.LogDebug("{Reason}", step.Reason);
                    }

                    break;
            }

            if (_record != null && !_record.GaveUp && _record.EventStart == running?.Start && step.Kind != CarPauseKind.Release)
            {
                note = "the car's charging is paused for the event";
            }
        }

        return new CarPauseOutcome(step, note, step.CheckAgainIn, command);
    }

    private async Task SendAsync(string entityId, bool on, string what, CarPauseRecord? rollBackOnFailure)
    {
        bool ok;
        try
        {
            ok = await _charger.SetSwitchAsync(on);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error {What} ({Entity})", what, entityId);
            ok = false;
        }

        if (ok)
        {
            return;
        }

        _logger.LogWarning("Home Assistant did not accept the command for {What} ({Entity})", what, entityId);
        if (rollBackOnFailure != null)
        {
            // The first command did not go, so nothing was paused: forget it rather than "put back" a charger that never stopped, and
            // do not try again for a little (the next pass would otherwise send it every few seconds).
            lock (_lock)
            {
                if (ReferenceEquals(_record, rollBackOnFailure))
                {
                    _record = null;
                    _failedAt = _time.GetUtcNow();
                    Save();
                }
            }
        }
    }

    private CarPauseRecord? Load()
    {
        if (_path == null || !File.Exists(_path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<CarPauseRecord>(File.ReadAllText(_path), _json);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read {Path}; assuming the app has not paused the car charger", _path);
            return null;
        }
    }

    private void Save()
    {
        if (_path == null)
        {
            return;
        }

        try
        {
            if (_record == null)
            {
                if (File.Exists(_path))
                {
                    File.Delete(_path);
                }

                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(_record, _json));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save {Path}", _path);
        }
    }
}
