using HomeAssistant.Functions.Services;
using HomeAssistant.Shared.Notifications;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomeAssistant.Functions;

/// <summary>
/// Web Push (owner, 2026-12-02). The installed web app subscribes a device (<c>push-subscription</c>) with its choice of
/// notification types, and the NetDaemon app asks for a notification (<c>push-send</c>), which goes to every device
/// that wants its type. Like everything here, the house ID is the credential for subscribing devices and choosing what they
/// receive. Sending needs the house's own send key (<see cref="PushSendKeys"/>), which one house's app cannot use for another
/// house. The house ID is still enough to <i>obtain</i> that key (<c>push-key</c> encrypts it to the public key the house's
/// app reported, and anyone with the house ID can report one), so this stops one house's key reaching another's phones, not
/// someone who holds the house ID.
/// </summary>
public class PushFunctions
{
    private const int MaxEndpointLength = 2048;
    private const int MaxKeyLength = 256;
    private const int MaxTitleLength = 120;
    private const int MaxBodyLength = 600;

    /// <summary>The app setting holding the master secret that each house's send key is derived from; never sent anywhere.</summary>
    internal const string SendKeySetting = "PushSendKey";

    internal const string SendKeyHeader = "X-Push-Send-Key";

    private readonly ILogger<PushFunctions> _logger;
    private readonly PushSubscriptionStorageService _storage;
    private readonly PushSender _sender;
    private readonly AxleStorageService _axleStorage;

    public PushFunctions(ILogger<PushFunctions> logger, PushSender sender)
    {
        _logger = logger;
        _sender = sender;

        string connectionString = Environment.GetEnvironmentVariable("ScheduleStorageConnectionString")
            ?? throw new InvalidOperationException("ScheduleStorageConnectionString not configured");
        _storage = new PushSubscriptionStorageService(connectionString, logger);
        _axleStorage = new AxleStorageService(connectionString);
    }

