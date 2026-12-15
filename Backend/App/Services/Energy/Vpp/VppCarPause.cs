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
/// What the app did to the car charger for an export event or a Power Down, kept in the cache folder so it survives a restart (owner,
/// 2026-12-03). Its existence is the proof that the app paused the charger itself: only then does the app put it back.
/// </summary>
public sealed class CarPauseRecord
{
    /// <summary>What the app paused the charger for. Records written before Power Downs were paused for read as a VPP event (the default).</summary>
    public CarPauseSource Source { get; set; }

    /// <summary>How the charger was paused. Records written before 2026-12-15 read as the charging switch (the default); new ones are a lock.</summary>
    public CarPauseVia Via { get; set; }

    /// <summary>The start of the window the pause is for: a VPP export event, or a joined Power Down (the name predates the second).</summary>
    public DateTimeOffset EventStart { get; set; }

    public DateTimeOffset EventEnd { get; set; }

    /// <summary>The entity the app locked (or, for an old record, turned off). Kept for the log: a command goes to the charger's entity now in force.</summary>
    public string EntityId { get; set; } = string.Empty;

    public DateTimeOffset PausedAt { get; set; }

    /// <summary>When the app last sent the charger a command: nothing is judged from the charger until a grace period after it.</summary>
    public DateTimeOffset LastCommandAt { get; set; }

    /// <summary>
    /// Only for a record made by turning the charging switch off (before 2026-12-15): an Octopus dispatch covered the moment it was paused, so
    /// the charge was Octopus's. When the dispatch is over by the end of the event the charger is left off (it is what the Hypervolt does itself
    /// between dispatches), because switching it on would start a charge at the day rate that nothing stops. Unlocking starts nothing, so a
    /// lock record never reads this.
    /// </summary>
    public bool InDispatch { get; set; }

    /// <summary>How many times the app locked it again after it was unlocked during the window.</summary>
    public int Reasserts { get; set; }

    /// <summary>The charger was unlocked again after the one re-assert: the app leaves it alone for the rest of the window.</summary>
    public bool GaveUp { get; set; }

    /// <summary>How many times the app has sent the command that puts it back (unlock; for an old record, switch on).</summary>
    public int ResumeAttempts { get; set; }
}

public enum CarPauseKind
{
    Nothing,
    /// <summary>Lock the charger for the window.</summary>
    Pause,
    /// <summary>It was unlocked during the window: lock it once more.</summary>
    Reassert,
    /// <summary>Stop trying for this window: it was unlocked again.</summary>
    GiveUp,
    /// <summary>Unlock the charger (for an old record made by switching charging off: turn charging back on).</summary>
    Resume,
    /// <summary>Forget the pause without sending anything (the charger is already unlocked, or is better left off).</summary>
    Release,
    /// <summary>The charger is still locked by us and another window wants it locked straight away (a Power Down after a VPP event, or the reverse): keep it locked, under the new window, and send nothing.</summary>
    Extend,
}

/// <summary>What the app pauses the car charger for. One record and one owner of the lock serve both, so they can never fight over it.</summary>
public enum CarPauseSource
{
    /// <summary>A VPP export event: the car would take the battery's export (owner, 2026-12-03).</summary>
    VppEvent = 0,

    /// <summary>A joined Octopus Power Down: any charging counts against the session, and in a surplus mode the top-up export would start the car (owner, 2026-12-15).</summary>
    PowerDown = 1,
}

/// <summary>
/// How the charger was kept out of the window. Locking is what the app does now (owner, 2026-12-15): in Super Eco the Hypervolt turns its
/// charging switch back on by itself within seconds of an export (HOME-ASSISTANT.md gotcha 59), so a switched-off charger does not stay off.
/// </summary>
public enum CarPauseVia
{
    /// <summary>The charging switch was turned off (every record before 2026-12-15). Only ever resumed, never made.</summary>
    ChargingSwitch = 0,

    /// <summary>The charger was locked.</summary>
    Lock = 1,
}

