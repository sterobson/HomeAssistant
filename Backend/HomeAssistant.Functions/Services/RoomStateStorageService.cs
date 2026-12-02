using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using HomeAssistant.Shared.Climate;
using System.Text.Json;
using HomeAssistant.Functions;

namespace HomeAssistant.Functions.Services;

public class RoomStateStorageService
{
    private readonly BlobContainerClient _containerClient;
    private const string ContainerName = "room-states";

    public RoomStateStorageService(string connectionString)
    {
        BlobServiceClient blobServiceClient = new BlobServiceClient(connectionString);
        _containerClient = blobServiceClient.GetBlobContainerClient(ContainerName);
        _containerClient.CreateIfNotExists();
    }

    public async Task<RoomStatesResponse?> GetRoomStatesAsync(string houseId)
    {
        var blobName = $"{houseId}/state.json";
        var blobClient = _containerClient.GetBlobClient(blobName);

        if (!await blobClient.ExistsAsync())
        {
            return null;
        }

        var response = await blobClient.DownloadContentAsync();
        var json = response.Value.Content.ToString();
        return JsonSerializer.Deserialize<RoomStatesResponse>(json, JsonConfiguration.CreateOptions());
    }

    /// <summary>
    /// When the app last uploaded its room states, or null if it never has: the blob's own last-modified time, read from
    /// its properties without downloading it. The app uploads every evaluation pass, and the per-room
    /// <c>LastUpdated</c> inside the blob is that same pass's clock, so this is the same fact for the price of a HEAD.
    /// </summary>
    public async Task<DateTimeOffset?> GetLastUploadAsync(string houseId)
    {
        BlobClient blobClient = _containerClient.GetBlobClient($"{houseId}/state.json");
        try
        {
            Azure.Response<BlobProperties> properties = await blobClient.GetPropertiesAsync();
            return properties.Value.LastModified;
        }
        catch (Azure.RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task SaveRoomStatesAsync(string houseId, RoomStatesResponse roomStates)
    {
        var blobName = $"{houseId}/state.json";
        var blobClient = _containerClient.GetBlobClient(blobName);

        JsonSerializerOptions options = JsonConfiguration.CreateOptions();
        options.WriteIndented = true;

        var json = JsonSerializer.Serialize(roomStates, options);

        await blobClient.UploadAsync(
            BinaryData.FromString(json),
            overwrite: true);
    }
}
