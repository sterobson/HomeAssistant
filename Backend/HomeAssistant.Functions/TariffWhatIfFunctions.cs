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
/// The battery page's "Tariff what-if" (owner, 2026-12-02). Like <see cref="BatteryScenarioFunctions"/> this app stores nothing: it checks
/// the request, relays it to the NetDaemon app over SignalR (<c>tariff-whatif-request</c>), and relays each answer back to the page
/// (<c>tariff-whatif-result</c>). The page matches answers to its request by <c>requestId</c>. The house ID is the only credential, as
/// everywhere here; a what-if changes nothing, it only asks for a calculation (the NetDaemon app reads Octopus's public rates for it).
/// </summary>
public class TariffWhatIfFunctions
{
    private readonly ILogger<TariffWhatIfFunctions> _logger;
    private readonly SignalRService _signalRService;

    public TariffWhatIfFunctions(ILogger<TariffWhatIfFunctions> logger, SignalRService signalRService)
    {
        _logger = logger;
        _signalRService = signalRService;
    }

    /// <summary>
    /// POST /api/tariff-whatif?houseId=... with { month, region?, export }: from the page. Returns { requestId } at once; the answers come
    /// over SignalR as <c>tariff-whatif-result</c>.
    /// </summary>
    [Function("RequestTariffWhatIf")]
    public async Task<IActionResult> RequestTariffWhatIf(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "tariff-whatif")] HttpRequest req)
    {
        if (!TryGetHouseId(req, out string houseId))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        TariffWhatIfRequestDto? request = await ReadBodyAsync<TariffWhatIfRequestDto>(req);
        if (request == null || !request.IsValid())
        {
            return new BadRequestObjectResult(new { error = "Expected month as yyyy-MM, an optional region letter A-P, and export outgoing or fixed" });
        }

        string requestId = Guid.NewGuid().ToString("N");
        try
        {
            await _signalRService.SendMessageToGroupAsync($"house-{houseId}", "tariff-whatif-request", new
            {
                requestId,
                month = request.Month,
                region = request.Region,
                export = request.Export
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to relay a tariff what-if request to house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }

        return new OkObjectResult(new { requestId });
    }

    /// <summary>POST /api/tariff-whatif/result?houseId=...: from the NetDaemon app, relayed to the page and not stored.</summary>
    [Function("PostTariffWhatIfResult")]
    public async Task<IActionResult> PostTariffWhatIfResult(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "tariff-whatif/result")] HttpRequest req)
    {
        if (!TryGetHouseId(req, out string houseId))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        TariffWhatIfResultDto? result = await ReadBodyAsync<TariffWhatIfResultDto>(req);
        if (result == null || string.IsNullOrEmpty(result.RequestId) || result.Tariffs.Count > 20)
        {
            return new BadRequestObjectResult(new { error = "Expected a requestId and up to 20 tariffs" });
        }

        try
        {
            // The result goes out as the app wrote it, in camelCase: the page reads those exact names, and the DTO's own
            // property names would depend on the SignalR serialiser's settings.
            JsonSerializerOptions options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never };
            JsonElement payload = JsonSerializer.SerializeToElement(result, options);
            await _signalRService.SendMessageToGroupAsync($"house-{houseId}", "tariff-whatif-result", payload);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to relay a tariff what-if result to house {HouseId}", houseId);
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
