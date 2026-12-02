using System.Collections.Generic;

namespace HomeAssistant.Services.Energy;

public class BatteryZoneRules
{
    public List<BatteryZoneRule> Rules { get; set; } = [];
}

public class BatteryZoneRule
{
    public string Id { get; set; } = string.Empty;
    public TimeDefinition StartTime { get; set; } = new();
    public TimeDefinition EndTime { get; set; } = new();
    public BatteryZoneAction Action { get; set; } = BatteryZoneAction.Import;
    public int TargetPercent { get; set; }
    public bool GraduatedTarget { get; set; }
}

public enum BatteryZoneAction
{
    Import,
    Export,

    /// <summary>
    /// The battery is planned by <see cref="Auto.AutoPlanner"/> inside this zone (owner, 2026-12-01); the zone's
    /// target is the least charge it keeps. A manual zone overlapping it wins.
    /// </summary>
    Auto
}

public class TimeDefinition
{
    public TimeDefinitionType Type { get; set; } = TimeDefinitionType.FixedTime;
    public int? FixedTimeMinutes { get; set; }
    public string? PriceType { get; set; }
    public string? ExtremaType { get; set; }
    public string? RegionType { get; set; }
    public string? ThresholdType { get; set; }
    public double? ThresholdValue { get; set; }
}

public enum TimeDefinitionType
{
    FixedTime,
    StartOfCheapImport,
    EndOfCheapImport,
    StartOfExpensiveImport,
    EndOfExpensiveImport,
    StartOfCheapExport,
    EndOfCheapExport,
    StartOfExpensiveExport,
    EndOfExpensiveExport,
    ExportExceedsImport,
    ImportExceedsExport
}