/// <summary>A stretch of time the car charger should be locked, and why.</summary>
public sealed record CarPauseWindow(CarPauseSource Source, DateTimeOffset Start, DateTimeOffset End);

public sealed record CarPauseStep(CarPauseKind Kind, string Reason, TimeSpan? CheckAgainIn = null);

/// <param name="Enabled">The pause is switched on in the settings for what it is (or would be) for.</param>
/// <param name="HasLock">The house has a charger lock to use.</param>
/// <param name="LockOn">The lock reads locked (true), unlocked (false), or cannot be read (null).</param>
/// <param name="Window">The VPP export event running now, per the battery plan (Discharge), else the joined Power Down running now; null when neither is.</param>
/// <param name="BoostStopsExport">A battery boost (hold, charge or "don't export") is in force: a VPP event does not export, so locking the car out would gain nothing. Not asked of a Power Down.</param>
/// <param name="BatteryHasEnergy">The battery is above the event's floor, so there is something to export. Not asked of a Power Down.</param>
/// <param name="CarCharging">The charger is delivering current.</param>
/// <param name="DispatchCoversNow">An Octopus dispatch covers this moment. Only an old record made by switching charging off reads it.</param>
/// <param name="CarPluggedIn">The car is plugged in: a plugged-in car in Super Eco would start from the export, so it is locked out whether or not it is drawing current yet.</param>
/// <param name="ChargingSwitchOn">The charging switch. Only an old record made by switching it off reads it.</param>
public sealed record CarPauseFacts(DateTimeOffset Now, bool Enabled, bool HasLock, bool? LockOn, CarPauseWindow? Window, bool BoostStopsExport,
    bool BatteryHasEnergy, bool CarCharging, bool DispatchCoversNow, bool CarPluggedIn = false, bool? ChargingSwitchOn = null);

/// <summary>
/// Keeping the car out of a VPP export event (owner, 2026-12-03). An Octopus dispatch (12:30-16:00 on 2026-12-03) covered a whole
/// 15:00-16:00 event: the car took 6.3 kW of the inverter's 8, so about 50p reached the grid instead of about £4.10. The app first turned the
/// charging switch off for the event; since 2026-12-15 it <b>locks the charger</b> instead, because in Super Eco the Hypervolt turns its
/// charging switch back on by itself within seconds of seeing an export (gotcha 59), while a locked charger is not offered the export.
/// It unlocks after, and only if it locked it itself. The same record and rules lock the charger for a joined Octopus Power Down (a car charging
/// in a session ruins it, and in Super Eco the top-up export would start it). Pure, so every rule is a test.
/// </summary>
public static class VppCarPause
{
    /// <summary>How long after a command the lock is left to settle before it is judged. The Hypervolt answers through the cloud.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(30);

    /// <summary>How many times the app locks the charger again after it was unlocked. It cannot tell a person (the Hypervolt app) from anything else, so once, then it leaves it.</summary>
    public const int MaxReasserts = 1;

    /// <summary>How many times it sends the command that puts the charger back before it gives up and says so.</summary>
    public const int MaxResumeAttempts = 3;

    /// <summary>A charger the app cannot read for this long after the window is released: nothing is sent blind.</summary>
    public static readonly TimeSpan GiveUpReadingAfter = TimeSpan.FromMinutes(30);

