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
/// The battery prediction made for each local day, kept so the battery page can show it beside what happened on a past
/// day (owner, 2026-12-02). Written by the NetDaemon app (the first snapshot per day wins), read by the web app.
/// </summary>
public class ForecastSnapshotFunctions
{
    /// <summary>A day's snapshot has at most this many hourly points (a 25-hour day), and no more are accepted.</summary>
    private const int MaximumPoints = 25;

    private readonly ILogger<ForecastSnapshotFunctions> _logger;
    private readonly ForecastSnapshotStorageService _storage;

    public ForecastSnapshotFunctions(ILogger<ForecastSnapshotFunctions> logger)
    {
        _logger = logger;
        string connectionString = Environment.GetEnvironmentVariable("ScheduleStorageConnectionString")
            ?? throw new InvalidOperationException("ScheduleStorageConnectionString not configured");
        _storage = new ForecastSnapshotStorageService(connectionString);
    }

    /// <summary>
    /// GET /api/battery-forecast-snapshots?houseId=...&amp;date=yyyy-MM-dd for one day (204 if none was kept), or
    /// &amp;from=yyyy-MM-dd&amp;to=yyyy-MM-dd for a range of at most 62 days: { snapshots: [{ date, madeAt, points }] }.
    /// One day with &amp;sunlight=true also gives the sunlight figures the day was forecast from (never the location).
    /// </summary>
    [Function("GetForecastSnapshots")]
    public async Task<IActionResult> GetForecastSnapshots(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "battery-forecast-snapshots")] HttpRequest req)
    {
        string houseId = req.Query.TryGetValue("houseId", out StringValues value) ? value.ToString() : string.Empty;
        if (string.IsNullOrWhiteSpace(houseId))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        string? date = req.Query.TryGetValue("date", out StringValues dateValue) ? dateValue.ToString() : null;
        string? from = req.Query.TryGetValue("from", out StringValues fromValue) ? fromValue.ToString() : null;
        string? to = req.Query.TryGetValue("to", out StringValues toValue) ? toValue.ToString() : null;

        try
        {
            if (!string.IsNullOrEmpty(date))
            {
                if (!ForecastSnapshotStorageService.IsDate(date))
                {
                    return new BadRequestObjectResult(new { error = "date must be yyyy-MM-dd" });
                }

                bool withSunlight = req.Query.TryGetValue("sunlight", out StringValues sunlightValue)
                    && string.Equals(sunlightValue.ToString(), "true", StringComparison.OrdinalIgnoreCase);
                ForecastSnapshotDto? snapshot = await _storage.GetDayAsync(houseId, date, withSunlight);
                return snapshot == null ? new NoContentResult() : new OkObjectResult(snapshot);
            }

            if (!ForecastSnapshotStorageService.IsDate(from) || !ForecastSnapshotStorageService.IsDate(to))
            {
                return new BadRequestObjectResult(new { error = "Give date=yyyy-MM-dd, or from and to as yyyy-MM-dd" });
            }

            DateOnly fromDay = DateOnly.ParseExact(from!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            DateOnly toDay = DateOnly.ParseExact(to!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (toDay < fromDay || toDay.DayNumber - fromDay.DayNumber >= ForecastSnapshotStorageService.MaximumDaysPerRead)
            {
                return new BadRequestObjectResult(new { error = $"to must not be before from, and at most {ForecastSnapshotStorageService.MaximumDaysPerRead} days later" });
            }

            return new OkObjectResult(new ForecastSnapshotsDto { Snapshots = await _storage.GetAsync(houseId, from!, to!) });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting battery forecast snapshots for house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary>
    /// POST /api/battery-forecast-snapshots?houseId=... with { date, madeAt, points }, from the NetDaemon app. The first
    /// snapshot for a day is kept; a later one is ignored (200 with stored: false), so a restarted app can repeat itself.
    /// </summary>
    [Function("PostForecastSnapshot")]
    public async Task<IActionResult> PostForecastSnapshot(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "battery-forecast-snapshots")] HttpRequest req)
    {
        string houseId = req.Query.TryGetValue("houseId", out StringValues value) ? value.ToString() : string.Empty;
        if (string.IsNullOrWhiteSpace(houseId))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        try
        {
            using StreamReader reader = new(req.Body);
            ForecastSnapshotDto? snapshot = JsonSerializer.Deserialize<ForecastSnapshotDto>(await reader.ReadToEndAsync(), JsonConfiguration.CreateOptions());
            if (snapshot == null || !ForecastSnapshotStorageService.IsDate(snapshot.Date))
            {
                return new BadRequestObjectResult(new { error = "date must be yyyy-MM-dd" });
            }

            if (!DateTimeOffset.TryParse(snapshot.MadeAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _))
            {
                return new BadRequestObjectResult(new { error = "madeAt must be an ISO 8601 date and time" });
            }

            if (snapshot.Points.Count == 0 || snapshot.Points.Count > MaximumPoints)
            {
                return new BadRequestObjectResult(new { error = $"points must hold 1 to {MaximumPoints} hours" });
            }

            bool stored = await _storage.SaveIfAbsentAsync(houseId, snapshot);
            return new OkObjectResult(new { success = true, stored });
        }
        catch (JsonException)
        {
            return new BadRequestObjectResult(new { error = "Invalid JSON format" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error saving the battery forecast snapshot for house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }
}
