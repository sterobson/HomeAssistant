using HomeAssistant.Devices.CarChargers;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Vpp;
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

/// <summary>The Happy Hours the plan may treat as free, and the Power Ups the account is in.</summary>
public interface IHappyHours
{
    /// <summary>Hours the app booked and Octopus lists, from the earliest. An hour booked by hand is not among them.</summary>
    IReadOnlyList<HappyHourWindow> Booked { get; }

    /// <summary>The joined Power Ups of the last fortnight and to come (<see cref="HappyHours.JoinedPowerUps"/>), from the earliest.</summary>
    IReadOnlyList<PowerUpWindow> PowerUps { get; }

    event Action? Changed;
}

/// <summary>
/// The booked hours and joined Power Ups, on their own so that the planner can read them while the booking service, which asks the planner what each
/// slot is worth, writes them.
/// </summary>
public sealed class HappyHourBookings : IHappyHours
{
    private volatile IReadOnlyList<HappyHourWindow> _booked = [];

    public IReadOnlyList<HappyHourWindow> Booked => _booked;

    private volatile IReadOnlyList<PowerUpWindow> _powerUps = [];

    public IReadOnlyList<PowerUpWindow> PowerUps => _powerUps;

    public event Action? Changed;

    internal void Set(IReadOnlyList<HappyHourWindow> booked, IReadOnlyList<PowerUpWindow>? powerUps = null)
    {
        IReadOnlyList<PowerUpWindow> joined = powerUps ?? [];
        if (_booked.SequenceEqual(booked) && _powerUps.SequenceEqual(joined))
        {
            return;
        }

        _booked = booked;
        _powerUps = joined;
        Changed?.Invoke();
    }
}

/// <summary>What became of the app's last request to book a slot.</summary>
public enum HappyHourOutcome
{
    /// <summary>Sent, with no outcome recorded (the app stopped part-way). Never sent again.</summary>
    Sent,

    /// <summary>Home Assistant reported success. Never sent again.</summary>
    Accepted,

    /// <summary>Home Assistant reported an error, or did not answer. Tried again a few times while the slot is still offered.</summary>
    Refused,
}

/// <summary>One slot the app asked to book, as kept in <c>happy-hours.json</c>.</summary>
public class HappyHourRecord
{
    public string Id { get; set; } = string.Empty;
    public string? Code { get; set; }
    public DateTimeOffset Start { get; set; }
    public DateTimeOffset End { get; set; }
    public HappyHourOutcome Outcome { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset LastAttemptAt { get; set; }

    /// <summary>Octopus lists it among the account's events: the only proof it is booked.</summary>
    public bool Listed { get; set; }

    public bool WarnedUnlisted { get; set; }

    /// <summary>It is, or may be, booked, so it has been spent: it counts towards the weekend and the hours left.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Spent => Listed || Outcome != HappyHourOutcome.Refused;
}

/// <summary>
/// Books Octoplus weekend Happy Hours when the account has hours to spend and slots are offered (owner, 2026-12-08): at most the hours
/// the sensor shows and two a weekend, the slot where free import is worth most (room in the battery, and the car), the earliest of
/// equals. A booking spends tokens and no way to cancel one is known, so it is stricter than joining a Power Down: the attempt is
/// saved before it is sent, only one the integration refused is sent again, and the plan treats an hour as free only once Octopus
/// lists it.
/// </summary>
public sealed class HappyHourService
{
    private const string FileName = "happy-hours.json";

    /// <summary>How long after a request nothing else is booked unless Octopus lists it, so the hours left have been read again.</summary>
    internal static readonly TimeSpan ConfirmWithin = TimeSpan.FromMinutes(20);

    internal const int MaxAttempts = 3;

    /// <summary>Between two tries at one slot.</summary>
    internal static readonly TimeSpan SameSlotRetry = TimeSpan.FromMinutes(30);

    /// <summary>Between a refusal and a try at any other slot.</summary>
    internal static readonly TimeSpan AfterRefusal = TimeSpan.FromMinutes(5);

    /// <summary>A slot this close to starting is not booked.</summary>
    private static readonly TimeSpan Lead = TimeSpan.FromMinutes(5);

