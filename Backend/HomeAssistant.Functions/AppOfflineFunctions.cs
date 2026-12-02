using HomeAssistant.Functions.Models;
using HomeAssistant.Functions.Services;
using HomeAssistant.Shared.Notifications;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using System.Globalization;

namespace HomeAssistant.Functions;

/// <summary>
/// Tells the owner when a house's NetDaemon app has stopped reporting (owner, 2026-12-02; <c>docs/NOTIFICATIONS-PLAN.md</c>,
/// type 9). The app cannot report its own death, so this timer looks for its signs of life in storage. All the decisions
/// are <see cref="AppOfflineDecider"/>; this class reads storage, sends, and stores the outage state.
/// </summary>
public class AppOfflineFunctions
{
    private readonly ILogger<AppOfflineFunctions> _logger;
    private readonly PushSender _sender;
    private readonly PushSubscriptionStorageService _subscriptions;
    private readonly BatteryHistoryStorageService _batteryHistory;
    private readonly RoomStateStorageService _roomStates;
    private readonly AppReleaseStorageService _appReleases;
    private readonly DeviceSettingsStorageService _deviceSettings;
    private readonly AppOfflineStorageService _state;

    public AppOfflineFunctions(ILogger<AppOfflineFunctions> logger, PushSender sender)
    {
        _logger = logger;
        _sender = sender;

        string connectionString = Environment.GetEnvironmentVariable("ScheduleStorageConnectionString")
            ?? throw new InvalidOperationException("ScheduleStorageConnectionString not configured");

        _subscriptions = new PushSubscriptionStorageService(connectionString, logger);
        _batteryHistory = new BatteryHistoryStorageService(connectionString, logger);
        _roomStates = new RoomStateStorageService(connectionString);
        _appReleases = new AppReleaseStorageService(connectionString);
        _deviceSettings = new DeviceSettingsStorageService(connectionString);
        _state = new AppOfflineStorageService(connectionString, logger);
    }

    /// <summary>
    /// Every 6 hours at 01:30, 07:30, 13:30 and 19:30 UTC (owner, 2026-12-02), chosen so that the first run after the
    /// default quiet hours (23:00 to 07:00 local) is 07:30 UTC (08:30 in summer), and no run falls just before they start.
    /// An outage is noticed at the next run, so up to 6 hours late.
    /// </summary>
    [Function("AppOfflineCheck")]
    public async Task Run([TimerTrigger("0 30 1,7,13,19 * * *")] TimerInfo timerInfo, CancellationToken cancellationToken)
    {
        try
        {
            if (!_sender.IsConfigured)
            {
                _logger.LogDebug("Push is not configured: the app-offline check does nothing");
                return;
            }

            List<string> houseIds = await _subscriptions.GetHouseIdsAsync();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            TimeZoneInfo zone = AppOfflineDecider.LondonTimeZone();

            foreach (string houseId in houseIds)
            {
                // One house failing must not stop the others.
                try
                {
                    await CheckHouseAsync(houseId, now, zone, cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "The app-offline check failed for house {HouseId}", houseId);
                }
            }
        }
        catch (Exception ex)
        {
            // Never out of the timer.
            _logger.LogError(ex, "The app-offline check failed");
        }
    }

