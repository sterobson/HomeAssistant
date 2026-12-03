using Azure;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Sas;
using HomeAssistant.Shared;
using System.IO;
using System.Text;
using System.Text.Json;

namespace HomeAssistant.Functions.Services;

public class AppReleaseStorageService
{
    private readonly BlobServiceClient _blobServiceClient;
    private readonly BlobContainerClient _containerClient;
    private readonly TableClient _tableClient;
    private const string ContainerName = "app-releases";
    private const string TableName = "AppReleaseState";

    public AppReleaseStorageService(string connectionString)
    {
        _blobServiceClient = new BlobServiceClient(connectionString);
        _containerClient = _blobServiceClient.GetBlobContainerClient(ContainerName);
        _tableClient = new TableClient(connectionString, TableName);
    }

    public async Task UploadReleaseAsync(string version, Stream zipStream)
    {
        await _containerClient.CreateIfNotExistsAsync(PublicAccessType.None);

        BlobClient blobClient = _containerClient.GetBlobClient($"{version}.zip");
        await blobClient.UploadAsync(zipStream, overwrite: true);
    }

    public async Task<string?> GetLatestVersionAsync()
    {
        return await GetTableValueAsync("global", "latest");
    }

    public async Task SetLatestVersionAsync(string version)
    {
        await SetTableValueAsync("global", "latest", version);
    }

    public async Task<string?> GetDesiredVersionAsync(string houseId)
    {
        return await GetTableValueAsync("house", houseId);
    }

