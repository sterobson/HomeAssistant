using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace HomeAssistant.Services;

public interface IAppUpdateApiClient
{
    Task<string?> GetDesiredVersionAsync(string houseId);
    Task<string?> GetDownloadUrlAsync(string version);
    /// <param name="addon">What the Supervisor says about the add-on (watchdog, boot); null reports neither.</param>
    /// <param name="filesReplacedDiskVersion">
    /// Null while the files the app runs from are as they were at start-up. Otherwise the version now on disk, or
    /// <see cref="InstalledFiles.UnknownDiskVersion"/>: the files were replaced under the running app (see <see cref="InstalledFiles"/>).
    /// </param>
    Task ReportRunningVersionAsync(string houseId, string version, AddonInfo? addon, string? filesReplacedDiskVersion);
    Task AcknowledgeUpdateAsync(string houseId);

    /// <summary>Tells the website how far an update it asked for has got. <paramref name="stage"/> is one of <see cref="HomeAssistant.Shared.AppUpdateStages"/>.</summary>
    Task ReportUpdateProgressAsync(string houseId, string version, string stage, string? detail);
}

public class AppUpdateApiClient : IAppUpdateApiClient
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<AppUpdateApiClient> _logger;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public AppUpdateApiClient(HttpClient httpClient, ILogger<AppUpdateApiClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<string?> GetDesiredVersionAsync(string houseId)
    {
        try
        {
            HttpResponseMessage response = await _httpClient.GetAsync($"/api/app-release/desired?houseId={houseId}");
            response.EnsureSuccessStatusCode();

            JsonDocument doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
            JsonElement root = doc.RootElement;

            if (root.TryGetProperty("version", out JsonElement versionElement) &&
                versionElement.ValueKind != JsonValueKind.Null)
            {
                return versionElement.GetString();
            }

            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting desired version for house {HouseId}", houseId);
            throw;
        }
    }

    public async Task<string?> GetDownloadUrlAsync(string version)
    {
        try
        {
            HttpResponseMessage response = await _httpClient.GetAsync($"/api/app-release/download?version={version}");
            response.EnsureSuccessStatusCode();

            JsonDocument doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
            JsonElement root = doc.RootElement;

            if (root.TryGetProperty("url", out JsonElement urlElement))
            {
                return urlElement.GetString();
            }

            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting download URL for version {Version}", version);
            throw;
        }
    }

    public async Task ReportUpdateProgressAsync(string houseId, string version, string stage, string? detail)
    {
        try
        {
            string query = $"houseId={Uri.EscapeDataString(houseId)}&version={Uri.EscapeDataString(version)}&stage={Uri.EscapeDataString(stage)}";
            if (!string.IsNullOrWhiteSpace(detail))
            {
                string trimmed = detail.Length > 300 ? detail[..300] : detail;
                query += $"&detail={Uri.EscapeDataString(trimmed)}";
            }

            HttpResponseMessage response = await _httpClient.PostAsync($"/api/app-release/progress?{query}", null);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error reporting update progress {Stage} for version {Version}", stage, version);
            throw;
        }
    }

    public async Task ReportRunningVersionAsync(string houseId, string version, AddonInfo? addon, string? filesReplacedDiskVersion)
    {
        try
        {
            // The watchdog, boot and filesReplaced parameters are optional on the Functions side: an older app sends none.
            string query = $"houseId={houseId}&version={version}";
            if (!string.IsNullOrEmpty(filesReplacedDiskVersion))
            {
                query += $"&filesReplaced={Uri.EscapeDataString(filesReplacedDiskVersion)}";
            }

            if (addon?.Watchdog is bool watchdog)
            {
                query += $"&watchdog={(watchdog ? "true" : "false")}";
            }

            if (!string.IsNullOrEmpty(addon?.Boot))
            {
                query += $"&boot={Uri.EscapeDataString(addon.Boot)}";
            }

            HttpResponseMessage response = await _httpClient.PostAsync($"/api/app-release/running?{query}", null);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error reporting running version {Version} for house {HouseId}", version, houseId);
            throw;
        }
    }

    public async Task AcknowledgeUpdateAsync(string houseId)
    {
        try
        {
            HttpResponseMessage response = await _httpClient.PostAsync(
                $"/api/app-release/acknowledge?houseId={houseId}", null);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error acknowledging update for house {HouseId}", houseId);
            throw;
        }
    }
}
