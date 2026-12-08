using HomeAssistant.Shared;
using NetDaemon.HassModel.Entities;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Energy.Octoplus;

/// <summary>The Power Downs the app knows of, for the plan and the export trim.</summary>
public interface IPowerDownSessions
{
    /// <summary>Sessions offered for the house's region over the last weeks and to come. Empty while the feature is switched off.</summary>
    IReadOnlyList<PowerDownSession> Sessions { get; }

    /// <summary>A session appeared, was joined, or the feature was switched on or off.</summary>
    event Action? Changed;
}

/// <summary>One session as kept in <c>power-downs.json</c>.</summary>
public class PowerDownRecord
{
    public string Id { get; set; } = string.Empty;
    public string? Code { get; set; }
    public DateTimeOffset Start { get; set; }
    public DateTimeOffset End { get; set; }
    public int? PointsPerKwh { get; set; }

    /// <summary>Octopus lists it as joined (<c>joined_events</c>): the only proof a join worked.</summary>
    public bool Confirmed { get; set; }

    /// <summary>Home Assistant reported the app's request to join as successful, and Octopus has not listed it yet.</summary>
    public DateTimeOffset? AcceptedAt { get; set; }

    public int Attempts { get; set; }
    public DateTimeOffset? LastAttemptAt { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool Joined => Confirmed || AcceptedAt != null;
}

/// <summary>
/// Joins every Octopus Power Down offered for the house's region (owner, 2026-12-08) and remembers each one it sees, since the
/// integration drops a session from its list once it starts. A join is sent once, confirmed by the session appearing in
/// <c>joined_events</c> (the integration refreshes within about a minute of a successful join, otherwise every 15), and tried
/// again only while the session is still offered. A house without the Octoplus entities is not touched.
/// </summary>
public sealed class PowerDownService : IPowerDownSessions
{
    private const string FileName = "power-downs.json";

    /// <summary>How long a join Home Assistant accepted may go unlisted before it is taken not to have worked.</summary>
    internal static readonly TimeSpan ConfirmWithin = TimeSpan.FromMinutes(20);

    internal const int MaxAttempts = 6;

    private static readonly TimeSpan[] RetryAfter = [TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15)];

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly IHaContext _ha;
    private readonly IDeviceSettingsPersistenceService _settings;
    private readonly TimeProvider _time;
    private readonly IScheduler _scheduler;
    private readonly IGracefulShutdownService _shutdown;
    private readonly ILogger<PowerDownService> _logger;
    private readonly string? _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<PowerDownRecord> _records;
    private volatile IReadOnlyList<PowerDownSession> _sessions = [];
    private bool _enabled = true;

    public PowerDownService(IHaContext ha, IDeviceSettingsPersistenceService settings, TimeProvider time, IScheduler scheduler,
        IGracefulShutdownService shutdown, ILogger<PowerDownService> logger)
        : this(ha, settings, time, scheduler, shutdown, logger, Path.Combine(LocalStorageFolder.Resolve(), FileName))
    {
    }

    /// <summary>For tests: <paramref name="path"/> null keeps nothing on disk.</summary>
    internal PowerDownService(IHaContext ha, IDeviceSettingsPersistenceService settings, TimeProvider time, IScheduler scheduler,
        IGracefulShutdownService shutdown, ILogger<PowerDownService> logger, string? path)
    {
        _ha = ha;
        _settings = settings;
        _time = time;
        _scheduler = scheduler;
        _shutdown = shutdown;
        _logger = logger;
        _path = path;
        _records = Load();
        Publish();
    }

    public IReadOnlyList<PowerDownSession> Sessions => _sessions;

    public event Action? Changed;

    internal IReadOnlyList<PowerDownRecord> Records => _records;

    public void Start()
    {
        CancellationToken stopping = _shutdown.ShutdownToken;
        _scheduler.Schedule(TimeSpan.FromSeconds(20), () => _ = CheckSafelyAsync());
        _scheduler.SchedulePeriodic(TimeSpan.FromMinutes(1), () =>
        {
            if (!stopping.IsCancellationRequested)
            {
                _ = CheckSafelyAsync();
            }
        });

        _ha.StateAllChanges()
            .Where(c => c.Entity.EntityId is { } id && (OctoplusEvents.IsPowerDownEntity(id) || OctoplusEvents.IsSavingSessionEntity(id)))
            .Subscribe(change =>
            {
                if (!stopping.IsCancellationRequested)
                {
                    _ = CheckSafelyAsync();
                }
            });

        _settings.SettingsUpdated += async () => await CheckSafelyAsync();
    }

