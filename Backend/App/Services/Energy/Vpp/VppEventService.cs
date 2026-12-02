using HomeAssistant.Shared.Energy;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reactive.Concurrency;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Energy.Vpp;

public interface IVppEventSource
{
    /// <summary>The earliest event, not cancelled, that has not ended at <paramref name="now"/>.</summary>
    VppEvent? NextEvent(DateTimeOffset now);

    /// <summary>Every event, not cancelled, overlapping [from, to).</summary>
    IReadOnlyList<VppEvent> EventsBetween(DateTimeOffset from, DateTimeOffset to);

    /// <summary>Every event that was announced and then withdrawn (cancelled) and overlaps [from, to). For the cancellation notification.</summary>
    IReadOnlyList<VppEvent> CancelledEventsBetween(DateTimeOffset from, DateTimeOffset to);

    /// <summary>Raised when an event is added, changed or cancelled.</summary>
    event Func<Task>? EventsChanged;

    /// <summary>
    /// Completes once the stored events have been read back from the Functions app (or that failed, or 60 s passed).
    /// Anything that rewrites past hours waits for it, or a fresh cache folder would price them without their events.
    /// </summary>
    Task WhenLoadedAsync();
}

/// <summary>
/// Polls Axle every 10 minutes (as Home Assistant's own integration does) and keeps every event it has seen, in
/// <c>vpp-events.json</c> in the local cache folder and in the Functions app's <c>vppevents</c> table, because Axle's
/// API shows only the current or next event. The battery controller plans from it and the energy history prices past
/// hours from it.
/// </summary>
internal class VppEventService : IVppEventSource
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(10);

    /// <summary>How far back events are kept and re-read from the Functions app at startup.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(400);

    private const string StorageFileName = "vpp-events.json";

    private static readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    private readonly IAxleClient _axle;
    private readonly IAxleTokenProvider _tokens;
    private readonly Notifications.IPushSendKeyProvider? _pushKeys;
    private readonly ISignalRConnectionService? _signalR;
    private readonly IVppEventApiClient _api;
    private readonly WebSynchronisationConfiguration _configuration;
    private readonly IScheduler _scheduler;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<VppEventService> _logger;
    private readonly IGracefulShutdownService _shutdownService;
    private readonly string? _path;
    private readonly SemaphoreSlim _lock = new(1, 1);

    private List<VppEventDto> _events = [];
    private readonly HashSet<string> _unsynced = new(StringComparer.Ordinal);
    private string? _lastPollError;
    private string? _tokenError;
    private DateTimeOffset? _lastPollAt;
    private bool? _lastPollOk;
    private bool _started;
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public event Func<Task>? EventsChanged;

    public VppEventService(IAxleClient axle, IAxleTokenProvider tokens, ISignalRConnectionService signalR, IVppEventApiClient api,
        WebSynchronisationConfiguration configuration, IScheduler scheduler, TimeProvider timeProvider, ILogger<VppEventService> logger,
        IGracefulShutdownService shutdownService, Notifications.IPushSendKeyProvider? pushKeys = null)
        : this(axle, tokens, signalR, api, configuration, scheduler, timeProvider, logger, shutdownService, Path.Combine(LocalStorageFolder.Resolve(), StorageFileName), pushKeys)
    {
    }

    /// <summary>For tests: <paramref name="path"/> null keeps nothing on disk.</summary>
    internal VppEventService(IAxleClient axle, IAxleTokenProvider tokens, ISignalRConnectionService? signalR, IVppEventApiClient api,
        WebSynchronisationConfiguration configuration, IScheduler scheduler, TimeProvider timeProvider, ILogger<VppEventService> logger,
        IGracefulShutdownService shutdownService, string? path, Notifications.IPushSendKeyProvider? pushKeys = null)
    {
        _axle = axle;
        _tokens = tokens;
        _pushKeys = pushKeys;
        _signalR = signalR;
        _api = api;
        _configuration = configuration;
        _scheduler = scheduler;
        _timeProvider = timeProvider;
        _logger = logger;
        _shutdownService = shutdownService;
        _path = path;
    }

    public void Start()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        LoadFromDisk();

        // A token entered on the website: the Functions app says so, and this fetches and decrypts it.
        _signalR?.On<JsonElement>("axle-token-set", async _ =>
        {
            await FetchWebTokenAsync();
            await PollAsync();
        });

        if (_signalR != null)
        {
            // A token entered while the connection was down would otherwise wait for the next restart.
            _signalR.ConnectionRestored += FetchWebTokenAsync;
        }

        // The push send key arriving (or the override changing) changes what the status says about it; say so now, not at the next poll.
        if (_pushKeys != null)
        {
            _pushKeys.Changed += ReportStatusAsync;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await MergeFromFunctionsAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not read the stored VPP events from the Functions app");
            }
            finally
            {
                _loaded.TrySetResult();
            }

            // One entered while this app was offline or restarting.
            await FetchWebTokenAsync();
            if (!_axle.IsConfigured)
            {
                _logger.LogWarning("No Axle token (none set from the website, and no Axle.Token in appsettings.secrets): VPP events will not be read. Stored events are still used");
            }

            await PollAsync();
        });

        _scheduler.SchedulePeriodic(PollInterval, async () =>
        {
            if (_shutdownService.ShutdownToken.IsCancellationRequested) return;
            await PollAsync();
        });
    }

    public async Task WhenLoadedAsync()
    {
        if (!_started)
        {
            return;
        }

        await Task.WhenAny(_loaded.Task, Task.Delay(TimeSpan.FromSeconds(60)));
    }

    public VppEvent? NextEvent(DateTimeOffset now) =>
        Snapshot().Where(e => e.End > now).OrderBy(e => e.Start).FirstOrDefault();

    public IReadOnlyList<VppEvent> EventsBetween(DateTimeOffset from, DateTimeOffset to) =>
        [.. Snapshot().Where(e => e.End > from && e.Start < to).OrderBy(e => e.Start)];

    public IReadOnlyList<VppEvent> CancelledEventsBetween(DateTimeOffset from, DateTimeOffset to)
    {
        List<VppEvent> result = [];
        foreach (VppEventDto dto in _events)
        {
            if (dto.Cancelled && TryToEvent(dto, out VppEvent? vppEvent) && vppEvent!.End > from && vppEvent.Start < to)
            {
                result.Add(vppEvent);
            }
        }

        return [.. result.OrderBy(e => e.Start)];
    }

    private List<VppEvent> Snapshot()
    {
        List<VppEventDto> events = _events;
        List<VppEvent> result = [];
        foreach (VppEventDto dto in events)
        {
            if (!dto.Cancelled && TryToEvent(dto, out VppEvent? vppEvent))
            {
                result.Add(vppEvent!);
            }
        }

        return result;
    }

    internal async Task PollAsync()
    {
        try
        {
            if (!_axle.IsConfigured)
            {
                // No token: nothing is read and the battery plans only from events already known (none, usually).
                _lastPollAt = null;
                _lastPollOk = null;
                await ReportStatusAsync();
                return;
            }

            AxlePollResult result = await _axle.GetEventAsync(_shutdownService.ShutdownToken);
            _lastPollAt = _timeProvider.GetUtcNow();
            _lastPollOk = result.Succeeded;
            if (!result.Succeeded)
            {
                // A refused or failing token leaves the known events alone: they were real when Axle announced them.
                if (result.Error != _lastPollError)
                {
                    _logger.LogWarning("Could not read Axle's VPP event: {Error}. Keeping the {Count} events already known", result.Error, _events.Count);
                }

                _lastPollError = result.Error;
                await ReportStatusAsync();
                return;
            }

            if (_lastPollError != null)
            {
                _logger.LogInformation("Reading Axle's VPP events again");
                _lastPollError = null;
            }

            List<VppEventDto> changed;
            await _lock.WaitAsync();
            try
            {
                List<VppEventDto> updated = _events.Select(Copy).ToList();
                changed = ApplyPoll(updated, _timeProvider.GetUtcNow(), result.Event, result.UpdatedAt);
                if (changed.Count > 0)
                {
                    _events = Prune(updated, _timeProvider.GetUtcNow());
                    SaveToDisk();
                }

                foreach (VppEventDto dto in changed)
                {
                    _unsynced.Add(dto.Start);
                }
            }
            finally
            {
                _lock.Release();
            }

            foreach (VppEventDto dto in changed)
            {
                _logger.LogInformation("VPP event {State}: {Direction} {Start} to {End}{OptedOut}",
                    dto.Cancelled ? "cancelled" : "announced or changed", dto.Direction, dto.Start, dto.End, dto.OptedOut ? " (opted out)" : string.Empty);
            }

            await UploadUnsyncedAsync();
            await ReportStatusAsync();

            if (changed.Count > 0 && EventsChanged != null)
            {
                await EventsChanged.Invoke();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error polling Axle for VPP events");
        }
    }

    /// <summary>
    /// Folds one poll into the known events and returns the ones that changed. Axle shows only the earliest event that
    /// has not ended, so any known event that has not started yet and starts before the one shown (or every such event,
    /// when none is shown) has been withdrawn, and is marked cancelled. A cancelled event shown again comes back.
    /// </summary>
    internal static List<VppEventDto> ApplyPoll(List<VppEventDto> events, DateTimeOffset now, VppEvent? shown, DateTimeOffset? updatedAt)
    {
        List<VppEventDto> changed = [];

        if (shown != null)
        {
            string start = FormatInstant(shown.Start);
            string end = FormatInstant(shown.End);
            string direction = shown.Direction == VppEventDirection.Export ? "export" : "import";
            VppEventDto? existing = events.FirstOrDefault(e => SameInstant(e.Start, shown.Start));
            if (existing == null)
            {
                VppEventDto added = new()
                {
                    Start = start,
                    End = end,
                    Direction = direction,
                    OptedOut = shown.OptedOut,
                    FirstSeen = FormatInstant(now),
                    UpdatedAt = updatedAt.HasValue ? FormatInstant(updatedAt.Value) : null
                };
                events.Add(added);
                changed.Add(added);
            }
            else if (!SameInstant(existing.End, shown.End) || existing.Direction != direction || existing.OptedOut != shown.OptedOut || existing.Cancelled)
            {
                existing.End = end;
                existing.Direction = direction;
                existing.OptedOut = shown.OptedOut;
                existing.Cancelled = false;
                existing.UpdatedAt = updatedAt.HasValue ? FormatInstant(updatedAt.Value) : existing.UpdatedAt;
                changed.Add(existing);
            }
        }

        foreach (VppEventDto dto in events)
        {
            if (dto.Cancelled || !TryParseInstant(dto.Start, out DateTimeOffset start) || start <= now)
            {
                continue;
            }

            if (shown == null || start < shown.Start)
            {
                dto.Cancelled = true;
                changed.Add(dto);
            }
        }

        return changed;
    }

    /// <summary>Applies the newest token entered on the website, if this app has not already.</summary>
    internal async Task FetchWebTokenAsync()
    {
        try
        {
            if (string.IsNullOrEmpty(_configuration.HouseId))
            {
                return;
            }

            AxleTokenDto? token = await _api.GetTokenAsync(_configuration.HouseId);
            if (token == null || token.SetAt == null || token.SetAt == _tokens.AppliedSetAt)
            {
                return;
            }

            _tokenError = _tokens.Apply(token, out string? error) ? null : error;
            if (_tokenError != null)
            {
                _logger.LogWarning("{Error}", _tokenError);
            }

            // A new token deserves a fresh start: an error from the old one no longer applies.
            _lastPollError = null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error applying the Axle token entered on the website");
        }
    }

    private async Task ReportStatusAsync()
    {
        if (string.IsNullOrEmpty(_configuration.HouseId))
        {
            return;
        }

        AxleStatusDto status = new()
        {
            PublicKey = _tokens.PublicKey,
            TokenSource = _tokens.Source,
            TokenSetAt = _tokens.AppliedSetAt,
            LastPollAt = _lastPollAt.HasValue ? FormatInstant(_lastPollAt.Value) : null,
            LastPollOk = _lastPollOk,
            LastError = _tokenError ?? (_lastPollOk == false ? _lastPollError : null),
            PushKeySource = _pushKeys?.Source
        };

        await _api.PostStatusAsync(_configuration.HouseId, status);
    }

    private async Task MergeFromFunctionsAsync()
    {
        if (string.IsNullOrEmpty(_configuration.HouseId))
        {
            return;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        List<VppEventDto>? stored = await _api.GetEventsAsync(_configuration.HouseId, now - KeepFor, now.AddDays(7));
        if (stored == null || stored.Count == 0)
        {
            return;
        }

        bool added = false;
        await _lock.WaitAsync();
        try
        {
            List<VppEventDto> merged = _events.Select(Copy).ToList();
            foreach (VppEventDto dto in stored)
            {
                if (!TryParseInstant(dto.Start, out DateTimeOffset start) || merged.Any(e => SameInstant(e.Start, start)))
                {
                    continue;
                }

                merged.Add(dto);
                added = true;
            }

            if (added)
            {
                _events = Prune(merged, now);
                SaveToDisk();
            }
        }
        finally
        {
            _lock.Release();
        }

        if (added)
        {
            _logger.LogInformation("Read {Count} stored VPP events from the Functions app", stored.Count);
            if (EventsChanged != null)
            {
                await EventsChanged.Invoke();
            }
        }
    }

    private async Task UploadUnsyncedAsync()
    {
        if (_unsynced.Count == 0 || string.IsNullOrEmpty(_configuration.HouseId))
        {
            return;
        }

        List<VppEventDto> toSend = [.. _events.Where(e => _unsynced.Contains(e.Start)).Select(Copy)];
        if (toSend.Count == 0)
        {
            _unsynced.Clear();
            return;
        }

        if (await _api.PostEventsAsync(_configuration.HouseId, toSend))
        {
            foreach (VppEventDto dto in toSend)
            {
                _unsynced.Remove(dto.Start);
            }
        }
    }

    private static List<VppEventDto> Prune(List<VppEventDto> events, DateTimeOffset now) =>
        [.. events.Where(e => !TryParseInstant(e.End, out DateTimeOffset end) || end > now - KeepFor)
            .OrderBy(e => e.Start, StringComparer.Ordinal)];

    private void LoadFromDisk()
    {
        if (_path == null || !File.Exists(_path))
        {
            return;
        }

        try
        {
            _events = JsonSerializer.Deserialize<List<VppEventDto>>(File.ReadAllText(_path), _jsonOptions) ?? [];
            _logger.LogInformation("Loaded {Count} VPP events from {Path}", _events.Count, _path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read {Path}; starting with no VPP events until Axle and the Functions app are read", _path);
        }
    }

    private void SaveToDisk()
    {
        if (_path == null)
        {
            return;
        }

        try
        {
            File.WriteAllText(_path, JsonSerializer.Serialize(_events, _jsonOptions));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not write {Path}", _path);
        }
    }

    internal static bool TryToEvent(VppEventDto dto, out VppEvent? vppEvent)
    {
        vppEvent = null;
        if (!TryParseInstant(dto.Start, out DateTimeOffset start) || !TryParseInstant(dto.End, out DateTimeOffset end) || end <= start)
        {
            return false;
        }

        VppEventDirection direction = string.Equals(dto.Direction, "import", StringComparison.OrdinalIgnoreCase)
            ? VppEventDirection.Import
            : VppEventDirection.Export;
        vppEvent = new VppEvent(start, end, direction, dto.OptedOut);
        return true;
    }

    private static VppEventDto Copy(VppEventDto dto) => new()
    {
        Start = dto.Start,
        End = dto.End,
        Direction = dto.Direction,
        OptedOut = dto.OptedOut,
        Cancelled = dto.Cancelled,
        FirstSeen = dto.FirstSeen,
        UpdatedAt = dto.UpdatedAt
    };

    private static bool SameInstant(string value, DateTimeOffset instant) =>
        TryParseInstant(value, out DateTimeOffset parsed) && parsed == instant;

    private static string FormatInstant(DateTimeOffset instant) => instant.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static bool TryParseInstant(string? value, out DateTimeOffset instant) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out instant);
}
