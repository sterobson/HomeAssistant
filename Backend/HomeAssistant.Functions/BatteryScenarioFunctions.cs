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
/// The battery page's "What if?" panel (owner, 2026-12-02). This app stores nothing: it checks the ranges, relays the
/// page's request to the NetDaemon app over SignalR (<c>battery-scenario-request</c>), and relays the app's answer back to
/// the page (<c>battery-scenario-result</c>). The page matches the answer to its request by <c>requestId</c>, and treats no
/// answer within its timeout as "the app did not answer". Like every endpoint here, the house ID is the only credential
/// (CLAUDE.md → Access); a scenario can change nothing, it only asks for a prediction.
/// </summary>
public class BatteryScenarioFunctions
{
    /// <summary>A week of hours is about 190 points; anything far bigger is not a result.</summary>
    private const int MaxProjectionPoints = 400;

    private readonly ILogger<BatteryScenarioFunctions> _logger;
    private readonly SignalRService _signalRService;

    public BatteryScenarioFunctions(ILogger<BatteryScenarioFunctions> logger, SignalRService signalRService)
    {
        _logger = logger;
        _signalRService = signalRService;
    }

    /// <summary>
    /// POST /api/battery-scenario?houseId=... with { loadFactor, solarFactor, exportAllowed }: from the page. Returns
    /// { requestId } at once; the answer comes over SignalR as <c>battery-scenario-result</c>.
    /// </summary>
    [Function("RequestBatteryScenario")]
    public async Task<IActionResult> RequestBatteryScenario(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "battery-scenario")] HttpRequest req)
    {
        if (!TryGetHouseId(req, out string houseId))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        BatteryScenarioRequestDto? request = await ReadBodyAsync<BatteryScenarioRequestDto>(req);
        if (request == null || !BatteryScenarioRequestDto.IsInRange(request.LoadFactor, request.SolarFactor))
        {
            return new BadRequestObjectResult(new
            {
                error = $"Expected loadFactor {BatteryScenarioRequestDto.MinLoadFactor}-{BatteryScenarioRequestDto.MaxLoadFactor} "
                    + $"and solarFactor {BatteryScenarioRequestDto.MinSolarFactor}-{BatteryScenarioRequestDto.MaxSolarFactor}"
            });
        }

        string requestId = Guid.NewGuid().ToString("N");
        try
        {
            await _signalRService.SendMessageToGroupAsync($"house-{houseId}", "battery-scenario-request", new
            {
                requestId,
                loadFactor = request.LoadFactor,
                solarFactor = request.SolarFactor,
                exportAllowed = request.ExportAllowed
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to relay a what-if request to house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }

        return new OkObjectResult(new { requestId });
    }

    /// <summary>POST /api/battery-scenario/result?houseId=...: from the NetDaemon app, relayed to the page and not stored.</summary>
    [Function("PostBatteryScenarioResult")]
    public async Task<IActionResult> PostBatteryScenarioResult(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "battery-scenario/result")] HttpRequest req)
    {
        if (!TryGetHouseId(req, out string houseId))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        BatteryScenarioResultDto? result = await ReadBodyAsync<BatteryScenarioResultDto>(req);
        if (result == null || string.IsNullOrEmpty(result.RequestId) || result.Projection.Count > MaxProjectionPoints)
        {
            return new BadRequestObjectResult(new { error = $"Expected a requestId and up to {MaxProjectionPoints} points" });
        }

        try
        {
            await _signalRService.SendMessageToGroupAsync($"house-{houseId}", "battery-scenario-result", new
            {
                requestId = result.RequestId,
                ok = result.Ok,
                error = result.Error,
                retry = result.Retry,
                generatedAt = result.GeneratedAt,
                // By hand, as every other relay here does: a DTO would go out with whatever naming the SignalR
                // serialiser uses, and the page reads these exact camelCase names.
                projection = result.Projection.Select(p => new
                {
                    at = p.At,
                    socPercent = p.SocPercent,
                    solarKwh = p.SolarKwh,
                    loadKwh = p.LoadKwh,
                    carKwh = p.CarKwh,
                    importKwh = p.ImportKwh,
                    exportKwh = p.ExportKwh,
                    clippedKwh = p.ClippedKwh,
                    costPence = p.CostPence,
                    action = p.Action,
                    reason = p.Reason,
                    vpp = p.Vpp
                })
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to relay a what-if result to house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }

        return new OkObjectResult(new { success = true });
    }

    private static bool TryGetHouseId(HttpRequest req, out string houseId)
    {
        houseId = req.Query.TryGetValue("houseId", out StringValues value) ? value.ToString() : string.Empty;
        return !string.IsNullOrWhiteSpace(houseId);
    }

    private async Task<T?> ReadBodyAsync<T>(HttpRequest req) where T : class
    {
        try
        {
            using StreamReader reader = new(req.Body);
            string body = await reader.ReadToEndAsync();
            return JsonSerializer.Deserialize<T>(body, JsonConfiguration.CreateOptions());
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Invalid JSON for {Type}", typeof(T).Name);
            return null;
        }
    }
}