    private async Task CheckSafelyAsync()
    {
        try
        {
            await CheckAsync();
        }
        catch (ObjectDisposedException)
        {
            _logger.LogDebug("Ignoring a Power Down check - app context has been disposed");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error checking for Octopus Power Down sessions");
        }
    }

    /// <summary>Reads the entities, remembers what they list, and joins what is not yet joined.</summary>
    internal async Task CheckAsync()
    {
        // An instance the app has finished with can still hear a settings change (HOME-ASSISTANT.md gotcha 58): it must not join,
        // or write over what the running one keeps.
        if (_shutdown.ShutdownToken.IsCancellationRequested)
        {
            return;
        }

        bool published = false;
        await _gate.WaitAsync();
        try
        {
            BatterySettingsDto? battery = (await _settings.GetSettingsAsync())?.Battery;
            _enabled = battery?.PowerDownEnabled ?? true;
            bool savingSessions = battery?.PowerDownSavingSessions ?? true;
            DateTimeOffset now = _time.GetUtcNow();

            (List<OctoplusEntity> powerDowns, List<OctoplusEntity> savings) = ReadEntities();
            List<OctoplusEntity> used = savingSessions ? [.. powerDowns, .. savings] : powerDowns;

            bool dirty = false;
            Dictionary<string, (OctoplusEntity Entity, OctoplusEvent Event)> offered = [];

            // The Power Down entities come first, so a session in both is joined through the Power Down one.
            foreach (OctoplusEntity entity in used)
            {
                foreach (OctoplusEvent e in entity.Available.Where(e => PowerDownRules.InRegion(e.TargetRegions, entity.Region)))
                {
                    offered.TryAdd(e.Id, (entity, e));
                    dirty |= Remember(e, confirmed: false, now);
                }

                foreach (OctoplusEvent e in entity.Joined)
                {
                    dirty |= Remember(e, confirmed: true, now);
                }
            }

            dirty |= _records.RemoveAll(r => r.Start < now.AddDays(-(PowerDownRules.RememberDays + 5))) > 0;

            if (_enabled)
            {
                foreach ((OctoplusEntity entity, OctoplusEvent e) in offered.Values.OrderBy(o => o.Event.Start))
                {
                    dirty |= await JoinIfNeededAsync(entity, e, now);
                }
            }

            if (dirty)
            {
                Save();
            }

            published = Publish();
        }
        finally
        {
            _gate.Release();
        }

        // Outside the lock: whoever hears of it re-plans.
        if (published)
        {
            Changed?.Invoke();
        }
    }

    private (List<OctoplusEntity> PowerDowns, List<OctoplusEntity> Savings) ReadEntities()
    {
        List<OctoplusEntity> powerDowns = [];
        List<OctoplusEntity> savings = [];
        foreach (Entity entity in _ha.GetAllEntities())
        {
            string id = entity.EntityId;
            List<OctoplusEntity>? into = OctoplusEvents.IsPowerDownEntity(id) ? powerDowns : OctoplusEvents.IsSavingSessionEntity(id) ? savings : null;
            if (into != null && OctoplusEvents.Parse(id, _ha.GetState(id)) is { } parsed)
            {
                into.Add(parsed);
            }
        }

        return (powerDowns, savings);
    }

