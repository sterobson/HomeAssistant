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
    /// <summary>What the app paused the charger for. Records written before Power Downs were paused for read as a VPP event (the default).</summary>
    public CarPauseSource Source { get; set; }

    /// <summary>The start of the window the pause is for: a VPP export event, or a joined Power Down (the name predates the second).</summary>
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
    /// <summary>The charger is still off from our pause and another window wants it off straight away (a Power Down after a VPP event, or the reverse): keep it paused, under the new window, and send nothing.</summary>
    Extend,
}

/// <summary>What the app pauses the car charger for. One record and one owner of the switch serve both, so they can never fight over it.</summary>
public enum CarPauseSource
{
    /// <summary>A VPP export event: the car would take the battery's export (owner, 2026-12-03).</summary>
    VppEvent = 0,

    /// <summary>A joined Octopus Power Down: any charging counts against the session, and in a surplus mode the top-up export would start the car (owner, 2026-12-15).</summary>
    PowerDown = 1,
}

/// <summary>A stretch of time the car charger should be off, and why.</summary>
public sealed record CarPauseWindow(CarPauseSource Source, DateTimeOffset Start, DateTimeOffset End);

public sealed record CarPauseStep(CarPauseKind Kind, string Reason, TimeSpan? CheckAgainIn = null);

/// <param name="Enabled">The pause is switched on in the settings for what it is (or would be) for.</param>
/// <param name="Window">The VPP export event running now, per the battery plan (Discharge), else the joined Power Down running now; null when neither is.</param>
/// <param name="BoostStopsExport">A battery boost (hold, charge or "don't export") is in force: a VPP event does not export, so pausing the car would gain nothing. Not asked of a Power Down.</param>
/// <param name="BatteryHasEnergy">The battery is above the event's floor, so there is something to export. Not asked of a Power Down.</param>
/// <param name="CarCharging">The charger is delivering current.</param>
/// <param name="DispatchCoversNow">An Octopus dispatch covers this moment.</param>
/// <param name="CarPluggedIn">The car is plugged in (what a Power Down pause needs: it pauses a car that is not drawing yet, since in a surplus mode the top-up export would start it).</param>
public sealed record CarPauseFacts(DateTimeOffset Now, bool Enabled, bool HasSwitch, bool? SwitchOn, CarPauseWindow? Window, bool BoostStopsExport,
    bool BatteryHasEnergy, bool CarCharging, bool DispatchCoversNow, bool CarPluggedIn = false);