    private async Task CheckHouseAsync(string houseId, DateTimeOffset now, TimeZoneInfo zone, CancellationToken cancellationToken)
    {
        DateTimeOffset? heartbeat = await GetNewestHeartbeatAsync(houseId, now, zone);

        AppReleaseStorageService.RunningAppState running = await _appReleases.GetRunningVersionAsync(houseId);
        (string Version, DateTimeOffset? RequestedAt)? desired = await _appReleases.GetDesiredUpdateAsync(houseId);

        DeviceSettingsDto? settings = await _deviceSettings.GetSettingsAsync(houseId);
        NotificationSettingsDto? notifications = settings?.Notifications;
        NotificationSettings notificationSettings = NotificationSettings.From(
            notifications?.QuietHoursEnabled, notifications?.QuietHoursStart, notifications?.QuietHoursEnd, notifications?.ImportCostThresholdPence);

        AppOfflineState state = await _state.GetAsync(houseId);

        AppOfflineDecision decision = AppOfflineDecider.Decide(new AppOfflineInputs(
            now,
            heartbeat,
            new AppOfflineReport(running.Version, running.ReportedAt, running.Watchdog, running.Boot),
            desired == null ? null : new AppOfflineRequestedUpdate(desired.Value.Version, desired.Value.RequestedAt),
            notificationSettings,
            state,
            zone));

        AppOfflineState toStore = decision.NewState;
        if (decision.Notification != null)
        {
            bool delivered = await DeliverAsync(houseId, decision.Notification, cancellationToken);
            if (!delivered)
            {
                // Every device refused it: remember the outage but not the notification, so the next run tries again.
                toStore = decision.StateIfNotDelivered;
            }

            _logger.LogInformation("App offline for house {HouseId}: \"{Title}\" {Outcome}", houseId, decision.Notification.Title,
                delivered ? "sent" : "could not be delivered");
        }

        if (toStore != state)
        {
            await _state.SaveAsync(houseId, toStore);
        }
    }

    /// <summary>
    /// The newest sign of life: the later of the newest battery-history row (the app pushes one at least every 10
    /// minutes; each day's rows are keyed by the app's local date, so today's and yesterday's London dates, plus the UTC
    /// date, cover it) and the last upload of the room-states blob (every evaluation pass). Not <c>app-release/running</c>,
    /// which only reports every 6 hours. Null when neither exists: a house that never reported.
    /// </summary>
    private async Task<DateTimeOffset?> GetNewestHeartbeatAsync(string houseId, DateTimeOffset now, TimeZoneInfo zone)
    {
        DateTimeOffset local = TimeZoneInfo.ConvertTime(now, zone);
        string[] dates =
        [
            local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            local.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            now.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        ];

        DateTimeOffset? battery = await _batteryHistory.GetNewestRecordedAtAsync(houseId, dates);
        DateTimeOffset? rooms = await _roomStates.GetLastUploadAsync(houseId);

        if (battery == null)
        {
            return rooms;
        }

        return rooms == null || battery > rooms ? battery : rooms;
    }

    /// <summary>
    /// Sends to every device of the house that wants the type, the way <c>push-send</c> does, deleting subscriptions the
    /// push service reports gone. False only when there were devices to send to and every one failed (kept, to retry);
    /// true when at least one took it, or when no device wants this type at all.
    /// </summary>
    private async Task<bool> DeliverAsync(string houseId, AppOfflineMessage message, CancellationToken cancellationToken)
    {
        PushSendRequestDto request = new()
        {
            Type = NotificationTypes.AppOffline,
            Title = message.Title,
            Body = message.Body,
            Url = "/",
            Tag = AppOfflineDecider.Tag,
            TtlSeconds = 6 * 60 * 60,
            Urgency = "normal"
        };

        List<PushSubscriptionRecord> devices = await _subscriptions.GetAllAsync(houseId);
        List<PushSubscriptionRecord> targets = devices.Where(device => device.GetPreferences().Wants(NotificationTypes.AppOffline)).ToList();
        if (targets.Count == 0)
        {
            return true;
        }

        PushDeliveryResult[] outcomes = await Task.WhenAll(targets.Select(device => _sender.SendAsync(device, request, cancellationToken)));
        int accepted = 0;
        for (int i = 0; i < targets.Count; i++)
        {
            switch (outcomes[i])
            {
                case PushDeliveryResult.Sent:
                    accepted++;
                    break;
                case PushDeliveryResult.Gone:
                    accepted++;
                    await _subscriptions.DeleteAsync(houseId, targets[i].RowKey);
                    break;
            }
        }

        // Mirrors push-send: a subscription that was gone is not a failure of delivery.
        return accepted > 0;
    }
}