    public static CarPauseStep Decide(CarPauseFacts f, CarPauseRecord? record)
    {
        bool boostBlocks = f.BoostStopsExport && f.Window?.Source == CarPauseSource.VppEvent;
        bool wants = f.Enabled && f.HasLock && f.Window != null && !boostBlocks;

        if (record != null)
        {
            bool sameWindow = f.Window != null && f.Window.Source == record.Source && f.Window.Start == record.EventStart;

            if (record.Via == CarPauseVia.ChargingSwitch)
            {
                // Made by the version that switched charging off. It is not carried on with: it is put back the old way, once, when its window is over.
                return wants && sameWindow && f.Now < record.EventEnd
                    ? Nothing($"The car charger stays switched off for {Label(record.Source)} (paused before it was locked instead); it is switched back on after")
                    : DecideLegacyResume(f, record, Why(f, record));
            }

            if (wants && !sameWindow && f.LockOn == true)
            {
                return new CarPauseStep(CarPauseKind.Extend,
                    $"The car charger stays locked: {Label(f.Window!.Source)} follows {Label(record.Source)} straight away");
            }

            if (!wants || !sameWindow || f.Now >= record.EventEnd)
            {
                return DecideUnlock(f, record);
            }

            // During the window, with the charger locked by us.
            if (f.LockOn != false || record.GaveUp)
            {
                return Nothing($"The car charger stays locked for {Label(record.Source)}");
            }

            TimeSpan sinceCommand = f.Now - record.LastCommandAt;
            if (sinceCommand < Settle)
            {
                return new CarPauseStep(CarPauseKind.Nothing, "Waiting to see whether the charger took the last command", Settle - sinceCommand);
            }

            if (record.Reasserts < MaxReasserts)
            {
                return new CarPauseStep(CarPauseKind.Reassert,
                    $"The car charger was unlocked during {Label(record.Source, "the event")} (a person, in the Hypervolt app, looks like anything else): locking it once more", Settle);
            }

            return new CarPauseStep(CarPauseKind.GiveUp,
                $"The car charger was unlocked again after one re-lock: leaving it alone for the rest of {Label(record.Source, "the event")}");
        }

        if (!wants)
        {
            return Nothing(f.Window == null ? "No VPP export event or joined Power Down is running" : "The car pause does not apply");
        }

        if (f.LockOn == true)
        {
            // Locked by someone else: not ours to touch or to unlock later. (The plan and the top-up do not count it as a pause of ours.)
            return Nothing("The car charger is already locked");
        }

        if (f.LockOn == null)
        {
            return Nothing("The car charger's lock cannot be read");
        }

        // Lock whatever the charging switch reads (owner, 2026-12-15): a charger that is off between dispatches still turns itself on to follow an export.
        // The car must be there: plugged in, or already drawing current.
        if (!f.CarPluggedIn && !f.CarCharging)
        {
            return Nothing($"The car is not plugged in, so there is nothing to lock out of {Label(f.Window!.Source)}");
        }

        if (f.Window!.Source == CarPauseSource.PowerDown)
        {
            return new CarPauseStep(CarPauseKind.Pause, "Locking the car charger for the Power Down so the car's charging does not count against the session", Settle);
        }

        if (!f.BatteryHasEnergy)
        {
            return Nothing("The battery has nothing above its floor to export, so the car is left to charge");
        }

        return new CarPauseStep(CarPauseKind.Pause, "Locking the car charger for the VPP export event so the battery's export reaches the grid", Settle);
    }

    /// <summary>What the pause is for, as a phrase: "the VPP export event" or "the Power Down". <paramref name="vppWording"/> replaces the first where older, shorter wording is kept.</summary>
    private static string Label(CarPauseSource source, string? vppWording = null) =>
        source == CarPauseSource.PowerDown ? "the Power Down" : vppWording ?? "the VPP export event";

    private static string Why(CarPauseFacts f, CarPauseRecord record) =>
        !f.Enabled ? "the car pause was switched off"
        : f.BoostStopsExport && f.Window?.Source == CarPauseSource.VppEvent && record.Source == CarPauseSource.VppEvent ? "a battery boost stops the event exporting"
        : $"{Label(record.Source)} is over";