/// <summary>
/// Pausing the car's charging for a VPP export event (owner, 2026-12-03). An Octopus dispatch (12:30-16:00 on 2026-12-03) covered a whole
/// 15:00-16:00 event: the car took 6.3 kW of the inverter's 8, so about 50p reached the grid instead of about £4.10. The app turns the
/// charger's switch off for the event and back on after, and puts it back only if it paused it itself. Pure, so every rule is a test.
/// Since 2026-12-15 the same record and rules pause the charger for a joined Octopus Power Down too (a car charging in a session ruins it,
/// and in Super Eco the top-up export would start it).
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
        bool boostBlocks = f.BoostStopsExport && f.Window?.Source == CarPauseSource.VppEvent;
        bool wants = f.Enabled && f.HasSwitch && f.Window != null && !boostBlocks;

        if (record != null)
        {
            bool sameWindow = f.Window != null && f.Window.Source == record.Source && f.Window.Start == record.EventStart;
            if (wants && !sameWindow && f.SwitchOn == false)
            {
                return new CarPauseStep(CarPauseKind.Extend,
                    $"The car charger stays paused: {Label(f.Window!.Source)} follows {Label(record.Source)} straight away");
            }

            if (!wants || !sameWindow || f.Now >= record.EventEnd)
            {
                return DecideResume(f, record);
            }

            // During the window, with the charger paused by us.
            if (f.SwitchOn != true || record.GaveUp)
            {
                return Nothing($"The car's charging stays paused for {Label(record.Source)}");
            }

            TimeSpan sinceCommand = f.Now - record.LastCommandAt;
            if (sinceCommand < Settle)
            {
                return new CarPauseStep(CarPauseKind.Nothing, "Waiting to see whether the charger took the last command", Settle - sinceCommand);
            }

            if (record.Reasserts < MaxReasserts)
            {
                return new CarPauseStep(CarPauseKind.Reassert,
                    $"The car charger was switched back on during {Label(record.Source, "the event")} (Octopus's smart control or a person; they look the same): pausing it once more", Settle);
            }

            return new CarPauseStep(CarPauseKind.GiveUp,
                $"The car charger was switched on again after one re-assert: leaving it alone for the rest of {Label(record.Source, "the event")}");
        }

        if (!wants)
        {
            return Nothing(f.Window == null ? "No VPP export event or joined Power Down is running" : "The car pause does not apply");
        }

        if (f.SwitchOn != true)
        {
            // Off, or unreadable: not ours to touch, and nothing to stop.
            return Nothing("The car charger is not on");
        }

        if (f.Window!.Source == CarPauseSource.PowerDown)
        {
            // Paused whether or not it is drawing current (owner, 2026-12-15): a car charging in a session ruins it, and a Super Eco charger
            // would start from the top-up export. Not paused when there is no car to pause.
            return f.CarPluggedIn || f.CarCharging
                ? new CarPauseStep(CarPauseKind.Pause, "Pausing the car's charging for the Power Down so it does not count against the session", Settle)
                : Nothing("The car is not plugged in, so there is nothing to pause for the Power Down");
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

    /// <summary>What the pause is for, as a phrase: "the VPP export event" or "the Power Down". <paramref name="vppWording"/> replaces the first where older, shorter wording is kept.</summary>
    private static string Label(CarPauseSource source, string? vppWording = null) =>
        source == CarPauseSource.PowerDown ? "the Power Down" : vppWording ?? "the VPP export event";

    private static CarPauseStep DecideResume(CarPauseFacts f, CarPauseRecord record)
    {
        string why = !f.Enabled ? "the car pause was switched off"
            : f.BoostStopsExport && f.Window?.Source == CarPauseSource.VppEvent && record.Source == CarPauseSource.VppEvent ? "a battery boost stops the event exporting"
            : $"{Label(record.Source)} is over";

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
/// <param name="Note">A sentence for the battery decision while the car is paused for the event or Power Down, else null.</param>
/// <param name="CheckAgainIn">When to look again (a command was just sent, or the switch could not be read).</param>
/// <param name="Command">The switch command in flight, or a completed task when none was needed. Tests await it; the controller does not.</param>
public sealed record CarPauseOutcome(CarPauseStep Step, string? Note, TimeSpan? CheckAgainIn, Task Command)
{
    public static CarPauseOutcome Idle { get; } = new(new CarPauseStep(CarPauseKind.Nothing, "Not applicable"), null, null, Task.CompletedTask);
}

public interface ICarChargerVppPause
{
    /// <summary>The VPP pause is switched on in the settings and the house has a charger switch: the plan then treats event slots as car-free.</summary>
    Task<bool> IsActiveAsync();

    /// <summary>
    /// True when the app itself has paused the charger for a window that is still running and the switch reads off, <see cref="VppCarPause.Settle"/>
    /// after the command, so the charger is known not to be taking anything. While it is, a forced export cannot go into the car, so the
    /// "plugged in on a surplus mode" rule that holds exports back does not apply (2026-12-15). A charger that is off for any other reason does
    /// not count: only the app's own pause is proven.
    /// </summary>
    bool IsPauseConfirmed(DateTimeOffset now);

    /// <summary>
    /// Looks at the event, the battery, the car and the switch, decides and sends any command without waiting for it to land. Cheap: the
    /// battery pass awaits only the decision. Must run on every pass, so a pause is always lifted.
    /// </summary>
    /// <param name="powerDown">The joined Power Down running now (a VPP export event, if there is one, comes first); null when none is.</param>
    /// <param name="carPluggedIn">The car is plugged in, which is what pauses it for a Power Down.</param>
    Task<CarPauseOutcome> EvaluateAsync(VppPlan plan, bool batteryHasEnergy, bool carCharging, bool boostStopsExport,
        CarPauseWindow? powerDown = null, bool carPluggedIn = false);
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

    public async Task<bool> IsActiveAsync() => (await IsEnabledAsync(CarPauseSource.VppEvent)) && _charger.SwitchEntityId != null;

    public bool IsPauseConfirmed(DateTimeOffset now)
    {
        lock (_lock)
        {
            return _record is { GaveUp: false } record && now < record.EventEnd && _charger.IsSwitchOn == false
                && now - record.LastCommandAt >= VppCarPause.Settle;
        }
    }

    private async Task<bool> IsEnabledAsync(CarPauseSource source)
    {
        try
        {
            DeviceSettingsDto settings = await _settings.GetSettingsAsync();
            return source == CarPauseSource.PowerDown
                ? settings.CarCharger?.PauseForPowerDown ?? true
                : settings.CarCharger?.PauseForVpp ?? true;
        }
        catch (Exception ex)
        {
            // Unreadable settings: the default, on. A pause that is already in place is lifted by its own rules whatever this says.
            _logger.LogDebug(ex, "Could not read the car pause setting; taking it as on");
            return true;
        }
    }

    public async Task<CarPauseOutcome> EvaluateAsync(VppPlan plan, bool batteryHasEnergy, bool carCharging, bool boostStopsExport,
        CarPauseWindow? powerDown = null, bool carPluggedIn = false)
    {
        DateTimeOffset now = _time.GetUtcNow();
        VppEvent? runningEvent = plan.Action == VppPlanAction.Discharge ? plan.Event : null;

        // A VPP export event always comes first (owner, 2026-12-08); a Power Down is only looked at when none is running.
        CarPauseWindow? running = runningEvent != null
            ? new CarPauseWindow(CarPauseSource.VppEvent, runningEvent.Start, runningEvent.End)
            : powerDown is { Source: CarPauseSource.PowerDown } ? powerDown : null;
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

        // Whether the pause is switched on for what it is for: the window's kind, else the kind the record was made for (to say why a
        // pause is lifted).
        bool enabled = await IsEnabledAsync(running?.Source ?? record!.Source);

        bool? switchOn = _charger.IsSwitchOn;
        bool dispatchCovers = false;
        if (running != null || record != null)
        {
            dispatchCovers = _charger.PlannedDispatches().Any(d => d.Start <= now && now < d.End);
        }

        CarPauseFacts facts = new(now, enabled, entity != null, switchOn, running, boostStopsExport, batteryHasEnergy, carCharging, dispatchCovers,
            carPluggedIn);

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
                        Source = running!.Source,
                        EventStart = running.Start,
                        EventEnd = running.End,
                        EntityId = entity!,
                        PausedAt = now,
                        LastCommandAt = now,
                        InDispatch = dispatchCovers,
                    };
                    _record = record;
                    Save();
                    _logger.LogInformation("{Reason}: {Entity} off until {End:HH:mm}{Dispatch}", step.Reason, entity, running.End,
                        dispatchCovers ? " (an Octopus dispatch covers it)"
                        : carCharging ? " (the car is charging outside any dispatch)"
                        : " (the car is plugged in, not charging)");
                    command = SendAsync(record.EntityId, false,
                        running.Source == CarPauseSource.PowerDown ? "pausing the car for the Power Down" : "pausing the car for the VPP export event",
                        rollBackOnFailure: record);
                    break;

                case CarPauseKind.Extend:
                    record!.Source = running!.Source;
                    record.EventStart = running.Start;
                    record.EventEnd = running.End;
                    record.Reasserts = 0;
                    record.GaveUp = false;
                    Save();
                    _logger.LogInformation("{Reason}", step.Reason);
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

            if (_record != null && !_record.GaveUp && running != null && _record.Source == running.Source && _record.EventStart == running.Start
                && step.Kind != CarPauseKind.Release)
            {
                note = running.Source == CarPauseSource.PowerDown ? "the car's charging is paused for the Power Down" : "the car's charging is paused for the event";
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
