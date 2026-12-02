using HomeAssistant.Shared.Energy;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Energy;

public interface IBatteryDecisionApiClient
{
    Task<bool> PostDecisionsAsync(string houseId, List<BatteryDecisionDto> decisions);

    Task<bool> PostPlanAsync(string houseId, BatteryPlanDto plan);

    /// <summary>
    /// Stores the prediction made for one local day. The Functions app keeps the first one it is given for a house and day,
    /// so a repeat (after a restart) is harmless: true means it is stored, now or already.
    /// </summary>
    Task<bool> PostForecastSnapshotAsync(string houseId, ForecastSnapshotDto snapshot);
}

/// <summary>The Functions app's <c>battery-decisions</c> and <c>battery-plan</c> endpoints.</summary>
public class BatteryDecisionApiClient : IBatteryDecisionApiClient
{
    private static readonly JsonSerializerOptions _jsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly HttpClient _httpClient;
    private readonly ILogger<BatteryDecisionApiClient> _logger;

    public BatteryDecisionApiClient(HttpClient httpClient, ILogger<BatteryDecisionApiClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public Task<bool> PostDecisionsAsync(string houseId, List<BatteryDecisionDto> decisions) =>
        PostAsync($"/api/battery-decisions?houseId={Uri.EscapeDataString(houseId)}", new BatteryDecisionsDto { Decisions = decisions });

    public Task<bool> PostPlanAsync(string houseId, BatteryPlanDto plan) =>
        PostAsync($"/api/battery-plan?houseId={Uri.EscapeDataString(houseId)}", plan);

    public Task<bool> PostForecastSnapshotAsync(string houseId, ForecastSnapshotDto snapshot) =>
        PostAsync($"/api/battery-forecast-snapshots?houseId={Uri.EscapeDataString(houseId)}", snapshot);

    private async Task<bool> PostAsync(string url, object body)
    {
        try
        {
            StringContent content = new(JsonSerializer.Serialize(body, _jsonOptions), Encoding.UTF8, "application/json");
            HttpResponseMessage response = await _httpClient.PostAsync(url, content);
            response.EnsureSuccessStatusCode();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not upload to {Url}", url.Split('?')[0]);
            return false;
        }
    }
}
