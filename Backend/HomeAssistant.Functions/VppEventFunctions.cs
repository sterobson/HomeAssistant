using HomeAssistant.Functions.Services;
using HomeAssistant.Shared.Energy;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using System.Globalization;
using System.Text.Json;

namespace HomeAssistant.Functions;

/// <summary>
/// Axle Energy VPP grid events (owner, 2026-12-01). The NetDaemon app polls Axle and posts every event it sees here;
/// the battery page reads them to draw them on its chart, and the app reads them back to price past hours.
/// </summary>
public class VppEventFunctions
{
    /// <summary>The longest window the GET returns.</summary>
    private static readonly TimeSpan MaxWindow = TimeSpan.FromDays(400);

    private readonly ILogger<VppEventFunctions> _logger;
    private readonly VppEventStorageService _storageService;
    private readonly SignalRService _signalRService;

    public VppEventFunctions(ILogger<VppEventFunctions> logger, SignalRService signalRService)
    {
        _logger = logger;
        _signalRService = signalRService;

        string connectionString = Environment.GetEnvironmentVariable("ScheduleStorageConnectionString")
            ?? throw new InvalidOperationException("ScheduleStorageConnectionString not configured");

        _storageService = new VppEventStorageService(connectionString, logger);
    }

    /// <summary>GET /api/vpp-events?houseId=...&amp;from=ISO&amp;to=ISO (default: 31 days ago to 2 days ahead).</summary>
    [Function("GetVppEvents")]
    public async Task<IActionResult> GetVppEvents(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "vpp-events")] HttpRequest req)
    {
        if (!req.Query.TryGetValue("houseId", out StringValues houseIdStr) || string.IsNullOrWhiteSpace(houseIdStr))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset from = now.AddDays(-31);
        DateTimeOffset to = now.AddDays(2);
        if (req.Query.TryGetValue("from", out StringValues fromStr) && !string.IsNullOrWhiteSpace(fromStr) && !TryParse(fromStr!, out from))
        {
            return new BadRequestObjectResult(new { error = "from must be an ISO 8601 date and time" });
        }

        if (req.Query.TryGetValue("to", out StringValues toStr) && !string.IsNullOrWhiteSpace(toStr) && !TryParse(toStr!, out to))
        {
            return new BadRequestObjectResult(new { error = "to must be an ISO 8601 date and time" });
        }

        if (to <= from || to - from > MaxWindow)
        {
            return new BadRequestObjectResult(new { error = "to must be after from, and at most 400 days later" });
        }

        string houseId = houseIdStr.ToString();
        try
        {
            List<VppEventDto> events = await _storageService.GetAsync(houseId, from, to);
            return new OkObjectResult(new VppEventsDto { Events = events });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting VPP events for house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary>POST /api/vpp-events?houseId=... with { events: [...] }, from the NetDaemon app.</summary>
    [Function("PostVppEvents")]
    public async Task<IActionResult> PostVppEvents(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "vpp-events")] HttpRequest req)
    {
        if (!req.Query.TryGetValue("houseId", out StringValues houseIdStr) || string.IsNullOrWhiteSpace(houseIdStr))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        string houseId = houseIdStr.ToString();
        try
        {
            using StreamReader reader = new(req.Body);
            string body = await reader.ReadToEndAsync();
            VppEventsDto? request = JsonSerializer.Deserialize<VppEventsDto>(body, JsonConfiguration.CreateOptions());
            if (request == null)
            {
                return new BadRequestObjectResult(new { error = "Invalid request body" });
            }

            int changed = await _storageService.SaveAsync(houseId, request.Events);
            if (changed > 0)
            {
                try
                {
                    await _signalRService.SendMessageToGroupAsync($"house-{houseId}", "vpp-events-changed", new { });
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to send vpp-events-changed to house {HouseId}", houseId);
                }
            }

            return new OkObjectResult(new { success = true, changed });
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Error parsing VPP events for house {HouseId}", houseId);
            return new BadRequestObjectResult(new { error = "Invalid JSON format" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error saving VPP events for house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    private static bool TryParse(string value, out DateTimeOffset instant) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out instant);
}