    /// <summary>No booking in the first minutes after a start, while VPP events, Power Downs and the projection are still being read.</summary>
    private static readonly TimeSpan SettleAfterStart = TimeSpan.FromMinutes(5);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly IHaContext _ha;
    private readonly IDeviceSettingsPersistenceService _settings;
    private readonly IVppEventSource _vpp;
    private readonly IPowerDownSessions _powerDowns;
    private readonly IAutoPlanService _plans;
    private readonly ICarCharger _car;
    private readonly HappyHourBookings _bookings;
    private readonly TimeProvider _time;
    private readonly IScheduler _scheduler;
    private readonly IGracefulShutdownService _shutdown;
    private readonly ILogger<HappyHourService> _logger;
    private readonly string? _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<HappyHourRecord> _records;
    private DateTimeOffset? _startedAt;
    private IReadOnlyList<PowerUpWindow> _powerUps = [];

    /// <summary>How long the app keeps what it asked for, and so how far back a Power Up can be told from a Happy Hour.</summary>
    private const int KeepDays = 14;

    public HappyHourService(IHaContext ha, IDeviceSettingsPersistenceService settings, IVppEventSource vpp, IPowerDownSessions powerDowns,
        IAutoPlanService plans, ICarCharger car, HappyHourBookings bookings, TimeProvider time, IScheduler scheduler,
        IGracefulShutdownService shutdown, ILogger<HappyHourService> logger)
        : this(ha, settings, vpp, powerDowns, plans, car, bookings, time, scheduler, shutdown, logger,
            Path.Combine(LocalStorageFolder.Resolve(), FileName))
    {
    }

    /// <summary>For tests: <paramref name="path"/> null keeps nothing on disk.</summary>
    internal HappyHourService(IHaContext ha, IDeviceSettingsPersistenceService settings, IVppEventSource vpp, IPowerDownSessions powerDowns,
        IAutoPlanService plans, ICarCharger car, HappyHourBookings bookings, TimeProvider time, IScheduler scheduler,
        IGracefulShutdownService shutdown, ILogger<HappyHourService> logger, string? path)
    {
        _ha = ha;
        _settings = settings;
        _vpp = vpp;
        _powerDowns = powerDowns;
        _plans = plans;
        _car = car;
        _bookings = bookings;
        _time = time;
        _scheduler = scheduler;
        _shutdown = shutdown;
        _logger = logger;
        _path = path;
        _records = Load();
        Publish(Windows());
    }

    internal IReadOnlyList<HappyHourRecord> Records => _records;

    public void Start()
    {
        _startedAt = _time.GetUtcNow();
        CancellationToken stopping = _shutdown.ShutdownToken;

        void Check()
        {
            if (!stopping.IsCancellationRequested)
            {
                _ = CheckSafelyAsync();
            }
        }

        _scheduler.Schedule(TimeSpan.FromSeconds(30), Check);
        _scheduler.SchedulePeriodic(TimeSpan.FromMinutes(1), Check);
        _ha.StateAllChanges()
            .Where(c => c.Entity.EntityId is { } id && (HappyHours.IsEventsEntity(id) || HappyHours.IsHoursSensor(id)))
            .Subscribe(change => Check());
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
            _logger.LogDebug("Ignoring a Happy Hour check - app context has been disposed");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error checking for Octoplus Happy Hours");
        }
    }

    /// <summary>Reads what Octopus lists, then books one slot if one should be.</summary>
    internal async Task CheckAsync()
    {
        // An instance the app has finished with can still hear a settings change (HOME-ASSISTANT.md gotcha 58): it must not book,
        // or write over what the running one keeps.
        if (_shutdown.ShutdownToken.IsCancellationRequested)
        {
            return;
        }

        List<HappyHourWindow> booked;
        await _gate.WaitAsync();
        try
        {
            DateTimeOffset now = _time.GetUtcNow();
            PowerUpEntity? entity = ReadEntity();
            bool dirty = _records.RemoveAll(r => r.End < now.AddDays(-KeepDays)) > 0;
            if (entity != null)
            {
                dirty |= Confirm(entity, now);
            }

            if (dirty)
            {
                Save();
            }

            DeviceSettingsDto settings = await _settings.GetSettingsAsync() ?? new DeviceSettingsDto();
            bool enabled = settings.Battery?.HappyHourBooking ?? true;
            bool settled = _startedAt == null || now - _startedAt >= SettleAfterStart;
            if (enabled && settled && entity != null)
            {
                await BookOneAsync(entity, settings, now);
            }

            // An unreadable entity keeps what was last seen.
            if (entity != null)
            {
                _powerUps = HappyHours.JoinedPowerUps(entity, [.. _records.Select(r => new HappyHourWindow(r.Start, r.End))],
                    now.AddDays(-KeepDays));
            }

            booked = Windows();
        }
        finally
        {
            _gate.Release();
        }

        // Outside the lock: whoever hears of it re-plans.
        Publish(booked);
    }

