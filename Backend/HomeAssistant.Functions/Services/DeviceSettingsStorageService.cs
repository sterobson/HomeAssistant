using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using HomeAssistant.Functions.Models;
using System.Text;
using System.Text.Json;

namespace HomeAssistant.Functions.Services;

public class DeviceSettingsStorageService
{
    private readonly BlobContainerClient _containerClient;
    private const string ContainerName = "device-settings";
    private readonly JsonSerializerOptions _deserialiserOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly JsonSerializerOptions _serialiserOptions = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public DeviceSettingsStorageService(string connectionString)
    {
        BlobServiceClient blobServiceClient = new(connectionString);
        _containerClient = blobServiceClient.GetBlobContainerClient(ContainerName);
    }

    public async Task<DeviceSettingsDto?> GetSettingsAsync(string houseId)
    {
        BlobClient blobClient = _containerClient.GetBlobClient($"{houseId}.json");

        if (!await blobClient.ExistsAsync())
        {
            return null;
        }

        Response<BlobDownloadResult> response = await blobClient.DownloadContentAsync();
        string json = response.Value.Content.ToString();

        return JsonSerializer.Deserialize<DeviceSettingsDto>(json, _deserialiserOptions);
    }

    /// <summary>The settings and the version of the blob they were read from, for a write that must not overwrite a newer save.</summary>
    public async Task<(DeviceSettingsDto? Settings, ETag? Version)> GetSettingsWithVersionAsync(string houseId)
    {
        BlobClient blobClient = _containerClient.GetBlobClient($"{houseId}.json");

        if (!await blobClient.ExistsAsync())
        {
            return (null, null);
        }

        Response<BlobDownloadResult> response = await blobClient.DownloadContentAsync();
        string json = response.Value.Content.ToString();

        return (JsonSerializer.Deserialize<DeviceSettingsDto>(json, _deserialiserOptions), response.Value.Details.ETag);
    }

    /// <summary>
    /// Saves only if the blob is still the version that was read. Returns false when someone saved in between, in which case
    /// nothing is written: the caller was only tidying, and the newer save wins.
    /// </summary>
    public async Task<bool> SaveSettingsIfUnchangedAsync(string houseId, DeviceSettingsDto settings, ETag version)
    {
        BlobClient blobClient = _containerClient.GetBlobClient($"{houseId}.json");
        string json = JsonSerializer.Serialize(settings, _serialiserOptions);
        BinaryData content = new(Encoding.UTF8.GetBytes(json));

        try
        {
            await blobClient.UploadAsync(content, new BlobUploadOptions { Conditions = new BlobRequestConditions { IfMatch = version } });
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 412)
        {
            return false;
        }
    }

    public async Task SaveSettingsAsync(string houseId, DeviceSettingsDto settings)
    {
        await _containerClient.CreateIfNotExistsAsync(PublicAccessType.None);

        BlobClient blobClient = _containerClient.GetBlobClient($"{houseId}.json");

        string json = JsonSerializer.Serialize(settings, _serialiserOptions);

        BinaryData content = new(Encoding.UTF8.GetBytes(json));

        await blobClient.UploadAsync(content, overwrite: true);
    }
}
