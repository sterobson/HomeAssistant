using Azure.Data.Tables;
using HomeAssistant.Functions.Models;
using HomeAssistant.Shared.Energy;
using Microsoft.Extensions.Logging;

namespace HomeAssistant.Functions.Services;

public class BatteryHistoryStorageService
{
    private readonly TableClient _tableClient;
    private readonly ILogger _logger;
    private const string TableName = "batteryhistory";

    public BatteryHistoryStorageService(string connectionString, ILogger logger)
    {
        _logger = logger;
        TableServiceClient serviceClient = new TableServiceClient(connectionString);
        _tableClient = serviceClient.GetTableClient(TableName);

        _tableClient.CreateIfNotExists();
    }

    public async Task SaveHistoryPointAsync(
        string houseId,
        string date,
        double batteryPercent,
        double? powerWatts,
        DateTimeOffset recordedAt)
    {
        try
        {
            BatteryHistoryPoint point = new BatteryHistoryPoint
            {
                PartitionKey = $"{houseId}_{date}",
                RowKey = GenerateRowKey(recordedAt),
                HouseId = houseId,
                Date = date,
                BatteryPercent = batteryPercent,
                PowerWatts = powerWatts,
                RecordedAt = recordedAt
            };

            await _tableClient.AddEntityAsync(point);
            _logger.LogDebug("Saved battery history point for house {HouseId} at {RecordedAt}", houseId, recordedAt);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save battery history point for house {HouseId}", houseId);
            throw;
        }
    }

    public async Task<List<BatteryHistoryPoint>> GetHistoryAsync(string houseId, string date)
    {
        try
        {
            string partitionKey = $"{houseId}_{date}";
            List<BatteryHistoryPoint> results = [];

            await foreach (BatteryHistoryPoint point in _tableClient.QueryAsync<BatteryHistoryPoint>(
                filter: $"PartitionKey eq '{partitionKey}'"))
            {
                results.Add(point);
            }

            _logger.LogDebug("Retrieved {Count} battery history points for house {HouseId} on {Date}",
                results.Count, houseId, date);
            return results.OrderBy(p => p.RecordedAt).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retrieve battery history for house {HouseId} on {Date}", houseId, date);
            throw;
        }
    }

    /// <summary>
    /// Gets the most recent point from a day's partition (first result due to inverted RowKey ordering).
    /// </summary>
    public async Task<BatteryHistoryPoint?> GetLastPointAsync(string houseId, string date)
    {
        try
        {
            string partitionKey = $"{houseId}_{date}";
            await foreach (BatteryHistoryPoint point in _tableClient.QueryAsync<BatteryHistoryPoint>(
                filter: $"PartitionKey eq '{partitionKey}'"))
            {
                return point; // First result is the most recent due to inverted RowKey
            }
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get last battery history point for house {HouseId} on {Date}", houseId, date);
            return null;
        }
    }

    /// <summary>
    /// When the newest point in any of the given days' partitions was recorded (the server's clock at receipt), or null if
    /// they are empty. Cheap: a day's rows sort newest first (inverted RowKey), so each day costs one one-row query that
    /// returns only <c>RecordedAt</c>. Unlike <see cref="GetLastPointAsync"/> a failure is thrown, not turned into "no
    /// point", so a storage outage cannot be mistaken for a silent app.
    /// </summary>
    public async Task<DateTimeOffset?> GetNewestRecordedAtAsync(string houseId, IEnumerable<string> dates)
    {
        DateTimeOffset? newest = null;
        foreach (string date in dates.Distinct())
        {
            string partitionKey = $"{houseId}_{date}";
            await foreach (BatteryHistoryPoint point in _tableClient.QueryAsync<BatteryHistoryPoint>(
                filter: $"PartitionKey eq '{partitionKey.Replace("'", "''")}'",
                maxPerPage: 1,
                select: ["RecordedAt"]))
            {
                if (newest == null || point.RecordedAt > newest)
                {
                    newest = point.RecordedAt;
                }

                break;
            }
        }

        return newest;
    }

    /// <summary>
    /// Gets the earliest point from a day's partition (last result due to inverted RowKey ordering).
    /// </summary>
    public async Task<BatteryHistoryPoint?> GetFirstPointAsync(string houseId, string date)
    {
        try
        {
            string partitionKey = $"{houseId}_{date}";
            BatteryHistoryPoint? firstPoint = null;
            await foreach (BatteryHistoryPoint point in _tableClient.QueryAsync<BatteryHistoryPoint>(
                filter: $"PartitionKey eq '{partitionKey}'"))
            {
                firstPoint = point; // Keep overwriting — last iterated is the earliest
            }
            return firstPoint;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get first battery history point for house {HouseId} on {Date}", houseId, date);
            return null;
        }
    }

