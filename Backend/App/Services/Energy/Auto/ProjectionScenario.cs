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

    /// <summary>
    /// The slots with solar and the house's use scaled, and, when export is off, no forced export. The owner's expected
    /// car charging (<paramref name="carKwh"/>, per slot, the car's energy as the page sees it) is part of each slot's use
    /// at 1 / <see cref="AutoPlanner.LoadMargin"/> of itself (so the planner's margin gives it back exactly), and is not
    /// scaled: "use +20%" is the house, and the car charges what the owner said it would.
    /// </summary>
    /// <param name="loadMargin">The use factor the slots were built with (it is the planner's margin, <see cref="AutoPlanner.LoadMargin"/> unless tuned).</param>
    public List<AutoSlot> Apply(IReadOnlyList<AutoSlot> slots, IReadOnlyList<double>? carKwh = null, double loadMargin = AutoPlanner.LoadMargin) =>
    [
        .. slots.Select((s, i) =>
        {
            double car = carKwh != null && i < carKwh.Count ? carKwh[i] / loadMargin : 0;
            return s with
            {
                SolarKwh = s.SolarKwh * SolarFactor,
                LoadKwh = ((s.LoadKwh - car) * LoadFactor) + car,
                IsVppExport = ExportAllowed && s.IsVppExport,
                Rule = ExportAllowed ? s.Rule : WithoutExport(s.Rule),
            };
        })
    ];

    /// <summary>
    /// A rule that cannot ask for an export: an export zone becomes self-use, and so does an owner's discharge override (its
    /// inner rule), since the grid is closed in this what-if.
    /// </summary>
    internal static SlotRule WithoutExport(SlotRule rule) => rule switch
    {
        SlotRule.ExportTo => new SlotRule.SelfUseOnly(),
        SlotRule.OwnerOverride { Inner: SlotRule.ExportTo } owner => owner with { Inner = new SlotRule.SelfUseOnly() },
        // The override's own no-export turns the level's discharge into self-use (the house uses the battery down to the level) and keeps
        // its hold and charge as they were; the zone underneath loses its export too.
        SlotRule.OwnerOverride { Inner: SlotRule.Level level } owner => owner with { NoExport = true, Inner = level with { Underlying = WithoutExport(level.Underlying) } },
        _ => rule,
    };

    /// <summary>The battery with the export limit taken away when export is off.</summary>
    public AutoBattery Apply(AutoBattery battery) => ExportAllowed ? battery : battery with { ExportLimitKw = 0 };

    /// <summary>
    /// What the battery is doing as the plan starts. With export off, an export or feed-in start is taken as self-use:
    /// closed to the grid they are the same thing, and the planner's small cost for changing action would otherwise keep
    /// it in the one that was running, calling every hour "feed-in".
    /// </summary>
    public AutoAction? StartingAction(AutoAction? current) =>
        !ExportAllowed && current is AutoAction.FeedIn or AutoAction.Export ? AutoAction.SelfUse : current;

    /// <summary>
    /// The plan with export off, its hours that say "export" or "feed-in" said as self-use. With the grid closed the planner
    /// simulates both exactly as self-use (feed-in sends nothing to the grid; an export in an hour the house is drawing
    /// only covers the house), so only the label would be wrong ("Sending solar to the grid first" with no grid), never the
    /// energy. A plan that allows export is returned as it is.
    /// </summary>
    public AutoPlan Relabel(AutoPlan plan)
    {
        if (ExportAllowed)
        {
            return plan;
        }

        return plan with
        {
            Slots = [.. plan.Slots.Select(s => s.Action is AutoAction.FeedIn or AutoAction.Export
                ? s with { Action = AutoAction.SelfUse, Reason = "Self-use: the battery covers the house" }
                : s)]
        };
    }
}
