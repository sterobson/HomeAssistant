using System.Collections.Generic;

namespace HomeAssistant.Shared.Energy;

/// <summary>
/// A grid event from Axle Energy's virtual power plant (VPP), as the NetDaemon app saw it when it polled Axle. Axle's
/// API gives only the current or next event, with no id and no history, so the app keeps every event it has seen and
/// uploads them to the Functions app, which stores them by start time for the battery page and the cost history.
/// Linked into the Functions app: a field missing there is dropped on the way through.
/// </summary>
public class VppEventDto
{
    /// <summary>ISO 8601, UTC.</summary>
    public string Start { get; set; } = string.Empty;

    /// <summary>ISO 8601, UTC.</summary>
    public string End { get; set; } = string.Empty;

    /// <summary>"export" (discharge to the grid, paid per kWh exported) or "import" (charge from the grid).</summary>
    public string Direction { get; set; } = string.Empty;

    /// <summary>Axle's <c>opted_out</c>: the owner has opted out, so the battery is not dispatched and nothing is earned.</summary>
    public bool OptedOut { get; set; }

    /// <summary>
    /// Axle stopped announcing the event before it started (cancelled or moved). Axle's API shows only the earliest
    /// event that has not ended, so an announced event that has not started and is no longer that one is gone.
    /// </summary>
    public bool Cancelled { get; set; }

    /// <summary>When the app first saw the event, ISO 8601 UTC.</summary>
    public string FirstSeen { get; set; } = string.Empty;

    /// <summary>Axle's <c>updated_at</c>, ISO 8601 UTC, if it gave one.</summary>
    public string? UpdatedAt { get; set; }
}

public class VppEventsDto
{
    public List<VppEventDto> Events { get; set; } = [];
}
