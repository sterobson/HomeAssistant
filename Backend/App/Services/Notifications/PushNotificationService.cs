using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared;
using HomeAssistant.Shared.Notifications;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Concurrency;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Notifications;

/// <summary>
/// Decides when to send a push notification and asks the Functions app to send it (owner, 2026-12-02; the types are
/// <c>docs/NOTIFICATIONS-PLAN.md</c>). Every minute, and whenever the VPP events change, it gathers what the app knows (the
/// projection, the VPP events, the inverter, the heating, the device batteries, the settings) and feeds it to
/// <see cref="NotificationDecider"/>, then posts each notification that returns. A notification counts as sent, and is
/// remembered across restarts, only once the Functions app has accepted it: a failure is tried again after a few minutes,
/// never marked sent. (The "house app stopped reporting" alert is not decided here: this app cannot report its own death. A
/// timer in the Functions app does.)
/// </summary>
internal class PushNotificationService
{
    public static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);

    /// <summary>After a failed post, that notification waits this long before the next try.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(5);

    /// <summary>A projection older than this is not trusted: its planning has stopped, so what it predicts is out of date.</summary>
    public static readonly TimeSpan MaxProjectionAge = TimeSpan.FromHours(1);

    private readonly IAutoPlanService _autoPlans;
    private readonly IVppEventSource _vppEvents;
    private readonly IDeviceSettingsPersistenceService _deviceSettings;
    private readonly Devices.Batteries.IHomeBattery _battery;
    private readonly IPushNotificationApiClient _api;
    private readonly INotificationSentStore _sent;
    private readonly WebSynchronisationConfiguration _webConfiguration;
    private readonly TimeProvider _timeProvider;
    private readonly IScheduler _scheduler;
    private readonly ILogger<PushNotificationService> _logger;
    private readonly IGracefulShutdownService _shutdownService;
    private readonly IInverterHealthSource? _inverter;
    private readonly IHeatingFacts? _heating;
    private readonly IVppHourLedger? _vppHours;
    private readonly IPriceHealthSource? _prices;
    private readonly IDeviceBatteryLevels? _deviceBatteries;
    private readonly EpisodeLedger _episodes;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Dictionary<string, DateTimeOffset> _retryNotBefore = new(StringComparer.Ordinal);
    private bool _started;

    public PushNotificationService(IAutoPlanService autoPlans, IVppEventSource vppEvents, IDeviceSettingsPersistenceService deviceSettings,
        Devices.Batteries.IHomeBattery battery, IPushNotificationApiClient api, INotificationSentStore sent,
        WebSynchronisationConfiguration webConfiguration, TimeProvider timeProvider, IScheduler scheduler,
        ILogger<PushNotificationService> logger, IGracefulShutdownService shutdownService,
        IInverterHealthSource? inverter = null, IHeatingFacts? heating = null, IVppHourLedger? vppHours = null,
        IDeviceBatteryLevels? deviceBatteries = null, EpisodeLedger? episodes = null, IPriceHealthSource? prices = null)
    {
        _autoPlans = autoPlans;
        _vppEvents = vppEvents;
        _deviceSettings = deviceSettings;
        _battery = battery;
        _api = api;
        _sent = sent;
        _webConfiguration = webConfiguration;
        _timeProvider = timeProvider;
        _scheduler = scheduler;
        _logger = logger;
        _shutdownService = shutdownService;
        _inverter = inverter;
        _heating = heating;
        _vppHours = vppHours;
        _prices = prices;
        _deviceBatteries = deviceBatteries;
        _episodes = episodes ?? new EpisodeLedger(null, null);
    }

    public void Start()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        _vppEvents.EventsChanged += CheckAsync;
        _scheduler.SchedulePeriodic(CheckInterval, async () =>
        {
            if (_shutdownService.ShutdownToken.IsCancellationRequested) return;
            await CheckAsync();
        });
    }

    /// <summary>One look at what is worth telling the owner. Never throws: a notification is not worth upsetting the heating or battery for.</summary>
    internal async Task CheckAsync()
    {
        if (string.IsNullOrEmpty(_webConfiguration.HouseId) || !await _lock.WaitAsync(0))
        {
            return;
        }

        try
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            DeviceSettingsDto? settings = await _deviceSettings.GetSettingsAsync();
            NotificationInputs gathered = new(
                now,
                _timeProvider.LocalTimeZone,
                NotificationSettingsMapper.From(settings?.Notifications),
                _vppEvents.EventsBetween(now, now.AddDays(14)),
                ProjectedSlots(now),
                settings?.Battery?.MinDischargePercent ?? BatteryControlService.VppDefaultFloorPercent,
                GatherFacts(now));

            // Which ongoing conditions there are, so the ledger can say when each began (an alert is one per outage).
            IReadOnlyDictionary<string, DateTimeOffset> starts = _episodes.Update(NotificationDecider.ActiveEpisodeKeys(gathered), now);
            NotificationInputs inputs = gathered with { EpisodeStarts = starts };

            foreach (NotificationCandidate candidate in NotificationDecider.Decide(inputs, _sent.Sent,
                held => _logger.LogDebug("Holding the {Type} notification back: the hourly limit is reached", held.Type)))
            {
                if (_retryNotBefore.TryGetValue(candidate.Key, out DateTimeOffset notBefore) && now < notBefore)
                {
                    continue;
                }

                PushSendRequestDto request = new()
                {
                    Type = candidate.Type,
                    Title = candidate.Title,
                    Body = candidate.Body,
                    Url = candidate.Url,
                    Tag = candidate.Key,
                    TtlSeconds = candidate.TtlSeconds,
                    Urgency = candidate.BypassQuietHours ? "high" : null
                };

                if (await _api.SendAsync(_webConfiguration.HouseId, request))
                {
                    _retryNotBefore.Remove(candidate.Key);
                    await _sent.MarkSentAsync(candidate.Key, now, candidate.AlsoMarkSent);
                    _logger.LogInformation("Sent a {Type} push notification: {Body}", candidate.Type, candidate.Body);
                }
                else
                {
                    _retryNotBefore[candidate.Key] = now + RetryAfter;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not check whether a push notification is due");
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>What the inverter, the heating, the devices and the VPP events say, each as far as it is known.</summary>
    private NotificationFacts GatherFacts(DateTimeOffset now)
    {
        List<VppResultFact> results = [];
        foreach (VppEvent ended in _vppEvents.EventsBetween(now - NotificationDecider.ResultValidFor, now)
            .Where(e => e.End <= now && e.Direction == VppEventDirection.Export))
        {
            (double ExportKwh, double EarningsPence)? total = _vppHours?.Total(ended.Start, ended.End);
            results.Add(new VppResultFact(ended, total?.ExportKwh, total?.EarningsPence));
        }

        HeatingFactsSnapshot heating = _heating?.Current ?? HeatingFactsSnapshot.Empty;
        List<LowBattery> low = _deviceBatteries == null
            ? []
            : LowBatteryRule.Find(_deviceBatteries.History(),
                id => _episodes.WasActive(NotificationDecider.EpisodeKey(NotificationTypes.DeviceBatteryLow, id), now));

        return new NotificationFacts(
            _inverter?.GetInverterFacts(),
            heating.SilentThermometers,
            heating.ValveFindings,
            heating.InRelayMode,
            heating.RelayUnavailable,
            low,
            results,
            _vppEvents.CancelledEventsBetween(now, now.AddDays(14)),
            _prices?.GetPriceFacts());
    }

    private IReadOnlyList<ProjectedSlot> ProjectedSlots(DateTimeOffset now)
    {
        AutoProjection? projection = _autoPlans.LatestProjection;
        double capacity = _battery.BatteryCapacitykWh;
        if (projection == null || capacity <= 0 || now - projection.MadeAt > MaxProjectionAge)
        {
            return [];
        }

        return ToProjectedSlots(projection, capacity, now);
    }

    /// <summary>
    /// The projection's slots from <paramref name="now"/> on. The projection's <c>Slots</c> (prices, events) and its plan's
    /// <c>Slots</c> (what the plan does) run in step, as <see cref="ProjectionPoints.Hourly"/> relies on.
    /// </summary>
    internal static List<ProjectedSlot> ToProjectedSlots(AutoProjection projection, double capacityKwh, DateTimeOffset now)
    {
        List<ProjectedSlot> slots = [];
        int count = Math.Min(projection.Slots.Count, projection.Plan.Slots.Count);
        for (int i = 0; i < count; i++)
        {
            AutoSlot input = projection.Slots[i];
            PlannedSlot planned = projection.Plan.Slots[i];
            if (planned.Start.AddHours(planned.Hours) <= now)
            {
                continue;
            }

            slots.Add(new ProjectedSlot(planned.Start, planned.Hours, input.ImportPence, input.ExportPence, planned.ImportKwh, planned.ClippedKwh,
                planned.SocStartKwh / capacityKwh * 100, planned.SocEndKwh / capacityKwh * 100));
        }

        return slots;
    }
}