    public async Task CleanupOldHistoryAsync(string houseId, int retentionDays = 30)
    {
        try
        {
            DateTimeOffset cutoffDate = DateTimeOffset.UtcNow.AddDays(-retentionDays);
            int deletedCount = 0;

            // Query all partitions for this house that are older than the cutoff
            // Partition keys are formatted as {houseId}_{date}
            await foreach (BatteryHistoryPoint point in _tableClient.QueryAsync<BatteryHistoryPoint>(
                filter: $"HouseId eq '{houseId}' and RecordedAt lt datetime'{cutoffDate:O}'"))
            {
                await _tableClient.DeleteEntityAsync(point.PartitionKey, point.RowKey);
                deletedCount++;
            }

            _logger.LogInformation("Cleaned up {Count} old battery history records for house {HouseId}", deletedCount, houseId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to cleanup old battery history for house {HouseId}", houseId);
            throw;
        }
    }

    public async Task DeletePointsAsync(List<BatteryHistoryPoint> points)
    {
        try
        {
            int deletedCount = 0;
            foreach (BatteryHistoryPoint point in points)
            {
                await _tableClient.DeleteEntityAsync(point.PartitionKey, point.RowKey);
                deletedCount++;
            }

            _logger.LogDebug("Deleted {Count} battery history points", deletedCount);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete battery history points");
            throw;
        }
    }

    /// <summary>
    /// Removes collinear points that lie on (or near) a straight line between their neighbors.
    /// Keeps the first and last points always. For each intermediate point, interpolates
    /// between the last kept point and the next point — if the actual value is within
    /// the tolerance, it is discarded.
    /// </summary>
    public static List<BatteryHistoryPoint> SimplifyHistory(List<BatteryHistoryPoint> points, double tolerancePercent = 1.0)
    {
        if (points.Count <= 2)
        {
            return new List<BatteryHistoryPoint>(points);
        }

        List<BatteryHistoryPoint> simplified = [points[0]];

        for (int i = 1; i < points.Count - 1; i++)
        {
            BatteryHistoryPoint lastKept = simplified[^1];
            BatteryHistoryPoint current = points[i];
            BatteryHistoryPoint next = points[i + 1];

            double totalTime = (next.RecordedAt - lastKept.RecordedAt).TotalSeconds;
            double currentTime = (current.RecordedAt - lastKept.RecordedAt).TotalSeconds;

            if (totalTime <= 0)
            {
                // Degenerate case: keep the point
                simplified.Add(current);
                continue;
            }

            double ratio = currentTime / totalTime;
            double interpolated = lastKept.BatteryPercent + (next.BatteryPercent - lastKept.BatteryPercent) * ratio;

            if (Math.Abs(current.BatteryPercent - interpolated) > tolerancePercent)
            {
                simplified.Add(current);
            }
        }

        simplified.Add(points[^1]);
        return simplified;
    }

    /// <summary>
    /// Saves a day's points from a backfill. By default (<paramref name="mergeWithStored"/>) it <b>merges</b>: only the stored
    /// points the new ones contradict or repeat are deleted (<see cref="BatteryHistoryMerge"/>), so the ten-minute readings the
    /// app stores between the recorder's changes survive a backfill; every new point is then written, replacing a stored one
    /// with the same time. With <paramref name="mergeWithStored"/> false it deletes every stored point of the day first, as it
    /// always did, which is only for repairing a day that is known to be bad.
    /// </summary>
    /// <returns>How many stored points were kept and how many were deleted.</returns>
    public async Task<(int Kept, int Deleted)> ReplaceHistoryAsync(
        string houseId, string date, List<BatteryHistoryPoint> newPoints, bool mergeWithStored = true)
    {
        try
        {
            string partitionKey = $"{houseId}_{date}";

            // 1. Load all existing points for this partition
            List<BatteryHistoryPoint> existingPoints = [];
            await foreach (BatteryHistoryPoint point in _tableClient.QueryAsync<BatteryHistoryPoint>(
                filter: $"PartitionKey eq '{partitionKey}'"))
            {
                existingPoints.Add(point);
            }

            // 2. Delete the stored points the new ones replace (all of them, unless merging)
            List<BatteryHistoryPoint> toDelete = existingPoints;
            if (mergeWithStored)
            {
                IReadOnlyList<int> indexes = BatteryHistoryMerge.StoredPointsToDelete(
                    [.. existingPoints.Select(p => new BatteryHistoryMerge.Reading(p.RecordedAt, p.BatteryPercent))],
                    [.. newPoints.Select(p => new BatteryHistoryMerge.Reading(p.RecordedAt, p.BatteryPercent))]);
                toDelete = [.. indexes.Select(i => existingPoints[i])];
            }

            if (toDelete.Count > 0)
            {
                _logger.LogInformation("Deleting {Count} of {Total} existing battery history points for {PartitionKey}",
                    toDelete.Count, existingPoints.Count, partitionKey);
                await DeletePointsAsync(toDelete);
            }

            // 3. Save all new points. An upsert, since a point of the same time may now still be there.
            foreach (BatteryHistoryPoint point in newPoints)
            {
                point.PartitionKey = partitionKey;
                point.RowKey = GenerateRowKey(point.RecordedAt);
                point.HouseId = houseId;
                point.Date = date;
                await _tableClient.UpsertEntityAsync(point, TableUpdateMode.Replace);
            }

            int kept = existingPoints.Count - toDelete.Count;
            _logger.LogInformation("{Mode} battery history for {PartitionKey}: {OldCount} stored ({Kept} kept) + {NewCount} new points",
                mergeWithStored ? "Merged" : "Replaced", partitionKey, existingPoints.Count, kept, newPoints.Count);
            return (kept, toDelete.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to replace battery history for house {HouseId} on {Date}", houseId, date);
            throw;
        }
    }

    private static string GenerateRowKey(DateTimeOffset timestamp)
    {
        long invertedTicks = long.MaxValue - timestamp.UtcTicks;
        return invertedTicks.ToString("D19");
    }
}
