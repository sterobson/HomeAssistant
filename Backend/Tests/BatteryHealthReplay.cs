using HomeAssistant.Services.Energy.Health;
using HomeAssistant.Shared.Energy;
using Shouldly;
using System.Globalization;
using System.Text.Json;

namespace HomeAssistant.Tests;

/// <summary>
/// Backfills the battery health rows from the stored history the way the NetDaemon app does for days the recorder no longer
/// holds, and writes them with their summary (2026-12-02). Opt-in: set BATTERY_HEALTH_REPLAY_INPUT to the file written by
/// <c>node tools/ha/battery-health-export.cjs --out file.json</c> and BATTERY_HEALTH_REPLAY_OUTPUT to where the result goes
/// ({days, summary}, the shape of the Functions app's battery-health response, so the page can be run against it).
/// BATTERY_HEALTH_RATED_KWH, _USABLE_KWH and _WARRANTY_KWH are the house's settings (default 20.4, 19.69 and 63600: the
/// owner's, for the first run only; the code reads them per house).
/// </summary>
[TestClass]
[TestCategory("Replay")]
public sealed class BatteryHealthReplay
{
    private static double Setting(string name, double fallback) =>
        double.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : fallback;

    [TestMethod]
    public void BackfillFromStoredHistory()
    {
        string? input = Environment.GetEnvironmentVariable("BATTERY_HEALTH_REPLAY_INPUT");
        string? output = Environment.GetEnvironmentVariable("BATTERY_HEALTH_REPLAY_OUTPUT");
        if (string.IsNullOrEmpty(input) || !File.Exists(input))
        {
            Assert.Inconclusive("Set BATTERY_HEALTH_REPLAY_INPUT to the file written by tools/ha/battery-health-export.cjs");
            return;
        }

        double rated = Setting("BATTERY_HEALTH_RATED_KWH", 20.4);
        double usable = Setting("BATTERY_HEALTH_USABLE_KWH", 19.69);
        double warranty = Setting("BATTERY_HEALTH_WARRANTY_KWH", 63600);
        TimeZoneInfo london = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

        Dictionary<DateOnly, StoredHistoryDay> stored = Load(input);
        DateTime now = DateTime.UtcNow;
        List<BatteryHealthDayDto> rows = [];
        foreach (DateOnly day in stored.Keys.OrderBy(d => d))
        {
            BatteryHealthDayDto? row = BatteryHealthBackfill.ComputeDay(day, stored, london, usable, now);
            if (row != null)
            {
                rows.Add(row);
            }
        }

        BatteryHealthSummaryDto? summary = BatteryHealthSummarizer.Summarize(rows, rated, usable, warranty);
        summary.ShouldNotBeNull();
        Console.WriteLine($"Days {summary.DayCount} ({summary.FirstDay} to {summary.LastDay}), samples {summary.Capacity.SampleCount}");
        Console.WriteLine($"Charged {summary.ChargedTotalKwh} kWh, discharged {summary.DischargedTotalKwh} kWh, cycles {summary.CyclesTotal}");
        Console.WriteLine($"Throughput {summary.ThroughputKwh} kWh since {summary.ThroughputSince}, {summary.WarrantyPercent}% of warranty");
        Console.WriteLine($"Efficiency all time {summary.EfficiencyAllTime?.Percent}% over {summary.EfficiencyAllTime?.Days} days; last 30 {summary.EfficiencyLast30Days?.Percent}%");
        foreach (EfficiencyDto month in summary.EfficiencyByMonth)
        {
            Console.WriteLine($"  {month.From[..7]}: {month.Percent}% (in {month.ChargedKwh}, out {month.DischargedKwh}, SOC {month.SocChangePercent:+0.0;-0.0}%)");
        }

        CapacityEstimateDto capacity = summary.Capacity;
        Console.WriteLine($"Charge side: n={capacity.Charge?.Count} median {capacity.Charge?.Median} (p25 {capacity.Charge?.P25}, p75 {capacity.Charge?.P75}) kWh per 100%");
        Console.WriteLine($"Discharge side: n={capacity.Discharge?.Count} median {capacity.Discharge?.Median} (p25 {capacity.Discharge?.P25}, p75 {capacity.Discharge?.P75}) kWh per 100%");
        Console.WriteLine($"Stored {capacity.StoredKwh?.Median} ({capacity.StoredKwh?.Low} to {capacity.StoredKwh?.High}) kWh = {capacity.PercentOfUsable}% of {summary.UsableCapacityKwh}");
        Console.WriteLine($"Change: known {capacity.Change.Known}, charge {capacity.Change.ChargeChangePercent}% (sig {capacity.Change.ChargeSignificant}), discharge {capacity.Change.DischargeChangePercent}% (sig {capacity.Change.DischargeSignificant}) {capacity.Change.Reason}");
        foreach (CapacityPeriodDto period in capacity.Trend)
        {
            Console.WriteLine($"  {period.Month}: charge n={period.ChargeCount} {period.Charge?.Median}, discharge n={period.DischargeCount} {period.Discharge?.Median}, stored {period.Stored?.Median}");
        }

        if (!string.IsNullOrEmpty(output))
        {
            BatteryHealthResponseDto response = new() { Days = rows, Summary = summary };
            JsonSerializerOptions options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = false };
            File.WriteAllText(output, JsonSerializer.Serialize(response, options));
        }
    }

    private static Dictionary<DateOnly, StoredHistoryDay> Load(string path)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        Dictionary<DateOnly, StoredHistoryDay> days = [];
        foreach (JsonProperty entry in document.RootElement.GetProperty("days").EnumerateObject())
        {
            StoredHistoryDay day = new();
            int hour = 0;
            foreach (JsonElement value in entry.Value.GetProperty("energy").EnumerateArray())
            {
                day.NetKwhByHour[hour++] = value.ValueKind == JsonValueKind.Null ? null : value.GetDouble();
            }

            foreach (JsonElement point in entry.Value.GetProperty("soc").EnumerateArray())
            {
                day.Soc.Add(new SocReading(
                    DateTime.Parse(point[0].GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal),
                    point[1].GetDouble()));
            }

            days[DateOnly.ParseExact(entry.Name, "yyyy-MM-dd", CultureInfo.InvariantCulture)] = day;
        }

        return days;
    }
}
