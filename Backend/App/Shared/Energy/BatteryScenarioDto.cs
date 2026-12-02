using System.Collections.Generic;

namespace HomeAssistant.Shared.Energy;

/// <summary>
/// A "what if?" for the battery page's 7-day prediction (owner, 2026-12-02): the page posts it to the Functions app
/// (<c>battery-scenario</c>), which relays it to the NetDaemon app over SignalR (<c>battery-scenario-request</c>). The
/// app re-plans the week with the inputs scaled and answers with a <see cref="BatteryScenarioResultDto"/>. Linked into
/// the Functions app, which checks the ranges again before relaying: deploy it first.
/// </summary>
public class BatteryScenarioRequestDto
{
    /// <summary>Lowest and highest share of the forecast use a scenario may plan with.</summary>
    public const double MinLoadFactor = 0.5;

    public const double MaxLoadFactor = 2.0;

    /// <summary>Lowest and highest share of the forecast solar a scenario may plan with.</summary>
    public const double MinSolarFactor = 0;

    public const double MaxSolarFactor = 1.5;

    /// <summary>Chosen by the Functions app, and echoed in the result so the page knows which request it answers.</summary>
    public string RequestId { get; set; } = string.Empty;

    /// <summary>1 = the forecast use as it is; 1.2 = 20% more.</summary>
    public double LoadFactor { get; set; } = 1;

    /// <summary>1 = the forecast solar as it is; 0.4 = a cloudy week.</summary>
    public double SolarFactor { get; set; } = 1;

    /// <summary>False: the grid takes nothing, so no solar is sent out, no battery export and no VPP export event.</summary>
    public bool ExportAllowed { get; set; } = true;

    /// <summary>Whether the factors are inside what a scenario may ask for (and are numbers at all).</summary>
    public static bool IsInRange(double loadFactor, double solarFactor) =>
        double.IsFinite(loadFactor) && double.IsFinite(solarFactor)
        && loadFactor is >= MinLoadFactor and <= MaxLoadFactor
        && solarFactor is >= MinSolarFactor and <= MaxSolarFactor;
}

/// <summary>
/// What the NetDaemon app answers with. Always sent, even when it cannot plan, so the page only ever times out when the
/// app is not there. <see cref="Projection"/> has the same points as <c>battery-plan</c>'s, so the page reads it with the
/// same code.
/// </summary>
public class BatteryScenarioResultDto
{
    public string RequestId { get; set; } = string.Empty;

    public bool Ok { get; set; }

    /// <summary>Why not, in words for the page, when <see cref="Ok"/> is false.</summary>
    public string? Error { get; set; }

    /// <summary>True when asking again a few seconds later is likely to work (another scenario running, or too soon).</summary>
    public bool Retry { get; set; }

    public string GeneratedAt { get; set; } = string.Empty;

    public List<BatteryProjectionPointDto> Projection { get; set; } = [];
}
