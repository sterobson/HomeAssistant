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
/// What the battery controller decided and why, and its plan for the next VPP event (owner, 2026-12-01), for the
/// battery page's chart. Written by the NetDaemon app.
/// </summary>
public class BatteryDecisionFunctions
{
    private readonly ILogger<BatteryDecisionFunctions> _logger;
    private readonly BatteryDecisionStorageService _storage;
    private readonly SignalRService _signalRService;

    public BatteryDecisionFunctions(ILogger<BatteryDecisionFunctions> logger, SignalRService signalRService)
    {
        _logger = logger;
        _signalRService = signalRService;
        string connectionString = Environment.GetEnvironmentVariable("ScheduleStorageConnectionString")
            ?? throw new InvalidOperationException("ScheduleStorageConnectionString not configured");
        _storage = new BatteryDecisionStorageService(connectionString);
    }

    /// <summary>GET /api/battery-decisions?houseId=...&amp;from=ISO&amp;to=ISO (at most 40 days apart; default the last 24 hours).</summary>
    [Function("GetBatteryDecisions")]
    public async Task<IActionResult> GetBatteryDecisions(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "battery-decisions")] HttpRequest req)
    {
        if (!TryGetHouseId(req, out string houseId))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        DateTimeOffset to = DateTimeOffset.UtcNow;
        DateTimeOffset from = to.AddDays(-1);
        if (req.Query.TryGetValue("from", out StringValues fromStr) && !string.IsNullOrWhiteSpace(fromStr)
            && !BatteryDecisionStorageService.TryParse(fromStr, out from))
        {
            return new BadRequestObjectResult(new { error = "from must be an ISO 8601 date and time" });
        }

        if (req.Query.TryGetValue("to", out StringValues toStr) && !string.IsNullOrWhiteSpace(toStr)
            && !BatteryDecisionStorageService.TryParse(toStr, out to))
        {
            return new BadRequestObjectResult(new { error = "to must be an ISO 8601 date and time" });
        }

        if (to <= from || to - from > TimeSpan.FromDays(40))
        {
            return new BadRequestObjectResult(new { error = "to must be after from, and at most 40 days later" });
        }

        try
        {
            return new OkObjectResult(new BatteryDecisionsDto { Decisions = await _storage.GetAsync(houseId, from, to) });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting battery decisions for house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary>POST /api/battery-decisions?houseId=... with { decisions: [...] }, from the NetDaemon app.</summary>
    [Function("PostBatteryDecisions")]
    public async Task<IActionResult> PostBatteryDecisions(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "battery-decisions")] HttpRequest req)
    {
        if (!TryGetHouseId(req, out string houseId))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        try
        {
            BatteryDecisionsDto? body = await ReadBodyAsync<BatteryDecisionsDto>(req);
            if (body == null)
            {
                return new BadRequestObjectResult(new { error = "Invalid request body" });
            }

            await _storage.SaveAsync(houseId, body.Decisions);
            await TrySendAsync(houseId, "battery-decisions-changed");
            return new OkObjectResult(new { success = true });
        }
        catch (JsonException)
        {
            return new BadRequestObjectResult(new { error = "Invalid JSON format" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error saving battery decisions for house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary>GET /api/battery-plan?houseId=...: the plan for the next VPP event (204 if none has been reported).</summary>
    [Function("GetBatteryPlan")]
    public async Task<IActionResult> GetBatteryPlan(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "battery-plan")] HttpRequest req)
    {
        if (!TryGetHouseId(req, out string houseId))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        try
        {
            BatteryPlanDto? plan = await _storage.GetPlanAsync(houseId);
            return plan == null ? new NoContentResult() : new OkObjectResult(plan);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting the battery plan for house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary>POST /api/battery-plan?houseId=...: from the NetDaemon app, replacing the stored plan.</summary>
    [Function("SetBatteryPlan")]
    public async Task<IActionResult> SetBatteryPlan(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "battery-plan")] HttpRequest req)
    {
        if (!TryGetHouseId(req, out string houseId))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        try
        {
            BatteryPlanDto? plan = await ReadBodyAsync<BatteryPlanDto>(req);
            if (plan == null)
            {
                return new BadRequestObjectResult(new { error = "Invalid request body" });
            }

            await _storage.SavePlanAsync(houseId, plan);
            await TrySendAsync(houseId, "battery-plan-changed");
            return new OkObjectResult(new { success = true });
        }
        catch (JsonException)
        {
            return new BadRequestObjectResult(new { error = "Invalid JSON format" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error saving the battery plan for house {HouseId}", houseId);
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
        return JsonSerializer.Deserialize<T>(await reader.ReadToEndAsync(), JsonConfiguration.CreateOptions());
    }
}
