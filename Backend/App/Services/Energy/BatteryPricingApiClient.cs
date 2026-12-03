using HomeAssistant.Services.Energy;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace HomeAssistant.Services;

public interface IBatteryPricingApiClient
{
    Task PostPricingAsync(string houseId, string date, List<PricingSlot> slots);

    /// <summary>
    /// Octopus's own rates for a day that has a live override laid over what <see cref="PostPricingAsync"/> stored, so the website
    /// can repeat the published daily pattern on days past the rates it has, and not the override. Stored by the Functions app
    /// like any other day, under the date key <c>{date}-published</c> (<see cref="PublishedKey"/>): no Functions change.
    /// </summary>
    Task PostPublishedPricingAsync(string houseId, string date, List<PricingSlot> slots);

    /// <summary>
    /// What the Functions app has stored for a day (<c>GET battery-pricing</c>, which exists already). Empty when nothing is stored; <b>null when it
    /// could not be read</b>, which callers must treat as "unknown, change nothing" (<see cref="StoredHistoryRules.PricingMayReplace"/>).
    /// </summary>
    Task<List<PricingSlot>?> GetPricingAsync(string houseId, string date);
}

public class BatteryPricingApiClient : IBatteryPricingApiClient
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<BatteryPricingApiClient> _logger;

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public BatteryPricingApiClient(HttpClient httpClient, ILogger<BatteryPricingApiClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    /// <summary>The date key a day's published rates are stored under; the website builds the same one (<c>publishedKey</c> in utils/assumedPricing.js).</summary>
    public static string PublishedKey(string date) => $"{date}-published";

    public async Task<List<PricingSlot>?> GetPricingAsync(string houseId, string date)
    {
        try
        {
            using HttpResponseMessage response = await _httpClient.GetAsync(
                $"/api/battery-pricing?houseId={houseId}&date={date}");
            response.EnsureSuccessStatusCode();

            string json = await response.Content.ReadAsStringAsync();
            StoredPricingResponse? parsed = JsonSerializer.Deserialize<StoredPricingResponse>(json, _jsonOptions);
            if (parsed?.Points == null)
            {
                return null;
            }

            return [.. parsed.Points.Select(p => new PricingSlot { TimeMinutes = p.TimeMinutes, ImportPrice = p.ImportPrice, ExportPrice = p.ExportPrice })];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the stored battery pricing for house {HouseId} on {Date}", houseId, date);
            return null;
        }
    }

    private sealed class StoredPricingResponse
    {
        public List<StoredPricingPoint>? Points { get; set; }
    }

    private sealed class StoredPricingPoint
    {
        public int TimeMinutes { get; set; }
        public double ImportPrice { get; set; }
        public double ExportPrice { get; set; }
    }

    public Task PostPublishedPricingAsync(string houseId, string date, List<PricingSlot> slots) =>
        PostPricingAsync(houseId, PublishedKey(date), slots);

    public async Task PostPricingAsync(string houseId, string date, List<PricingSlot> slots)
    {
        try
        {
            string json = JsonSerializer.Serialize(slots, _jsonOptions);
            StringContent content = new(json, Encoding.UTF8, "application/json");

            HttpResponseMessage response = await _httpClient.PostAsync(
                $"/api/battery-pricing?houseId={houseId}&date={date}", content);
            response.EnsureSuccessStatusCode();

            _logger.LogDebug("Successfully posted {Count} pricing slots for house {HouseId} on {Date}",
                slots.Count, houseId, date);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error posting battery pricing to API for house {HouseId} on {Date}", houseId, date);
            throw;
        }
    }
}
