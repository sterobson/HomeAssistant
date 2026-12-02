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

/// <summary>The Functions app's <c>push-send</c> endpoint.</summary>
public class PushNotificationApiClient : IPushNotificationApiClient
{
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<PushNotificationApiClient> _logger;

    public PushNotificationApiClient(HttpClient httpClient, ILogger<PushNotificationApiClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<bool> SendAsync(string houseId, PushSendRequestDto request)
    {
        try
        {
            StringContent content = new(JsonSerializer.Serialize(request, _jsonOptions), Encoding.UTF8, "application/json");
            HttpResponseMessage response = await _httpClient.PostAsync($"/api/push-send?houseId={Uri.EscapeDataString(houseId)}", content);
            if (response.IsSuccessStatusCode)
            {
                return true;
            }

            // 503 is "push is not set up in the Functions app yet" (no VAPID keys): not an error worth more than a debug line.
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