    /// <summary>
    /// Unlocking. Unlike switching charging back on it starts nothing (Octopus and the charge mode decide that), so there is no question of whether
    /// a charge is wanted and no dispatch to wait for: a locked charger is simply unlocked when the window is over, if the app locked it.
    /// </summary>
    private static CarPauseStep DecideUnlock(CarPauseFacts f, CarPauseRecord record)
    {
        string why = Why(f, record);

        if (record.GaveUp)
        {
            // Someone else unlocked it during the window and the app left it alone: it is not ours to touch any more.
            return new CarPauseStep(CarPauseKind.Release, $"The car charger is no longer the app's to unlock ({why})");
        }

        if (f.LockOn == false)
        {
            return new CarPauseStep(CarPauseKind.Release, $"The car charger is unlocked ({why}): nothing to unlock");
        }

        if (f.LockOn == null)
        {
            // Not forgotten after a time, as a switched-off charger was: a charger left locked stops the owner charging at all. The record stays
            // until the lock can be read, and the log says so once.
            return new CarPauseStep(CarPauseKind.Nothing,
                f.Now - record.EventEnd > GiveUpReadingAfter
                    ? $"The car charger's lock cannot be read ({why}) and it may still be locked: it is unlocked as soon as it can be read, or by hand"
                    : "The car charger cannot be read yet: not unlocking it blind",
                TimeSpan.FromMinutes(1));
        }

        TimeSpan since = f.Now - record.LastCommandAt;
        if (since < Settle)
        {
            return new CarPauseStep(CarPauseKind.Nothing, "Waiting to see whether the charger took the last command", Settle - since);
        }

        if (record.ResumeAttempts >= MaxResumeAttempts)
        {
            return new CarPauseStep(CarPauseKind.Release, $"The car charger would not unlock after {record.ResumeAttempts} tries ({why}): it needs unlocking by hand");
        }

        return new CarPauseStep(CarPauseKind.Resume, $"Unlocking the car charger ({why})", Settle);
    }

