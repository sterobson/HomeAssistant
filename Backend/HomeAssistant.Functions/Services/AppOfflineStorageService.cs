using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging;

namespace HomeAssistant.Functions.Services;

/// <summary>
/// Where the app-offline timer keeps its memory between runs (owner, 2026-12-02): one row per house in
/// <c>appofflinestate</c>, partition key the house ID, row key <c>state</c>. A house with no row has no outage.
/// </summary>
public class AppOfflineStorageService
{
    private const string TableName = "appofflinestate";
    private const string RowKey = "state";

    private readonly TableClient _tableClient;
    private readonly ILogger _logger;

    public AppOfflineStorageService(string connectionString, ILogger logger)
    {
        _logger = logger;
        TableServiceClient serviceClient = new(connectionString);
        _tableClient = serviceClient.GetTableClient(TableName);
        _tableClient.CreateIfNotExists();
    }

    public async Task<AppOfflineState> GetAsync(string houseId)
    {
        NullableResponse<AppOfflineStateRecord> response = await _tableClient.GetEntityIfExistsAsync<AppOfflineStateRecord>(houseId, RowKey);
        if (!response.HasValue)
        {
            return AppOfflineState.None;
        }

        AppOfflineStateRecord record = response.Value!;
        return new AppOfflineState(record.OutageStartedAt, record.LastNotifiedAt, record.NotifiedCount, record.PendingFollowUp);
    }

    /// <summary>Stores the state; the row for a house with nothing to remember is deleted rather than kept empty.</summary>
    public async Task SaveAsync(string houseId, AppOfflineState state)
    {
        if (state == AppOfflineState.None)
        {
            try
            {
                await _tableClient.DeleteEntityAsync(houseId, RowKey);
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                // Already gone.
            }

            return;
        }

        AppOfflineStateRecord record = new()
        {
            PartitionKey = houseId,
            RowKey = RowKey,
            OutageStartedAt = state.OutageStartedAt,
            LastNotifiedAt = state.LastNotifiedAt,
            NotifiedCount = state.NotifiedCount,
            PendingFollowUp = state.PendingFollowUp
        };

        await _tableClient.UpsertEntityAsync(record, TableUpdateMode.Replace);
        _logger.LogDebug("App offline state saved for house {HouseId}", houseId);
    }
}

public class AppOfflineStateRecord : ITableEntity
{
    public string PartitionKey { get; set; } = string.Empty;
    public string RowKey { get; set; } = string.Empty;
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; }

    public DateTimeOffset? OutageStartedAt { get; set; }
    public DateTimeOffset? LastNotifiedAt { get; set; }
    public int NotifiedCount { get; set; }
    public bool PendingFollowUp { get; set; }
}
