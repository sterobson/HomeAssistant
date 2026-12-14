using System.Collections.Generic;

namespace HomeAssistant.Shared.Energy;

public class BatteryZoneRulesDto
{
    public List<BatteryZoneRuleDto> Rules { get; set; } = [];

    /// <summary>
    /// What the battery does at times no zone covers: "auto" or "selfUse". Null (never saved, or saved by an older page
    /// or Functions app that does not know it) means "auto" (owner, 2026-12-02).
    /// </summary>
    public string? DefaultBehaviour { get; set; }

    /// <summary>The least charge Auto keeps in the gaps, 0 to 100. Null means 20.</summary>
    public int? DefaultAutoMinPercent { get; set; }

    /// <summary>The charge below which Auto imports to charge the battery in the gaps, 0 to 100 (0 is off). Null means 15.</summary>
    public int? DefaultAutoNeverBelowPercent { get; set; }

    /// <summary>"Aim no higher than" for Auto in the gaps, 0 to 100. Null means 100 (no limit).</summary>
    public int? DefaultAutoMaxPercent { get; set; }
}

public class BatteryZoneRuleDto
{
    public string Id { get; set; } = string.Empty;
    public TimeDefinitionDto StartTime { get; set; } = new();
    public TimeDefinitionDto EndTime { get; set; } = new();
    public string Action { get; set; } = string.Empty;
    public int TargetPercent { get; set; }

    /// <summary>Auto zones only: the charge below which the battery is charged from the grid, 0 to 100 (0 is off). Null means 15.</summary>
    public int? NeverBelowPercent { get; set; }

    /// <summary>Auto zones only: "Aim no higher than", 0 to 100. Null means 100 (no limit); at or under the target it is no limit either.</summary>
    public int? MaxPercent { get; set; }
    public string? RateMode { get; set; }
}

public class TimeDefinitionDto
{
    public string Type { get; set; } = string.Empty;
    public int? FixedTimeMinutes { get; set; }
    public string? PriceType { get; set; }
    public string? ExtremaType { get; set; }
    public string? RegionType { get; set; }
    public string? ThresholdType { get; set; }
    public double? ThresholdValue { get; set; }
}
