using HomeAssistant.Functions.Models;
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
/// Battery health (2026-12-02): the daily rows the NetDaemon app works out, and the summary the battery page shows, made
/// from them with the house's own battery settings when asked (so a change of the usable capacity or the warranty limit
/// shows at once). Read-only for the page; written by the app.
/// </summary>
public class BatteryHealthFunctions
{
    /// <summary>The most capacity samples one day may carry (a day has a handful; this stops nonsense).</summary>
    private const int MaximumSamplesPerDay = 24;

    private readonly ILogger<BatteryHealthFunctions> _logger;
    private readonly BatteryHealthStorageService _storage;
    private readonly DeviceSettingsStorageService _settings;

    public BatteryHealthFunctions(ILogger<BatteryHealthFunctions> logger)
    {
        _logger = logger;
        string connectionString = Environment.GetEnvironmentVariable("ScheduleStorageConnectionString")
            ?? throw new InvalidOperationException("ScheduleStorageConnectionString not configured");
        _storage = new BatteryHealthStorageService(connectionString);
        _settings = new DeviceSettingsStorageService(connectionString);
    }

    /// <summary>
    /// GET /api/battery-health?houseId=... gives { days, summary }. <c>&amp;index=true</c> leaves each day's capacity samples
    /// out (the app asks for this to see which days it already has), <c>&amp;summary=false</c> leaves the summary out.
    /// </summary>
    [Function("GetBatteryHealth")]
    public async Task<IActionResult> GetBatteryHealth(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "battery-health")] HttpRequest req)
    {
        string houseId = req.Query.TryGetValue("houseId", out StringValues value) ? value.ToString() : string.Empty;
        if (string.IsNullOrWhiteSpace(houseId))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        bool indexOnly = req.Query.TryGetValue("index", out StringValues index) && index == "true";
        bool withSummary = !(req.Query.TryGetValue("summary", out StringValues summary) && summary == "false");

        try
        {
            List<BatteryHealthDayDto> days = await _storage.GetAllAsync(houseId, indexOnly);
            BatteryHealthResponseDto response = new() { Days = days };
            if (withSummary)
            {
                // Read per house: nothing here knows the size of any particular battery
                BatterySettingsDto? battery = (await _settings.GetSettingsAsync(houseId))?.Battery;
                response.Summary = BatteryHealthSummarizer.Summarize(
                    days, battery?.BatteryCapacityKwh, battery?.BatteryUsableCapacityKwh, battery?.BatteryWarrantyThroughputKwh);
            }

            return new OkObjectResult(response);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting battery health for house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary>
    /// POST /api/battery-health?houseId=... with one day's row, from the NetDaemon app. Replaces the day if it is already held
    /// (the recorder's exact figures replace ones made from stored history).
    /// </summary>
    [Function("PostBatteryHealthDay")]
    public async Task<IActionResult> PostBatteryHealthDay(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "battery-health")] HttpRequest req)
    {
        string houseId = req.Query.TryGetValue("houseId", out StringValues value) ? value.ToString() : string.Empty;
        if (string.IsNullOrWhiteSpace(houseId))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        try
        {
            using StreamReader reader = new(req.Body);
            BatteryHealthDayDto? day = JsonSerializer.Deserialize<BatteryHealthDayDto>(await reader.ReadToEndAsync(), JsonConfiguration.CreateOptions());
            string? problem = day == null ? "Invalid request body" : Validate(day);
            if (problem != null)
            {
                return new BadRequestObjectResult(new { error = problem });
            }

            await _storage.UpsertAsync(houseId, day!);
            return new OkObjectResult(new { success = true });
        }
        catch (JsonException)
        {
            return new BadRequestObjectResult(new { error = "Invalid JSON format" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error saving the battery health day for house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary>What is wrong with a posted day, or null. Public for the sake of being checked.</summary>
    internal static string? Validate(BatteryHealthDayDto day)
    {
        if (!BatteryHealthStorageService.IsDate(day.Date))
        {
            return "date must be yyyy-MM-dd";
        }

        if (day.Source != "recorder" && day.Source != "history")
        {
            return "source must be recorder or history";
        }

        if (!IsEnergy(day.ChargedKwh) || !IsEnergy(day.DischargedKwh) || !IsEnergy(day.CapacityKwh) || day.FullCycles < 0 || day.FullCycles > 50)
        {
            return "charged, discharged, capacity and cycles must be sensible and not negative";
        }

        if (!IsPercent(day.SocStartPercent) || !IsPercent(day.SocEndPercent) || !IsPercent(day.InverterStateOfHealthPercent))
        {
            return "percentages must be between 0 and 100";
        }

        if (day.Samples.Count > MaximumSamplesPerDay)
        {
            return $"samples must hold at most {MaximumSamplesPerDay} swings";
        }

        foreach (CapacitySampleDto sample in day.Samples)
        {
            if ((sample.Direction != "charge" && sample.Direction != "discharge") || sample.Kwh <= 0 || sample.KwhPer100 <= 0 || sample.KwhPer100 > 1000
                || !IsPercent(sample.SocFrom) || !IsPercent(sample.SocTo)
                || !DateTimeOffset.TryParse(sample.Start, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _)
                || !DateTimeOffset.TryParse(sample.End, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _))
            {
                return "a sample is not valid";
            }
        }

        return DateTimeOffset.TryParse(day.MadeAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _) ? null : "madeAt must be an ISO 8601 date and time";
    }

    // A day cannot move more than a few hundred kWh through a home battery
    private static bool IsEnergy(double value) => value is >= 0 and <= 2000 && !double.IsNaN(value);

    private static bool IsPercent(double? value) => value == null || value is >= 0 and <= 100;
}