    private PowerUpEntity? ReadEntity()
    {
        foreach (Entity entity in _ha.GetAllEntities())
        {
            if (HappyHours.IsEventsEntity(entity.EntityId) && HappyHours.Parse(entity.EntityId, _ha.GetState(entity.EntityId)) is { } parsed)
            {
                return parsed;
            }
        }

        return null;
    }

    /// <summary>
    /// Marks what Octopus lists. A joined event has no code (a free electricity session has one), and is matched on its times and its
    /// id, or on its times alone: whether the id offered is the id listed once booked has not been seen.
    /// </summary>
    private bool Confirm(PowerUpEntity entity, DateTimeOffset now)
    {
        bool changed = false;
        foreach (HappyHourRecord record in _records.Where(r => r.End > now))
        {
            bool listed = entity.Events.Any(e => e.Start == record.Start && e.End == record.End && (e.Id == record.Id || e.Code == null));
            if (listed && !record.Listed)
            {
                record.Listed = true;
                changed = true;
                _logger.LogInformation("Happy Hour booked: {Start:u} to {End:u}, listed by Octopus; the plan treats its import as free",
                    record.Start, record.End);
            }
            else if (!listed && record.Listed && record.Start > now && entity.Events.Count > 0)
            {
                record.Listed = false;
                changed = true;
                _logger.LogWarning("Happy Hour {Start:u} is no longer listed by Octopus, so it is no longer planned as free", record.Start);
            }
            else if (!listed && record.Outcome != HappyHourOutcome.Refused && !record.WarnedUnlisted && now - record.LastAttemptAt >= ConfirmWithin)
            {
                record.WarnedUnlisted = true;
                changed = true;
                _logger.LogWarning("Asked to book the Happy Hour at {Start:u} at {At:u}, but Octopus does not list it. It is not asked again "
                    + "and not planned as free: check the Octopus app", record.Start, record.LastAttemptAt);
            }
        }

        return changed;
    }

    private async Task BookOneAsync(PowerUpEntity entity, DeviceSettingsDto settings, DateTimeOffset now)
    {
        int hours = HappyHours.BookableHours(_ha.GetState(HappyHours.HoursSensorFor(entity.EntityId))?.State) ?? 0;

        // Requests not yet listed have been spent as far as is known, though the sensor may not show it yet.
        hours -= _records.Count(r => !r.Listed && r.Outcome != HappyHourOutcome.Refused && r.Start > now);
        if (hours <= 0
            || _records.Any(r => !r.Listed && r.Outcome != HappyHourOutcome.Refused && now - r.LastAttemptAt < ConfirmWithin)
            || _records.Any(r => r.Outcome == HappyHourOutcome.Refused && !r.Listed && now - r.LastAttemptAt < AfterRefusal))
        {
            return;
        }

        PowerUpEvent? choice = Choose(entity, settings, now);
        if (choice == null)
        {
            return;
        }

        if (_ha is not IConfirmedServiceCaller caller)
        {
            _logger.LogWarning("Not booking a Happy Hour: there is no way to hear whether Home Assistant accepted it");
            return;
        }

        HappyHourRecord? record = _records.FirstOrDefault(r => r.Id == choice.Id);
        if (record == null)
        {
            record = new HappyHourRecord { Id = choice.Id };
            _records.Add(record);
        }

        record.Code = choice.Code;
        record.Start = choice.Start;
        record.End = choice.End;
        record.Outcome = HappyHourOutcome.Sent;
        record.Attempts++;
        record.LastAttemptAt = now;
        if (!Save())
        {
            // Without the record a restart could spend the tokens twice.
            record.Outcome = HappyHourOutcome.Refused;
            return;
        }

        bool ok;
        try
        {
            ok = await caller.CallServiceConfirmedAsync("octopus_energy", "join_octoplus_weekend_happy_hour_event",
                ServiceTarget.FromEntity(entity.EntityId), new { event_code = choice.Code });
        }
        catch (Exception ex)
        {
            // Not known whether it was booked, so it stays "sent" and is not asked again.
            _logger.LogWarning(ex, "Error booking the Happy Hour at {Start:u}", choice.Start);
            return;
        }

        record.Outcome = ok ? HappyHourOutcome.Accepted : HappyHourOutcome.Refused;
        Save();
        if (ok)
        {
            _logger.LogInformation("Asked to book the Happy Hour {Start:u} to {End:u}; waiting for Octopus to list it", choice.Start, choice.End);
        }
        else
        {
            _logger.LogWarning("Could not book the Happy Hour at {Start:u} (try {Attempt} of {Max}); Home Assistant's log says why. "
                + "The slot may be full, or cost more tokens than the sensor assumes", choice.Start, record.Attempts, MaxAttempts);
        }
    }

