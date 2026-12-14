namespace HomeAssistant.Functions.Models;

public class BatteryZoneRulesDto
{
    public List<BatteryZoneRuleDto> Rules { get; set; } = [];

    // What the battery does at times no zone covers ("auto" or "selfUse"), and the least charge Auto keeps there. Null
    // means not chosen: the app reads that as Auto at 20%. Keep in step with Backend/App/Shared/Energy/BatteryZoneRuleDto.cs:
    // this copy must know the fields, or a save drops them.
    public string? DefaultBehaviour { get; set; }
    public int? DefaultAutoMinPercent { get; set; }
    public int? DefaultAutoNeverBelowPercent { get; set; }
    public int? DefaultAutoMaxPercent { get; set; }
}

public class BatteryZoneRuleDto
{
    public string Id { get; set; } = string.Empty;
    public TimeDefinitionDto StartTime { get; set; } = new();
    public TimeDefinitionDto EndTime { get; set; } = new();
    public string Action { get; set; } = string.Empty;
    public int TargetPercent { get; set; }
    public int? NeverBelowPercent { get; set; }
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
