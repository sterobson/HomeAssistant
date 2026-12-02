using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Services.Energy.Auto;

/// <summary>
/// A "what if?" for the 7-day projection (owner, 2026-12-02): the slots the planner is given, scaled, and the grid's
/// export switched off or not. Pure: it only builds the inputs, and never touches the controller or the live projection.
/// </summary>
/// <param name="LoadFactor">Share of the forecast use: 1.2 is 20% more.</param>
/// <param name="SolarFactor">Share of the forecast solar: 0.4 is a cloudy week.</param>
/// <param name="ExportAllowed">
/// False means nothing can be sent to the grid. That is a limit on the inverter, not a price: the export limit is 0, and a
/// slot that would force an export (a VPP export event, or an export zone) is rewritten as one that cannot ask for it.
/// Otherwise the planner's export action, finding the grid closed, would clip the solar surplus instead of storing it,
/// and still say "VPP export event" for an hour that earns nothing.
/// </param>
public record ProjectionScenario(double LoadFactor, double SolarFactor, bool ExportAllowed)
{
    /// <summary>The live inputs, unchanged.</summary>
    public static ProjectionScenario Live { get; } = new(1, 1, true);

    public bool IsLive => LoadFactor == 1 && SolarFactor == 1 && ExportAllowed;

    /// <summary>The slots with solar and use scaled, and, when export is off, no forced export.</summary>
    public List<AutoSlot> Apply(IReadOnlyList<AutoSlot> slots) =>
    [
        .. slots.Select(s => s with
        {
            SolarKwh = s.SolarKwh * SolarFactor,
            LoadKwh = s.LoadKwh * LoadFactor,
            IsVppExport = ExportAllowed && s.IsVppExport,
            Rule = !ExportAllowed && s.Rule is SlotRule.ExportTo ? new SlotRule.SelfUseOnly() : s.Rule,
        })
    ];

    /// <summary>The battery with the export limit taken away when export is off.</summary>
    public AutoBattery Apply(AutoBattery battery) => ExportAllowed ? battery : battery with { ExportLimitKw = 0 };
}
