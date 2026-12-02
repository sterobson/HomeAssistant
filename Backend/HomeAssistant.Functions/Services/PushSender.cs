using HomeAssistant.Shared.Notifications;
using Lib.Net.Http.WebPush;
using Lib.Net.Http.WebPush.Authentication;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Text.Json;
using PushSubscription = Lib.Net.Http.WebPush.PushSubscription;

namespace HomeAssistant.Functions.Services;

/// <summary>What happened when one notification was handed to one device's push service.</summary>
public enum PushDeliveryResult
{
    /// <summary>The push service accepted it (it may still be queued for an offline device).</summary>
    Sent,

    /// <summary>The push service said the subscription no longer exists (404 or 410): delete it.</summary>
    Gone,

    /// <summary>Refused or unreachable: keep the subscription and try again next time.</summary>
    Failed
}

/// <summary>
/// Delivers Web Push messages with the house's VAPID keys. The keys are the Functions app's settings
/// <c>VapidPublicKey</c> and <c>VapidPrivateKey</c> (URL-safe base64, as <c>npx web-push generate-vapid-keys</c> prints
/// them) and <c>VapidSubject</c> (a <c>mailto:</c> or https URL that Apple, Google and Mozilla may use to reach the
/// sender; the owner's own, never committed). With any of them missing the sender reports it is not configured, and the
/// endpoints say so, instead of failing at startup.
/// </summary>
public class PushSender
{
    private readonly ILogger<PushSender> _logger;
    private readonly PushServiceClient? _client;
    private readonly VapidAuthentication? _vapid;

    public PushSender(ILogger<PushSender> logger)
    {
        _logger = logger;

        PublicKey = Environment.GetEnvironmentVariable("VapidPublicKey")?.Trim();
        string? privateKey = Environment.GetEnvironmentVariable("VapidPrivateKey")?.Trim();
        string? subject = Environment.GetEnvironmentVariable("VapidSubject")?.Trim();

        if (string.IsNullOrEmpty(PublicKey) || string.IsNullOrEmpty(privateKey) || string.IsNullOrEmpty(subject))
        {
            PublicKey = null;
            _logger.LogWarning("VapidPublicKey, VapidPrivateKey and VapidSubject are not all set: push notifications are not configured");
            return;
        }

        try
        {
            _vapid = new VapidAuthentication(PublicKey, privateKey) { Subject = subject };
            _client = new PushServiceClient(new HttpClient { Timeout = TimeSpan.FromSeconds(20) }) { DefaultAuthentication = _vapid };
        }
        catch (Exception ex)
        {
            // A malformed key: the page then says "not set up" rather than every send throwing.
            PublicKey = null;
            _logger.LogError(ex, "The VAPID keys could not be read: push notifications are not configured");
        }
    }

    public bool IsConfigured => _client != null;

    /// <summary>The key the browser subscribes with, or null when not configured.</summary>
    public string? PublicKey { get; private set; }

    public async Task<PushDeliveryResult> SendAsync(PushSubscriptionRecord record, PushSendRequestDto request, CancellationToken cancellationToken)
    {
        if (_client == null)
        {
            return PushDeliveryResult.Failed;
        }

        string tag = string.IsNullOrWhiteSpace(request.Tag) ? request.Type : request.Tag!;
        string payload = JsonSerializer.Serialize(new
        {
            title = request.Title,
            body = request.Body,
            tag,
            url = string.IsNullOrWhiteSpace(request.Url) ? "/" : request.Url,
            type = request.Type
        }, JsonConfiguration.CreateOptions());

        PushSubscription subscription = new() { Endpoint = record.Endpoint };
        subscription.SetKey(PushEncryptionKeyName.P256DH, record.P256dh);
        subscription.SetKey(PushEncryptionKeyName.Auth, record.Auth);

        PushMessage message = new(payload)
        {
            TimeToLive = Math.Clamp(request.TtlSeconds ?? 3600, 60, 86400),
            Urgency = ParseUrgency(request.Urgency),
            // The topic is limited to 32 URL-safe base64 characters; a short tag fits, anything else is left out.
            Topic = IsValidTopic(tag) ? tag : null
        };

        try
        {
            await _client.RequestPushMessageDeliveryAsync(subscription, message, cancellationToken);
            return PushDeliveryResult.Sent;
        }
        catch (PushServiceClientException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            _logger.LogInformation("Push subscription {Endpoint} is gone ({Status})", Redact(record.Endpoint), (int)ex.StatusCode);
            return PushDeliveryResult.Gone;
        }
        catch (PushServiceClientException ex)
        {
            _logger.LogWarning("The push service refused a notification for {Endpoint}: {Status} {Body}", Redact(record.Endpoint), (int)ex.StatusCode, ex.Body);
            return PushDeliveryResult.Failed;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Could not reach the push service for {Endpoint}", Redact(record.Endpoint));
            return PushDeliveryResult.Failed;
        }
    }

    internal static PushMessageUrgency ParseUrgency(string? urgency) => urgency?.Trim().ToLowerInvariant() switch
    {
        "low" => PushMessageUrgency.Low,
        "high" => PushMessageUrgency.High,
        _ => PushMessageUrgency.Normal
    };

    internal static bool IsValidTopic(string topic) =>
        topic.Length is > 0 and <= 32 && topic.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>The push service's host only: the path is the secret that addresses the device.</summary>
    private static string Redact(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri) ? uri.Host : "(unreadable endpoint)";
}
