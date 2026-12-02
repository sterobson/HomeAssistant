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
    /// POST /api/tariff-whatif?houseId=... with { month, region?, export, tariffs? }: from the page. Returns { requestId } at once; the answers come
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
            return new BadRequestObjectResult(new { error = "Expected month as yyyy-MM, an optional region letter A-P, export outgoing or fixed, and optionally tariffs: a list of " + string.Join(", ", TariffWhatIfRequestDto.KnownTariffIds) });
        }

        string requestId = Guid.NewGuid().ToString("N");
        try
        {
            await _signalRService.SendMessageToGroupAsync($"house-{houseId}", "tariff-whatif-request", new
            {
                requestId,
                month = request.Month,
                region = request.Region,
                export = request.Export,
                // Written out by hand like the rest: a field left off here is dropped without any error.
                tariffs = request.Tariffs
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
            // Written out by hand, as every other relay here does: the page reads these exact camelCase names, and a DTO (or a JsonElement,
            // which the SignalR serialiser may not write as JSON at all) would go out as whatever that serialiser makes of it. Found by
            // running the page against the local SignalR emulator on 2026-12-02: with a JsonElement nothing reached the page.
            await _signalRService.SendMessageToGroupAsync($"house-{houseId}", "tariff-whatif-result", Project(result));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to relay a tariff what-if result to house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }

        return new OkObjectResult(new { success = true });
    }

    private static object? Cost(TariffCostDto? c) => c == null ? null : new
    {
        importPence = c.ImportPence,
        exportPence = c.ExportPence,
        standingPence = c.StandingPence,
        carPence = c.CarPence,
        chargeAdjustmentPence = c.ChargeAdjustmentPence,
        totalPence = c.TotalPence,
        importKwh = c.ImportKwh,
        exportKwh = c.ExportKwh,
        clippedKwh = c.ClippedKwh,
        startChargePercent = c.StartChargePercent,
        endChargePercent = c.EndChargePercent
    };

    private static object Days(List<TariffDayDto> days) => days.Select(d => new { date = d.Date, repricedPence = d.RepricedPence, plannedPence = d.PlannedPence }).ToList();

    /// <summary>The result as the page reads it, every name written out.</summary>
    internal static object Project(TariffWhatIfResultDto r) => new
    {
        requestId = r.RequestId,
        ok = r.Ok,
        error = r.Error,
        retry = r.Retry,
        final = r.Final,
        generatedAt = r.GeneratedAt,
        month = r.Month,
        region = r.Region,
        regionName = r.RegionName,
        regionSource = r.RegionSource,
        currentTariffCode = r.CurrentTariffCode,
        currentId = r.CurrentId,
        planningSeconds = r.PlanningSeconds,
        notes = r.Notes,
        data = r.Data == null ? null : new
        {
            daysInMonth = r.Data.DaysInMonth,
            daysComplete = r.Data.DaysComplete,
            daysPartial = r.Data.DaysPartial,
            daysEmpty = r.Data.DaysEmpty,
            expectedHours = r.Data.ExpectedHours,
            coveredHours = r.Data.CoveredHours,
            missingHours = r.Data.MissingHours,
            missingDays = r.Data.MissingDays.Select(d => new { date = d.Date, missingHours = d.MissingHours }).ToList(),
            carHours = r.Data.CarHours,
            carKwh = r.Data.CarKwh
        },
        actual = r.Actual == null ? null : new { cost = Cost(r.Actual.Cost), standingFrom = r.Actual.StandingFrom, days = Days(r.Actual.Days) },
        tariffs = r.Tariffs.Select(t => new
        {
            id = t.Id,
            name = t.Name,
            importProduct = t.ImportProduct,
            exportProduct = t.ExportProduct,
            exportName = t.ExportName,
            current = t.Current,
            available = t.Available,
            reason = t.Reason,
            rules = t.Rules,
            cheapestImportPence = t.CheapestImportPence,
            dearestImportPence = t.DearestImportPence,
            standingPencePerDay = t.StandingPencePerDay,
            repriced = Cost(t.Repriced),
            planned = Cost(t.Planned),
            plannedReason = t.PlannedReason,
            days = Days(t.Days)
        }).ToList()
    };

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
