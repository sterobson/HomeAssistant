using Azure;
using Azure.Data.Tables;
using HomeAssistant.Shared.Energy;
using Microsoft.Extensions.Logging;
using System.Globalization;

namespace HomeAssistant.Functions.Services;

/// <summary>
/// Axle Energy VPP grid events, as the NetDaemon app saw them (owner, 2026-12-01). Axle's API gives only the current or
/// next event, so this table is the only history of them: the battery page draws them and the app's cost backfill
/// reads them. One row per event, keyed by its start time, so the app re-uploading an event it has seen before
/// replaces the row rather than adding one.
/// </summary>
public class VppEventStorageService
{
    private const string TableName = "vppevents";

    private readonly TableClient _tableClient;
    private readonly ILogger _logger;

    public VppEventStorageService(string connectionString, ILogger logger)
    {
        _logger = logger;
        TableServiceClient serviceClient = new TableServiceClient(connectionString);
        _tableClient = serviceClient.GetTableClient(TableName);
        _tableClient.CreateIfNotExists();
    }

    /// <summary>Stores each event, replacing any stored with the same start. Returns how many were new or changed.</summary>
    public async Task<int> SaveAsync(string houseId, IEnumerable<VppEventDto> events)
    {
        int changed = 0;
        foreach (VppEventDto dto in events)
        {
            if (!TryParseInstant(dto.Start, out DateTimeOffset start) || !TryParseInstant(dto.End, out DateTimeOffset end) || end <= start)
            {
                _logger.LogWarning("Ignoring a VPP event for house {HouseId} with an unreadable or empty window: {Start} to {End}",
                    houseId, dto.Start, dto.End);
                continue;
            }

            string rowKey = GenerateRowKey(start);
            VppEventRecord? existing = await ReadAsync(houseId, rowKey);
            if (existing != null && existing.End == end && existing.Direction == dto.Direction && existing.OptedOut == dto.OptedOut
                && existing.Cancelled == dto.Cancelled)
            {
                continue;
            }

            VppEventRecord record = new VppEventRecord
            {
                PartitionKey = houseId,
                RowKey = rowKey,
                Start = start,
                End = end,
                Direction = dto.Direction,
                OptedOut = dto.OptedOut,
                Cancelled = dto.Cancelled,
                FirstSeen = existing?.FirstSeen ?? (TryParseInstant(dto.FirstSeen, out DateTimeOffset firstSeen) ? firstSeen : DateTimeOffset.UtcNow),
                UpdatedAt = TryParseInstant(dto.UpdatedAt, out DateTimeOffset updatedAt) ? updatedAt : null
            };

            await _tableClient.UpsertEntityAsync(record, TableUpdateMode.Replace);
            changed++;
            _logger.LogInformation("VPP event for house {HouseId}: {Direction} {Start:O} to {End:O}{OptedOut}",
                houseId, dto.Direction, start, end, dto.OptedOut ? " (opted out)" : string.Empty);
        }

        return changed;
    }

    /// <summary>Every event overlapping [from, to), oldest first.</summary>
    public async Task<List<VppEventDto>> GetAsync(string houseId, DateTimeOffset from, DateTimeOffset to)
    {
        List<VppEventDto> events = [];

        // Row keys sort by start; an event that started before the window can still overlap it, so read from a day earlier.
        string fromKey = GenerateRowKey(from.AddDays(-1));
        string toKey = GenerateRowKey(to);
        await foreach (VppEventRecord record in _tableClient.QueryAsync<VppEventRecord>(
            filter: $"PartitionKey eq '{Escape(houseId)}' and RowKey ge '{fromKey}' and RowKey lt '{toKey}'"))
        {
            if (record.End > from && record.Start < to)
            {
                events.Add(ToDto(record));
            }
        }

        return [.. events.OrderBy(e => e.Start, StringComparer.Ordinal)];
    }

    private async Task<VppEventRecord?> ReadAsync(string houseId, string rowKey)
    {
        NullableResponse<VppEventRecord> response = await _tableClient.GetEntityIfExistsAsync<VppEventRecord>(houseId, rowKey);
        return response.HasValue ? response.Value : null;
    }

    private static VppEventDto ToDto(VppEventRecord record) => new VppEventDto
    {
        Start = record.Start.UtcDateTime.ToString("O"),
        End = record.End.UtcDateTime.ToString("O"),
        Direction = record.Direction,
        OptedOut = record.OptedOut,
        Cancelled = record.Cancelled,
        FirstSeen = record.FirstSeen.UtcDateTime.ToString("O"),
        UpdatedAt = record.UpdatedAt?.UtcDateTime.ToString("O")
    };

    private static bool TryParseInstant(string? value, out DateTimeOffset instant) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out instant);

    private static string Escape(string value) => value.Replace("'", "''");

    /// <summary>The start's UTC time, sortable, so a time-range query is a row-key range.</summary>
    internal static string GenerateRowKey(DateTimeOffset start) => start.UtcDateTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
}

public class VppEventRecord : ITableEntity
{
    public string PartitionKey { get; set; } = string.Empty;
    public string RowKey { get; set; } = string.Empty;
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; }

    public DateTimeOffset Start { get; set; }
    public DateTimeOffset End { get; set; }
    public string Direction { get; set; } = string.Empty;
    public bool OptedOut { get; set; }
    public bool Cancelled { get; set; }
    public DateTimeOffset FirstSeen { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}
