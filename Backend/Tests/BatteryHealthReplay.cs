using HomeAssistant.Services;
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

    /// <summary>
    /// Opt-in (BATTERY_HEALTH_REPLAY_INPUT and BATTERY_HEALTH_RECORDER_INPUT, the second written by
    /// <c>battery-health-export.cjs --recorder-out</c>): works each of the last complete days out twice, from the recorder's own readings
    /// exactly as the app does for recent days, and from the stored hourly history as it does for older ones, and prints them side
    /// by side. The two should agree on the swings picked (the rows from the recorder have the exact energy, so their totals run
    /// higher by what the hourly netting hides).
    /// </summary>
    [TestMethod]
    public void RecorderPathAgainstStoredHistory()
    {
        string? input = Environment.GetEnvironmentVariable("BATTERY_HEALTH_REPLAY_INPUT");
        string? recorderInput = Environment.GetEnvironmentVariable("BATTERY_HEALTH_RECORDER_INPUT");
        if (string.IsNullOrEmpty(input) || string.IsNullOrEmpty(recorderInput) || !File.Exists(input) || !File.Exists(recorderInput))
        {
            Assert.Inconclusive("Set BATTERY_HEALTH_REPLAY_INPUT and BATTERY_HEALTH_RECORDER_INPUT to compare the recorder path with the stored history");
            return;
        }

        TimeZoneInfo london = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");
        Dictionary<DateOnly, StoredHistoryDay> stored = Load(input);
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(recorderInput));
        DateTime recorderFrom = DateTime.Parse(document.RootElement.GetProperty("from").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
        DateTime recorderTo = DateTime.Parse(document.RootElement.GetProperty("to").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
        List<NumericHistoryEntry> power = [.. document.RootElement.GetProperty("power").EnumerateArray().Select(p => new NumericHistoryEntry
        {
            LastChanged = DateTime.Parse(p[0].GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal),
            State = p[1].GetDouble()
        })];
        List<SocReading> soc = [.. document.RootElement.GetProperty("soc").EnumerateArray().Select(p =>
            new SocReading(DateTime.Parse(p[0].GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal), p[1].GetDouble()))];

        int compared = 0;
        double exactCharged = 0, netCharged = 0, exactDischarged = 0, netDischarged = 0;
        List<double> exactPer100 = [], netPer100 = [];
        foreach (DateOnly day in stored.Keys.OrderBy(d => d))
        {
            (DateTime dayStart, DateTime dayEnd) = BatteryHealthCalculator.LocalDayBoundsUtc(day, london);
            DateTime to = dayEnd + BatteryHealthCalculator.LookAhead;
            if (dayStart - BatteryHealthCalculator.LookBack < recorderFrom || to > recorderTo)
            {
                continue;
            }

            List<HourlyBatteryEnergy> hours = BatteryHealthCalculator.HourlyFromPower(power, dayStart - BatteryHealthCalculator.LookBack, to);
            BatteryHealthDayDto exact = BatteryHealthCalculator.ComputeDay(day, london, hours, soc, 19.69, "recorder", DateTime.UtcNow);
            BatteryHealthDayDto? netted = BatteryHealthBackfill.ComputeDay(day, stored, london, 19.69, DateTime.UtcNow);
            if (netted == null)
            {
                continue;
            }

            compared++;
            exactCharged += exact.ChargedKwh;
            netCharged += netted.ChargedKwh;
            exactDischarged += exact.DischargedKwh;
            netDischarged += netted.DischargedKwh;
            exactPer100.AddRange(exact.Samples.Select(s => s.KwhPer100));
            netPer100.AddRange(netted.Samples.Select(s => s.KwhPer100));
            Console.WriteLine($"{exact.Date}: charged {exact.ChargedKwh:F1} exact / {netted.ChargedKwh:F1} netted, discharged {exact.DischargedKwh:F1} / {netted.DischargedKwh:F1}, "
                + $"SOC {exact.SocStartPercent}-{exact.SocEndPercent} / {netted.SocStartPercent}-{netted.SocEndPercent}, "
                + $"samples exact [{string.Join(", ", exact.Samples.Select(s => $"{s.Direction[0]} {s.SocFrom:F0}-{s.SocTo:F0} {s.KwhPer100:F1}"))}] "
                + $"netted [{string.Join(", ", netted.Samples.Select(s => $"{s.Direction[0]} {s.SocFrom:F0}-{s.SocTo:F0} {s.KwhPer100:F1}"))}]");
        }

        Console.WriteLine($"{compared} days: charged exact {exactCharged:F1} vs netted {netCharged:F1} ({(1 - netCharged / exactCharged) * 100:F1}% hidden), "
            + $"discharged {exactDischarged:F1} vs {netDischarged:F1} ({(1 - netDischarged / exactDischarged) * 100:F1}% hidden); "
            + $"swings picked {exactPer100.Count} exact vs {netPer100.Count} netted");
        compared.ShouldBeGreaterThan(0);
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
