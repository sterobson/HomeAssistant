using System.Collections.Generic;

namespace HomeAssistant.Shared.Energy;

/// <summary>
/// A change in what the battery controller told the inverter to do, and why (owner, 2026-12-01: "so we can see WHY we
/// imported before an export"). One is recorded each time the commanded state changes; it holds until the next.
/// Linked into the Functions app.
/// </summary>
public class BatteryDecisionDto
{
    /// <summary>ISO 8601 UTC.</summary>
    public string At { get; set; } = string.Empty;

    /// <summary>"NormalTOU" (self-use), "ForceCharging", "ForceDischarging" or "Stopped".</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>"zone" (a battery rule), "vpp" (an Axle event), "car" (paused while the car charges) or "default".</summary>
    public string Cause { get; set; } = string.Empty;

    /// <summary>A sentence for a tooltip, e.g. "Charging cheaply to 47% for the VPP export event at 17:00".</summary>
    public string Reason { get; set; } = string.Empty;

    public string? ZoneRuleId { get; set; }

    /// <summary>For cause "vpp", the event's start, ISO 8601 UTC.</summary>
    public string? VppEventStart { get; set; }

    public double? BatteryPercent { get; set; }
}

public class BatteryDecisionsDto
{
    public List<BatteryDecisionDto> Decisions { get; set; } = [];
}

/// <summary>
/// The controller's plan for the next VPP export event, replaced each time it changes: the floor export zones may not go
/// below and the level at which the battery is stopped, from now to the event's start. Lets the chart show what the
/// battery is keeping back and why. No event = no points.
/// </summary>
public class BatteryPlanDto
{
    public string GeneratedAt { get; set; } = string.Empty;

    public VppEventDto? Event { get; set; }

    public List<BatteryPlanPointDto> Points { get; set; } = [];

    /// <summary>
    /// The Auto zone's plan, half hour by half hour to the end of tomorrow (owner, 2026-12-01), when the house has an
    /// Auto zone. Empty otherwise.
    /// </summary>
    public List<BatteryPlanSlotDto> Slots { get; set; } = [];
}

public class BatteryPlanSlotDto
{
    /// <summary>ISO 8601 UTC.</summary>
    public string At { get; set; } = string.Empty;

    public double Hours { get; set; }

    /// <summary>"selfUse", "charge", "hold", "export" or "feedIn" (solar to the grid first, then the battery).</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>Planned charge at the end of the slot.</summary>
    public double SocPercent { get; set; }

    /// <summary>Forecast solar and house use (without the car) in the slot, as planned (use ×1.1).</summary>
    public double SolarKwh { get; set; }

    public double LoadKwh { get; set; }

    public double ImportKwh { get; set; }

    public double ExportKwh { get; set; }

    /// <summary>Solar the plan expects to lose because the battery is full and export is at its limit.</summary>
    public double ClippedKwh { get; set; }

    public string Reason { get; set; } = string.Empty;
}

public class BatteryPlanPointDto
{
    /// <summary>ISO 8601 UTC.</summary>
    public string At { get; set; } = string.Empty;

    /// <summary>Export zones may not take the battery below this.</summary>
    public double ReservePercent { get; set; }

    /// <summary>Below this the battery is stopped (or charged, if it can no longer wait).</summary>
    public double HoldPercent { get; set; }
}
