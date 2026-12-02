using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using HomeAssistant.Shared.Energy;
using System.Text;
using System.Text.Json;

namespace HomeAssistant.Functions.Services;

/// <summary>
/// One blob per house in <c>axle</c>: the app's last Axle status and public key, and the newest Axle token entered on
/// the website, encrypted to that key. The token is never stored or returned in the clear: only the house's app can
/// decrypt it, so anyone else with the house ID can replace it but not read it.
/// </summary>
public class AxleStorageService
{
    private const string ContainerName = "axle";

    private readonly BlobContainerClient _containerClient;

    public AxleStorageService(string connectionString)
    {
        BlobServiceClient blobServiceClient = new(connectionString);
        _containerClient = blobServiceClient.GetBlobContainerClient(ContainerName);
    }

    public async Task<AxleRecord> GetAsync(string houseId)
    {
        BlobClient blobClient = _containerClient.GetBlobClient($"{houseId}.json");
        if (!await _containerClient.ExistsAsync() || !await blobClient.ExistsAsync())
        {
            return new AxleRecord();
        }

        Response<BlobDownloadResult> response = await blobClient.DownloadContentAsync();
        return JsonSerializer.Deserialize<AxleRecord>(response.Value.Content.ToString(), JsonConfiguration.CreateOptions()) ?? new AxleRecord();
    }

    public async Task SaveAsync(string houseId, AxleRecord record)
    {
        await _containerClient.CreateIfNotExistsAsync(PublicAccessType.None);
        BlobClient blobClient = _containerClient.GetBlobClient($"{houseId}.json");
        string json = JsonSerializer.Serialize(record, JsonConfiguration.CreateOptions());
        await blobClient.UploadAsync(new BinaryData(Encoding.UTF8.GetBytes(json)), overwrite: true);
    }
}

public class AxleRecord
{
    public AxleStatusDto Status { get; set; } = new();

    public AxleTokenDto? Token { get; set; }
}