    /// <summary>
    /// Putting back a charger that an older version switched off (the record's <see cref="CarPauseVia.ChargingSwitch"/>): the old rules, once. Switching
    /// charging on can start a charge nothing stops, so it is only done if a dispatch covers now or the charge was not Octopus's.
    /// </summary>
    private static CarPauseStep DecideLegacyResume(CarPauseFacts f, CarPauseRecord record, string why)
    {
        if (f.ChargingSwitchOn == true)
        {
            return new CarPauseStep(CarPauseKind.Release, $"The car charger is on again ({why}): nothing to turn on");
        }

        if (f.ChargingSwitchOn == null)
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
/// <param name="CheckAgainIn">When to look again (a command was just sent, or the lock could not be read).</param>
/// <param name="Command">The lock command in flight, or a completed task when none was needed. Tests await it; the controller does not.</param>
public sealed record CarPauseOutcome(CarPauseStep Step, string? Note, TimeSpan? CheckAgainIn, Task Command)
{
    public static CarPauseOutcome Idle { get; } = new(new CarPauseStep(CarPauseKind.Nothing, "Not applicable"), null, null, Task.CompletedTask);
}

public interface ICarChargerVppPause
{
    /// <summary>The VPP pause is switched on in the settings and the house has a charger lock: the plan then treats event slots as car-free.</summary>
    Task<bool> IsActiveAsync();

    /// <summary>
    /// True when the app itself has locked the charger for a window that is still running and the lock reads locked, <see cref="VppCarPause.Settle"/>
    /// after the command, so the charger is known not to take an export. While it is, a forced export cannot go into the car, so the
    /// "plugged in on a surplus mode" rule that holds exports back does not apply (2026-12-15). A charger that is off, or locked, for any other reason does
    /// not count: only the app's own lock is proven. False while the charger is quiet (a lock that cannot be read back is not proven).
    /// </summary>
    bool IsPauseConfirmed(DateTimeOffset now);

    /// <summary>
    /// Looks at the event, the battery, the car and the lock, decides and sends any command without waiting for it to land. Cheap: the
    /// battery pass awaits only the decision. Must run on every pass, so a lock is always lifted.
    /// </summary>
    /// <param name="powerDown">The joined Power Down running now (a VPP export event, if there is one, comes first); null when none is.</param>
    /// <param name="carPluggedIn">The car is plugged in, which is what locks it out.</param>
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

    public async Task<bool> IsActiveAsync() => (await IsEnabledAsync(CarPauseSource.VppEvent)) && _charger.LockEntityId != null;

    public bool IsPauseConfirmed(DateTimeOffset now)
    {
        lock (_lock)
        {
            return _record is { Via: CarPauseVia.Lock, GaveUp: false } record && now < record.EventEnd && _charger.IsLocked == true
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
        string? entity = _charger.LockEntityId;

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

        bool? lockOn = _charger.IsLocked;

        // Only a record made by switching charging off (before 2026-12-15) reads the charging switch or the dispatches: it is put back the old way, once.
        bool? chargingSwitchOn = null;
        bool dispatchCovers = false;
        if (record is { Via: CarPauseVia.ChargingSwitch })
        {
            chargingSwitchOn = _charger.IsSwitchOn;
            dispatchCovers = _charger.PlannedDispatches().Any(d => d.Start <= now && now < d.End);
        }

        CarPauseFacts facts = new(now, enabled, entity != null, lockOn, running, boostStopsExport, batteryHasEnergy, carCharging, dispatchCovers,
            carPluggedIn, chargingSwitchOn);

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
                        Via = CarPauseVia.Lock,
                        EventStart = running.Start,
                        EventEnd = running.End,
                        EntityId = entity!,
                        PausedAt = now,
                        LastCommandAt = now,
                    };
                    _record = record;
                    Save();
                    _logger.LogInformation("{Reason}: {Entity} locked until {End:HH:mm}{Car}", step.Reason, entity, running.End,
                        carCharging ? " (the car is charging)" : " (the car is plugged in, not charging)");
                    command = SendLockAsync(true,
                        running.Source == CarPauseSource.PowerDown ? "locking the car charger for the Power Down" : "locking the car charger for the VPP export event",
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
                    command = SendLockAsync(true, "locking the car charger again", rollBackOnFailure: null);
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
                    if (record.Via == CarPauseVia.ChargingSwitch)
                    {
                        _logger.LogInformation("{Reason}: {Entity} on (try {Try})", step.Reason, record.EntityId, record.ResumeAttempts);
                        command = SendSwitchAsync(true, "putting the car's charging back");
                    }
                    else
                    {
                        _logger.LogInformation("{Reason}: {Entity} unlocked (try {Try})", step.Reason, record.EntityId, record.ResumeAttempts);
                        command = SendLockAsync(false, "unlocking the car charger", rollBackOnFailure: null);
                    }

                    break;

                case CarPauseKind.Release:
                    _logger.Log(step.Reason.Contains("would not ") ? LogLevel.Error : LogLevel.Information, "{Reason}", step.Reason);
                    _record = null;
                    Save();
                    break;

                default:
                    if (step.Reason != _lastReasonLogged && (record != null || running != null))
                    {
                        _lastReasonLogged = step.Reason;
                        _logger.Log(step.Reason.Contains("may still be locked") ? LogLevel.Warning : LogLevel.Debug, "{Reason}", step.Reason);
                    }

                    break;
            }

            if (_record is { Via: CarPauseVia.Lock, GaveUp: false } && running != null && _record.Source == running.Source && _record.EventStart == running.Start
                && step.Kind != CarPauseKind.Release)
            {
                note = running.Source == CarPauseSource.PowerDown ? "the car's charging is paused for the Power Down" : "the car's charging is paused for the event";
            }
        }

        return new CarPauseOutcome(step, note, step.CheckAgainIn, command);
    }

    private async Task SendLockAsync(bool locked, string what, CarPauseRecord? rollBackOnFailure)
    {
        bool ok;
        try
        {
            ok = await _charger.SetLockAsync(locked);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error {What}", what);
            ok = false;
        }

        FinishCommand(ok, what, rollBackOnFailure);
    }

    private async Task SendSwitchAsync(bool on, string what)
    {
        bool ok;
        try
        {
            ok = await _charger.SetSwitchAsync(on);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error {What}", what);
            ok = false;
        }

        FinishCommand(ok, what, null);
    }

    private void FinishCommand(bool ok, string what, CarPauseRecord? rollBackOnFailure)
    {
        if (ok)
        {
            return;
        }

        _logger.LogWarning("Home Assistant did not accept the command for {What}", what);
        if (rollBackOnFailure != null)
        {
            // The first command did not go, so nothing was locked: forget it rather than "unlock" a charger that was never locked, and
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
