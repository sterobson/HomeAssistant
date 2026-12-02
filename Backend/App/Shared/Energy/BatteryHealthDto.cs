using System.Collections.Generic;

namespace HomeAssistant.Shared.Energy;

// Battery health tracking (2026-12-02). One row per local day, made by the NetDaemon app and stored in the Functions
// app's `batteryhealthdays` table; the summary is worked out from the rows when the page asks (BatteryHealthSummarizer).
// This file and BatteryHealthSummarizer.cs are linked into the Functions project, so keep them free of app-only types.

/// <summary>
/// One clean, large change of the battery's charge level, with the energy that moved across it. The energy per 1% of
/// charge is the raw material of the capacity estimate. Charge and discharge are never mixed: the same battery reads
/// about 21 kWh per 100% charging and about 18 kWh discharging (the BMS's percentage is not the same function of stored
/// energy in both directions, and the inverter and cells lose energy each way).
/// </summary>
public class CapacitySampleDto
{
    /// <summary>"charge" or "discharge".</summary>
    public string Direction { get; set; } = "charge";

    /// <summary>ISO 8601 UTC, the start of the first hour of the swing.</summary>
    public string Start { get; set; } = string.Empty;

    /// <summary>ISO 8601 UTC, the end of the last hour. The swing belongs to the local day this falls in.</summary>
    public string End { get; set; } = string.Empty;

    /// <summary>State of charge at the start and at the end, percent, interpolated at the hour boundaries.</summary>
    public double SocFrom { get; set; }
    public double SocTo { get; set; }

    /// <summary>Energy that moved at the battery during the swing, kWh, always positive.</summary>
    public double Kwh { get; set; }

    /// <summary>Whole hours the swing spans.</summary>
    public int Hours { get; set; }

    /// <summary>Energy per 100% of charge: <see cref="Kwh"/> ÷ |<see cref="SocTo"/> − <see cref="SocFrom"/>| × 100.</summary>
    public double KwhPer100 { get; set; }
}

/// <summary>One local day of battery figures.</summary>
public class BatteryHealthDayDto
{
    /// <summary>The local date, yyyy-MM-dd.</summary>
    public string Date { get; set; } = string.Empty;

    /// <summary>Energy into and out of the battery that day, kWh, measured at the battery terminals.</summary>
    public double ChargedKwh { get; set; }
    public double DischargedKwh { get; set; }

    /// <summary>Full-cycle equivalents: <see cref="DischargedKwh"/> ÷ <see cref="CapacityKwh"/>.</summary>
    public double FullCycles { get; set; }

    /// <summary>The usable capacity the cycles were divided by, kWh (the house's own setting, so it differs per house).</summary>
    public double CapacityKwh { get; set; }

    /// <summary>State of charge at the start and the end of the local day, percent. Null when it could not be read.</summary>
    public double? SocStartPercent { get; set; }
    public double? SocEndPercent { get; set; }

    /// <summary>
    /// Where the energy came from: "recorder" (Home Assistant's own readings, every 15 seconds, charge and discharge
    /// separated exactly) or "history" (the Functions app's stored hourly figures, which are net per hour: energy that
    /// went in and out inside one hour cancels, so charged, discharged, cycles and efficiency read slightly low).
    /// </summary>
    public string Source { get; set; } = "recorder";

    /// <summary>The inverter's own lifetime counters at the end of the day, kWh, when the house has them. Null otherwise.</summary>
    public double? LifetimeChargedKwh { get; set; }
    public double? LifetimeDischargedKwh { get; set; }

    /// <summary>The inverter or BMS's own state-of-health reading at the end of the day, percent, when it has one.</summary>
    public double? InverterStateOfHealthPercent { get; set; }

    /// <summary>The clean, large charge swings that ended this day.</summary>
    public List<CapacitySampleDto> Samples { get; set; } = [];

    /// <summary>ISO 8601 UTC, when the row was worked out.</summary>
    public string MadeAt { get; set; } = string.Empty;
}

/// <summary>What the battery page asks for: the daily rows and the summary worked out from them.</summary>
public class BatteryHealthResponseDto
{
    public List<BatteryHealthDayDto> Days { get; set; } = [];
    public BatteryHealthSummaryDto? Summary { get; set; }
}

/// <summary>Round-trip efficiency over a window of days.</summary>
public class EfficiencyDto
{
    /// <summary>(energy out + change in stored energy) ÷ energy in, percent.</summary>
    public double Percent { get; set; }
    public double ChargedKwh { get; set; }
    public double DischargedKwh { get; set; }

    /// <summary>The change in the state of charge over the window, percentage points, and what it is worth in kWh (the correction).</summary>
    public double SocChangePercent { get; set; }
    public double StoredChangeKwh { get; set; }

    public int Days { get; set; }

    /// <summary>Days in the window whose energy comes from the hourly history, which reads slightly low.</summary>
    public int ApproximateDays { get; set; }

    public string From { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;
}

/// <summary>A middle value with the range the middle half of the samples spans.</summary>
public class SpreadDto
{
    public double Median { get; set; }

    /// <summary>The 25th and 75th percentiles (the "middle half").</summary>
    public double Low { get; set; }
    public double High { get; set; }
}

/// <summary>The samples of one direction, over all time.</summary>
public class DirectionStatsDto
{
    public int Count { get; set; }
    public double Median { get; set; }
    public double P10 { get; set; }
    public double P25 { get; set; }
    public double P75 { get; set; }
    public double P90 { get; set; }
    public double Min { get; set; }
    public double Max { get; set; }
}

/// <summary>The capacity samples of one calendar month, for the trend chart.</summary>
public class CapacityPeriodDto
{
    /// <summary>yyyy-MM.</summary>
    public string Month { get; set; } = string.Empty;