    /// <summary>
    /// GET /api/push-key?houseId=...: the house's push send key, encrypted (RSA-OAEP, SHA-256) to the public key the house's app
    /// last reported in <c>axle-status</c>, as <c>{ encryptedKey }</c>. 404 when the app has not reported a usable public key, or
    /// <c>PushSendKey</c> is not set. Never returns the key, the master secret or anything in the clear; only the app that holds
    /// the private key can read it. The house ID is the credential, as for every endpoint here, so anyone with it can register
    /// a public key and obtain this key (the same exposure as the Axle token).
    /// </summary>
    [Function("GetPushKey")]
    public async Task<IActionResult> GetPushKey(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "push-key")] HttpRequest req)
    {
        if (!TryGetHouseId(req, out string houseId))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        string? master = Environment.GetEnvironmentVariable(SendKeySetting);
        if (string.IsNullOrWhiteSpace(master))
        {
            return new NotFoundObjectResult(new { error = "push-send-key-not-configured" });
        }

        try
        {
            AxleRecord record = await _axleStorage.GetAsync(houseId);
            string? encrypted = PushSendKeys.EncryptFor(record.Status.PublicKey, PushSendKeys.Derive(master, houseId));
            return encrypted == null
                ? new NotFoundObjectResult(new { error = "no-public-key" })
                : new OkObjectResult(new { encryptedKey = encrypted });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting the push key for house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary>GET /api/push-config: whether push is set up, and the public key a browser subscribes with.</summary>
    [Function("GetPushConfig")]
    public IActionResult GetPushConfig(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "push-config")] HttpRequest req)
    {
        return new OkObjectResult(new PushConfigResponse { Configured = _sender.IsConfigured, PublicKey = _sender.PublicKey });
    }

    /// <summary>GET /api/push-subscription?houseId=...&amp;deviceId=...: whether the device is subscribed, and its choices. Never its endpoint or keys.</summary>
    [Function("GetPushSubscription")]
    public async Task<IActionResult> GetPushSubscription(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "push-subscription")] HttpRequest req)
    {
        if (!TryGetHouseAndDevice(req, out string houseId, out string deviceId, out IActionResult? bad))
        {
            return bad!;
        }

        try
        {
            PushSubscriptionRecord? record = await _storage.GetAsync(houseId, deviceId);
            return new OkObjectResult(new PushSubscriptionStatus
            {
                Subscribed = record != null,
                Preferences = record?.GetPreferences()
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error reading the push subscription for house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary>POST /api/push-subscription?houseId=...: subscribe a device (or replace its subscription).</summary>
    [Function("SavePushSubscription")]
    public async Task<IActionResult> SavePushSubscription(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "push-subscription")] HttpRequest req)
    {
        if (!TryGetHouseId(req, out string houseId))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        try
        {
            SaveSubscriptionRequest? body = await ReadBodyAsync<SaveSubscriptionRequest>(req);
            if (body == null || !TryNormaliseDeviceId(body.DeviceId, out string deviceId))
            {
                return new BadRequestObjectResult(new { error = "deviceId must be a GUID" });
            }

            PushSubscriptionInput? subscription = body.Subscription;
            if (subscription == null
                || !Uri.TryCreate(subscription.Endpoint, UriKind.Absolute, out Uri? endpoint)
                || endpoint.Scheme != Uri.UriSchemeHttps
                || subscription.Endpoint!.Length > MaxEndpointLength)
            {
                return new BadRequestObjectResult(new { error = "subscription.endpoint must be an https URL" });
            }

            string p256dh = subscription.Keys?.P256dh?.Trim() ?? string.Empty;
            string auth = subscription.Keys?.Auth?.Trim() ?? string.Empty;
            if (p256dh.Length == 0 || p256dh.Length > MaxKeyLength || auth.Length == 0 || auth.Length > MaxKeyLength)
            {
                return new BadRequestObjectResult(new { error = "subscription.keys.p256dh and subscription.keys.auth are required" });
            }

            string label = (body.Label ?? string.Empty).Trim();
            if (label.Length > 80)
            {
                label = label[..80];
            }

            bool saved = await _storage.UpsertAsync(houseId, deviceId, subscription.Endpoint, p256dh, auth, label,
                body.Preferences ?? new PushPreferencesDto());
            if (!saved)
            {
                return new ObjectResult(new { error = $"A house can have at most {PushSubscriptionStorageService.MaxDevicesPerHouse} subscribed devices" })
                {
                    StatusCode = StatusCodes.Status409Conflict
                };
            }

            return new OkObjectResult(new { success = true });
        }
        catch (JsonException)
        {
            return new BadRequestObjectResult(new { error = "Invalid JSON format" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error saving a push subscription for house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary>POST /api/push-preferences?houseId=...: replace a subscribed device's choices. 404 if it is not subscribed.</summary>
    [Function("SavePushPreferences")]
    public async Task<IActionResult> SavePushPreferences(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "push-preferences")] HttpRequest req)
    {
        if (!TryGetHouseId(req, out string houseId))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        try
        {
            SavePreferencesRequest? body = await ReadBodyAsync<SavePreferencesRequest>(req);
            if (body == null || !TryNormaliseDeviceId(body.DeviceId, out string deviceId))
            {
                return new BadRequestObjectResult(new { error = "deviceId must be a GUID" });
            }

            bool updated = await _storage.UpdatePreferencesAsync(houseId, deviceId, body.Preferences ?? new PushPreferencesDto());
            return updated
                ? new OkObjectResult(new { success = true })
                : new NotFoundObjectResult(new { error = "This device is not subscribed" });
        }
        catch (JsonException)
        {
            return new BadRequestObjectResult(new { error = "Invalid JSON format" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error saving push preferences for house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary>DELETE /api/push-subscription?houseId=...&amp;deviceId=...: forget a device. Succeeds if it was not subscribed.</summary>
    [Function("DeletePushSubscription")]
    public async Task<IActionResult> DeletePushSubscription(
        [HttpTrigger(AuthorizationLevel.Anonymous, "delete", Route = "push-subscription")] HttpRequest req)
    {
        if (!TryGetHouseAndDevice(req, out string houseId, out string deviceId, out IActionResult? bad))
        {
            return bad!;
        }

        try
        {
            await _storage.DeleteAsync(houseId, deviceId);
            return new OkObjectResult(new { success = true });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting a push subscription for house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary>
    /// POST /api/push-test?houseId=... with { deviceId }: a test notification to that one device, whatever its choices.
    /// 404 if it is not subscribed; 429 with <c>retryAfterSeconds</c> and a <c>Retry-After</c> header if that device had a
    /// test less than a minute ago; 410 (and the subscription deleted) if the push service says it is gone; 503 if
    /// push is not set up.
    /// </summary>
    [Function("SendPushTest")]
    public async Task<IActionResult> SendPushTest(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "push-test")] HttpRequest req, CancellationToken cancellationToken)
    {
        if (!TryGetHouseId(req, out string houseId))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        if (!_sender.IsConfigured)
        {
            return NotConfigured();
        }

        try
        {
            SavePreferencesRequest? body = await ReadBodyAsync<SavePreferencesRequest>(req);
            if (body == null || !TryNormaliseDeviceId(body.DeviceId, out string deviceId))
            {
                return new BadRequestObjectResult(new { error = "deviceId must be a GUID" });
            }

            PushSubscriptionRecord? record = await _storage.GetAsync(houseId, deviceId);
            if (record == null)
            {
                return new NotFoundObjectResult(new { error = "This device is not subscribed" });
            }

            // At most one a minute per device. Recorded before the send, so a slow or failing push service does not
            // let the button be hammered.
            int retryAfterSeconds = await _storage.TryClaimTestAsync(record, DateTimeOffset.UtcNow);
            if (retryAfterSeconds > 0)
            {
                req.HttpContext.Response.Headers["Retry-After"] = retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return new ObjectResult(new { error = "A test notification was sent to this device a moment ago", retryAfterSeconds })
                {
                    StatusCode = StatusCodes.Status429TooManyRequests
                };
            }

            PushSendRequestDto message = new()
            {
                Type = NotificationTypes.Test,
                Title = "Test notification",
                Body = "Notifications are working on this device.",
                Url = "/",
                Tag = "test",
                TtlSeconds = 120,
                Urgency = "high"
            };

            switch (await _sender.SendAsync(record, message, cancellationToken))
            {
                case PushDeliveryResult.Sent:
                    return new OkObjectResult(new { sent = 1 });
                case PushDeliveryResult.Gone:
                    await _storage.DeleteAsync(houseId, deviceId);
                    return new ObjectResult(new { error = "The push service no longer knows this device, so it was unsubscribed", removed = true })
                    {
                        StatusCode = StatusCodes.Status410Gone
                    };
                default:
                    return new ObjectResult(new { error = "The push service did not accept the notification" })
                    {
                        StatusCode = StatusCodes.Status502BadGateway
                    };
            }
        }
        catch (JsonException)
        {
            return new BadRequestObjectResult(new { error = "Invalid JSON format" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sending a test notification for house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary>
    /// POST /api/push-send?houseId=... with a <see cref="PushSendRequestDto"/>, from the NetDaemon app: to every device
    /// of the house that has not turned the type off. Needs the house's own send key in header <c>X-Push-Send-Key</c>
    /// (<see cref="PushSendKeys.Derive"/> of the app setting <c>PushSendKey</c> and the house ID): 503 <c>push-send-key-not-configured</c>
    /// when the setting is empty (it fails closed), 401 when the header is missing, another house's, or the master key. 503 if push is not set up
    /// (so the app does not count it as sent). A subscription the push service reports as gone (404 or 410) is deleted.
    /// </summary>
    [Function("SendPush")]
    public async Task<IActionResult> SendPush(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "push-send")] HttpRequest req, CancellationToken cancellationToken)
    {
        if (!TryGetHouseId(req, out string houseId))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        IActionResult? keyProblem = CheckSendKey(Environment.GetEnvironmentVariable(SendKeySetting), houseId, req.Headers[SendKeyHeader].ToString());
        if (keyProblem != null)
        {
            return keyProblem;
        }

        if (!_sender.IsConfigured)
        {
            return NotConfigured();
        }

        try
        {
            PushSendRequestDto? request = await ReadBodyAsync<PushSendRequestDto>(req);
            if (request == null || !NotificationTypes.IsKnown(request.Type) || request.Type == NotificationTypes.Test)
            {
                return new BadRequestObjectResult(new { error = "type must be one of: " + string.Join(", ", NotificationTypes.All) });
            }

            if (string.IsNullOrWhiteSpace(request.Title) || request.Title.Length > MaxTitleLength || (request.Body?.Length ?? 0) > MaxBodyLength)
            {
                return new BadRequestObjectResult(new { error = $"title is required (at most {MaxTitleLength} characters) and body at most {MaxBodyLength}" });
            }

            // A path on the web app only: a notification must never be made to open somebody else's site.
            if (!string.IsNullOrEmpty(request.Url) && (!request.Url.StartsWith('/') || request.Url.StartsWith("//")))
            {
                return new BadRequestObjectResult(new { error = "url must be a path starting with /" });
            }

            PushSendResultDto result = new();
            List<PushSubscriptionRecord> devices = await _storage.GetAllAsync(houseId);
            List<PushSubscriptionRecord> targets = [];
            foreach (PushSubscriptionRecord device in devices)
            {
                if (device.GetPreferences().Wants(request.Type))
                {
                    targets.Add(device);
                }
                else
                {
                    result.Skipped++;
                }
            }

            PushDeliveryResult[] outcomes = await Task.WhenAll(targets.Select(device => _sender.SendAsync(device, request, cancellationToken)));
            for (int i = 0; i < targets.Count; i++)
            {
                switch (outcomes[i])
                {
                    case PushDeliveryResult.Sent:
                        result.Sent++;
                        break;
                    case PushDeliveryResult.Gone:
                        result.Removed++;
                        await _storage.DeleteAsync(houseId, targets[i].RowKey);
                        break;
                    default:
                        result.Failed++;
                        break;
                }
            }

            _logger.LogInformation("Push {Type} for house {HouseId}: {Sent} sent, {Skipped} skipped, {Removed} removed, {Failed} failed",
                request.Type, houseId, result.Sent, result.Skipped, result.Removed, result.Failed);

            // Every device failing is the push services' trouble, not "nothing to send": say so, so the app tries again.
            if (targets.Count > 0 && result.Sent == 0 && result.Removed == 0)
            {
                return new ObjectResult(result) { StatusCode = StatusCodes.Status502BadGateway };
            }

            return new OkObjectResult(result);
        }
        catch (JsonException)
        {
            return new BadRequestObjectResult(new { error = "Invalid JSON format" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sending a push notification for house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary>
    /// Null when <paramref name="supplied"/> is this house's send key (<see cref="PushSendKeys.Derive"/>), derived from the master
    /// <c>PushSendKey</c>. An unset or empty master never lets anything through (503, not "open when unset"). Another house's
    /// key and the master itself are refused (401). The key is never logged.
    /// </summary>
    internal static IActionResult? CheckSendKey(string? master, string houseId, string? supplied)
    {
        switch (PushSendKeys.Check(master, houseId, supplied))
        {
            case PushSendKeyCheck.NotConfigured:
                return new ObjectResult(new { error = "push-send-key-not-configured" }) { StatusCode = StatusCodes.Status503ServiceUnavailable };
            case PushSendKeyCheck.Refused:
                return new UnauthorizedObjectResult(new { error = "invalid push send key" });
            default:
                return null;
        }
    }

    private static IActionResult NotConfigured() =>
        new ObjectResult(new { error = "push-not-configured" }) { StatusCode = StatusCodes.Status503ServiceUnavailable };

    private static bool TryGetHouseId(HttpRequest req, out string houseId)
    {
        houseId = string.Empty;
        if (!req.Query.TryGetValue("houseId", out StringValues value) || string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        houseId = value.ToString();
        return true;
    }

    private static bool TryGetHouseAndDevice(HttpRequest req, out string houseId, out string deviceId, out IActionResult? bad)
    {
        deviceId = string.Empty;
        bad = null;
        if (!TryGetHouseId(req, out houseId))
        {
            bad = new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
            return false;
        }

        if (!req.Query.TryGetValue("deviceId", out StringValues value) || !TryNormaliseDeviceId(value.ToString(), out deviceId))
        {
            bad = new BadRequestObjectResult(new { error = "deviceId must be a GUID" });
            return false;
        }

        return true;
    }

    /// <summary>Device IDs are GUIDs the web app makes up. Lower-case, no braces, so one device is always one row.</summary>
    internal static bool TryNormaliseDeviceId(string? value, out string deviceId)
    {
        if (Guid.TryParse(value, out Guid guid))
        {
            deviceId = guid.ToString("D");
            return true;
        }

        deviceId = string.Empty;
        return false;
    }

    private static async Task<T?> ReadBodyAsync<T>(HttpRequest req)
    {
        using StreamReader reader = new(req.Body);
        string json = await reader.ReadToEndAsync();
        return JsonSerializer.Deserialize<T>(json, JsonConfiguration.CreateOptions());
    }

    private sealed class PushConfigResponse
    {
        public bool Configured { get; set; }

        public string? PublicKey { get; set; }
    }

    private sealed class PushSubscriptionStatus
    {
        public bool Subscribed { get; set; }

        public PushPreferencesDto? Preferences { get; set; }
    }

    private sealed class SaveSubscriptionRequest
    {
        public string? DeviceId { get; set; }

        public string? Label { get; set; }

        public PushSubscriptionInput? Subscription { get; set; }

        public PushPreferencesDto? Preferences { get; set; }
    }

    private sealed class PushSubscriptionInput
    {
        public string? Endpoint { get; set; }

        public PushKeysInput? Keys { get; set; }
    }

    private sealed class PushKeysInput
    {
        [JsonPropertyName("p256dh")]
        public string? P256dh { get; set; }

        [JsonPropertyName("auth")]
        public string? Auth { get; set; }
    }

    private sealed class SavePreferencesRequest
    {
        public string? DeviceId { get; set; }

        public PushPreferencesDto? Preferences { get; set; }
    }
}
