using HomeAssistant.Shared.Energy;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Energy.Health;

public interface IBatteryHealthApiClient
{
    /// <summary>The days the Functions app holds (with only their date and source when <paramref name="indexOnly"/>), or null if they could not be read.</summary>
    Task<List<BatteryHealthDayDto>?> GetDaysAsync(string houseId, bool indexOnly);

    /// <summary>Stores (replaces) one day's row. True when the Functions app accepted it.</summary>
    Task<bool> PostDayAsync(string houseId, BatteryHealthDayDto day);

    /// <summary>One local day's stored state-of-charge readings, with the neighbouring days' boundary points. Null if they could not be read.</summary>
    Task<List<SocReading>?> GetSocReadingsAsync(string houseId, string date);
}

public class BatteryHealthApiClient : IBatteryHealthApiClient
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<BatteryHealthApiClient> _logger;

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public BatteryHealthApiClient(HttpClient httpClient, ILogger<BatteryHealthApiClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<List<BatteryHealthDayDto>?> GetDaysAsync(string houseId, bool indexOnly)
    {
        try
        {
            HttpResponseMessage response = await _httpClient.GetAsync(
                $"/api/battery-health?houseId={Uri.EscapeDataString(houseId)}&summary=false{(indexOnly ? "&index=true" : string.Empty)}");
            response.EnsureSuccessStatusCode();
            BatteryHealthResponseDto? body = JsonSerializer.Deserialize<BatteryHealthResponseDto>(await response.Content.ReadAsStringAsync(), _jsonOptions);
            return body?.Days ?? [];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the stored battery health days for house {HouseId}", houseId);
            return null;
        }
    }

    public async Task<bool> PostDayAsync(string houseId, BatteryHealthDayDto day)
    {
        try
        {
            StringContent content = new(JsonSerializer.Serialize(day, _jsonOptions), Encoding.UTF8, "application/json");
            HttpResponseMessage response = await _httpClient.PostAsync($"/api/battery-health?houseId={Uri.EscapeDataString(houseId)}", content);
            response.EnsureSuccessStatusCode();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not store the battery health for {Date} for house {HouseId}", day.Date, houseId);
            return false;
        }
    }

    public async Task<List<SocReading>?> GetSocReadingsAsync(string houseId, string date)
    {
        try
        {
            HttpResponseMessage response = await _httpClient.GetAsync($"/api/battery-history?houseId={Uri.EscapeDataString(houseId)}&date={date}");
            response.EnsureSuccessStatusCode();
            using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            List<(string, double)> points = [];
            foreach (string name in new[] { "previousDayLastPoint", "points", "nextDayFirstPoint" })
            {
                if (!document.RootElement.TryGetProperty(name, out JsonElement element))
                {
                    continue;
                }

                if (element.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement point in element.EnumerateArray())
                    {
                        AddPoint(points, point);
                    }
                }
                else if (element.ValueKind == JsonValueKind.Object)
                {
                    AddPoint(points, element);
                }
            }

            return BatteryHealthBackfill.ParseReadings(points);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the stored battery history for {Date} for house {HouseId}", date, houseId);
            return null;
        }
    }

    private static void AddPoint(List<(string, double)> points, JsonElement point)
    {
        if (point.TryGetProperty("timestamp", out JsonElement timestamp) && point.TryGetProperty("batteryPercent", out JsonElement percent)
            && timestamp.GetString() is string text && percent.TryGetDouble(out double value))
        {
            points.Add((text, value));
        }
    }
}
