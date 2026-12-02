using Azure;
using Azure.Data.Tables;
using HomeAssistant.Shared.Notifications;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace HomeAssistant.Functions.Services;

/// <summary>
/// Web Push subscriptions, one row per device in <c>pushsubscriptions</c> (owner, 2026-12-02): partition key the house
/// ID, row key the device's GUID, which the web app makes up once and keeps. The row holds the push service endpoint
/// and keys the subscription needs, and the device's notification choices, so the server can filter without asking
/// the device. The endpoint and keys are secrets of a sort (anyone with them can push to the device): nothing reads
/// them back out except the sender.
/// </summary>
public class PushSubscriptionStorageService
{
    private const string TableName = "pushsubscriptions";

    /// <summary>A house has a handful of phones and tablets; this stops the table growing without limit.</summary>
    public const int MaxDevicesPerHouse = 20;

    private readonly TableClient _tableClient;
    private readonly ILogger _logger;

    public PushSubscriptionStorageService(string connectionString, ILogger logger)
    {
        _logger = logger;
        TableServiceClient serviceClient = new(connectionString);
        _tableClient = serviceClient.GetTableClient(TableName);
        _tableClient.CreateIfNotExists();
    }

    public async Task<List<PushSubscriptionRecord>> GetAllAsync(string houseId)
    {
        List<PushSubscriptionRecord> records = [];
        await foreach (PushSubscriptionRecord record in _tableClient.QueryAsync<PushSubscriptionRecord>(
            filter: $"PartitionKey eq '{Escape(houseId)}'"))
        {
            records.Add(record);
        }

        return records;
    }

    public async Task<PushSubscriptionRecord?> GetAsync(string houseId, string deviceId)
    {
        NullableResponse<PushSubscriptionRecord> response = await _tableClient.GetEntityIfExistsAsync<PushSubscriptionRecord>(houseId, deviceId);
        return response.HasValue ? response.Value : null;
    }

    /// <summary>
    /// Stores or replaces a device's subscription. Returns false, storing nothing, when the house already has
    /// <see cref="MaxDevicesPerHouse"/> other devices.
    /// </summary>
    public async Task<bool> UpsertAsync(string houseId, string deviceId, string endpoint, string p256dh, string auth, string label,
        PushPreferencesDto preferences)
    {
        PushSubscriptionRecord? existing = await GetAsync(houseId, deviceId);
        if (existing == null && (await GetAllAsync(houseId)).Count >= MaxDevicesPerHouse)
        {
            return false;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        PushSubscriptionRecord record = new()
        {
            PartitionKey = houseId,
            RowKey = deviceId,
            Endpoint = endpoint,
            P256dh = p256dh,
            Auth = auth,
            Label = label,
            PreferencesJson = JsonSerializer.Serialize(PushPreferencesDto.Clean(preferences), JsonConfiguration.CreateOptions()),
            CreatedAt = existing?.CreatedAt ?? now,
            UpdatedAt = now
        };

        await _tableClient.UpsertEntityAsync(record, TableUpdateMode.Replace);
        _logger.LogInformation("Push subscription saved for house {HouseId}, device {DeviceId} ({Label})", houseId, deviceId, label);
        return true;
    }

    /// <summary>Replaces a device's choices, leaving its subscription alone. False if the device has none.</summary>
    public async Task<bool> UpdatePreferencesAsync(string houseId, string deviceId, PushPreferencesDto preferences)
    {
        PushSubscriptionRecord? record = await GetAsync(houseId, deviceId);
        if (record == null)
        {
            return false;
        }

        record.PreferencesJson = JsonSerializer.Serialize(PushPreferencesDto.Clean(preferences), JsonConfiguration.CreateOptions());
        record.UpdatedAt = DateTimeOffset.UtcNow;
        await _tableClient.UpsertEntityAsync(record, TableUpdateMode.Replace);
        return true;
    }

    public async Task DeleteAsync(string houseId, string deviceId)
    {
        await _tableClient.DeleteEntityAsync(houseId, deviceId);
    }

    private static string Escape(string value) => value.Replace("'", "''");
}

public class PushSubscriptionRecord : ITableEntity
{
    public string PartitionKey { get; set; } = string.Empty;
    public string RowKey { get; set; } = string.Empty;
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; }

    public string Endpoint { get; set; } = string.Empty;
    public string P256dh { get; set; } = string.Empty;
    public string Auth { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string PreferencesJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public PushPreferencesDto GetPreferences()
    {
        try
        {
            return JsonSerializer.Deserialize<PushPreferencesDto>(PreferencesJson, JsonConfiguration.CreateOptions()) ?? new PushPreferencesDto();
        }
        catch (JsonException)
        {
            // Unreadable choices mean every type on, the same as never having chosen.
            return new PushPreferencesDto();
        }
    }
}
