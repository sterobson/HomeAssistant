using System.Collections.Generic;

namespace HomeAssistant.Services.Energy;

public class BatteryZoneRules
{
    /// <summary>The least charge Auto keeps in the gaps when the owner has not chosen one (the Auto zone editor's default).</summary>
    public const int DefaultAutoMinPercentFallback = 20;

    /// <summary>
    /// The charge below which an Auto zone imports to charge the battery whatever the plan says (owner, 2026-12-04: "Never below %").
    /// </summary>
    public const int DefaultAutoNeverBelowPercentFallback = 15;

    /// <summary>
    /// "Aim no higher than" (owner, 2026-12-14): the charge an Auto plan aims to keep each day's highest planned charge at or under, by
    /// importing less beforehand. 100 is no limit, and what a missing value means.
    /// </summary>
    public const int DefaultAutoMaxPercentFallback = 100;

    public List<BatteryZoneRule> Rules { get; set; } = [];

    /// <summary>
    /// What the battery does at times no zone covers (owner, 2026-12-02). <b>A bare <c>new BatteryZoneRules()</c> is
    /// <see cref="BatteryDefaultBehaviour.SelfUse"/></b>, which is what the controller did before this setting existed
    /// (and what it does while no rules have ever been loaded). The owner's default, Auto, is applied where the rules come
    /// from the wire or the local cache: <see cref="BatteryRuleMapper.MapFromDto"/> reads a missing value as Auto.
    /// </summary>
    public BatteryDefaultBehaviour DefaultBehaviour { get; set; } = BatteryDefaultBehaviour.SelfUse;

    /// <summary>The least charge Auto keeps in the gaps, when <see cref="DefaultBehaviour"/> is Auto (0 to 100).</summary>
    public int DefaultAutoMinPercent { get; set; } = DefaultAutoMinPercentFallback;

    /// <summary>The charge below which Auto imports to charge the battery, in the gaps, when <see cref="DefaultBehaviour"/> is Auto (0 to 100; 0 is off).</summary>
    public int DefaultAutoNeverBelowPercent { get; set; } = DefaultAutoNeverBelowPercentFallback;

    /// <summary>"Aim no higher than" for Auto in the gaps (0 to 100; 100 is no limit), when <see cref="DefaultBehaviour"/> is Auto.</summary>
    public int DefaultAutoMaxPercent { get; set; } = DefaultAutoMaxPercentFallback;
}

/// <summary>What the battery does where no zone applies.</summary>
public enum BatteryDefaultBehaviour
{
    /// <summary>The inverter's own self-use (<see cref="Devices.Batteries.BatteryState.NormalTOU"/>, "Smart Schedule" on the SolaX).</summary>
    SelfUse,

    /// <summary><see cref="Auto.AutoPlanner"/> decides, as inside a drawn Auto zone with <see cref="BatteryZoneRules.DefaultAutoMinPercent"/> as its floor.</summary>
    Auto
}

public class BatteryZoneRule
{
    public string Id { get; set; } = string.Empty;
    public TimeDefinition StartTime { get; set; } = new();
    public TimeDefinition EndTime { get; set; } = new();
    public BatteryZoneAction Action { get; set; } = BatteryZoneAction.Import;
    public int TargetPercent { get; set; }

    /// <summary>
    /// Auto zones only: below this charge the battery is charged from the grid whatever the plan says, back up to <see cref="TargetPercent"/>
    /// (owner, 2026-12-04). 0 switches it off.
    /// </summary>
    public int NeverBelowPercent { get; set; } = BatteryZoneRules.DefaultAutoNeverBelowPercentFallback;

    /// <summary>
    /// Auto zones only: "Aim no higher than". The plan aims for each day's highest planned charge, from grid charging and forecast solar
    /// together, to be at or under this, by importing less beforehand. Advisory (owner, 2026-12-14): more sun than forecast may fill the rest,
    /// and solar is never exported or wasted to stay under it. 100 is no limit; a value at or under <see cref="TargetPercent"/> is no limit.
    /// </summary>
    public int MaxPercent { get; set; } = BatteryZoneRules.DefaultAutoMaxPercentFallback;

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