    /// <summary>
    /// The update requested for a house and not yet acknowledged, with when it was requested: the row's own storage
    /// timestamp, which every <see cref="SetDesiredVersionAsync"/> (a replace) refreshes. Null when none is pending. The
    /// app clears the row (<see cref="ClearDesiredVersionAsync"/>) as soon as it has unpacked an update, just before it
    /// restarts, so a row that survives is an update the app never picked up or never got as far as unpacking.
    /// </summary>
    public async Task<(string Version, DateTimeOffset? RequestedAt)?> GetDesiredUpdateAsync(string houseId)
    {
        await _tableClient.CreateIfNotExistsAsync();

        try
        {
            Response<TableEntity> response = await _tableClient.GetEntityAsync<TableEntity>("house", houseId);
            string? version = response.Value.GetString("Value");
            return string.IsNullOrWhiteSpace(version) ? null : (version, response.Value.Timestamp);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task SetDesiredVersionAsync(string houseId, string version)
    {
        await SetTableValueAsync("house", houseId, version);
    }

    public async Task ClearDesiredVersionAsync(string houseId)
    {
        await _tableClient.CreateIfNotExistsAsync();

        try
        {
            await _tableClient.DeleteEntityAsync("house", houseId);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // Already cleared
        }
    }

    /// <summary>
    /// What the NetDaemon app last reported about itself. Watchdog and Boot are null when it did not say (an older app).
    /// <paramref name="FilesReplaced"/> is true when the app noticed that the files it runs from were replaced while it was
    /// running (a deploy that copies over a running add-on), with the version now on disk in <paramref name="DiskVersion"/>
    /// when it could read it; false or null otherwise.
    /// </summary>
    public record RunningAppState(string? Version, DateTimeOffset? ReportedAt, bool? Watchdog, string? Boot, bool? FilesReplaced = null, string? DiskVersion = null);

    /// <summary>
    /// One website-requested update, kept apart from the desired-version row because the app clears that row just before
    /// it restarts, and the page must still be able to say how the update went. Replaced by each new request.
    /// </summary>
    public record AppUpdateRecord(
        string Version,
        DateTimeOffset RequestedAt,
        bool? SignalSent,
        string? SignalError,
        string Stage,
        DateTimeOffset StageAt,
        string? Detail);

    private const string UpdatePartition = "update";

    /// <summary>Writes the record for a new request, stage "requested". The signal's outcome is added by <see cref="RecordSignalOutcomeAsync"/>.</summary>
    public async Task BeginUpdateAsync(string houseId, string version, DateTimeOffset now)
    {
        await _tableClient.CreateIfNotExistsAsync();

        TableEntity entity = new(UpdatePartition, houseId)
        {
            { "Value", version },
            { "RequestedAt", now },
            { "Stage", AppUpdateStages.Requested },
            { "StageAt", now }
        };

        await _tableClient.UpsertEntityAsync(entity, TableUpdateMode.Replace);
    }

    /// <summary>
    /// Records whether the messaging service accepted the "update-available" signal. A merge, so a stage the app has
    /// already reported in the meantime is kept. Only for the request it belongs to.
    /// </summary>
    public async Task RecordSignalOutcomeAsync(string houseId, string version, bool signalSent, string? error)
    {
        AppUpdateRecord? current = await GetUpdateAsync(houseId);
        if (current == null || current.Version != version)
        {
            return;
        }

        TableEntity patch = new(UpdatePartition, houseId) { { "SignalSent", signalSent } };
        if (!string.IsNullOrEmpty(error))
        {
            patch["SignalError"] = error.Length > 300 ? error[..300] : error;
        }

        await _tableClient.UpdateEntityAsync(patch, ETag.All, TableUpdateMode.Merge);
    }

    public async Task<AppUpdateRecord?> GetUpdateAsync(string houseId)
    {
        await _tableClient.CreateIfNotExistsAsync();

        try
        {
            Response<TableEntity> response = await _tableClient.GetEntityAsync<TableEntity>(UpdatePartition, houseId);
            TableEntity entity = response.Value;
            string? version = entity.GetString("Value");
            if (string.IsNullOrWhiteSpace(version))
            {
                return null;
            }

            DateTimeOffset requestedAt = entity.GetDateTimeOffset("RequestedAt") ?? entity.Timestamp ?? DateTimeOffset.UtcNow;
            return new AppUpdateRecord(
                version,
                requestedAt,
                entity.GetBoolean("SignalSent"),
                entity.GetString("SignalError"),
                entity.GetString("Stage") ?? AppUpdateStages.Requested,
                entity.GetDateTimeOffset("StageAt") ?? requestedAt,
                entity.GetString("Detail"));
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    /// <summary>
    /// Stores a stage the app reported for the update it is working on. Ignored (false) when there is no such request,
    /// or when the update has already been seen running: a late report must never move a finished update backwards.
    /// </summary>
    public async Task<AppUpdateRecord?> RecordUpdateProgressAsync(string houseId, string version, string stage, string? detail, DateTimeOffset now)
    {
        AppUpdateRecord? current = await GetUpdateAsync(houseId);
        if (current == null || current.Version != version || current.Stage == AppUpdateStages.Running)
        {
            return null;
        }

        TableEntity patch = new(UpdatePartition, houseId)
        {
            { "Stage", stage },
            { "StageAt", now },
            { "Detail", detail ?? string.Empty }
        };

        await _tableClient.UpdateEntityAsync(patch, ETag.All, TableUpdateMode.Merge);
        return current with { Stage = stage, StageAt = now, Detail = detail };
    }

    /// <summary>The app reported running exactly the requested version: the update is done.</summary>
    public async Task<AppUpdateRecord?> MarkUpdateRunningAsync(string houseId, string version, DateTimeOffset now)
    {
        AppUpdateRecord? current = await GetUpdateAsync(houseId);
        if (current == null || current.Version != version || current.Stage == AppUpdateStages.Running)
        {
            return null;
        }

        TableEntity patch = new(UpdatePartition, houseId)
        {
            { "Stage", AppUpdateStages.Running },
            { "StageAt", now },
            { "Detail", string.Empty }
        };

        await _tableClient.UpdateEntityAsync(patch, ETag.All, TableUpdateMode.Merge);
        return current with { Stage = AppUpdateStages.Running, StageAt = now, Detail = null };
    }

    public async Task<RunningAppState> GetRunningVersionAsync(string houseId)
    {
        await _tableClient.CreateIfNotExistsAsync();

        try
        {
            Response<TableEntity> response = await _tableClient.GetEntityAsync<TableEntity>("running", houseId);
            TableEntity entity = response.Value;
            return new RunningAppState(
                entity.GetString("Value"),
                entity.GetDateTimeOffset("ReportedAt"),
                entity.GetBoolean("Watchdog"),
                entity.GetString("Boot"),
                entity.GetBoolean("FilesReplaced"),
                entity.GetString("DiskVersion"));
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return new RunningAppState(null, null, null, null);
        }
    }

    /// <summary>
    /// Stores the report. The row is replaced, so a report that leaves the add-on's watchdog or boot out (an app from
    /// before they were reported) clears what an earlier report said.
    /// </summary>
    public async Task SetRunningVersionAsync(string houseId, string version, bool? watchdog = null, string? boot = null, bool? filesReplaced = null, string? diskVersion = null)
    {
        await _tableClient.CreateIfNotExistsAsync();

        TableEntity entity = new("running", houseId)
        {
            { "Value", version },
            { "ReportedAt", DateTimeOffset.UtcNow }
        };

        if (filesReplaced == true)
        {
            entity["FilesReplaced"] = true;
            if (!string.IsNullOrEmpty(diskVersion))
            {
                entity["DiskVersion"] = diskVersion;
            }
        }

        if (watchdog.HasValue)
        {
            entity["Watchdog"] = watchdog.Value;
        }

        if (!string.IsNullOrEmpty(boot))
        {
            entity["Boot"] = boot;
        }

        await _tableClient.UpsertEntityAsync(entity, TableUpdateMode.Replace);
    }

    public string GenerateDownloadSasUrl(string version)
    {
        BlobClient blobClient = _containerClient.GetBlobClient($"{version}.zip");

        BlobSasBuilder sasBuilder = new()
        {
            BlobContainerName = ContainerName,
            BlobName = $"{version}.zip",
            Resource = "b",
            ExpiresOn = DateTimeOffset.UtcNow.AddMinutes(5)
        };
        sasBuilder.SetPermissions(BlobSasPermissions.Read);

        Uri sasUri = blobClient.GenerateSasUri(sasBuilder);
        return sasUri.ToString();
    }

    private async Task<string?> GetTableValueAsync(string partitionKey, string rowKey)
    {
        await _tableClient.CreateIfNotExistsAsync();

        try
        {
            Response<TableEntity> response = await _tableClient.GetEntityAsync<TableEntity>(partitionKey, rowKey);
            return response.Value.GetString("Value");
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    private async Task SetTableValueAsync(string partitionKey, string rowKey, string value)
    {
        await _tableClient.CreateIfNotExistsAsync();

        TableEntity entity = new(partitionKey, rowKey)
        {
            { "Value", value }
        };

        await _tableClient.UpsertEntityAsync(entity, TableUpdateMode.Replace);
    }
}
