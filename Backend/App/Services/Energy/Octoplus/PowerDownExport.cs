using HomeAssistant.Devices.Batteries;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Concurrency;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Energy.Octoplus;

/// <summary>Power Downs as the battery code sees them.</summary>
public interface IPowerDownExport
{
    /// <summary>The sessions and the trim the plan should assume.</summary>
    Task<PowerDownPlan> GetPlanAsync(DateTimeOffset now);

    /// <summary>
    /// The inverter's full export limit: <paramref name="readingW"/> unless that reading is the app's own trim (or there is none
    /// while a trim is in force), when it is the limit the trim started from. Everything sized from the export limit uses this.
    /// </summary>
    double FullLimitW(double readingW);

    /// <summary>The joined session running now, or null.</summary>
    PowerDownSession? Running(DateTimeOffset now);

    /// <summary>The next moment a joined session starts or ends after <paramref name="now"/>, or null.</summary>
    DateTimeOffset? NextBoundaryAfter(DateTimeOffset now);

    event Action? Changed;
}

/// <summary>
/// Keeps the inverter's export limit where the owner's rules put it (2026-12-08): <see cref="PowerDownRules.PowerDownExportTrimW"/> under its full
/// value at times of day that have had a Power Down in the last <see cref="PowerDownRules.RememberDays"/> days, and the full
/// value at every other time, during a joined session and during a VPP export event. It writes the limit only when the wanted
/// value changes, never trims unless the entity would accept the full value back, and keeps a record on disk until the full
/// value is seen again. A trim left by an earlier run is put back first.
/// </summary>
public sealed class PowerDownExport : IPowerDownExport
{
    private const string FileName = "export-limit.json";

    /// <summary>The limit goes back up this long before a session or event, so the inverter has it from the first minute.</summary>
    internal static readonly TimeSpan Lead = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan RestoreOverdue = TimeSpan.FromMinutes(2);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly IExportLimitControl _control;
    private readonly IPowerDownSessions _sessions;
    private readonly IVppEventSource _vppEvents;
    private readonly IDeviceSettingsPersistenceService _settings;
    private readonly TimeProvider _time;
    private readonly IScheduler _scheduler;
    private readonly IGracefulShutdownService _shutdown;
    private readonly ILogger<PowerDownExport> _logger;
    private readonly string? _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ExportTrimRecord? _record;
    private bool _restoreFirst;
    private bool _blockedLogged;
    private DateTimeOffset _overdueLoggedAt = DateTimeOffset.MinValue;

    public PowerDownExport(IExportLimitControl control, IPowerDownSessions sessions, IVppEventSource vppEvents,
        IDeviceSettingsPersistenceService settings, TimeProvider time, IScheduler scheduler, IGracefulShutdownService shutdown,
        ILogger<PowerDownExport> logger)
        : this(control, sessions, vppEvents, settings, time, scheduler, shutdown, logger, Path.Combine(LocalStorageFolder.Resolve(), FileName))
    {
    }

    /// <summary>For tests: <paramref name="path"/> null keeps nothing on disk.</summary>
    internal PowerDownExport(IExportLimitControl control, IPowerDownSessions sessions, IVppEventSource vppEvents,
        IDeviceSettingsPersistenceService settings, TimeProvider time, IScheduler scheduler, IGracefulShutdownService shutdown,
        ILogger<PowerDownExport> logger, string? path)
    {
        _control = control;
        _sessions = sessions;
        _vppEvents = vppEvents;
        _settings = settings;
        _time = time;
        _scheduler = scheduler;
        _shutdown = shutdown;
        _logger = logger;
        _path = path;
        _record = Load();
        _restoreFirst = _record != null;
        _sessions.Changed += () => Changed?.Invoke();
    }

    public event Action? Changed;

    internal ExportTrimRecord? Record => _record;

    public void Start()
    {
        CancellationToken stopping = _shutdown.ShutdownToken;
        void Tick()
        {
            if (!stopping.IsCancellationRequested)
            {
                _ = EvaluateSafelyAsync();
            }
        }

        _scheduler.Schedule(TimeSpan.FromSeconds(15), Tick);
        _scheduler.SchedulePeriodic(TimeSpan.FromSeconds(30), Tick);
        _sessions.Changed += Tick;
        _vppEvents.EventsChanged += EvaluateSafelyAsync;
        _settings.SettingsUpdated += async () => await EvaluateSafelyAsync();

        // Stopped for good, or restarting for an update: do not leave the limit low behind. The record stays until a later run sees it back.
        stopping.Register(() => _ = RestoreOnShutdownAsync());
    }