    /// <summary>Records or updates a session. True when something changed.</summary>
    private bool Remember(OctoplusEvent e, bool confirmed, DateTimeOffset now)
    {
        if (e.Start < now.AddDays(-(PowerDownRules.RememberDays + 5)))
        {
            return false;
        }

        PowerDownRecord? record = _records.FirstOrDefault(r => r.Id == e.Id);
        bool changed = false;
        if (record == null)
        {
            record = new PowerDownRecord { Id = e.Id, Code = e.Code, Start = e.Start, End = e.End, PointsPerKwh = e.PointsPerKwh };
            _records.Add(record);
            changed = true;
            _logger.LogInformation("Power Down {Code} seen: {Start:u} to {End:u}", e.Code ?? e.Id, e.Start, e.End);
        }
        else if (record.Start != e.Start || record.End != e.End
            || (e.PointsPerKwh != null && record.PointsPerKwh != e.PointsPerKwh) || (e.Code != null && record.Code != e.Code))
        {
            record.Start = e.Start;
            record.End = e.End;
            record.PointsPerKwh = e.PointsPerKwh ?? record.PointsPerKwh;
            record.Code = e.Code ?? record.Code;
            changed = true;
        }

        if (confirmed && !record.Confirmed)
        {
            record.Confirmed = true;
            changed = true;
            if (record.End > now)
            {
                _logger.LogInformation("Power Down {Code} is joined: {Start:u} to {End:u}{ByWhom}", record.Code ?? record.Id, record.Start, record.End,
                    record.AcceptedAt != null ? " (joined by the app)" : string.Empty);
            }
        }

        return changed;
    }

    private async Task<bool> JoinIfNeededAsync(OctoplusEntity entity, OctoplusEvent e, DateTimeOffset now)
    {
        PowerDownRecord record = _records.First(r => r.Id == e.Id);
        if (record.Confirmed || e.Start <= now || string.IsNullOrEmpty(e.Code))
        {
            return false;
        }

        // The same event under another id (Power Down and Saving Session) is joined once.
        if (_records.Any(r => r.Id != e.Id && r.Code == e.Code && r.Joined))
        {
            return false;
        }

        if (record.AcceptedAt is { } accepted)
        {
            if (now - accepted < ConfirmWithin)
            {
                return false;
            }

            _logger.LogWarning("Power Down {Code}: Home Assistant accepted the request to join at {At:u}, but it is still offered and not listed as joined",
                e.Code, accepted);
            record.AcceptedAt = null;
        }

        if (record.Attempts >= MaxAttempts
            || (record.LastAttemptAt is { } last && now - last < RetryAfter[Math.Clamp(record.Attempts - 1, 0, RetryAfter.Length - 1)]))
        {
            return false;
        }

        record.Attempts++;
        record.LastAttemptAt = now;
        Save();

        string service = OctoplusEvents.IsPowerDownEntity(entity.EntityId)
            ? "join_octoplus_power_down_session_event"
            : "join_octoplus_saving_session_event";
        bool ok = await SendAsync(service, entity.EntityId, e.Code);
        if (ok)
        {
            record.AcceptedAt = now;
            _logger.LogInformation("Asked to join Power Down {Code} ({Start:u} to {End:u}, {Points} points a kWh); waiting for Octopus to list it",
                e.Code, e.Start, e.End, e.PointsPerKwh);
        }
        else
        {
            _logger.LogWarning("Could not join Power Down {Code} (try {Attempt} of {Max}); Home Assistant's log says why",
                e.Code, record.Attempts, MaxAttempts);
        }

        return true;
    }

    private async Task<bool> SendAsync(string service, string entityId, string code)
    {
        try
        {
            // Confirmed, never through the retry layer: a refused join is retried here, only while the session is still offered.
            if (_ha is IConfirmedServiceCaller caller)
            {
                return await caller.CallServiceConfirmedAsync("octopus_energy", service, ServiceTarget.FromEntity(entityId), new { event_code = code });
            }

            _ha.CallService("octopus_energy", service, ServiceTarget.FromEntity(entityId), new { event_code = code });
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error joining Power Down {Code}", code);
            return false;
        }
    }

    /// <summary>Refreshes <see cref="Sessions"/> from the records. True when it changed.</summary>
    private bool Publish()
    {
        List<PowerDownSession> next = _enabled
            ? [.. _records.OrderBy(r => r.Start).Select(r => new PowerDownSession(r.Id, r.Start, r.End, r.PointsPerKwh, r.Joined))]
            : [];
        if (next.SequenceEqual(_sessions))
        {
            return false;
        }

        _sessions = next;
        return true;
    }

    private List<PowerDownRecord> Load()
    {
        if (_path == null || !File.Exists(_path))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<PowerDownRecord>>(File.ReadAllText(_path), Json) ?? [];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read {Path}; the Power Down history starts again", _path);
            return [];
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
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(_records, Json));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save {Path}", _path);
        }
    }
}
