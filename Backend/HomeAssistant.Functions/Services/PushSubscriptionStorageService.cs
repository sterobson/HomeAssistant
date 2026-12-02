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

    /// <summary>Every house that has at least one subscribed device. A projection query of the partition key alone, so it reads no endpoints or keys.</summary>
    public async Task<List<string>> GetHouseIdsAsync()
    {
        HashSet<string> houseIds = [];
        await foreach (TableEntity entity in _tableClient.QueryAsync<TableEntity>(select: ["PartitionKey"]))
        {
            houseIds.Add(entity.PartitionKey);
        }

        return houseIds.Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>The test button's limit: one test notification per device in this many seconds.</summary>
    public const int TestIntervalSeconds = 60;

    /// <summary>Whole seconds until a device may be sent another test (0 when it may now), rounded up so a retry at that time succeeds.</summary>
    public static int SecondsUntilTestAllowed(DateTimeOffset? lastTestAt, DateTimeOffset now)
    {
        if (lastTestAt == null)
        {
            return 0;
        }

        double remaining = TestIntervalSeconds - (now - lastTestAt.Value).TotalSeconds;
        return remaining <= 0 ? 0 : (int)Math.Ceiling(remaining);
    }

    /// <summary>
    /// Records that a test is being sent now, if the device is allowed one: returns 0, or the seconds to wait. Written
    /// before the send, and conditional on the row being unchanged since it was read, so two clicks at once cannot both
    /// get through. Only <c>LastTestAt</c> is written (a merge), so the subscription and its choices are untouched.
    /// </summary>
    public async Task<int> TryClaimTestAsync(PushSubscriptionRecord record, DateTimeOffset now)
    {
        int wait = SecondsUntilTestAllowed(record.LastTestAt, now);
        if (wait > 0)
        {
            return wait;
        }

        TableEntity update = new(record.PartitionKey, record.RowKey) { { "LastTestAt", now } };
        try
        {
            await _tableClient.UpdateEntityAsync(update, record.ETag, TableUpdateMode.Merge);
            record.LastTestAt = now;
            return 0;
        }
        catch (RequestFailedException ex) when (ex.Status is 412 or 404)
        {
            // Changed under us (a second click, or a re-subscribe) or gone: take the full wait rather than guess.
            return TestIntervalSeconds;
        }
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
            UpdatedAt = now,
            // The row is replaced, so carry this over: a re-subscribe must not reset the test button's limit.
            LastTestAt = existing?.LastTestAt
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

    /// <summary>When a test notification was last sent to this device (the test button allows one a minute). Null: never. Rows from before it existed have none.</summary>
    public DateTimeOffset? LastTestAt { get; set; }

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