    public int ChargeCount { get; set; }
    public int DischargeCount { get; set; }

    /// <summary>kWh per 100% charge for each direction, null with fewer than <see cref="BatteryHealthSummarizer.MinimumSamplesPerPeriod"/> samples.</summary>
    public SpreadDto? Charge { get; set; }
    public SpreadDto? Discharge { get; set; }

    /// <summary>The stored-energy estimate from both directions, null unless both have enough samples.</summary>
    public SpreadDto? Stored { get; set; }
}

/// <summary>How the estimate has moved between the first and the last stretch of samples.</summary>
public class CapacityChangeDto
{
    /// <summary>False until there are at least <see cref="BatteryHealthSummarizer.MinimumTrendDays"/> days between the first and last samples and enough in each stretch.</summary>
    public bool Known { get; set; }

    /// <summary>Why it is not known, for the page. Null when it is.</summary>
    public string? Reason { get; set; }

    public string EarlyFrom { get; set; } = string.Empty;
    public string EarlyTo { get; set; } = string.Empty;
    public string LateFrom { get; set; } = string.Empty;
    public string LateTo { get; set; } = string.Empty;

    /// <summary>Change in the median kWh per 100% from the early stretch to the late one, percent (negative is a loss). Null when not known.</summary>
    public double? ChargeChangePercent { get; set; }
    public double? DischargeChangePercent { get; set; }

    /// <summary>Whether each change is bigger than the noise in the two medians (twice their combined standard error).</summary>
    public bool ChargeSignificant { get; set; }
    public bool DischargeSignificant { get; set; }
}

/// <summary>The capacity estimate.</summary>
public class CapacityEstimateDto
{
    public int SampleCount { get; set; }

    /// <summary>Energy per 100% of charge, charging and discharging, all samples to date. Null with no samples of that kind.</summary>
    public DirectionStatsDto? Charge { get; set; }
    public DirectionStatsDto? Discharge { get; set; }

    /// <summary>
    /// The energy the cells hold between 0% and 100%, assuming charging and discharging lose the same share: the
    /// geometric mean of the two medians. The spread is the same mean of the two middle halves. Null unless both directions
    /// have enough samples. It is an assumption, not a measurement, and the page says so.
    /// </summary>
    public SpreadDto? StoredKwh { get; set; }

    /// <summary>The stored estimate as a share of the usable capacity in the house's settings, percent.</summary>
    public double? PercentOfUsable { get; set; }

    public List<CapacityPeriodDto> Trend { get; set; } = [];
    public CapacityChangeDto Change { get; set; } = new();
}

/// <summary>Everything the "Battery health" section shows.</summary>
public class BatteryHealthSummaryDto
{
    public string FirstDay { get; set; } = string.Empty;
    public string LastDay { get; set; } = string.Empty;
    public int DayCount { get; set; }

    /// <summary>Days whose energy is from Home Assistant's own readings and days from the stored hourly history.</summary>
    public int RecorderDays { get; set; }
    public int HistoryDays { get; set; }

    /// <summary>The house's nominal capacity from its battery settings, kWh. Null when not set.</summary>
    public double? RatedCapacityKwh { get; set; }

    /// <summary>The usable capacity used for cycles and as the baseline: the usable figure when the house set one, else the nominal.</summary>
    public double? UsableCapacityKwh { get; set; }

    /// <summary>True when <see cref="UsableCapacityKwh"/> is a figure the owner entered, false when it is the nominal capacity.</summary>
    public bool UsableCapacityEntered { get; set; }

    public double ChargedTotalKwh { get; set; }
    public double DischargedTotalKwh { get; set; }

    /// <summary>Full-cycle equivalents to date.</summary>
    public double CyclesTotal { get; set; }

    /// <summary>Energy discharged to date, kWh: the inverter's lifetime counter when the house has one, else the sum of the stored days.</summary>
    public double ThroughputKwh { get; set; }

    /// <summary>"inverter-counter" or "stored-history".</summary>
    public string ThroughputSource { get; set; } = "stored-history";

    /// <summary>The first day counted, when the throughput is the sum of stored days (the battery is older than that). Null for the inverter's counter.</summary>
    public string? ThroughputSince { get; set; }

    /// <summary>The warranty's throughput limit, kWh, from the house's settings. Null when not set, and the page then shows no bar.</summary>
    public double? WarrantyThroughputKwh { get; set; }
    public double? WarrantyPercent { get; set; }

    public EfficiencyDto? EfficiencyLast30Days { get; set; }
    public EfficiencyDto? EfficiencyAllTime { get; set; }

    /// <summary>Efficiency for each calendar month with at least 10 days, oldest first. The month is in <see cref="EfficiencyDto.From"/>.</summary>
    public List<EfficiencyDto> EfficiencyByMonth { get; set; } = [];

    public CapacityEstimateDto Capacity { get; set; } = new();

    /// <summary>The inverter's own state of health from the latest day that had one, percent. Null when it has none.</summary>
    public double? InverterStateOfHealthPercent { get; set; }
    public string? InverterStateOfHealthDate { get; set; }
}
