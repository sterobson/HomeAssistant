using HomeAssistant.Shared.Notifications;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Notifications;

public interface IPushNotificationApiClient
{
    /// <summary>
    /// Asks the Functions app to send a notification to every device that wants its type. True once the Functions app has
    /// accepted it (even with no device to receive it); false when it could not be asked, or push is not set up there yet.
    /// </summary>
    Task<bool> SendAsync(string houseId, PushSendRequestDto request);
}

/// <summary>
/// The Functions app's <c>push-send</c> endpoint, which wants this house's own key in <c>X-Push-Send-Key</c>
/// (<see cref="IPushSendKeyProvider"/>: the config file's <c>Push:SendKey</c> override, else the key the Functions app delivered).
/// The key is never logged. With no key, or a delivered one that is refused, it asks <see cref="IPushKeyRefresher"/> to fetch it
/// again (rate-limited there), because a <c>PushSendKey</c> set or rotated after this app started is announced by nothing.
/// </summary>
public class PushNotificationApiClient : IPushNotificationApiClient
{
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly HttpClient _httpClient;
    private readonly IPushSendKeyProvider _keys;
    private readonly IPushKeyRefresher? _refresher;
    private readonly ILogger<PushNotificationApiClient> _logger;
    private bool _warnedNoKey;
    private bool _warnedRefused;

    public PushNotificationApiClient(HttpClient httpClient, IPushSendKeyProvider keys, ILogger<PushNotificationApiClient> logger,
        IPushKeyRefresher? refresher = null)
    {
        _httpClient = httpClient;
        _keys = keys;
        _refresher = refresher;
        _logger = logger;
    }

    public async Task<bool> SendAsync(string houseId, PushSendRequestDto request)
    {
        string? key = _keys.Key;
        if (string.IsNullOrWhiteSpace(key))
        {
            // Ask (rate-limited there) and look again, so the first notification after a key arrives is not held back for the next check.
            await AskForTheKeyAgainAsync();
            key = _keys.Key;
        }

        if (string.IsNullOrWhiteSpace(key))
        {
            if (!_warnedNoKey)
            {
                _logger.LogWarning("No push send key yet: push notifications are decided but not sent. The Functions app delivers one once it has this app's public key and its PushSendKey is set");
                _warnedNoKey = true;
            }

            return false;
        }

        _warnedNoKey = false;

        try
        {
            using HttpRequestMessage message = new(HttpMethod.Post, $"/api/push-send?houseId={Uri.EscapeDataString(houseId)}")
            {
                Content = new StringContent(JsonSerializer.Serialize(request, _jsonOptions), Encoding.UTF8, "application/json")
            };
            message.Headers.Add("X-Push-Send-Key", key);

            HttpResponseMessage response = await _httpClient.SendAsync(message);
            if (response.IsSuccessStatusCode)
            {
                _warnedRefused = false;
                return true;
            }

            // 503 is "push is not set up in the Functions app yet" (no VAPID keys or master send key); 401 is a wrong key.
            if ((int)response.StatusCode == 401)
            {
                if (!_warnedRefused)
                {
                    _logger.LogWarning(_keys.Source == "settings"
                        ? "The Functions app refused the push send key (401): Push:SendKey in appsettings.secrets is not this house's key. Remove it (the Functions app delivers the right one) or use this house's key"
                        : "The Functions app refused the push send key it delivered (401); asking for it again");
                    _warnedRefused = true;
                }

                // A rotated PushSendKey is announced by nothing; the delivered key is fetched again (never more than every few minutes).
                if (_keys.Source == "web")
                {
                    await AskForTheKeyAgainAsync();
                }
            }

            _logger.LogDebug("The Functions app did not accept the {Type} notification: {Status}", request.Type, (int)response.StatusCode);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not send the {Type} notification; it will be tried again", request.Type);
            return false;
        }
    }

    private async Task AskForTheKeyAgainAsync()
    {
        if (_refresher != null)
        {
            await _refresher.RefreshAsync();
        }
    }
}