    private PowerUpEvent? Choose(PowerUpEntity entity, DeviceSettingsDto settings, DateTimeOffset now)
    {
        TimeZoneInfo zone = _time.LocalTimeZone;

        // What is already booked, by the app or by hand: its own spent requests, and the account's joined events at a weekend (which
        // may include another kind of turn-up event, so this errs towards booking less).
        List<(DateTimeOffset Start, DateTimeOffset End)> taken =
        [
            .. _records.Where(r => r.Spent).Select(r => (r.Start, r.End))
                .Concat(entity.Events.Where(e => e.Code == null && HappyHours.IsSaturdayOrSunday(e.Start, zone)).Select(e => (e.Start, e.End)))
                .Distinct()
        ];

        IReadOnlyList<VppEvent> events = _vpp.EventsBetween(now, now.AddDays(30));
        List<PowerUpEvent> candidates =
        [
            .. entity.Available.Where(e => !string.IsNullOrEmpty(e.Code)
                && !HappyHours.IsFull(e)
                && e.Start > now + Lead
                && !taken.Any(t => t.Start < e.End && t.End > e.Start)
                && taken.Count(t => HappyHours.WeekendOf(t.Start, zone) == HappyHours.WeekendOf(e.Start, zone)) < HappyHours.MaxPerWeekend
                // A VPP export event comes first, then a Power Down: free import is no use in either.
                && !PowerDownRules.VppExportBetween(events, e.Start, e.End)
                && PowerDownRules.JoinedBetween(_powerDowns.Sessions, e.Start, e.End) == null
                && MayTry(e, now))
        ];

        return HappyHours.Pick(candidates, c => WorthKwh(c, settings, now));
    }

    private bool MayTry(PowerUpEvent e, DateTimeOffset now) =>
        _records.FirstOrDefault(r => r.Id == e.Id) is not { } record
        || (!record.Spent && record.Attempts < MaxAttempts && now - record.LastAttemptAt >= SameSlotRetry);

    /// <summary>
    /// How much free energy the house could take in the slot: the room the projection expects in the battery, up to what can be charged
    /// in the time, and the car where a charge is expected then, or it is plugged in and the slot is within a day.
    /// </summary>
    internal double WorthKwh(PowerUpEvent slot, DeviceSettingsDto settings, DateTimeOffset now)
    {
        double hours = (slot.End - slot.Start).TotalHours;
        double worth = 0;
        PlannedSlot? planned = _plans.LatestProjection?.Plan.Slots.FirstOrDefault(s => s.Start <= slot.Start && s.Start.AddHours(s.Hours) > slot.Start);
        if (planned != null && settings.Battery?.BatteryCapacityKwh is { } capacity && capacity > 0)
        {
            worth += Math.Clamp(capacity - planned.SocStartKwh, 0, BatteryControlService.VppMaxChargeKw * hours);
        }

        double car = ExpectedCarCharging.Expand(settings.CarCharger?.ExpectedCharging, _time.LocalTimeZone, slot.Start, slot.End)
            .Sum(s => s.KwhBetween(slot.Start, slot.End));
        if (car <= 0 && slot.Start - now <= TimeSpan.FromDays(1) && _car.IsPluggedIn == true)
        {
            car = ExpectedCarCharging.DefaultKw * hours;
        }

        return worth + car;
    }

    /// <summary>The listed hours not yet long over. The setting stops booking, not the use of an hour already paid for.</summary>
    private List<HappyHourWindow> Windows()
    {
        DateTimeOffset now = _time.GetUtcNow();
        return [.. _records.Where(r => r.Listed && r.End > now).OrderBy(r => r.Start).Select(r => new HappyHourWindow(r.Start, r.End))];
    }

    private void Publish(List<HappyHourWindow> booked) => _bookings.Set(booked, _powerUps);

    private List<HappyHourRecord> Load()
    {
        if (_path == null || !File.Exists(_path))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<HappyHourRecord>>(File.ReadAllText(_path), Json) ?? [];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read {Path}; Happy Hours already booked are not planned as free", _path);
            return [];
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
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(_records, Json));
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save {Path}", _path);
            return false;
        }
    }
}
