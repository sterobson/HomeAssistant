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
/// Decides when to send a push notification and asks the Functions app to send it (owner, 2026-12-02). Every minute, and
/// whenever the VPP events change, it feeds what the app knows (the projection, the VPP events, the settings) to
/// <see cref="NotificationDecider"/> and posts each notification it returns. A notification counts as sent, and is
/// remembered across restarts, only once the Functions app has accepted it: a failure is tried again after a few
/// minutes, never marked sent.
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
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Dictionary<string, DateTimeOffset> _retryNotBefore = new(StringComparer.Ordinal);
    private bool _started;

    public PushNotificationService(IAutoPlanService autoPlans, IVppEventSource vppEvents, IDeviceSettingsPersistenceService deviceSettings,
        Devices.Batteries.IHomeBattery battery, IPushNotificationApiClient api, INotificationSentStore sent,
        WebSynchronisationConfiguration webConfiguration, TimeProvider timeProvider, IScheduler scheduler,
        ILogger<PushNotificationService> logger, IGracefulShutdownService shutdownService)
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
            NotificationInputs inputs = new(
                now,
                _timeProvider.LocalTimeZone,
                NotificationSettings.From(settings?.Notifications),
                _vppEvents.EventsBetween(now, now.AddDays(14)),
                ProjectedSlots(now),
                settings?.Battery?.MinDischargePercent ?? BatteryControlService.VppDefaultFloorPercent);

            foreach (NotificationCandidate candidate in NotificationDecider.Decide(inputs, _sent.Keys))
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
                    TtlSeconds = candidate.TtlSeconds
                };

                if (await _api.SendAsync(_webConfiguration.HouseId, request))
                {
                    _retryNotBefore.Remove(candidate.Key);
                    await _sent.MarkSentAsync(candidate.Key, now);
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
