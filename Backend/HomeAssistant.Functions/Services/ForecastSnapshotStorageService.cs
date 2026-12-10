using Azure;
using Azure.Data.Tables;
using HomeAssistant.Shared.Energy;
using System.Globalization;
using System.Text.Json;

namespace HomeAssistant.Functions.Services;

/// <summary>
/// The battery prediction made for each local day (table <c>batteryforecastsnapshots</c>: partition = house, row = the
/// local date 'yyyy-MM-dd', so rows sort by day), so the battery page can compare it with what happened (owner,
/// 2026-12-02). The first snapshot written for a day is kept (it is the day-ahead prediction); later ones are ignored.
/// Rows older than <see cref="RetentionDays"/> are removed on write. The points are one JSON column: a day is at most
/// 25 hourly points, well inside a table cell.
/// </summary>
public class ForecastSnapshotStorageService
{
    private const string TableName = "batteryforecastsnapshots";

    /// <summary>How long a day's snapshot is kept.</summary>
    public const int RetentionDays = 60;

    /// <summary>The most days one read may ask for.</summary>
    public const int MaximumDaysPerRead = 62;

    private readonly TableClient _tableClient;

    public ForecastSnapshotStorageService(string connectionString)
    {
        TableServiceClient serviceClient = new(connectionString);
        _tableClient = serviceClient.GetTableClient(TableName);
        _tableClient.CreateIfNotExists();
    }

    /// <summary>Stores the snapshot unless one is already held for that house and day. True when this call stored it.</summary>
    public async Task<bool> SaveIfAbsentAsync(string houseId, ForecastSnapshotDto snapshot)
    {
        ForecastSnapshotRecord record = new()
        {
            PartitionKey = houseId,
            RowKey = snapshot.Date,
            MadeAt = snapshot.MadeAt,
            PointsJson = JsonSerializer.Serialize(snapshot.Points, JsonConfiguration.CreateOptions()),
            SunlightJson = snapshot.Sunlight?.IsValid() == true ? JsonSerializer.Serialize(snapshot.Sunlight, JsonConfiguration.CreateOptions()) : null
        };

        bool stored;
        try
        {
            await _tableClient.AddEntityAsync(record);
            stored = true;
        }
        catch (RequestFailedException ex) when (ex.Status == 409)
        {
            stored = false;
        }

        await PruneAsync(houseId, snapshot.Date);
        return stored;
    }

    /// <summary>
    /// The snapshots for the days from <paramref name="from"/> to <paramref name="to"/> inclusive ('yyyy-MM-dd'), oldest first.
    /// With <paramref name="withSunlight"/> each carries its sunlight figures, never the location they were fetched for.
    /// </summary>
    public async Task<List<ForecastSnapshotDto>> GetAsync(string houseId, string from, string to, bool withSunlight = false)
    {
        string escaped = houseId.Replace("'", "''");
        List<ForecastSnapshotDto> snapshots = [];
        await foreach (ForecastSnapshotRecord record in _tableClient.QueryAsync<ForecastSnapshotRecord>(
            filter: $"PartitionKey eq '{escaped}' and RowKey ge '{from}' and RowKey le '{to}'"))
        {
            snapshots.Add(new ForecastSnapshotDto
            {
                Date = record.RowKey,
                MadeAt = record.MadeAt,
                Points = JsonSerializer.Deserialize<List<BatteryProjectionPointDto>>(record.PointsJson, JsonConfiguration.CreateOptions()) ?? [],
                Sunlight = withSunlight && record.SunlightJson != null
                    ? JsonSerializer.Deserialize<ForecastSunlightDto>(record.SunlightJson, JsonConfiguration.CreateOptions())?.WithoutLocation()
                    : null
            });
        }

        return snapshots;
    }

    /// <summary>The snapshot for one day, or null.</summary>
    public async Task<ForecastSnapshotDto?> GetDayAsync(string houseId, string date, bool withSunlight = false) =>
        (await GetAsync(houseId, date, date, withSunlight)).FirstOrDefault();

    // Rows from before the retention window, measured from the day just written. Best effort: a failure here never fails the write.
    private async Task PruneAsync(string houseId, string newestDate)
    {
        try
        {
            if (!DateOnly.TryParseExact(newestDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly newest))
            {
                return;
            }

            string cutoff = newest.AddDays(-RetentionDays).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string escaped = houseId.Replace("'", "''");
            List<ForecastSnapshotRecord> old = [];
            await foreach (ForecastSnapshotRecord record in _tableClient.QueryAsync<ForecastSnapshotRecord>(
                filter: $"PartitionKey eq '{escaped}' and RowKey lt '{cutoff}'", select: ["PartitionKey", "RowKey"]))
            {
                old.Add(record);
            }

            foreach (ForecastSnapshotRecord record in old)
            {
                await _tableClient.DeleteEntityAsync(record.PartitionKey, record.RowKey);
            }
        }
        catch (Exception)
        {
            // Left for the next write.
        }
    }

    internal static bool IsDate(string? value) =>
        value != null && DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
}

public class ForecastSnapshotRecord : ITableEntity
{
    public string PartitionKey { get; set; } = string.Empty;
    public string RowKey { get; set; } = string.Empty;
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; }

    /// <summary>ISO 8601 UTC, when the projection it was taken from was made.</summary>
    public string MadeAt { get; set; } = string.Empty;

    /// <summary>The hourly points as JSON (<see cref="BatteryProjectionPointDto"/> list).</summary>
    public string PointsJson { get; set; } = "[]";

    /// <summary>The sunlight forecast behind the day's solar and where it was fetched for (<see cref="ForecastSunlightDto"/>), if the app sent it.</summary>
    public string? SunlightJson { get; set; }
}