    private async Task EvaluateSafelyAsync()
    {
        try
        {
            await EvaluateAsync();
        }
        catch (ObjectDisposedException)
        {
            _logger.LogDebug("Ignoring an export limit check - app context has been disposed");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error checking the inverter's export limit{Trimmed}",
                _record is { } r ? $"; it may still be at {r.TrimmedW} W instead of {r.FullW} W" : string.Empty);
        }
    }

    /// <summary>One look at the limit: work out what it should be and write it if it is not.</summary>
    internal async Task EvaluateAsync()
    {
        await _gate.WaitAsync();
        try
        {
            DateTimeOffset now = _time.GetUtcNow();
            string? entityId = _record?.EntityId ?? _control.ExportLimitEntityId;
            if (entityId == null)
            {
                return;
            }

            bool wantTrim = !_restoreFirst && await WantsTrimAsync(now);
            ExportLimitReading reading = _control.ReadExportLimit(entityId);
            ExportTrimStep step = ExportTrim.Decide(wantTrim, reading.ValueW, reading.MaxW, _record, now);

            if (_record != null)
            {
                _record.RestoreWantedSince = wantTrim ? null : _record.RestoreWantedSince ?? now;
            }

            switch (step.Kind)
            {
                case ExportTrimKind.Trim:
                    await TrimAsync(entityId, reading, step.Watts, now);
                    break;

                case ExportTrimKind.Restore:
                    await RestoreAsync(reading, now);
                    break;

                case ExportTrimKind.Clear:
                    _logger.LogInformation("The export limit is back at {FullW} W", _record!.FullW);
                    _record = null;
                    _restoreFirst = false;
                    Save();
                    break;

                case ExportTrimKind.Adopt:
                    _logger.LogWarning("The export limit reads {Value} W, which the app did not write (it had {FullW} W and trimmed to {TrimmedW} W): leaving it as it is",
                        reading.ValueW, _record!.FullW, _record.TrimmedW);
                    _record = null;
                    _restoreFirst = false;
                    Save();
                    break;

                case ExportTrimKind.Blocked:
                    if (!_blockedLogged)
                    {
                        _blockedLogged = true;
                        _logger.LogWarning(
                            "Not trimming the export for Power Downs: {Entity} reads {Value} W but accepts at most {Max} W, so Home Assistant would refuse to put it back. Enable 'Config Max Export' in the SolaX Modbus integration and set it to at least the export limit",
                            entityId, reading.ValueW, reading.MaxW);
                    }

                    break;
            }

            WarnIfRestoreOverdue(reading, now);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task TrimAsync(string entityId, ExportLimitReading reading, int watts, DateTimeOffset now)
    {
        _blockedLogged = false;
        bool first = _record == null;
        _record ??= new ExportTrimRecord { EntityId = entityId, FullW = (int)Math.Round(reading.ValueW!.Value), TrimmedW = watts };
        Note(watts, now);
        if (!Save())
        {
            // Without the record a restart could not put the limit back, so do not lower it at all.
            if (first)
            {
                _record = null;
            }

            return;
        }

        _logger.LogInformation("Trimming the export limit to {Watts} W ({PowerDownExportTrimW} W under {FullW} W): this time of day has had a Power Down in the last {Days} days",
            watts, PowerDownRules.PowerDownExportTrimW, _record.FullW, PowerDownRules.RememberDays);
        if (!await SendAsync(entityId, watts))
        {
            _logger.LogWarning("Home Assistant did not accept {Watts} W for {Entity}", watts, entityId);
        }
    }

    private async Task RestoreAsync(ExportLimitReading reading, DateTimeOffset now)
    {
        ExportTrimRecord record = _record!;
        Note(record.FullW, now);
        Save();
        _logger.Log(record.Attempts > 1 ? LogLevel.Warning : LogLevel.Information,
            "Putting the export limit back to {FullW} W (it reads {Value} W, try {Attempt})", record.FullW, reading.ValueW, record.Attempts);
        if (!await SendAsync(record.EntityId, record.FullW))
        {
            _logger.LogWarning("Home Assistant did not accept {FullW} W for {Entity} (it accepts at most {Max} W): the export limit is still {Value} W",
                record.FullW, record.EntityId, reading.MaxW, reading.ValueW);
        }
    }

    private void Note(int watts, DateTimeOffset now)
    {
        ExportTrimRecord record = _record!;
        record.Attempts = record.SentW == watts ? record.Attempts + 1 : 1;
        record.SentW = watts;
        record.SentAt = now;
    }

    private void WarnIfRestoreOverdue(ExportLimitReading reading, DateTimeOffset now)
    {
        if (_record is not { RestoreWantedSince: { } since } record || now - since < RestoreOverdue || now - _overdueLoggedAt < ExportTrim.SlowRetry)
        {
            return;
        }

        _overdueLoggedAt = now;
        _logger.LogWarning("The export limit has not been seen back at {FullW} W since {Since:u}: {Entity} reads {Value} W. Check it in Home Assistant",
            record.FullW, since, record.EntityId, reading.ValueW);
    }

    private async Task<bool> SendAsync(string entityId, int watts)
    {
        try
        {
            return await _control.SetExportLimitAsync(entityId, watts);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error setting {Entity} to {Watts} W", entityId, watts);
            return false;
        }
    }

    private async Task RestoreOnShutdownAsync()
    {
        if (_record is not { } record)
        {
            return;
        }

        _logger.LogWarning("Stopping while the export limit is trimmed: putting it back to {FullW} W", record.FullW);
        if (!await SendAsync(record.EntityId, record.FullW))
        {
            _logger.LogWarning("Could not put the export limit back to {FullW} W while stopping; the next start will try again", record.FullW);
        }
    }

    /// <summary>Whether the rules ask for a trim now. Anything unreadable means no: the full limit.</summary>
    private async Task<bool> WantsTrimAsync(DateTimeOffset now)
    {
        try
        {
            if (!await TrimEnabledAsync())
            {
                return false;
            }

            DateTimeOffset until = now + Lead;
            return PowerDownRules.TrimApplies(_sessions.Sessions, _vppEvents.EventsBetween(now, until), now, until, _time.LocalTimeZone);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not work out whether to trim the export; using the full limit");
            return false;
        }
    }

    private async Task<bool> TrimEnabledAsync()
    {
        BatterySettingsDto? battery = (await _settings.GetSettingsAsync())?.Battery;
        return (battery?.PowerDownEnabled ?? true) && (battery?.PowerDownExportTrim ?? true);
    }

    public async Task<PowerDownPlan> GetPlanAsync(DateTimeOffset now)
    {
        try
        {
            IReadOnlyList<PowerDownSession> sessions = _sessions.Sessions;
            double trimKw = 0;
            string? entityId = _record?.EntityId ?? _control.ExportLimitEntityId;
            if (entityId != null && sessions.Count > 0 && await TrimEnabledAsync())
            {
                ExportLimitReading reading = _control.ReadExportLimit(entityId);
                double full = FullLimitW(reading.ValueW ?? 0);
                if (full > PowerDownRules.PowerDownExportTrimW * 2 && reading.MaxW >= full)
                {
                    trimKw = PowerDownRules.PowerDownExportTrimW / 1000.0;
                }
            }

            return new PowerDownPlan(sessions, trimKw);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the Power Down plan; planning without it");
            return PowerDownPlan.None;
        }
    }

    public double FullLimitW(double readingW) =>
        _record is { } record && (readingW <= 0 || ExportTrim.IsAtTrim(record, readingW)) ? record.FullW : readingW;

    public PowerDownSession? Running(DateTimeOffset now) =>
        PowerDownRules.JoinedBetween(_sessions.Sessions, now, now.AddTicks(1));

    public DateTimeOffset? NextBoundaryAfter(DateTimeOffset now) =>
        _sessions.Sessions.Where(s => s.Joined).SelectMany(s => new[] { s.Start, s.End }).Where(t => t > now)
            .Select(t => (DateTimeOffset?)t).Min();

    private ExportTrimRecord? Load()
    {
        if (_path == null || !File.Exists(_path))
        {
            return null;
        }

        try
        {
            ExportTrimRecord? record = JsonSerializer.Deserialize<ExportTrimRecord>(File.ReadAllText(_path), Json);
            return record is { FullW: > 0, EntityId.Length: > 0 } ? record : null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read {Path}: if the app had trimmed the inverter's export limit, check it in Home Assistant", _path);
            return null;
        }
    }

    private bool Save()
    {
        if (_path == null)
        {
            return true;
        }

        try
        {
            if (_record == null)
            {
                if (File.Exists(_path))
                {
                    File.Delete(_path);
                }

                return true;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(_record, Json));
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save {Path}", _path);
            return false;
        }
    }
}
