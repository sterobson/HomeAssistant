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
/// The Functions app's <c>push-send</c> endpoint, which wants the secret in <c>X-Push-Send-Key</c> (<see cref="PushConfiguration"/>).
/// The key is never logged.
/// </summary>
public class PushNotificationApiClient : IPushNotificationApiClient
{
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly HttpClient _httpClient;
    private readonly PushConfiguration _configuration;
    private readonly ILogger<PushNotificationApiClient> _logger;
    private bool _warnedNoKey;
    private bool _warnedRefused;

    public PushNotificationApiClient(HttpClient httpClient, PushConfiguration configuration, ILogger<PushNotificationApiClient> logger)
    {
        _httpClient = httpClient;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<bool> SendAsync(string houseId, PushSendRequestDto request)
    {
        if (string.IsNullOrWhiteSpace(_configuration.SendKey))
        {
            if (!_warnedNoKey)
            {
                _logger.LogWarning("No Push:SendKey in appsettings.secrets: push notifications are decided but not sent. Set it to the Functions app's PushSendKey");
                _warnedNoKey = true;
            }

            return false;
        }

        try
        {
            using HttpRequestMessage message = new(HttpMethod.Post, $"/api/push-send?houseId={Uri.EscapeDataString(houseId)}")
            {
                Content = new StringContent(JsonSerializer.Serialize(request, _jsonOptions), Encoding.UTF8, "application/json")
            };
            message.Headers.Add("X-Push-Send-Key", _configuration.SendKey.Trim());

            HttpResponseMessage response = await _httpClient.SendAsync(message);
            if (response.IsSuccessStatusCode)
            {
                return true;
            }

            // 503 is "push is not set up in the Functions app yet" (no VAPID keys or send key); 401 is a wrong key.
            if ((int)response.StatusCode == 401 && !_warnedRefused)
            {
                _logger.LogWarning("The Functions app refused the push send key (401): Push:SendKey does not match its PushSendKey setting");
                _warnedRefused = true;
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
}
