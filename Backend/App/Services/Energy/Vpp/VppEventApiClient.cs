using HomeAssistant.Shared.Energy;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Energy.Vpp;

public interface IVppEventApiClient
{
    Task<List<VppEventDto>?> GetEventsAsync(string houseId, DateTimeOffset from, DateTimeOffset to);

    Task<bool> PostEventsAsync(string houseId, List<VppEventDto> events);

    /// <summary>The newest token entered on the website (still encrypted), or null if none or it could not be read.</summary>
    Task<AxleTokenDto?> GetTokenAsync(string houseId);

    Task<bool> PostStatusAsync(string houseId, AxleStatusDto status);
}

/// <summary>The Functions app's <c>vpp-events</c> endpoints.</summary>
public class VppEventApiClient : IVppEventApiClient
{
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<VppEventApiClient> _logger;

    public VppEventApiClient(HttpClient httpClient, ILogger<VppEventApiClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<List<VppEventDto>?> GetEventsAsync(string houseId, DateTimeOffset from, DateTimeOffset to)
    {
        try
        {
            string url = $"/api/vpp-events?houseId={Uri.EscapeDataString(houseId)}" +
                $"&from={Uri.EscapeDataString(from.UtcDateTime.ToString("O"))}&to={Uri.EscapeDataString(to.UtcDateTime.ToString("O"))}";
            HttpResponseMessage response = await _httpClient.GetAsync(url);
            response.EnsureSuccessStatusCode();
            string json = await response.Content.ReadAsStringAsync();
            return JsonSerializer.Deserialize<VppEventsDto>(json, _jsonOptions)?.Events ?? [];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the stored VPP events");
            return null;
        }
    }

    public async Task<bool> PostEventsAsync(string houseId, List<VppEventDto> events)
    {
        try
        {
            string json = JsonSerializer.Serialize(new VppEventsDto { Events = events }, _jsonOptions);
            StringContent content = new(json, Encoding.UTF8, "application/json");
            HttpResponseMessage response = await _httpClient.PostAsync($"/api/vpp-events?houseId={Uri.EscapeDataString(houseId)}", content);
            response.EnsureSuccessStatusCode();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not upload {Count} VPP events; they are kept and sent again on the next change", events.Count);
            return false;
        }
    }

    public async Task<AxleTokenDto?> GetTokenAsync(string houseId)
    {
        try
        {
            HttpResponseMessage response = await _httpClient.GetAsync($"/api/axle-token?houseId={Uri.EscapeDataString(houseId)}");
            if (response.StatusCode == System.Net.HttpStatusCode.NoContent)
            {
                return null;
            }

            response.EnsureSuccessStatusCode();
            return JsonSerializer.Deserialize<AxleTokenDto>(await response.Content.ReadAsStringAsync(), _jsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the Axle token entered on the website");
            return null;
        }
    }

    public async Task<bool> PostStatusAsync(string houseId, AxleStatusDto status)
    {
        try
        {
            string json = JsonSerializer.Serialize(status, _jsonOptions);
            StringContent content = new(json, Encoding.UTF8, "application/json");
            HttpResponseMessage response = await _httpClient.PostAsync($"/api/axle-status?houseId={Uri.EscapeDataString(houseId)}", content);
            response.EnsureSuccessStatusCode();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not report the Axle status");
            return false;
        }
    }
}
