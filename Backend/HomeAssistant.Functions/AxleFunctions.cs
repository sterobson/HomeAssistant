using HomeAssistant.Functions.Services;
using HomeAssistant.Shared.Energy;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using System.Text.Json;

namespace HomeAssistant.Functions;

/// <summary>
/// Getting an Axle token to a house's app from the website (owner, 2026-12-01), and the app's Axle status. The website
/// encrypts the token to the app's public key (from <c>axle-status</c>), posts it to <c>axle-token</c>, and the app is
/// told over SignalR to fetch it. Nothing here ever holds or returns the token in the clear.
/// </summary>
public class AxleFunctions
{
    /// <summary>An RSA-4096 ciphertext is 512 bytes, ~684 characters of base64; anything far bigger is not one.</summary>
    private const int MaxEncryptedTokenLength = 4096;

    private readonly ILogger<AxleFunctions> _logger;
    private readonly AxleStorageService _storage;
    private readonly SignalRService _signalRService;

    public AxleFunctions(ILogger<AxleFunctions> logger, SignalRService signalRService)
    {
        _logger = logger;
        _signalRService = signalRService;

        string connectionString = Environment.GetEnvironmentVariable("ScheduleStorageConnectionString")
            ?? throw new InvalidOperationException("ScheduleStorageConnectionString not configured");
        _storage = new AxleStorageService(connectionString);
    }

    /// <summary>GET /api/axle-status?houseId=...: the app's last report, its public key, and whether a website token is waiting.</summary>
    [Function("GetAxleStatus")]
    public async Task<IActionResult> GetAxleStatus(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "axle-status")] HttpRequest req)
    {
        if (!TryGetHouseId(req, out string houseId))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        try
        {
            AxleRecord record = await _storage.GetAsync(houseId);
            AxleStatusDto status = record.Status;
            status.PendingToken = record.Token?.SetAt != null && record.Token.SetAt != status.TokenSetAt;
            return new OkObjectResult(status);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting the Axle status for house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary>POST /api/axle-status?houseId=...: from the NetDaemon app, its status and public key.</summary>
    [Function("SetAxleStatus")]
    public async Task<IActionResult> SetAxleStatus(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "axle-status")] HttpRequest req)
    {
        if (!TryGetHouseId(req, out string houseId))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        try
        {
            AxleStatusDto? status = await ReadBodyAsync<AxleStatusDto>(req);
            if (status == null)
            {
                return new BadRequestObjectResult(new { error = "Invalid request body" });
            }

            AxleRecord record = await _storage.GetAsync(houseId);
            string? previousPublicKey = record.Status.PublicKey;
            status.PendingToken = false;
            status.ReportedAt = DateTimeOffset.UtcNow.ToString("O");
            record.Status = status;
            await _storage.SaveAsync(houseId, record);
            await TrySendAsync(houseId, "axle-status-changed");

            // A new or changed public key means the app can now be given its push send key (push-key). Only on a change: the
            // app reports after every poll, and an event each time would make it fetch, report and be told again for ever.
            if (PushSendKeys.ShouldAnnounce(previousPublicKey, status.PublicKey))
            {
                await TrySendAsync(houseId, "push-key-changed");
            }

            return new OkObjectResult(new { success = true });
        }
        catch (JsonException)
        {
            return new BadRequestObjectResult(new { error = "Invalid JSON format" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error saving the Axle status for house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary>GET /api/axle-token?houseId=...: the newest website token, still encrypted, for the app to decrypt.</summary>
    [Function("GetAxleToken")]
    public async Task<IActionResult> GetAxleToken(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "axle-token")] HttpRequest req)
    {
        if (!TryGetHouseId(req, out string houseId))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        try
        {
            AxleRecord record = await _storage.GetAsync(houseId);
            return record.Token == null ? new NoContentResult() : new OkObjectResult(record.Token);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting the Axle token for house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary>POST /api/axle-token?houseId=... with { encryptedToken }: from the website; "" removes the website token.</summary>
    [Function("SetAxleToken")]
    public async Task<IActionResult> SetAxleToken(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "axle-token")] HttpRequest req)
    {
        if (!TryGetHouseId(req, out string houseId))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        try
        {
            AxleTokenDto? token = await ReadBodyAsync<AxleTokenDto>(req);
            if (token == null || token.EncryptedToken.Length > MaxEncryptedTokenLength)
            {
                return new BadRequestObjectResult(new { error = "Invalid request body" });
            }

            AxleRecord record = await _storage.GetAsync(houseId);
            if (!string.IsNullOrEmpty(token.EncryptedToken) && string.IsNullOrEmpty(record.Status.PublicKey))
            {
                return new ConflictObjectResult(new { error = "The house's app has not reported a public key yet" });
            }

            record.Token = new AxleTokenDto { EncryptedToken = token.EncryptedToken, SetAt = DateTimeOffset.UtcNow.ToString("O") };
            await _storage.SaveAsync(houseId, record);
            _logger.LogInformation("Axle token {Action} from the website for house {HouseId}", token.EncryptedToken.Length == 0 ? "removed" : "set", houseId);

            // Carries nothing: the app fetches the ciphertext from axle-token.
            await TrySendAsync(houseId, "axle-token-set");
            return new OkObjectResult(new { success = true });
        }
        catch (JsonException)
        {
            return new BadRequestObjectResult(new { error = "Invalid JSON format" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error saving the Axle token for house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    private async Task TrySendAsync(string houseId, string message)
    {
        try
        {
            await _signalRService.SendMessageToGroupAsync($"house-{houseId}", message, new { });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send {Message} to house {HouseId}", message, houseId);
        }
    }

    private static bool TryGetHouseId(HttpRequest req, out string houseId)
    {
        houseId = req.Query.TryGetValue("houseId", out StringValues value) ? value.ToString() : string.Empty;
        return !string.IsNullOrWhiteSpace(houseId);
    }

    private static async Task<T?> ReadBodyAsync<T>(HttpRequest req)
    {
        using StreamReader reader = new(req.Body);
        string body = await reader.ReadToEndAsync();
        return JsonSerializer.Deserialize<T>(body, JsonConfiguration.CreateOptions());
    }
}
