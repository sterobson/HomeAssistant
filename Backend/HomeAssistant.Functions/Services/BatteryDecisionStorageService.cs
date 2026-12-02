using Azure;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using HomeAssistant.Shared.Energy;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace HomeAssistant.Functions.Services;

/// <summary>
/// What the battery controller told the inverter and why (table <c>batterydecisions</c>, one row per change, keyed by
/// time), and its current VPP plan (blob <c>battery-plan/{houseId}.json</c>, replaced). Owner, 2026-12-01.
/// </summary>
public class BatteryDecisionStorageService
{
    private const string TableName = "batterydecisions";
    private const string PlanContainerName = "battery-plan";

    private readonly TableClient _tableClient;
    private readonly BlobContainerClient _planContainer;

    public BatteryDecisionStorageService(string connectionString)
    {
        TableServiceClient serviceClient = new(connectionString);
        _tableClient = serviceClient.GetTableClient(TableName);
        _tableClient.CreateIfNotExists();
        _planContainer = new BlobServiceClient(connectionString).GetBlobContainerClient(PlanContainerName);
    }

    public async Task SaveAsync(string houseId, IEnumerable<BatteryDecisionDto> decisions)
    {
        foreach (BatteryDecisionDto decision in decisions)
        {
            if (!TryParse(decision.At, out DateTimeOffset at))
            {
                continue;
            }

            BatteryDecisionRecord record = new()
            {
                PartitionKey = houseId,
                RowKey = RowKey(at),
                At = at,
                State = decision.State,
                Cause = decision.Cause,
                Reason = decision.Reason,
                ZoneRuleId = decision.ZoneRuleId,
                VppEventStart = decision.VppEventStart,
                BatteryPercent = decision.BatteryPercent
            };
            await _tableClient.UpsertEntityAsync(record, TableUpdateMode.Replace);
        }
    }

    /// <summary>The decisions within [from, to), oldest first, preceded by the last one before <paramref name="from"/> (what held as the window opened).</summary>
    public async Task<List<BatteryDecisionDto>> GetAsync(string houseId, DateTimeOffset from, DateTimeOffset to)
    {
        string escaped = houseId.Replace("'", "''");
        List<BatteryDecisionDto> decisions = [];

        // The one in force at the window's start: the newest within the previous week.
        BatteryDecisionRecord? before = null;
        await foreach (BatteryDecisionRecord record in _tableClient.QueryAsync<BatteryDecisionRecord>(
            filter: $"PartitionKey eq '{escaped}' and RowKey ge '{RowKey(from.AddDays(-7))}' and RowKey lt '{RowKey(from)}'"))
        {
            before = record;
        }

        if (before != null)
        {
            decisions.Add(ToDto(before));
        }

        await foreach (BatteryDecisionRecord record in _tableClient.QueryAsync<BatteryDecisionRecord>(
            filter: $"PartitionKey eq '{escaped}' and RowKey ge '{RowKey(from)}' and RowKey lt '{RowKey(to)}'"))
        {
            decisions.Add(ToDto(record));
        }

        return decisions;
    }

    public async Task<BatteryPlanDto?> GetPlanAsync(string houseId)
    {
        BlobClient blob = _planContainer.GetBlobClient($"{houseId}.json");
        if (!await _planContainer.ExistsAsync() || !await blob.ExistsAsync())
        {
            return null;
        }

        Response<BlobDownloadResult> response = await blob.DownloadContentAsync();
        return JsonSerializer.Deserialize<BatteryPlanDto>(response.Value.Content.ToString(), JsonConfiguration.CreateOptions());
    }

    public async Task SavePlanAsync(string houseId, BatteryPlanDto plan)
    {
        await _planContainer.CreateIfNotExistsAsync(PublicAccessType.None);
        string json = JsonSerializer.Serialize(plan, JsonConfiguration.CreateOptions());
        await _planContainer.GetBlobClient($"{houseId}.json").UploadAsync(new BinaryData(Encoding.UTF8.GetBytes(json)), overwrite: true);
    }

    private static BatteryDecisionDto ToDto(BatteryDecisionRecord record) => new()
    {
        At = record.At.UtcDateTime.ToString("O"),
        State = record.State,
        Cause = record.Cause,
        Reason = record.Reason,
        ZoneRuleId = record.ZoneRuleId,
        VppEventStart = record.VppEventStart,
        BatteryPercent = record.BatteryPercent
    };

    internal static string RowKey(DateTimeOffset at) => at.UtcDateTime.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);

    internal static bool TryParse(string? value, out DateTimeOffset instant) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out instant);
}

public class BatteryDecisionRecord : ITableEntity
{
    public string PartitionKey { get; set; } = string.Empty;
    public string RowKey { get; set; } = string.Empty;
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; }

    public DateTimeOffset At { get; set; }
    public string State { get; set; } = string.Empty;
    public string Cause { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public string? ZoneRuleId { get; set; }
    public string? VppEventStart { get; set; }
    public double? BatteryPercent { get; set; }
}
