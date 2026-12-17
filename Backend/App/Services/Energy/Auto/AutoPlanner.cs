using HomeAssistant.Services.Energy.Octoplus;
using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Services.Energy.Auto;

public enum AutoAction
{
    /// <summary>Normal self-use: the battery covers the house and stores surplus solar.</summary>
    SelfUse,

    /// <summary>Charge at full rate, from solar first, then the grid.</summary>
    Charge,

    /// <summary>The battery does nothing; the house runs from solar and the grid.</summary>
    Hold,

    /// <summary>Discharge at full rate to the house and the grid, up to the export limit.</summary>
    Export,

    /// <summary>
    /// Feed-in first (SolaX "Feedin Priority"): solar serves the house, then the grid up to the export limit, and only
    /// the excess charges the battery. On a big solar day this was meant to keep the battery from filling by noon, which
    /// self-use (battery first, grid with what's left) can't: found replaying 12 July 2026, when self-use filled the
    /// battery by 11:00 and the afternoon's solar was lost.
    /// <para>
    /// <b>That is not what the inverter does</b> (measured 2026-12-03): the battery does not discharge for the house, and below
    /// its upper charge limit it grid-charges, so the planner now models both and only picks it when that pays (in practice
    /// when the battery is full, where it is the same as self-use). The replay figures that favoured it were made with the
    /// old model and do not hold.
    /// </para>
    /// </summary>
    FeedIn
}

/// <summary>What a slot outside an Auto zone does: the battery rule that applies there, which the planner must follow.</summary>
public abstract record SlotRule
{
    public sealed record Free : SlotRule;

    public sealed record SelfUseOnly : SlotRule;

    public sealed record ChargeTo(double TargetKwh) : SlotRule;

    public sealed record ExportTo(double TargetKwh) : SlotRule;

    /// <summary>The battery is stopped: it neither charges nor discharges (an owner's "hold" override).</summary>
    public sealed record HoldOnly : SlotRule;

    /// <summary>
    /// The owner's quick override (2026-12-02): <paramref name="Inner"/> is what it asks of the battery (a charge or export target,
    /// a hold, or the rule the zones would give when it only forbids export), <paramref name="NoExport"/> removes every action
    /// that sends battery energy to the grid, <paramref name="Label"/> is the reason shown, and <paramref name="ByMode"/> says a charge, hold or
    /// discharge override fixed <paramref name="Inner"/> (false: it only forbids export, over whatever rule the zones gave). Unlike a zone it beats a VPP export
    /// event: the event's forced export is ignored in such a slot.
    /// </summary>
    public sealed record OwnerOverride(SlotRule Inner, bool NoExport, string Label, bool ByMode) : SlotRule;

    /// <summary>
    /// A level battery action that moves the battery (owner, 2026-12-15), the <see cref="OwnerOverride.Inner"/> of one. What the slot
    /// allows depends on the charge: below <paramref name="TargetKwh"/> a charge-up charges, above it a discharge-down exports (the
    /// override's no-export turns that into self-use), and a hold stops the battery once it is at the level (both directions: from either
    /// side; charge-up alone: at or below it, so it does not drop under; discharge-down alone: at or above it). Everywhere else
    /// <paramref name="Underlying"/>, the rule the zones give there, stands.
    /// </summary>
    public sealed record Level(double TargetKwh, bool ChargeUp, bool DischargeDown, bool Hold, SlotRule Underlying) : SlotRule;
}

/// <param name="IsVppExport">Inside an Axle export event: discharge, and every net kWh exported earns the VPP rate.</param>
/// <param name="CarCharging">The car is (or is planned to be) charging: the battery must not discharge into it.</param>
/// <param name="CarPaused">
/// The car would be charging here (an Octopus dispatch, a charge running now) but the app pauses it for this VPP export event
/// (owner, 2026-12-03), so the slot is planned car-free and exports. Only for the reasons: <see cref="CarCharging"/> is false.
/// </param>
/// <param name="OctopusDispatch">A smart-charge dispatch Octopus has planned (or is running) covers this slot. Only for the reasons: the
/// car flag also covers a charge running with no dispatch (the owner's own, or Super Eco following surplus), which Octopus is not
/// charging and does not bill at the cheap rate (2026-12-04).</param>
/// <param name="CarAbsorbsExport">The car is plugged in and its charger follows surplus (Hypervolt Eco or Super Eco), so a forced
/// export here would be taken by the car and not reach the grid: the plan may not export or feed in first in this slot (2026-12-04).</param>
/// <param name="BoostKwh">The energy the owner's usage boosts add in this slot (2026-12-02). Already inside <paramref name="LoadKwh"/>
/// (divided by <see cref="AutoPlanner.LoadMargin"/> first, so the planned use holds exactly this much), kept apart so it can be
/// shown and explained.</param>
/// <param name="BoostTotalKwh">The whole size of the planned usage(s) using energy in this slot, for the reasons ("your 4 kWh of planned usage").</param>
/// <param name="BoostParts">Each planned usage using energy in this slot with its optional name and whole size (2026-12-14), so a reason can
/// name it ("Oven at 18:00 (2 kWh)"). Null or empty: unnamed, described by <paramref name="BoostTotalKwh"/> alone.</param>
/// <param name="ExportTrimKw">How far under the inverter's export limit this slot exports (<see cref="PowerDownRules.PowerDownExportTrimW"/> at a time
/// of day that has had a Power Down recently, otherwise 0; never in a VPP export event or a joined session).</param>
/// <param name="PowerDown">A Power Down the house has joined covers this slot: nothing is bought to charge the battery in it unless it
/// is at its floor, each kWh imported costs the session's points on top and each kWh exported earns them.</param>
/// <param name="PowerUp">A Power Up the house has joined covers this slot: import is paid back at the import rate, and export loses as much.</param>
/// <param name="ReserveKwh">Energy the battery must still be able to give in this slot beyond the forecast (the margin on a VPP event,
/// <see cref="AutoPlanner.WithVppMargin"/>, 2026-12-03): planned as extra use, never shown as use.</param>
/// <param name="ChargeCapKwh">The most a grid charge may fill the battery to in this slot (<see cref="AutoPlanner.WithTopUpCaps"/>);
/// null for no limit.</param>
/// <param name="AimCapKwh">The "Aim no higher than" level for this slot (<see cref="AutoPlanner.WithAimNoHigherCaps"/>), also laid over <see cref="ChargeCapKwh"/>,
/// not a thin top-up's: the reasons say so, and the controller stops a charge at it.</param>
/// <param name="RunFromBattery">Between the night's cheap rate and the sun coming up: the battery covers the house to make room
/// for solar (<see cref="AutoPlanner.WithMorningSelfUse"/>).</param>
/// <param name="ExportCapKwh">The most this slot may send to the grid in total (2026-12-16): the figure the same plan made with the soft
/// target as a hard floor sent in it. Set only by the planner itself, on free slots, for the second of the two passes that plan a soft
/// target's band (<see cref="AutoPlanner.PlanPrepared"/>), so the band covers the house and is never counted on to buy back an export.
/// Null: no cap, which is every slot the caller hands in.</param>
/// <param name="KeepForHouseKwh">What a battery export in this slot must leave above the target for the house (owner, 2026-12-17: "the export is
/// supposed to target 20% as a minimum, so any additional usage won't take him below that"): the house's forecast use from here to the
/// next cheap rate (<see cref="AutoPlanner.WithHouseReserve"/>). Set only by the planner. 0: nothing beyond the target.</param>
/// <param name="CeilingKwh">The most anything, the sun included, may fill the battery to in this slot: the "Aim no higher than" level (owner,
/// 2026-12-17: the plan's line "should not go above the 97%"). Past it the sun goes to the grid. Set only by the planner. Null: the battery's capacity.</param>
/// <param name="BandClosed">The house may not plan on the charge between Never below and the target here: the slot comes after the next cheap rate,
/// which can be used to avoid it (<see cref="AutoPlanner.PlanPrepared"/>). Set only by the planner.</param>
/// <param name="FillToTarget">The cheap rate: a battery under its target is charged back up to it here. Set only by the planner.</param>
public record AutoSlot(DateTimeOffset Start, double Hours, double ImportPence, double ExportPence, double SolarKwh, double LoadKwh,
    bool IsVppExport, bool CarCharging, SlotRule Rule, double BoostKwh = 0, double BoostTotalKwh = 0, double ReserveKwh = 0,
    bool CarPaused = false, bool OctopusDispatch = false, bool CarAbsorbsExport = false, double ExportTrimKw = 0,
    PowerDownWindow? PowerDown = null, double FreeImportKwh = 0, PowerUpWindow? PowerUp = null, double? ChargeCapKwh = null,
    bool RunFromBattery = false, IReadOnlyList<UsageBoostPart>? BoostParts = null, double? AimCapKwh = null, double? ExportCapKwh = null,
    double KeepForHouseKwh = 0, double? CeilingKwh = null, bool BandClosed = false, bool FillToTarget = false);

/// <param name="SolarMargin">Forecast solar is planned as this share of itself.</param>
/// <param name="LoadMargin">Forecast use is planned as this share of itself.</param>
/// <param name="NoArbitrageAllDay">
/// True: battery energy sent to the grid is never worth more than buying it back, at any time of day. False: only while
/// importing is cheaper than exporting (the cheap night, an Octopus dispatch), so the evening's 12p-out, 7.6p-back-in
/// trade the owner's manual rules make is still allowed.
/// </param>
/// <param name="WearPencePerKwh">
/// What each kWh taken from the battery costs in wear, weighed in every decision. Default 0 (<see cref="AutoPlanner.WearPencePerKwh"/>):
/// off for now at the owner's request (2026-12-02). Estimated from the owner's battery (4 × SolaX TP-HS50E, 20.4 kWh):
/// ~£6,000 to replace (UK module prices, Dec 2026), warranted to 70% after 63.6 MWh, rated 6,000 cycles, so 3.5–9p a kWh.
/// At 5p it is more than the 3.4p a kWh of buying at 7.6p to export at 12p, so the plan makes that trade only when
/// something else pays for it.
/// </param>
/// <param name="MinArbitrageProfitPence">
/// The least profit a kWh must make, after the losses both ways, for the plan to buy it to sell at a better price later while
/// importing is cheaper than exporting (<see cref="AutoPlanner.MinArbitrageProfitPence"/>).
/// </param>
/// <param name="EveningReserveFraction">
/// How much dearer the plan counts house imports after a VPP event, so the battery keeps charge for the evening (<see cref="AutoPlanner.EveningReserveFraction"/>); 0 turns it off.
/// </param>
/// <param name="FloorKwh">The hard floor: the plan never takes the battery below it (an Auto zone's "Never below", or its target where that is off).</param>
/// <param name="TargetKwh">
/// The soft target (an Auto zone's "Target", owner 2026-12-04: "the target is just what it aims for, it is allowed to dip below if there's no
/// alternative"; and 2026-12-16: "Target 20%, but don't bother topping up unless you get below 15%"): the band between it and
/// <paramref name="FloorKwh"/> is free for covering the house, so the plan does not buy to keep it full. It never exports, feeds in first or
/// feeds the car from it, and it never exports more than the plan made with the target as a hard floor would
/// (<see cref="AutoPlanner.PlanPrepared"/>: the band is for the house only). 0, or anything at or under <paramref name="FloorKwh"/>, means
/// there is no band between them and the floor is the target, exactly as before.
/// </param>
/// <param name="LimitThinTopUps">Above the cheapest rate, buy no more than the house needs unless selling it clears
/// <paramref name="MinArbitrageProfitPence"/> (<see cref="AutoPlanner.WithTopUpCaps"/>).</param>
/// <param name="MaxKwh">"Aim no higher than" (owner, 2026-12-14): the plan aims for each day's highest planned charge, from grid charging and
/// forecast solar together, to be at or under this, by importing less beforehand (<see cref="AutoPlanner.WithAimNoHigherCaps"/>).
/// 0, anything not under the capacity, or anything at or under the floor or target, is no limit, and then the plan is exactly what it
/// was without the setting.</param>
public record AutoBattery(double CapacityKwh, double FloorKwh, double ChargeKw, double DischargeKw, double ExportLimitKw,
    double ChargeEfficiency = 0.95, double DischargeEfficiency = 0.95,
    double SolarMargin = AutoPlanner.SolarMargin, double LoadMargin = AutoPlanner.LoadMargin, bool NoArbitrageAllDay = false,
    double WearPencePerKwh = AutoPlanner.WearPencePerKwh, double MinArbitrageProfitPence = AutoPlanner.MinArbitrageProfitPence,
    double EveningReserveFraction = AutoPlanner.EveningReserveFraction, double TargetKwh = 0, bool LimitThinTopUps = false,
    double MaxKwh = 0);

/// <param name="AimCapKwh">The charge a grid charge in this slot stops at because of "Aim no higher than" (null: no such limit here).
/// The controller stops an Auto charge there even when the plan it is following is a minute old.</param>
public record PlannedSlot(DateTimeOffset Start, double Hours, AutoAction Action, double SocStartKwh, double SocEndKwh, double SolarKwh,
    double LoadKwh, double ImportKwh, double ExportKwh, double ClippedKwh, double CostPence, string Reason, double? AimCapKwh = null);

public record AutoPlan(IReadOnlyList<PlannedSlot> Slots, double CostPence)
{
    public PlannedSlot? First => Slots.Count > 0 ? Slots[0] : null;
}

/// <summary>
/// Plans the battery slot by slot to the end of the known prices (owner, 2026-12-01): a dynamic programme over the
/// battery's charge in 0.1 kWh steps, choosing self-use, charge, hold or export in each slot to make the whole
/// horizon cheapest. It sees what a person planning by hand would: that a 7.6p night refills what is exported at 12p
/// in the evening; that a summer battery full by noon throws away solar the export limit can't take, so emptying it in
/// the morning pays; that a VPP export event is worth charging for; and where the house would otherwise import at the
/// peak rate. It is re-run on every evaluation with the battery's real charge and the latest forecasts, so a wrong
/// forecast is corrected as the day goes. Pure, so it can be tested.
/// </summary>
public static class AutoPlanner
{
    public const double StepKwh = 0.1;

    /// <summary>What Axle pays per net kWh exported in an export event.</summary>
    public const double VppPencePerKwh = 100;

    /// <summary>
    /// The least profit, in pence for each kWh exported, that makes buying power now to sell it later worth doing (owner,
    /// 2026-12-03: "where there's decent profit to be made we can import so we can export as much as possible in the good export.
    /// For example, if it costs 30p to import but we can sell for 50p, then that's definitely worth topping up"). Measured after
    /// both losses: the export price less the cheapest import before it divided by the round trip (0.95 x 0.95), so 30p in and
    /// 50p out makes 16.8p. **8p, chosen between the owner's two examples**: it is more than the 3.6p of the 7.6p night against
    /// 12p export that they called pointless on 2026-12-01 ("don't import then export during cheap periods just for a few pence"),
    /// and about what battery wear is likely to cost (3.5-9p a kWh by the 2026-12-02 estimate, which is switched off for now), so
    /// a trade this size is not eaten by wear; and well under the 16.8p they called definitely worth it. An export price
    /// that includes a VPP event's bonus clears it by a mile.
    /// </summary>
    public const double MinArbitrageProfitPence = 8;

    /// <summary>
    /// After a VPP export event the plan would rather the battery carried the house until power is cheap again than leave it at the floor
    /// and import at the day rate (owner, 2026-12-03: "I would like to keep something back for the evening if we can, but exporting as
    /// much as possible during VPP is the priority"). Each kWh the house would import in that stretch counts as this share of its price
    /// dearer when the plan weighs it, so keeping charge for it beats importing. Buying at the peak to use at the peak loses about 11%
    /// of the price (charge and discharge losses), so the share must be more than that to tip the plan: 15% leaves it a net 4%, which
    /// is why the owner's "roughly 2p a kWh" is accepted but nothing bigger is paid. Small beside an event's 112p a kWh, so it can
    /// never take export from the event: the event wins whenever the battery cannot hold both.
    /// </summary>
    public const double EveningReserveFraction = 0.15;

    /// <summary>The stretch after an event ends when power costs less than this share of its price when the event ended (a cheap window), or the sun covers the house.</summary>
    public const double EveningCheapRatio = 0.75;

    /// <summary>Whether the app's planner limits thin top-ups (<see cref="WithTopUpCaps"/>).</summary>
    public static readonly bool LimitThinTopUps = false;

    /// <summary>Whether the app's planner runs the house from the battery until the sun is up (<see cref="WithMorningSelfUse"/>).</summary>
    public static readonly bool MorningSelfUse = true;

    /// <summary>A small cost for changing action, so near-ties do not flip the inverter back and forth.</summary>
    public const double SwitchPence = 0.3;

    /// <summary>
    /// Use is planned a little high, so a miss leaves charge rather than a shortfall. Solar is planned as forecast (the
    /// forecast is unbiased in the backtest): planning it 10% low left too little room on sunny days, losing ~50 kWh
    /// more solar over Mar–Nov 2026 in the replay for ~£6 more income (owner chose no margin, 2026-12-01).
    /// </summary>
    public const double LoadMargin = 1.1;
    public const double SolarMargin = 1.0;


    /// <summary>How far ahead of a slot a usage boost may be and still be named in its reason.</summary>
    public static readonly TimeSpan BoostReasonHorizon = TimeSpan.FromHours(24);

    /// <summary>
    /// Battery wear per kWh taken from it (see <see cref="AutoBattery.WearPencePerKwh"/>). <b>Switched off for now</b>, at
    /// the owner's request (2026-12-02), until further investigation: with 0 the planner ignores wear and the rest of the
    /// mechanism (the cost in every decision) is untouched, so setting this back on later is one number. Background for
    /// that: the owner's battery (4 × SolaX TP-HS50E, ~£6,000 to replace, warranted to 70% after 63.6 MWh, rated 6,000
    /// cycles) works out at 3.5–9p a kWh, and 5p was used in the first version.
    /// </summary>
    public const double WearPencePerKwh = 0.0;

    private static readonly AutoAction[] Actions = [AutoAction.SelfUse, AutoAction.Charge, AutoAction.Hold, AutoAction.Export, AutoAction.FeedIn];

    /// <param name="displayZone">The house's time zone, for the times in the reasons; UTC if null.</param>
    public static AutoPlan Plan(IReadOnlyList<AutoSlot> slots, AutoBattery battery, double socKwh, AutoAction? currentAction = null,
        TimeZoneInfo? displayZone = null)
    {
        IReadOnlyList<AutoSlot> ordered = VppFirst(slots, battery, socKwh, currentAction, displayZone);
        if (!AimNoHigherActive(battery))
        {
            return PlanSlots(ordered, battery, socKwh, currentAction, displayZone);
        }

        // "Aim no higher than": plan, cap the grid charging in the run-up to each day's peak, plan again (WithAimNoHigherCaps).
        // The peak is judged on a day with no safety margin on the house's use (2026-12-17): the plan's
        // use is padded by 10% so that a miss leaves charge, which is the wrong way round here. It hid about 1 kWh by the afternoon, so even a
        // perfect forecast ended over the level. The plan returned is made with the usual margins, so both are held to it on every pass: where
        // only the unpadded one was looked at, a night it left under the level had no caps at all, and the padded plan charged on to full.
        // Not with a VPP export event ahead: what must be held for it is judged with the usual margins, since it comes first.
        AutoBattery unpadded = ordered.Any(s => s.IsVppExport) ? battery : battery with { LoadMargin = Math.Min(1, battery.LoadMargin) };
        TimeZoneInfo zone = displayZone ?? TimeZoneInfo.Utc;
        IReadOnlyList<AutoSlot> prepared = Prepare(ordered, battery);

        (IReadOnlyList<AutoSlot> Slots, AutoPlan Usual, AutoPlan Unpadded, double Excess, double Over) Make(IReadOnlyList<AutoSlot> from)
        {
            AutoPlan usual = PlanPrepared(from, battery, socKwh, currentAction, displayZone);
            AutoPlan bare = unpadded == battery ? usual : PlanPrepared(from, unpadded, socKwh, currentAction, displayZone);
            (double usualPeak, double usualOver) = AimExcessKwh(from, usual, battery, zone);
            (double barePeak, double bareOver) = AimExcessKwh(from, bare, battery, zone);
            return (from, usual, bare, usualPeak + barePeak, usualOver + bareOver);
        }

        // The plan with the least excess over the level so far; a later one replaces it only if its peaks are lower by more than the
        // tolerance, or are as low and it spends less time over the level (the sun fills the battery over it whatever is imported, but
        // less bought beforehand, or a battery used rather than held, still takes more of the sun). Cuts that bring nothing are not kept.
        (IReadOnlyList<AutoSlot> Slots, AutoPlan Usual, AutoPlan Unpadded, double Excess, double Over) made = Make(prepared);
        (IReadOnlyList<AutoSlot> Slots, AutoPlan Usual, AutoPlan Unpadded, double Excess, double Over) best = made;
        for (int pass = 0; pass < MaxAimPasses; pass++)
        {
            IReadOnlyList<AutoSlot>? capped = WithAimNoHigherCaps(prepared, made.Unpadded, unpadded, zone, pass > 0, battery.LoadMargin)
                ?? WithAimNoHigherCaps(prepared, made.Usual, unpadded, zone, pass > 0, battery.LoadMargin);
            if (capped == null)
            {
                break;
            }

            prepared = capped;
            (double excessBefore, double overBefore) = (made.Excess, made.Over);
            made = Make(prepared);
            if (pass > 0 && Math.Abs(made.Excess - excessBefore) < 1e-6 && Math.Abs(made.Over - overBefore) < 1e-6)
            {
                break; // Lower caps changed nothing: what is left over the level is the sun's alone.
            }

            if (made.Excess < best.Excess - AimToleranceKwh || (made.Excess <= best.Excess + 1e-6 && made.Over < best.Over - AimToleranceKwh))
            {
                best = made;
            }
        }

        // The caps above leave room for the sun; where the sun alone is more than that, the rest of it is sold rather than stored, so the plan never
        // goes over the level (owner, 2026-12-17). Only now: with it in place from the start no plan would be over, and no room would be left.
        return PlanPrepared(WithCeiling(best.Slots, battery), battery, socKwh, currentAction, displayZone);
    }

    /// <summary>
    /// The "Aim no higher than" level as a ceiling on what the sun may fill the battery to. Not where something that comes first needs the
    /// room: a VPP export event within the next 24 hours, a Happy Hour, a joined Power Up, or a slot a battery rule or the owner's action fixes.
    /// </summary>
    private static IReadOnlyList<AutoSlot> WithCeiling(IReadOnlyList<AutoSlot> slots, AutoBattery battery)
    {
        List<DateTimeOffset> events = [.. slots.Where(s => s.IsVppExport).Select(s => s.Start)];
        return [.. slots.Select(slot => slot.Rule is SlotRule.Free && !slot.IsVppExport && slot.FreeImportKwh <= 0 && slot.PowerUp == null
            && !events.Any(e => e >= slot.Start && e - slot.Start <= HouseReserveHorizon)
                ? slot with { CeilingKwh = battery.MaxKwh }
                : slot)];
    }

    /// <summary>How far the plan's highest charge of each local day is over the level, summed over the days, and how much it is over it for how long (kWh x hours).</summary>
    private static (double PeakKwh, double OverKwhHours) AimExcessKwh(IReadOnlyList<AutoSlot> slots, AutoPlan plan, AutoBattery battery, TimeZoneInfo zone)
    {
        Dictionary<int, double> peaks = [];
        double over = 0;
        for (int i = 0; i < slots.Count && i < plan.Slots.Count; i++)
        {
            over += Math.Max(0, plan.Slots[i].SocEndKwh - battery.MaxKwh) * slots[i].Hours;
            int day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(slots[i].Start, zone).DateTime).DayNumber;
            peaks[day] = Math.Max(peaks.GetValueOrDefault(day, double.MinValue), plan.Slots[i].SocEndKwh);
        }

        return (peaks.Values.Sum(peak => Math.Max(0, peak - battery.MaxKwh)), over);
    }

    /// <summary>How long before a VPP export event a joined Power Down can be asked to give way to the charge for it.</summary>
    private static readonly TimeSpan VppPreparationHorizon = TimeSpan.FromHours(24);

    /// <summary>
    /// A VPP export event always comes first (owner, 2026-12-08). Nothing of a Power Down applies in the event itself. Before it, a
    /// session must never block or delay buying what the event needs: if the plan made with no sessions at all would charge in a session
    /// ahead of an event, that session and any other before the event are dropped, so the plan is the event's own.
    /// </summary>
    private static IReadOnlyList<AutoSlot> VppFirst(IReadOnlyList<AutoSlot> slots, AutoBattery battery, double socKwh,
        AutoAction? currentAction, TimeZoneInfo? displayZone)
    {
        if (!slots.Any(s => s.PowerDown != null))
        {
            return slots;
        }

        List<AutoSlot> result = [.. slots.Select(s => s.IsVppExport ? s with { PowerDown = null } : s)];
        if (!result.Any(s => s.IsVppExport) || !result.Any(s => s.PowerDown != null))
        {
            return result;
        }

        AutoPlan without = PlanSlots([.. result.Select(s => s with { PowerDown = null })], battery, socKwh, currentAction, displayZone);
        for (int i = result.Count - 1; i >= 0; i--)
        {
            if (result[i].PowerDown == null || without.Slots[i].Action != AutoAction.Charge)
            {
                continue;
            }

            int next = result.FindIndex(i + 1, s => s.IsVppExport);
            if (next < 0 || result[next].Start - result[i].Start > VppPreparationHorizon)
            {
                continue;
            }

            for (int k = 0; k < next; k++)
            {
                result[k] = result[k] with { PowerDown = null };
            }
        }

        return result;
    }

    private static AutoPlan PlanSlots(IReadOnlyList<AutoSlot> slots, AutoBattery battery, double socKwh, AutoAction? currentAction,
        TimeZoneInfo? displayZone) =>
        PlanPrepared(Prepare(slots, battery), battery, socKwh, currentAction, displayZone);

    /// <summary>The slots as the planner reads them: the VPP margin laid over each event, the house's use kept back from exports, and any thin top-ups capped.</summary>
    private static IReadOnlyList<AutoSlot> Prepare(IReadOnlyList<AutoSlot> slots, AutoBattery battery) =>
        WithTopUpCaps(WithHouseReserve(WithVppMargin(slots, battery), battery), battery);

    /// <summary>How far up from the day's cheapest import price to its dearest a price still counts as the cheap rate, for <see cref="WithHouseReserve"/>.</summary>
    private const double CheapBandFraction = 0.25;

    /// <summary>How far ahead <see cref="WithHouseReserve"/> looks for the next cheap rate.</summary>
    private static readonly TimeSpan HouseReserveHorizon = TimeSpan.FromHours(24);

    /// <summary>
    /// Keeps back from each battery export what the house will use until power is next cheap (owner, 2026-12-17: "the export is supposed to
    /// target 20% as a minimum, so any additional usage won't take him below that"). On Octopus Flux the evening peak pays 29.0p and power
    /// costs 25.6p straight after it, so the plan sold the battery down to the target by 19:00, the house then took it through the band, and
    /// the rest of the night to 02:00 was imported, all for 3.4p a kWh. That is the trade for a few pence the owner ruled out on 2026-12-01.
    /// <list type="bullet">
    /// <item>The stretch runs from the export to the first half hour at the cheap rate: within <see cref="CheapBandFraction"/> of the cheapest
    /// price of the next 24 hours, on the range between its cheapest and dearest. (Not a share of the price now: Flux's 25.6p is
    /// under 75% of its 35.8p peak, and is not cheap.)</item>
    /// <item>The house's net use in it is worked back from its end, so sun that comes before a use pays for it. Slots the car charges in are left out,
    /// since the battery does not feed it.</item>
    /// <item>Use that can be bought back for <see cref="AutoBattery.MinArbitrageProfitPence"/> less than this export pays is not kept for: that is
    /// a decent profit, the same line as for buying to sell.</item>
    /// <item>Only where some of that use would be bought back for less than the export pays. Everywhere else the plan already keeps
    /// it, because using it saves more than selling it earns, and the plan is left exactly as it was (Intelligent Go's 12p export).</item>
    /// <item>A VPP export event comes first and is never held back, and a battery rule or the owner's action fixes its own slots.</item>
    /// </list>
    /// </summary>
    internal static IReadOnlyList<AutoSlot> WithHouseReserve(IReadOnlyList<AutoSlot> slots, AutoBattery battery)
    {
        List<AutoSlot>? result = null;
        for (int t = 0; t < slots.Count; t++)
        {
            AutoSlot slot = slots[t];
            if (!IsFreeSlot(slot) || slot.IsVppExport)
            {
                continue;
            }

            int ahead = t + 1;
            double cheapest = slot.ImportPence;
            double dearest = slot.ImportPence;
            while (ahead < slots.Count && slots[ahead].Start - slot.Start < HouseReserveHorizon)
            {
                cheapest = Math.Min(cheapest, slots[ahead].ImportPence);
                dearest = Math.Max(dearest, slots[ahead].ImportPence);
                ahead++;
            }

            double cheap = cheapest + ((dearest - cheapest) * CheapBandFraction);
            int end = t + 1;
            while (end < ahead && slots[end].ImportPence > cheap + 1e-9)
            {
                end++;
            }

            double need = 0;
            bool soldForLittle = false;
            double cheapestAfter = double.MaxValue;
            for (int k = end - 1; k > t; k--)
            {
                AutoSlot later = slots[k];
                double net = (later.LoadKwh * battery.LoadMargin) - (later.SolarKwh * battery.SolarMargin);
                if (net <= 0)
                {
                    // Not sun in a half hour that pays more than power costs after it: the plan sells that too, so it is not there for the house.
                    cheapestAfter = Math.Min(cheapestAfter, later.ImportPence);
                    if (later.ExportPence < cheapestAfter)
                    {
                        need = Math.Max(0, need + (net * battery.ChargeEfficiency));
                    }
                }
                else if (!later.CarCharging && slot.ExportPence - later.ImportPence < battery.MinArbitrageProfitPence)
                {
                    cheapestAfter = Math.Min(cheapestAfter, later.ImportPence);
                    need += net / battery.DischargeEfficiency;
                    soldForLittle |= later.ImportPence < slot.ExportPence;
                }
            }

            if (soldForLittle && need > 0)
            {
                result ??= [.. slots];
                result[t] = slot with { KeepForHouseKwh = Math.Min(need, Math.Max(0, battery.CapacityKwh - Math.Max(battery.FloorKwh, battery.TargetKwh))) };
            }
        }

        return result ?? slots;
    }

    /// <summary>
    /// Plans the slots once, or twice where the battery has a soft target's band (owner, 2026-12-16: "Target 20%, but don't bother topping up
    /// unless you get below 15%"; "no extra exports counting on the band"). The band is free for covering the house, so the plan never buys
    /// to keep it full; but it must also never be sold by substitution (export more now, cover the house from the band later, buy the band
    /// back at the night rate), and a price on the band cannot tell that from plain house cover: on a flat 12p export the substitution
    /// margin is about 4.4p in every slot, so any penalty large enough to stop it also stops the cover (the old per-slot penalty, removed).
    /// <list type="number">
    /// <item><b>Pass 1</b>: the target as a hard floor and no band, which is exactly the plan from before the soft target. It is only read
    /// for what it sends to the grid in each slot.</item>
    /// <item><b>Pass 2</b>: the floor at Never below and the band free (self-use may draw it, with no price on it), but each free slot may send
    /// no more to the grid than pass 1 did (<see cref="AutoSlot.ExportCapKwh"/>). The band therefore only ever covers the house, and the
    /// below-target ban on exporting and feeding in first stays as well. This is the plan returned.</item>
    /// </list>
    /// It sits here, under every outer pass (<see cref="WithAimNoHigherCaps"/>, <see cref="WithTopUpCaps"/>, <see cref="VppFirst"/>,
    /// <see cref="WithVppMargin"/>), so each of them gets the same two passes on the slots it prepared and none has to know about them.
    /// With no band (Never below off, or no room between it and the target on the planner's 0.1 kWh steps) it is one pass and the plan is
    /// what it always was. The cost is a second DP, and a pass 1 that skips the reasons.
    /// <para>
    /// The band is only open until the next cheap rate (owner, 2026-12-17: the plan's line "should not go below 20%", "but if we use more power
    /// than planned near the end of the day, we won't import specifically to avoid going below 20%"). From the next cheap rate on it can be
    /// avoided by charging enough there, so the plan may not count on it; before that the only way to avoid it is to buy at a dearer rate, so
    /// the battery carries on covering the house. On one price there is no cheap rate to wait for and it stays open.
    /// </para>
    /// </summary>
    private static AutoPlan PlanPrepared(IReadOnlyList<AutoSlot> slots, AutoBattery battery, double socKwh, AutoAction? currentAction,
        TimeZoneInfo? displayZone)
    {
        if (!HasBand(battery) || slots.Count == 0)
        {
            return PlanCore(slots, battery, socKwh, currentAction, displayZone, explain: true);
        }

        AutoPlan hard = PlanCore(slots, battery with { FloorKwh = battery.TargetKwh, TargetKwh = 0 }, socKwh, currentAction, displayZone, explain: false);
        List<AutoSlot> capped = [.. slots];
        (int closedFrom, double cheapPence) = NextCheapSlot(slots);
        for (int t = 0; t < capped.Count; t++)
        {
            if (t >= closedFrom)
            {
                capped[t] = capped[t] with { BandClosed = true, FillToTarget = capped[t].ImportPence <= cheapPence + 1e-9 };
            }

            // A slot a battery rule or the owner's override fixes is left as it is; only the plan's own choices are capped.
            if (IsFreeSlot(capped[t]))
            {
                capped[t] = capped[t] with { ExportCapKwh = hard.Slots[t].ExportKwh };
            }
        }

        CapLastCheapSlots(capped, battery);
        return PlanCore(capped, battery, socKwh, currentAction, displayZone, explain: true);
    }

    /// <summary>
    /// Lets the last half hour of each cheap rate charge to exactly what the house takes from the battery before the next one, on top of the
    /// target. A charge is otherwise a whole half hour at full rate (2.4 kWh), and before a very sunny day, when the morning needs only
    /// 0.6 kWh and the sun fills the battery anyway, that cost more than it saved: the plan bought nothing and the morning went under the
    /// target (2026-12-17). The earlier half hours, at the same price, are left to charge for anything more. Not with a VPP export event in the next
    /// 24 hours, which comes first.
    /// </summary>
    private static void CapLastCheapSlots(List<AutoSlot> slots, AutoBattery battery)
    {
        for (int t = 0; t < slots.Count - 1; t++)
        {
            AutoSlot slot = slots[t];
            if (!slot.FillToTarget || slots[t + 1].FillToTarget || !IsFreeSlot(slot) || slot.CarCharging || slot.FreeImportKwh > 0 || slot.PowerUp != null
                || slots.Skip(t).TakeWhile(s => s.Start - slot.Start <= VppPreparationHorizon).Any(s => s.IsVppExport))
            {
                continue;
            }

            int end = t + 1;
            while (end < slots.Count && !slots[end].FillToTarget)
            {
                end++;
            }

            double need = 0;
            double cheapestAfter = double.MaxValue;
            for (int k = end - 1; k > t; k--)
            {
                AutoSlot later = slots[k];
                double net = (later.LoadKwh * battery.LoadMargin) + later.ReserveKwh - (later.SolarKwh * battery.SolarMargin);
                cheapestAfter = Math.Min(cheapestAfter, later.ImportPence);
                if (net > 0)
                {
                    need += later.CarCharging ? 0 : net / battery.DischargeEfficiency;
                }
                else if (later.ExportPence < cheapestAfter)
                {
                    need = Math.Max(0, need + (net * battery.ChargeEfficiency));
                }
            }

            double cap = Math.Min(battery.CapacityKwh, Math.Max(battery.FloorKwh, battery.TargetKwh) + need);
            slots[t] = slot with { ChargeCapKwh = Math.Min(cap, slot.ChargeCapKwh ?? double.MaxValue) };
        }
    }

    /// <summary>The first slot, this one included, at the cheap rate of its next 24 hours (<see cref="CheapBandFraction"/>), and the most that rate is; the number of slots if the price never changes.</summary>
    private static (int Slot, double CheapPence) NextCheapSlot(IReadOnlyList<AutoSlot> slots)
    {
        List<double> day = [.. slots.TakeWhile(s => s.Start - slots[0].Start < HouseReserveHorizon).Select(s => s.ImportPence)];
        double cheapest = day.Min();
        double dearest = day.Max();
        if (dearest - cheapest < 0.1)
        {
            return (slots.Count, cheapest);
        }

        double cheap = cheapest + ((dearest - cheapest) * CheapBandFraction);
        int t = 0;
        while (t < slots.Count && slots[t].ImportPence > cheap + 1e-9)
        {
            t++;
        }

        return (t, cheap);
    }

    /// <summary>Whether the battery has a band between Never below and the target on the planner's 0.1 kWh steps (what <see cref="PlanCore"/> sees).</summary>
    private static bool HasBand(AutoBattery battery) =>
        battery.TargetKwh > battery.FloorKwh + 1e-9
        && Math.Ceiling((battery.TargetKwh / StepKwh) - 1e-9) > Math.Ceiling((battery.FloorKwh / StepKwh) - 1e-9) + 1e-9;

    private static AutoPlan PlanCore(IReadOnlyList<AutoSlot> slots, AutoBattery battery, double socKwh, AutoAction? currentAction,
        TimeZoneInfo? displayZone, bool explain)
    {
        // The epsilon matters: 20.4 / 0.1 is 203.99999999999997 in doubles, so without it the top step was 20.3 kWh and a full
        // battery (20.4) was clamped to it, its last 0.1 kWh invisible to the plan (a hold looked the same as self-use there).
        int levels = (int)Math.Floor((battery.CapacityKwh / StepKwh) + 1e-9) + 1;
        int floorLevel = (int)Math.Ceiling(battery.FloorKwh / StepKwh - 1e-9);
        int n = slots.Count;
        if (n == 0)
        {
            return new AutoPlan([], 0);
        }

        // Energy left at the end is worth what using it would save at the cheapest price seen (on Intelligent
        // Octopus Go the next night always comes within a day). Valuing it at the last slot's price instead, often the
        // peak, made the plan hoard charge to the end and even buy at the peak to do so.
        double terminalPence = TerminalPencePerKwh(slots, battery);
        double rebuyPence = RebuyPencePerKwh(slots, battery);
        bool[] arbitrageOk = ArbitrageAllowed(slots, battery);
        List<EveningStretch> evening = EveningStretches(slots, battery);
        double[] eveningPence = new double[n];
        foreach (EveningStretch stretch in evening)
        {
            for (int k = stretch.Start; k < stretch.End; k++)
            {
                eveningPence[k] = battery.EveningReserveFraction * slots[k].ImportPence;
            }
        }

        // The charge is planned in 0.1 kWh steps and the floor (20% of 20.4 kWh = 4.08) is not one. A battery sitting at the floor is the step
        // above it (4.1), so self-use there drained the 0.02 kWh between them, each slot, and ended below the floor's step where the plan
        // reads a lower value: it looked as if self-use at the floor wasted charge, so the plan held instead and, wanting energy for a
        // later export, bought it at the first chance rather than the last (2026-12-03, ProfitExportTests). Planned from a floor on a step,
        // there is nothing between, and self-use at the floor is the same as holding there. The walk forward below uses the real floor.
        // The same goes for the soft target (4.08 kWh at 20%): on a step, a battery sitting at it is not "below" it by 0.02 kWh.
        double steppedTarget = battery.TargetKwh > battery.FloorKwh + 1e-9 ? Math.Ceiling((battery.TargetKwh / StepKwh) - 1e-9) * StepKwh : 0;
        AutoBattery stepped = battery with { FloorKwh = floorLevel * StepKwh, TargetKwh = steppedTarget };

        // value[t][level][previous action] = cheapest cost from slot t to the end.
        double[,,] value = new double[n + 1, levels, Actions.Length];
        int[,,] choice = new int[n, levels, Actions.Length];
        for (int level = 0; level < levels; level++)
        {
            for (int p = 0; p < Actions.Length; p++)
            {
                value[n, level, p] = -level * StepKwh * terminalPence;
            }
        }

        // One buffer for the whole plan, reused by every slot and level. (It was a stackalloc inside the loop, which C#
        // does not release until the method returns: ~0.8 MB for a two-day plan, against the 1 MB stack of the thread
        // NetDaemon calls this on, and a stack overflow cannot be caught. Only the allowed actions' entries are read,
        // and each is written first, so reusing it changes nothing.)
        double[] costAfter = new double[Actions.Length];
        for (int t = n - 1; t >= 0; t--)
        {
            AutoSlot slot = slots[t];
            for (int level = 0; level < levels; level++)
            {
                double soc = level * StepKwh;
                AutoAction[] allowed = PlanActions(slot, Allowed(slot, soc, battery), soc, stepped);

                // An action's outcome doesn't depend on the action before it, so each is simulated once.
                foreach (AutoAction action in allowed)
                {
                    Outcome o = Simulate(slot, stepped, soc, action, rebuyPence, arbitrageOk[t], eveningPence[t]);

                    // The charge a slot ends on is rarely a whole step. The cost ahead is read between the two steps either side of
                    // it (it is close to a straight line there), not at the nearer one: rounding gave away or took up to half a
                    // step (0.05 kWh, ~1.2p at 25p) with the action, enough to outweigh the losses of charging or the quarter
                    // penny between using charge and keeping it, and the plan took whichever way the rounding paid
                    // (2026-12-03, FlatPriceTests: it held full while the house imported, and bought a little to do so).
                    double position = Math.Clamp(o.SocEnd / StepKwh, 0, levels - 1);
                    int lower = Math.Max(0, Math.Min((int)Math.Floor(position), levels - 2));
                    int upper = Math.Min(lower + 1, levels - 1);
                    double fraction = position - lower;
                    costAfter[(int)action] = o.DecisionPence
                        + (value[t + 1, lower, (int)action] * (1 - fraction)) + (value[t + 1, upper, (int)action] * fraction);
                }

                for (int p = 0; p < Actions.Length; p++)
                {
                    double best = double.MaxValue;
                    int bestAction = 0;
                    foreach (AutoAction action in allowed)
                    {
                        double cost = costAfter[(int)action] + (p != (int)action ? SwitchPence : 0);
                        if (cost < best - 1e-9)
                        {
                            best = cost;
                            bestAction = (int)action;
                        }
                    }

                    value[t, level, p] = best;
                    choice[t, level, p] = bestAction;
                }
            }
        }

        // Walk forward from the real charge.
        List<PlannedSlot> planned = [];
        double socNow = Math.Clamp(socKwh, 0, battery.CapacityKwh);
        int previous = (int)(currentAction ?? AutoAction.SelfUse);
        double total = 0;
        List<Outcome> outcomes = [];
        List<AutoAction> chosen = [];
        for (int t = 0; t < n; t++)
        {
            int level = Math.Clamp((int)Math.Round(socNow / StepKwh), 0, levels - 1);
            AutoAction action = Actions[choice[t, level, previous]];
            Outcome o = Simulate(slots[t], battery, socNow, action, rebuyPence, arbitrageOk[t], eveningPence[t]);

            // A "charge" under an "Aim no higher than" cap that buys nothing (the sun alone takes the battery to the cap) is self-use. The
            // DP picks it only to avoid the cost of changing action, but a controller that followed it would force-charge from the grid to
            // the cap whenever the sun came in under the forecast.
            if (action == AutoAction.Charge && slots[t].AimCapKwh != null)
            {
                double net = (slots[t].SolarKwh * battery.SolarMargin) - ((slots[t].LoadKwh * battery.LoadMargin) + slots[t].ReserveKwh);
                double fromGrid = Math.Max(0, (o.SocEnd - o.SocStart) / battery.ChargeEfficiency - Math.Max(0, net));
                if (fromGrid <= AimToleranceKwh)
                {
                    action = AutoAction.SelfUse;
                }
            }

            outcomes.Add(o);
            chosen.Add(action);
            total += o.CostPence;
            socNow = o.SocEnd;
            previous = (int)action;
        }

        for (int t = 0; t < n; t++)
        {
            Outcome o = outcomes[t];
            AutoSlot slot = slots[t];
            planned.Add(new PlannedSlot(slot.Start, slot.Hours, chosen[t], o.SocStart, o.SocEnd, slot.SolarKwh * battery.SolarMargin,
                slot.LoadKwh * battery.LoadMargin, o.Import, o.Export, o.Clipped, o.CostPence,
                explain ? Explain(slots, outcomes, chosen, t, battery, displayZone ?? TimeZoneInfo.Utc, arbitrageOk, evening) : string.Empty,
                slot.AimCapKwh));
        }

        return new AutoPlan(planned, total);
    }

    /// <summary>
    /// A margin on each VPP export event (owner, 2026-12-03, with the VPP planner's: <see cref="Vpp.VppEventPlanner.EnergyMarginKwh"/>
    /// or <see cref="Vpp.VppEventPlanner.EnergyMarginFraction"/> of the event's energy, whichever is more). Not enough for an event costs
    /// about £1.12 a kWh the event cannot export, too much about 24p, and the real sun and use are not known, so the plan prepares
    /// for a little more than the forecast says. It is laid over the event's slots as <see cref="AutoSlot.ReserveKwh"/>, extra
    /// use the battery covers, in proportion to their length. A slot the owner's override has taken over is left alone.
    /// </summary>
    internal static IReadOnlyList<AutoSlot> WithVppMargin(IReadOnlyList<AutoSlot> slots, AutoBattery battery)
    {
        List<AutoSlot>? result = null;
        int i = 0;
        while (i < slots.Count)
        {
            if (!slots[i].IsVppExport || slots[i].Rule is SlotRule.OwnerOverride)
            {
                i++;
                continue;
            }

            int end = i;
            double hours = 0;
            double energy = 0;
            while (end < slots.Count && slots[end].IsVppExport && slots[end].Rule is not SlotRule.OwnerOverride)
            {
                hours += slots[end].Hours;
                energy += ((battery.ExportLimitKw * slots[end].Hours) + (slots[end].LoadKwh * battery.LoadMargin)) / battery.DischargeEfficiency;
                end++;
            }

            double margin = Math.Max(Vpp.VppEventPlanner.EnergyMarginKwh, Vpp.VppEventPlanner.EnergyMarginFraction * energy);
            result ??= [.. slots];
            for (int k = i; k < end; k++)
            {
                result[k] = result[k] with { ReserveKwh = slots[k].ReserveKwh + (margin * slots[k].Hours / hours) };
            }

            i = end;
        }

        return result ?? slots;
    }

    /// <summary>Import prices within this of the plan's cheapest count as the cheapest rate.</summary>
    private const double CheapRateTolerancePence = 0.5;

    /// <summary>
    /// Limits what is bought above the cheapest rate (<see cref="AutoBattery.LimitThinTopUps"/>). The 8p rule
    /// (<see cref="ArbitrageAllowed"/>) judges the half hour exported in, against the cheapest price before it, so once the
    /// evening peak counted as a good export the plan bought at any price that made even a fraction of a penny: 25.6p to sell at
    /// 29.0p on a nearly full battery (0.6p a kWh), on 2026-12-09. So in a free slot above the cheapest rate, where nothing
    /// later pays <see cref="AutoBattery.MinArbitrageProfitPence"/> over this slot's own price after the losses, a grid charge
    /// stops at what the house will need from the battery: its later use in half hours dear enough to repay the losses of
    /// buying now (not use at this same price), less the sun, less what half hours cheaper than this one could still put in.
    /// The cheapest rate itself is not limited.
    /// </summary>
    internal static IReadOnlyList<AutoSlot> WithTopUpCaps(IReadOnlyList<AutoSlot> slots, AutoBattery battery)
    {
        // With "Aim no higher than" it applies whatever the switch says (2026-12-17): a top-up at the day rate for a fraction of a penny is
        // what filled the room the level is there to leave.
        if ((!battery.LimitThinTopUps && !AimNoHigherActive(battery)) || slots.Count == 0)
        {
            return slots;
        }

        double cheapest = slots.Min(s => s.ImportPence);
        double roundTrip = battery.ChargeEfficiency * battery.DischargeEfficiency;
        double keep = Math.Max(battery.FloorKwh, battery.TargetKwh);
        List<AutoSlot> result = [.. slots];
        for (int t = 0; t < slots.Count; t++)
        {
            AutoSlot slot = slots[t];
            if (!IsFreeSlot(slot) || slot.ImportPence <= cheapest + CheapRateTolerancePence || slot.FreeImportKwh > 0 || slot.PowerUp != null)
            {
                continue;
            }

            bool paysToSell = false;
            for (int j = t + 1; j < slots.Count && !paysToSell; j++)
            {
                double worth = slots[j].ExportPence + (slots[j].IsVppExport ? VppPencePerKwh : slots[j].PowerDown?.PencePerKwh ?? 0);
                paysToSell = worth - (slot.ImportPence / roundTrip) >= battery.MinArbitrageProfitPence;
            }

            if (paysToSell)
            {
                continue;
            }

            // What the battery must hold after this slot, worked back from the end of the plan.
            double need = 0;
            for (int j = slots.Count - 1; j > t; j--)
            {
                AutoSlot later = slots[j];
                double net = (later.LoadKwh * battery.LoadMargin) + later.ReserveKwh - (later.SolarKwh * battery.SolarMargin);

                // Use counts only where it costs enough more than now to repay the losses of buying ahead for it. At this price,
                // or near it, it may as well be bought when it is used.
                bool worthBuyingFor = (later.ImportPence + (later.PowerDown?.PencePerKwh ?? 0)) * roundTrip > slot.ImportPence;
                double draw = net <= 0 ? net * battery.ChargeEfficiency
                    : later.CarCharging || !worthBuyingFor ? 0
                    : net / battery.DischargeEfficiency;
                double refill = later.ImportPence < slot.ImportPence - CheapRateTolerancePence
                    ? battery.ChargeKw * later.Hours * battery.ChargeEfficiency
                    : 0;
                // Never more than the battery can hold above its target: a longer shortfall cannot be bought for ahead of it, and
                // carried back through a cheap night it would justify a top-up the day before.
                need = Math.Clamp(need + draw - refill, 0, Math.Max(0, battery.CapacityKwh - keep));
            }

            result[t] = slot with { ChargeCapKwh = Math.Min(battery.CapacityKwh, keep + need) };
        }

        return result;
    }

    /// <summary>Whether "Aim no higher than" applies: a level under the capacity and over the floor and the target (otherwise it is no limit).</summary>
    public static bool AimNoHigherActive(AutoBattery battery) =>
        battery.MaxKwh > 0 && battery.MaxKwh < battery.CapacityKwh - 1e-6 && battery.MaxKwh > Math.Max(battery.FloorKwh, battery.TargetKwh) + 1e-6;

    /// <summary>How many times the plan is capped and made again at most: the first caps come from the forecast, the rest correct what it got wrong.</summary>
    private const int MaxAimPasses = 6;

    /// <summary>Peaks within this of the level count as at it.</summary>
    private const double AimToleranceKwh = 0.05;

    /// <summary>
    /// "Aim no higher than" (owner, 2026-12-14: what the plan "targets as what it would reach at a max during the day, so import plus solar
    /// etc.", "only advisory"; Kevin on Flux would use 95% for headroom for more sun than forecast, since on 2026-12-10/11 his plan charged
    /// to 100% overnight and the sun then had to be sold at about 10.6p). For each local day whose highest planned charge (<paramref name="plan"/>,
    /// the plan made with the caps so far) is over <see cref="AutoBattery.MaxKwh"/>, it limits the grid charging in the run-up to that peak
    /// so the peak lands at the level, and returns the slots with those caps, or null if nothing changes. The plan is then made again.
    /// <list type="bullet">
    /// <item>The run-up is the day from its start to its peak (its last slot within 0.05 kWh of the highest). Every free slot in it is
    /// capped, charging or not, or the plan would simply buy the same energy at a dearer rate (Flux's 25.6p instead of the 15.5p night).</item>
    /// <item>It only limits the grid charging. Sun beyond the level is sold by the ceiling laid over the final plan (<see cref="WithCeiling"/>).</item>
    /// <item>A slot's cap is the level minus the sun still to come: the surplus the forecast puts in the battery from the end of that slot to the
    /// end of the day, counted as if the battery had room (the plan's own peak cannot be used: a full battery hides how much sun it
    /// turned away, so "peak less level" under-cuts). Grid charging fills to there and the sun's own excess is never held back
    /// (<see cref="AutoSlot.ChargeCapKwh"/> already works so), so solar is never exported or wasted to stay under the level. Later passes,
    /// made from the capped plan, cut further by whatever excess is left (more use than the path assumed, say).</item>
    /// <item>It cannot cut what is not imported: with the forecast sun alone over the level the caps leave nothing to charge and the day
    /// keeps its peak.</item>
    /// <item>Imports that clearly pay are left alone: a VPP export event's preparation (the day's level is raised to what the battery must
    /// still hold for an event or a good export after the peak, see below), a booked Happy Hour, a joined Power Up, the owner's charge
    /// boosts and any battery rule (not free slots), and a day whose run-up holds one is not touched. A good export is one in a half hour
    /// where the 8p rule allows it <b>and</b> importing costs less than exporting pays (the same words the reasons use); Flux's evening
    /// peak, where import costs more than export pays, is not one.</item>
    /// <item>A cap never goes under the floor or the target, nor under the target plus what the house takes before the sun is over it (with
    /// the plan's usual margin, <paramref name="useMargin"/>): that charge is gone before the sun needs the room. Until 2026-12-17 a night before a
    /// very sunny day was capped at the target itself, and every such morning took the battery from 20% to 15%.</item>
    /// </list>
    /// </summary>
    internal static IReadOnlyList<AutoSlot>? WithAimNoHigherCaps(IReadOnlyList<AutoSlot> slots, AutoPlan plan, AutoBattery battery, TimeZoneInfo zone,
        bool correcting, double useMargin)
    {
        int n = slots.Count;
        if (!AimNoHigherActive(battery) || n == 0 || plan.Slots.Count != n)
        {
            return null;
        }

        IReadOnlyList<PlannedSlot> planned = plan.Slots;
        bool[] arbitrageOk = ArbitrageAllowed(slots, battery);
        double level = battery.MaxKwh;
        double keep = Math.Max(battery.FloorKwh, battery.TargetKwh);
        List<AutoSlot>? result = null;

        // Local days, in order.
        int[] dayOf = new int[n];
        for (int i = 0; i < n; i++)
        {
            dayOf[i] = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(slots[i].Start, zone).DateTime).DayNumber;
        }

        int first = 0;
        while (first < n)
        {
            int last = first;
            while (last + 1 < n && dayOf[last + 1] == dayOf[first])
            {
                last++;
            }

            int dayStart = first;
            int dayEnd = last;
            first = last + 1;

            double peak = double.MinValue;
            for (int i = dayStart; i <= dayEnd; i++)
            {
                peak = Math.Max(peak, planned[i].SocEndKwh);
            }

            if (peak <= level + AimToleranceKwh)
            {
                continue;
            }

            int p = dayEnd;
            while (planned[p].SocEndKwh < peak - AimToleranceKwh)
            {
                p--;
            }

            // The run-up: every slot of the day up to the peak. It is not only the climb straight to the peak: a night's charge may be
            // followed by a dip (the battery covering the house at dawn) and refilled by the sun to the same height, and it is the night's
            // charge that is imported. Each slot's own cap (below) says how high it may go, so a slot that was never going to matter is
            // not cut.
            int r = dayStart;

            // A day whose run-up has a charge that clearly pays is left as it is.
            bool exemptCharge = false;
            for (int k = r; k <= p && !exemptCharge; k++)
            {
                exemptCharge = planned[k].Action == AutoAction.Charge
                    && (!IsFreeSlot(slots[k]) || slots[k].IsVppExport || slots[k].FreeImportKwh > 0 || slots[k].PowerUp != null);
            }

            if (exemptCharge)
            {
                continue;
            }

            // What the battery must still hold at the peak for an export that clearly pays after it (a VPP event, or a good export), until
            // the next time it is topped up from the grid: the day's level is no lower than that.
            int refill = n;
            for (int k = p + 1; k < n; k++)
            {
                if (planned[k].Action == AutoAction.Charge && GridStoredKwh(slots[k], planned[k], battery) > AimToleranceKwh)
                {
                    refill = k;
                    break;
                }
            }

            int lastGoodExport = -1;
            for (int k = p + 1; k < refill; k++)
            {
                if (planned[k].Action == AutoAction.Export && (slots[k].IsVppExport || (arbitrageOk[k] && slots[k].ImportPence < slots[k].ExportPence)))
                {
                    lastGoodExport = k;
                }
            }

            double owed = lastGoodExport < 0
                ? 0
                : battery.FloorKwh + Math.Max(0, planned[p].SocEndKwh - Math.Max(battery.FloorKwh, planned[lastGoodExport].SocEndKwh));
            double dayLevel = Math.Max(level, owed);
            if (peak <= dayLevel + AimToleranceKwh)
            {
                continue;
            }

            double excess = peak - dayLevel;
            bool IsGridCharge(int k) => planned[k].Action == AutoAction.Charge && GridStoredKwh(slots[k], planned[k], battery) > AimToleranceKwh;

            for (int k = r; k <= p; k++)
            {
                AutoSlot slot = slots[k];
                if (!IsFreeSlot(slot) || slot.IsVppExport || slot.FreeImportKwh > 0 || slot.PowerUp != null)
                {
                    continue;
                }

                // The sun still to come after this slot, to the end of the day: the most the forecast adds to the charge from here, with the
                // house taking what it uses on the way (as if the battery had room).
                double path = 0;
                double sun = 0;
                double usedPath = 0;
                double lowest = 0;
                double usedFirst = 0;
                for (int j = k + 1; j <= dayEnd; j++)
                {
                    double padded = (slots[j].SolarKwh * battery.SolarMargin) - ((slots[j].LoadKwh * useMargin) + slots[j].ReserveKwh);
                    usedPath += padded > 0 ? padded * battery.ChargeEfficiency : padded / battery.DischargeEfficiency;
                    lowest = Math.Min(lowest, usedPath);
                    double net = (slots[j].SolarKwh * battery.SolarMargin) - ((slots[j].LoadKwh * battery.LoadMargin) + slots[j].ReserveKwh);
                    path += net > 0 ? net * battery.ChargeEfficiency : net / battery.DischargeEfficiency;
                    if (path > sun)
                    {
                        sun = path;
                        usedFirst = -lowest;
                    }
                }

                double cap = dayLevel - sun;
                // Made again from a capped plan, every cap of the run-up comes down by what is left over. All of them alike: until 2026-12-17
                // each slot was capped at its own planned charge less the excess, which tied each half hour of the night to the plan's order,
                // so the controller kept stopping at the first slots' low caps and the charge ran out of cheap rate.
                if (correcting && slot.AimCapKwh is { } before)
                {
                    cap = Math.Min(cap, before - excess);
                }

                cap = Math.Min(battery.CapacityKwh, Math.Max(Math.Min(keep + usedFirst, dayLevel), cap));
                double current = slot.AimCapKwh ?? double.MaxValue;
                if (cap < current - 1e-6)
                {
                    result ??= [.. slots];
                    result[k] = slot with { ChargeCapKwh = Math.Min(cap, slot.ChargeCapKwh ?? double.MaxValue), AimCapKwh = cap };
                }
            }
        }

        return result;
    }

    /// <summary>The charge a grid charge in a slot put into the battery (what the plan stored beyond the sun's own surplus).</summary>
    private static double GridStoredKwh(AutoSlot slot, PlannedSlot planned, AutoBattery battery)
    {
        double toBattery = Math.Max(0, planned.SocEndKwh - planned.SocStartKwh) / battery.ChargeEfficiency;
        double net = (slot.SolarKwh * battery.SolarMargin) - ((slot.LoadKwh * battery.LoadMargin) + slot.ReserveKwh);
        return Math.Max(0, toBattery - Math.Max(0, net)) * battery.ChargeEfficiency;
    }

    /// <summary>
    /// Marks the half hours between the night's cheap rate ending and the sun coming up, in which a battery above its target
    /// covers the house (<see cref="AutoSlot.RunFromBattery"/>): no holding or buying, so the morning's sun has somewhere to go
    /// even when it was forecast too low. The sun counts as up from the first half hour in which the best of the recent days
    /// (<paramref name="bestSolarKwhPerHour"/>, by local hour) would cover the house, not from the forecast, which is the thing
    /// being allowed for; and never later than noon. Nothing is marked on a tariff with no night rate, or with a VPP export
    /// event within a day (it must be bought for).
    /// </summary>
    public static IReadOnlyList<AutoSlot> WithMorningSelfUse(IReadOnlyList<AutoSlot> slots, Func<int, double> bestSolarKwhPerHour, TimeZoneInfo zone)
    {
        if (slots.Count == 0)
        {
            return slots;
        }

        double cheapest = slots.Min(s => s.ImportPence);
        if (slots.Max(s => s.ImportPence) <= cheapest + CheapRateTolerancePence)
        {
            return slots;
        }

        DateTime Local(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, zone).DateTime;

        // The time of day the night's cheap rate ends: the latest end, before noon, of a half hour at the cheapest price.
        // A smart-charge dispatch is priced at the cheap rate but says nothing about when the night rate ends.
        int nightEnds = slots.Where(s => !s.OctopusDispatch && s.ImportPence <= cheapest + CheapRateTolerancePence)
            .Select(s => (int)Local(s.Start.AddHours(s.Hours)).TimeOfDay.TotalMinutes)
            .Where(minutes => minutes > 0 && minutes <= MorningEndsMinutes)
            .DefaultIfEmpty(-1)
            .Max();
        if (nightEnds < 0)
        {
            return slots;
        }

        HashSet<DateTime> sunUp = [];
        List<AutoSlot> result = [.. slots];
        for (int i = 0; i < slots.Count; i++)
        {
            AutoSlot slot = slots[i];
            DateTime local = Local(slot.Start);
            int minute = (int)local.TimeOfDay.TotalMinutes;
            if (minute < nightEnds || minute >= MorningEndsMinutes || sunUp.Contains(local.Date))
            {
                continue;
            }

            if (bestSolarKwhPerHour(local.Hour) * slot.Hours >= slot.LoadKwh)
            {
                sunUp.Add(local.Date);
                continue;
            }

            if (slot.ImportPence > cheapest + CheapRateTolerancePence
                && !slots.Any(s => s.IsVppExport && s.Start >= slot.Start && s.Start - slot.Start <= VppPreparationHorizon))
            {
                result[i] = slot with { RunFromBattery = true };
            }
        }

        return result;
    }

    /// <summary>Local noon, in minutes: the latest the morning is taken to last.</summary>
    private const int MorningEndsMinutes = 12 * 60;

    /// <summary>
    /// What an action does to a slot whose solar and use are known (no planning margins), for replaying the past. The
    /// action is the one the slot's rule and the car allow, as on the real battery.
    /// </summary>
    internal static (AutoAction Action, double SocEnd, double Import, double Export, double Clipped, double CostPence) Execute(
        AutoSlot slot, AutoBattery battery, double soc, AutoAction wanted)
    {
        AutoAction[] allowed = Allowed(slot, soc, battery);
        AutoAction action = allowed.Contains(wanted) ? wanted : allowed[0];
        Outcome o = Simulate(slot, battery, soc, action, rebuyPence: 0, withMargins: false);
        return (action, o.SocEnd, o.Import, o.Export, o.Clipped, o.CostPence);
    }

    /// <summary>The slots after a VPP event, <paramref name="Start"/> to <paramref name="End"/> (exclusive), that the battery should carry; <paramref name="EventFirst"/> is the event's first slot.</summary>
    internal sealed record EveningStretch(int EventFirst, int Start, int End);

    /// <summary>
    /// The stretch after each VPP event until power is cheap again or the sun covers the house (owner, 2026-12-03): from the event's last
    /// slot to the first slot priced under <see cref="EveningCheapRatio"/> of what it cost when the event ended, with the sun above the
    /// house, or inside another event, whichever is first (the end of the plan if none is). An event an owner's override has taken over has none.
    /// </summary>
    internal static List<EveningStretch> EveningStretches(IReadOnlyList<AutoSlot> slots, AutoBattery battery)
    {
        List<EveningStretch> stretches = [];
        int i = 0;
        while (i < slots.Count)
        {
            if (!slots[i].IsVppExport || slots[i].Rule is SlotRule.OwnerOverride)
            {
                i++;
                continue;
            }

            int first = i;
            while (i < slots.Count && slots[i].IsVppExport && slots[i].Rule is not SlotRule.OwnerOverride)
            {
                i++;
            }

            double endPrice = slots[i - 1].ImportPence;
            int k = i;
            while (k < slots.Count && !slots[k].IsVppExport
                && !(slots[k].SolarKwh > 0 && slots[k].SolarKwh * battery.SolarMargin >= slots[k].LoadKwh * battery.LoadMargin)
                && slots[k].ImportPence >= endPrice * EveningCheapRatio)
            {
                k++;
            }

            if (k > i)
            {
                stretches.Add(new EveningStretch(first, i, k));
            }
        }

        return stretches;
    }

    /// <summary>
    /// For each slot, whether buying power to export it there makes a decent profit (<see cref="AutoBattery.MinArbitrageProfitPence"/>):
    /// the slot's export price, plus a VPP event's bonus (an event is simply a very high export price, owner 2026-12-03), less the
    /// cheapest import at or before it divided by the round trip. Where it does, battery energy exported is credited at its full
    /// price even while importing is cheaper than exporting, so the plan tops the battery up for it, in the cheapest slots before
    /// it and, between slots of one price, the latest (a tie goes to waiting). Where it does not, the 2026-12-01 rule stands:
    /// no import-then-export for a few pence. A VPP slot is always allowed, so a price of import that is higher than any bonus
    /// can never cap the export of charge the battery already holds.
    /// </summary>
    public static bool[] ArbitrageAllowed(IReadOnlyList<AutoSlot> slots, AutoBattery battery)
    {
        bool[] allowed = new bool[slots.Count];
        double roundTrip = battery.ChargeEfficiency * battery.DischargeEfficiency;
        double cheapestImport = double.MaxValue;
        for (int i = 0; i < slots.Count; i++)
        {
            cheapestImport = Math.Min(cheapestImport, slots[i].ImportPence);
            double exportPence = slots[i].ExportPence + (slots[i].IsVppExport ? VppPencePerKwh : 0);
            allowed[i] = slots[i].IsVppExport || exportPence - (cheapestImport / roundTrip) >= battery.MinArbitrageProfitPence;
        }

        return allowed;
    }

    /// <summary>
    /// The most a kWh exported from the battery is credited with when planning (not a VPP event): a little less than
    /// keeping it, so buying power to export it again is always a small loss, never a tie, and charge is not dumped
    /// at the end of the plan to be bought back.
    /// </summary>
    public static double RebuyPencePerKwh(IReadOnlyList<AutoSlot> slots, AutoBattery battery) =>
        (TerminalPencePerKwh(slots, battery) - 0.25) / battery.DischargeEfficiency;

    /// <summary>
    /// What a kWh left in the battery at the end of the plan is counted as worth: what using it would save at the
    /// cheapest import price seen (what comes out of the battery, at that price), less a quarter penny, so using it
    /// is never worse than keeping it and charging just to hold charge is a loss, never a tie.
    /// <para>
    /// It used to be what the kWh costs to buy at that price (the price over the charging efficiency). That is the
    /// right ceiling, but it is not a value: a bought kWh comes out only at the discharge efficiency, so it is worth
    /// more at the end of the plan than anything it can ever save. On flat prices that made keeping charge beat using
    /// it: 26.7p a kWh held against 24.3p saved at 25.6p import, so the plan held whatever it had (and, helped by the
    /// rounding of the 0.1 kWh grid, bought a little to hold at full) while the house imported at the full rate
    /// (2026-12-03, <c>FlatPriceTests</c>). The use value is always the lower of the two, since the two efficiencies
    /// multiply to under 1, so it is the one that is right to use. On Intelligent Go the cheapest price is 7.6p, so this
    /// moves the end value from 7.8p to 7.0p a kWh.
    /// </para>
    /// </summary>
    public static double TerminalPencePerKwh(IReadOnlyList<AutoSlot> slots, AutoBattery battery) =>
        slots.Count == 0 ? 0 : (slots.Min(s => s.ImportPence) * battery.DischargeEfficiency) - 0.25;

    /// <summary>The plan's cost less what the charge it leaves is worth: what the planner makes smallest.</summary>
    public static double NetCostPence(AutoPlan plan, IReadOnlyList<AutoSlot> slots, AutoBattery battery) =>
        plan.CostPence - ((plan.Slots.Count > 0 ? plan.Slots[^1].SocEndKwh : 0) * TerminalPencePerKwh(slots, battery));

    /// <summary>The actions a slot allows: a battery rule outside the Auto zone decides for it; the car must never be fed from the battery; a VPP export event discharges.</summary>
    private static AutoAction[] Allowed(AutoSlot slot, double soc, AutoBattery battery)
    {
        AutoAction[] actions = AllowedByRules(slot, soc);

        // Already holding what the house needs: nothing more is bought at this price (WithTopUpCaps).
        if (slot.ChargeCapKwh is { } cap && soc >= cap - 1e-6)
        {
            AutoAction[] kept = [.. actions.Where(a => a != AutoAction.Charge)];
            actions = kept.Length > 0 ? kept : [AutoAction.Hold];
        }

        // "Aim no higher than" (owner, 2026-12-17: the level is "the highest level the battery will get to at all that day, including
        // solar"): a battery over what leaves room for the sun still to come is used, not held. Holding it there while the house imported kept
        // the room for the evening's sale at 29p against 25.6p, and the sun had nowhere to go (the plan even held at 100% with the level at 97%).
        if (slot.AimCapKwh is { } aimCap && IsFreeSlot(slot) && !slot.CarCharging && soc > aimCap + AimToleranceKwh)
        {
            AutoAction[] kept = [.. actions.Where(a => a is not (AutoAction.Hold or AutoAction.FeedIn))];
            actions = kept.Length > 0 ? kept : [AutoAction.SelfUse];
        }

        // The morning, before the sun: a battery above its target covers the house rather than holding or buying (WithMorningSelfUse).
        if (slot.RunFromBattery && IsFreeSlot(slot) && !slot.IsVppExport && !slot.CarCharging && slot.PowerDown == null
            && slot.PowerUp == null && slot.FreeImportKwh <= 0 && soc > Math.Max(battery.FloorKwh, battery.TargetKwh) + 1e-6)
        {
            AutoAction[] kept = [.. actions.Where(a => a is AutoAction.SelfUse or AutoAction.Export)];
            actions = kept.Length > 0 ? kept : actions;
        }

        // In a joined Power Down nothing is bought that need not be (owner, 2026-12-08): no charging, and no feed-in first (which
        // grid-charges), unless the battery is down at its floor. The owner's own charge boost still wins.
        if (slot.PowerDown != null && slot.Rule is not SlotRule.OwnerOverride { ByMode: true } && soc > battery.FloorKwh + 1e-6)
        {
            AutoAction[] kept = [.. actions.Where(a => a is not (AutoAction.Charge or AutoAction.FeedIn))];
            return kept.Length > 0 ? kept : [slot.CarCharging ? AutoAction.Hold : AutoAction.SelfUse];
        }

        return actions;
    }

    private static AutoAction[] AllowedByRules(AutoSlot slot, double soc)
    {
        AutoAction[] actions;
        if (slot.Rule is SlotRule.OwnerOverride owner)
        {
            // The owner's override beats a VPP export event (it is their call, and the page warned them); the rule inside decides.
            actions = ActionsFor(owner.Inner, soc);
            if (owner.NoExport)
            {
                actions = [.. actions.Where(a => a is not (AutoAction.Export or AutoAction.FeedIn))];
                if (actions.Length == 0)
                {
                    actions = [AutoAction.SelfUse];
                }
            }
        }
        else
        {
            // A VPP export event is a very high export price (the tariff's plus Axle's bonus), so in a free stretch the plan chooses by
            // that price like any other: topping up for it, and then exporting, because nothing else earns as much (owner, 2026-12-03:
            // "VPP preparation isn't anything special"). Where a battery rule fixes the slot the controller discharges whatever it says,
            // so the plan shows that.
            actions = slot.IsVppExport && slot.Rule is not SlotRule.Free ? [AutoAction.Export] : ActionsFor(slot.Rule, soc);
        }

        // A booked Happy Hour, or a joined Power Up: grid power is free (or paid back), so the battery fills or waits, and never feeds the
        // house or the grid in it (in a Power Up that would cost nothing either way, and only wear the battery). A battery rule or an
        // owner's override that fixes the slot is left as it is (the controller follows those, not the plan).
        if (slot.CarCharging || ((slot.FreeImportKwh > 0 || (slot.PowerUp != null && !slot.IsVppExport)) && IsFreeSlot(slot)))
        {
            AutoAction[] safe = [.. actions.Where(a => a is AutoAction.Charge or AutoAction.Hold)];
            return safe.Length > 0 ? safe : [AutoAction.Hold];
        }

        // A charger that follows surplus (Hypervolt Eco, Super Eco) reads a forced export as solar and charges the car from it, so the
        // export would go into the car (2026-12-04). Only where the plan is free: a battery rule, an owner's override and a VPP export event
        // (where the car's charging is paused instead) command the export whatever the car does, and the plan shows that.
        if (slot.CarAbsorbsExport && slot.Rule is SlotRule.Free && !slot.IsVppExport)
        {
            AutoAction[] kept = [.. actions.Where(a => a is not (AutoAction.Export or AutoAction.FeedIn))];
            return kept.Length > 0 ? kept : [AutoAction.SelfUse];
        }

        return actions;
    }

    /// <summary>
    /// What the plan may choose among, from what the slot allows. Two cuts, both only where the choice would be a mistake:
    /// feed-in first only on a full battery, because the controller sends that mode only then (<see cref="FeedInGate"/>: below it the inverter
    /// grid-charges at the peak rate, so it is sent self-use instead), and the model of it below full is a grid charge that ties with
    /// "charge" and so was chosen where charging was meant, only to be refused by the gate; and "charge" on a full battery, which
    /// takes nothing and so is only "hold" under another name (the plan read "charging" while it bought the house's power). Full here
    /// is <see cref="ChargeTaper.FullForChargingPercent"/> and over, not only exactly 100%: the battery, held at 100%, drifts to 99%, and
    /// Force Charge at 99% draws 0 W, so a top-up there was 29 minutes of useless command and, tripping the not-charging alert, a 05:21
    /// push notification on 2026-12-05 and 06 (HOME-ASSISTANT.md gotcha 61).
    /// Replays of the past (<see cref="Execute"/>) keep every action the rule allows.
    /// </summary>
    private static AutoAction[] PlanActions(AutoSlot slot, AutoAction[] allowed, double soc, AutoBattery battery)
    {
        // Run below the target by a day that used more than planned: filled back to it while power is cheap (owner, 2026-12-17: the line "should not
        // go below 20%"). Only then: at a dearer rate it is left until Never below.
        if (slot.FillToTarget && IsFreeSlot(slot) && soc < battery.TargetKwh - 1e-6 && allowed.Contains(AutoAction.Charge))
        {
            return [AutoAction.Charge];
        }

        // At the target at the cheap rate, "self-use" in the plan is the house on the grid, but the inverter would go on discharging, be filled back, and
        // round again. So it is held there.
        if (slot.FillToTarget && IsFreeSlot(slot) && soc < battery.TargetKwh + (battery.CapacityKwh * 0.01) - 1e-6
            && slot.SolarKwh * battery.SolarMargin < (slot.LoadKwh * battery.LoadMargin) + slot.ReserveKwh)
        {
            allowed = [.. allowed.Where(a => a is AutoAction.Charge or AutoAction.Hold)];
            return allowed.Length > 0 ? allowed : [AutoAction.Hold];
        }

        bool full = IsFullForCharging(soc, battery);
        bool nearlyFull = soc >= (battery.CapacityKwh * FeedInGate.MinimumChargePercent / 100) - 1e-6;

        // Below the soft target the battery never exports or feeds in first (2026-12-04): those send its energy to the grid, and nothing
        // below the target is spare. Only where the plan is free: a battery rule or the owner's override fixes the slot as it always did.
        bool belowTarget = IsFreeSlot(slot) && battery.TargetKwh > battery.FloorKwh + 1e-9 && soc < battery.TargetKwh - 1e-6;

        // The export cap of the second pass over a soft target's band (PlanPrepared). Export is clipped in Simulate, so it is only dropped
        // here where it could add nothing; hold and feed-in first send the sun's surplus to the grid whatever the battery has room for, so
        // they are dropped where that alone is more than the cap: otherwise the plan would sell, at the day's export price, sun that the hard
        // plan stored, and cover the house from the band later (the same substitution, through the sun).
        bool exportCapped = false;
        bool surplusOverCap = false;
        if (slot.ExportCapKwh is { } cap)
        {
            double net = (slot.SolarKwh * battery.SolarMargin) - ((slot.LoadKwh * battery.LoadMargin) + slot.ReserveKwh);
            exportCapped = cap - Math.Max(0, net) < MinBatteryExportKwh;
            surplusOverCap = Math.Min(Math.Max(0, net), battery.ExportLimitKw * slot.Hours) > cap + ExportCapToleranceKwh;
        }

        // With only the house's own use left above the target (WithHouseReserve) there is nothing to sell. It must not even be labelled an
        // export: the controller force-discharges on the label alone.
        bool keptForHouse = slot.KeepForHouseKwh > 0
            && ((soc - Math.Max(battery.FloorKwh, battery.TargetKwh) - slot.KeepForHouseKwh) * battery.DischargeEfficiency)
                - Math.Max(0, (slot.LoadKwh * battery.LoadMargin) + slot.ReserveKwh - (slot.SolarKwh * battery.SolarMargin)) < MinBatteryExportKwh;

        // At the "Aim no higher than" level with the sun over the house: self-use would go on storing it, so it is held, and the sun is sold.
        if (slot.CeilingKwh is { } ceiling && soc >= ceiling - AimToleranceKwh - 1e-6
            && (slot.SolarKwh * battery.SolarMargin) > (slot.LoadKwh * battery.LoadMargin) + slot.ReserveKwh)
        {
            AutoAction[] still = [.. allowed.Where(a => a == AutoAction.Export && !keptForHouse && !exportCapped)];
            return [AutoAction.Hold, .. still];
        }

        AutoAction[] kept = [.. allowed.Where(a => (nearlyFull || a != AutoAction.FeedIn) && (!full || a != AutoAction.Charge)
            && !(keptForHouse && a == AutoAction.Export)
            && !(belowTarget && a is AutoAction.Export or AutoAction.FeedIn)
            && !(exportCapped && a == AutoAction.Export)
            && !(surplusOverCap && a is AutoAction.Hold or AutoAction.FeedIn))];
        return kept.Length > 0 ? kept : allowed;
    }

    /// <summary>An export that would send the grid less battery energy than this is no export (the same threshold as the "export the battery can't make" penalty).</summary>
    private const double MinBatteryExportKwh = 0.01;

    /// <summary>Rounding on an export cap: the plan's own figures are doubles, and a plan must not be refused its own export.</summary>
    private const double ExportCapToleranceKwh = 1e-6;

    /// <summary>At or over <see cref="ChargeTaper.FullForChargingPercent"/> of capacity: the battery takes next to nothing, so nothing is bought to charge it.</summary>
    private static bool IsFullForCharging(double soc, AutoBattery battery) =>
        soc >= (battery.CapacityKwh * ChargeTaper.FullForChargingPercent / 100) - 1e-6;

    /// <summary>
    /// A slot the plan chooses freely: no battery rule fixes it (an owner's override that only forbids export still leaves it free). A level
    /// that charges, discharges or holds is not free, even inside its band: the owner's action fixes the slot, so the soft-target dip, a Happy
    /// Hour's or Power Up's filter, the aim caps and the other free-slot rules leave it alone, as they leave a charge or discharge action alone.
    /// </summary>
    private static bool IsFreeSlot(AutoSlot slot) =>
        slot.Rule is SlotRule.Free or SlotRule.OwnerOverride { Inner: SlotRule.Free };

    /// <summary>Half a 0.1 kWh step: a charge this close to a level is at it (the planner's charge steps are not whole percents).</summary>
    private const double LevelToleranceKwh = 0.05;

    private static AutoAction[] LevelActions(SlotRule.Level level, double soc)
    {
        bool below = soc < level.TargetKwh - LevelToleranceKwh;
        bool above = soc > level.TargetKwh + LevelToleranceKwh;
        if (level.ChargeUp && below)
        {
            return [AutoAction.Charge];
        }

        if (level.DischargeDown && above)
        {
            // With no-export on the override this is filtered to self-use: the house uses the battery down to the level.
            return [AutoAction.Export];
        }

        if (level.Hold && ((level.ChargeUp && level.DischargeDown) || (level.ChargeUp && !above) || (level.DischargeDown && !below)))
        {
            return [AutoAction.Hold];
        }

        return ActionsFor(level.Underlying, soc);
    }

    private static AutoAction[] ActionsFor(SlotRule rule, double soc) => rule switch
    {
        SlotRule.SelfUseOnly => [AutoAction.SelfUse],
        SlotRule.HoldOnly => [AutoAction.Hold],
        SlotRule.Level level => LevelActions(level, soc),
        SlotRule.ChargeTo r => [soc < r.TargetKwh - 1e-9 ? AutoAction.Charge : AutoAction.SelfUse],
        SlotRule.ExportTo r => [soc > r.TargetKwh + 1e-9 ? AutoAction.Export : AutoAction.SelfUse],
        _ => Actions,
    };

    /// <param name="CostPence">What the slot really costs, at its real prices.</param>
    /// <param name="DecisionPence">What the planner weighs: the cost, less the battery-export rule below.</param>
    private readonly record struct Outcome(double SocStart, double SocEnd, double Import, double Export, double Clipped, double CostPence,
        double DecisionPence);

    /// <summary>One slot's energy flows for an action, as the inverter would behave.</summary>
    private static Outcome Simulate(AutoSlot slot, AutoBattery b, double soc, AutoAction action, double rebuyPence, bool arbitrageAllowed = false,
        double eveningPence = 0, bool withMargins = true)
    {
        double solar = slot.SolarKwh * (withMargins ? b.SolarMargin : 1);
        double load = (slot.LoadKwh * (withMargins ? b.LoadMargin : 1)) + (withMargins ? slot.ReserveKwh : 0);
        double exportCap = b.ExportLimitKw * slot.Hours;
        double chargeMax = b.ChargeKw * slot.Hours;
        double dischargeMax = b.DischargeKw * slot.Hours;
        double room = Math.Max(0, (Math.Min(b.CapacityKwh, slot.CeilingKwh ?? b.CapacityKwh) - soc) / b.ChargeEfficiency);

        // The soft target (2026-12-04). Only a free slot may draw the battery below it, and only to cover the house (self-use): an export
        // takes only what is above the target, as it always took only what was above the floor. A slot a battery rule fixes keeps the
        // target as its floor, so nothing about manual zones changes. With no band (target at or under the floor) the floors are one
        // floor and nothing below differs. The band is free (2026-12-16): nothing is charged for drawing it, and PlanPrepared's export
        // cap is what stops it being counted on to buy back an export.
        bool band = b.TargetKwh > b.FloorKwh + 1e-9;
        double aboveTarget = band ? b.TargetKwh : b.FloorKwh;
        double useFloor = band && IsFreeSlot(slot) && !slot.BandClosed ? b.FloorKwh : aboveTarget;
        double available = Math.Max(0, (soc - useFloor) * b.DischargeEfficiency);
        // What the house will use until power is cheap again is not for sale either (WithHouseReserve). It is measured from the end of this
        // slot, so the house's own draw in it comes off first.
        double ownUse = slot.KeepForHouseKwh > 0 ? Math.Max(0, load - solar) : 0;
        double availableToGrid = Math.Max(Math.Min(ownUse, available), (soc - aboveTarget - slot.KeepForHouseKwh) * b.DischargeEfficiency);

        double toBattery = 0, fromBattery = 0, import = 0, export = 0, clipped = 0;
        double net = solar - load;
        switch (action)
        {
            case AutoAction.SelfUse:
                if (net >= 0)
                {
                    toBattery = Math.Min(net, Math.Min(chargeMax, room));
                    double rest = net - toBattery;
                    export = Math.Min(rest, exportCap);
                    clipped = rest - export;
                }
                else
                {
                    fromBattery = Math.Min(-net, Math.Min(dischargeMax, available));
                    import = -net - fromBattery;
                }

                break;

            case AutoAction.Charge:
                toBattery = Math.Min(chargeMax, room);
                if (slot.ChargeCapKwh is { } cap)
                {
                    // The grid fills it only to the cap; the sun's own excess still goes in past that.
                    double toCap = Math.Max(0, (cap - soc) / b.ChargeEfficiency);
                    toBattery = Math.Min(toBattery, Math.Max(toCap, Math.Max(0, net)));
                }

                double surplus = net - toBattery;
                if (surplus >= 0)
                {
                    export = Math.Min(surplus, exportCap);
                    clipped = surplus - export;
                }
                else
                {
                    import = -surplus;
                }

                break;

            case AutoAction.Hold:
                export = Math.Min(Math.Max(net, 0), exportCap);
                clipped = Math.Max(net, 0) - export;
                import = Math.Max(-net, 0);
                break;

            case AutoAction.FeedIn:
            {
                // As the inverter really behaves (measured from the recorder, 2026-12-03, HOME-ASSISTANT.md gotcha 51): the battery
                // never discharges in this mode, so a house that uses more than the sun gives imports the difference; and below its
                // upper charge limit (100%) it charges at full rate from whatever is available, the grid included, with no sun at all.
                // Until 2026-12-03 this modelled the deficit as self-use and the charge as the sun's excess alone, so the plan saw no
                // import and chose it: 4.8 kWh were bought at 35.6p that morning.
                double excess = 0;
                if (net >= 0)
                {
                    export = Math.Min(net, exportCap);
                    excess = net - export;
                }
                else
                {
                    import = -net;
                }

                // Not from the grid at or over 98.5% (2026-12-06, gotcha 61): the battery takes next to nothing there, and the grid charge
                // modelled at 99% was the same top-up "charge" is no longer offered for, under another name. The sun's excess still goes in.
                double fromSun = Math.Min(excess, Math.Min(chargeMax, room));
                double fromGrid = IsFullForCharging(soc, b) ? 0 : Math.Min(chargeMax, room) - fromSun;
                toBattery = fromSun + fromGrid;
                import += fromGrid;
                clipped = excess - fromSun;
                break;
            }

            case AutoAction.Export:
                // Discharge as hard as the export limit allows once the house is covered, or less where a forced export is trimmed.
                // The trim is on the forced export only: solar surplus in the other modes goes out up to the limit.
                double forcedCap = ForcedExportCapKw(slot, b) * slot.Hours;
                fromBattery = Math.Min(Math.Min(dischargeMax, availableToGrid), Math.Max(0, forcedCap - net));
                if (slot.ExportCapKwh is { } exportCap2)
                {
                    // The second pass over a band sends no more to the grid than the hard-target plan did in this slot (PlanPrepared).
                    fromBattery = Math.Min(fromBattery, Math.Max(0, exportCap2 - net));
                }

                double toGrid = net + fromBattery;
                if (toGrid >= 0)
                {
                    export = Math.Min(toGrid, forcedCap);
                    clipped = toGrid - export;
                }
                else
                {
                    import = -toGrid;
                }

                break;
        }

        double socEnd = soc + (toBattery * b.ChargeEfficiency) - (fromBattery / b.DischargeEfficiency);
        // In a booked Happy Hour the import up to the allowance costs nothing. The slot keeps its price, so nothing else (the cheapest
        // import ahead, the value of charge left at the end) takes a free hour for a cheap tariff.
        double billed = Math.Max(0, import - slot.FreeImportKwh);
        double cost = (billed * slot.ImportPence) - (export * slot.ExportPence);
        double decision = cost;
        if (slot.IsVppExport)
        {
            cost -= Math.Max(0, export - import) * VppPencePerKwh;
            decision = cost;
        }

        // Octoplus sessions the house has joined (owner, 2026-12-08). Octopus pays on how far the net import (import less export) is from
        // the house's usual, which the app cannot read ahead, so the plan takes the usual as nothing: a price on the net, like a VPP
        // event's bonus. The choice is weighed with it both ways; the real cost only ever gains, since Octopus takes no points back.
        // A VPP export event comes first.
        if (slot.PowerDown is { } powerDown && !slot.IsVppExport)
        {
            double worth = powerDown.PencePerKwh;
            cost -= Math.Max(0, export - import) * worth;
            // Never sell what the house will need: with points an exported kWh could count for more than the house would pay to buy it
            // back, so for the choice it is held just under the slot's own import price.
            double exportWorth = Math.Min(worth, Math.Max(PowerDownKeepMarginPence, slot.ImportPence - slot.ExportPence - PowerDownKeepMarginPence));
            decision += (import * worth) - (export * exportWorth);
        }
        else if (slot.PowerUp != null && !slot.IsVppExport && slot.FreeImportKwh <= 0)
        {
            // A Power Up is the reverse, and what it pays a kWh is the import rate itself.
            cost -= Math.Max(0, import - export) * slot.ImportPence;
            decision -= (import - export) * slot.ImportPence;
        }

        // The owner's rule (2026-12-01): don't import then export just for a few pence. Battery energy sent to the
        // grid is credited at no more than it would cost to buy back (the cheapest import ahead, after losses both
        // ways), so charging cheaply to export later is worthless whenever it happens, while making room for solar
        // that would otherwise be lost still pays. Without it the plan charged to 100% overnight
        // to export at 12p in the morning, and on 12 July 2026 sat full of grid power as the sun came.
        // Not where the trade makes a decent profit (2026-12-03, ArbitrageAllowed): there the energy is credited in full, which is
        // what makes the plan top up for a VPP event or a good export price.
        if (!arbitrageAllowed && (b.NoArbitrageAllDay || slot.ImportPence < slot.ExportPence))
        {
            double batteryExport = Math.Max(0, export - Math.Max(0, net));
            decision += batteryExport * Math.Max(0, slot.ExportPence - rebuyPence);
        }

        // After a VPP event, until power is cheap again: every kWh imported counts dearer, so the plan keeps charge for the house
        // (EveningReserveFraction). All imports, charging included: otherwise it would buy at the peak after the event to hold for the
        // evening, which is only a loss (the same import, later, and 11% of the price gone to the charge and discharge).
        if (eveningPence > 0)
        {
            decision += billed * eveningPence;
        }

        // Wear: every kWh taken from the battery costs some of its life.
        decision += fromBattery / b.DischargeEfficiency * b.WearPencePerKwh;

        // An export the battery can't make (solar already fills the export limit) only throws away solar the battery
        // could have stored: never choose it over self-use for nothing.
        if (action == AutoAction.Export && fromBattery < 0.01)
        {
            decision += 0.5;
        }

        return new Outcome(soc, Math.Clamp(socEnd, 0, b.CapacityKwh), import, export, clipped, cost, decision);
    }

    /// <summary>
    /// How far under the slot's import price an export in a joined Power Down is held, points included, when the plan chooses (it also
    /// leaves surplus energy this much reason to go out in the session where export already pays more than import).
    /// </summary>
    private const double PowerDownKeepMarginPence = 1;

    /// <summary>The most a forced export in a slot may send out, in kW: the inverter's limit less any trim for it.</summary>
    public static double ForcedExportCapKw(AutoSlot slot, AutoBattery battery) => Math.Max(0, battery.ExportLimitKw - slot.ExportTrimKw);

    /// <summary><see cref="ExplainAction"/>, with what a Power Down changes about it.</summary>
    private static string Explain(IReadOnlyList<AutoSlot> slots, IReadOnlyList<Outcome> outcomes, IReadOnlyList<AutoAction> actions, int t,
        AutoBattery b, TimeZoneInfo zone, bool[] arbitrageOk, IReadOnlyList<EveningStretch> evening)
    {
        AutoSlot slot = slots[t];
        if (slot.PowerDown is { } session)
        {
            string window = $"Power Down {TimeZoneInfo.ConvertTime(session.Start, zone):HH:mm}-{TimeZoneInfo.ConvertTime(session.End, zone):HH:mm}";
            if (actions[t] == AutoAction.Export && !slot.IsVppExport)
            {
                return $"{window}: exporting at the full {b.ExportLimitKw:0.##} kW limit";
            }

            return $"{window}: {ExplainAction(slots, outcomes, actions, t, b, zone, arbitrageOk, evening)}";
        }

        if (slot.PowerUp is { } powerUp && !slot.IsVppExport && slot.FreeImportKwh <= 0 && IsFreeSlot(slot))
        {
            string window = $"Power Up {TimeZoneInfo.ConvertTime(powerUp.Start, zone):HH:mm}-{TimeZoneInfo.ConvertTime(powerUp.End, zone):HH:mm}";
            return actions[t] == AutoAction.Charge
                ? $"{window}: charging, as Octopus pays the import price back"
                : $"{window}: the battery waits and the house uses grid power, which Octopus pays back";
        }

        if (slot.FreeImportKwh > 0 && IsFreeSlot(slot))
        {
            return actions[t] == AutoAction.Charge
                ? "Happy Hour: charging while grid power is free"
                : "Happy Hour: grid power is free, so the battery waits";
        }

        if (actions[t] == AutoAction.Hold && slot.CeilingKwh is { } ceiling && b.CapacityKwh > 0 && outcomes[t].SocStart >= ceiling - AimToleranceKwh - 1e-6
            && slot.SolarKwh * b.SolarMargin > slot.LoadKwh * b.LoadMargin)
        {
            return $"Holding at {outcomes[t].SocStart / b.CapacityKwh * 100:0}%: as full as it should get today, so the spare sun goes to the grid (aim no higher than {b.MaxKwh / b.CapacityKwh * 100:0.#}%)";
        }

        // "Aim no higher than" is why a grid charge here stops, or does not start (2026-12-14).
        if (slot.AimCapKwh is { } aimCap && IsFreeSlot(slot) && !slot.IsVppExport && !slot.CarCharging && b.CapacityKwh > 0)
        {
            string aim = $"leaving room for more sun than forecast (aim no higher than {b.MaxKwh / b.CapacityKwh * 100:0.#}%)";
            if (actions[t] == AutoAction.Charge && outcomes[t].SocEnd >= aimCap - AimToleranceKwh)
            {
                return $"Charging only to {aimCap / b.CapacityKwh * 100:0.#}%: {aim}";
            }

            // A hold at the floor or the target is for the evening, not for the level.
            if (actions[t] == AutoAction.Hold && outcomes[t].SocStart >= aimCap - AimToleranceKwh
                && aimCap > Math.Max(b.FloorKwh, b.TargetKwh) + AimToleranceKwh)
            {
                return $"Holding at {outcomes[t].SocStart / b.CapacityKwh * 100:0.#}%: {aim}";
            }
        }

        string reason = ExplainAction(slots, outcomes, actions, t, b, zone, arbitrageOk, evening);
        return actions[t] == AutoAction.Export && slot.ExportTrimKw > 0
            ? $"{reason} (at {ForcedExportCapKw(slot, b):0.##} kW, {slot.ExportTrimKw * 1000:F0} W under the limit: this time of day has had a Power Down recently)"
            : reason;
    }

    /// <summary>Why a slot does what it does, in words for the battery page: what the energy it moves is for.</summary>
    private static string ExplainAction(IReadOnlyList<AutoSlot> slots, IReadOnlyList<Outcome> outcomes, IReadOnlyList<AutoAction> actions, int t,
        AutoBattery b, TimeZoneInfo zone, bool[] arbitrageOk, IReadOnlyList<EveningStretch> evening)
    {
        AutoSlot slot = slots[t];
        string At(int i) => TimeZoneInfo.ConvertTime(slots[i].Start, zone).ToString("HH:mm");
        int? NextWhere(Func<int, bool> test)
        {
            for (int i = t + 1; i < slots.Count; i++)
            {
                if (test(i))
                {
                    return i;
                }
            }

            return null;
        }

        // The next usage boost this slot can be said to be for: one that starts within a day, and where power then costs at least
        // what it does now (a boost in cheaper power needs no charge kept or bought for it). One days away is no reason for
        // tonight's charge: the 7-day projection has boosts that far ahead.
        int? NextBoost() => NextWhere(i => slots[i].BoostKwh > 0 && slots[i].ImportPence >= slot.ImportPence - 0.01
            && slots[i].Start - slot.Start <= BoostReasonHorizon);

        // The owner's override says why itself when it fixes what the battery does; one that only forbids export leaves the
        // plan free, so its reasons are the plan's own.
        if (slot.Rule is SlotRule.OwnerOverride { Inner: SlotRule.Level level } levelOwner)
        {
            // A level battery action (2026-12-15) names itself where it decides; where the underlying rule stands the plan explains as usual.
            string target = $"{level.TargetKwh / b.CapacityKwh * 100:0.#}%";
            bool aboveLevel = outcomes[t].SocStart > level.TargetKwh + LevelToleranceKwh;
            switch (actions[t])
            {
                case AutoAction.Charge when level.ChargeUp && !slot.CarCharging && outcomes[t].SocStart < level.TargetKwh - LevelToleranceKwh:
                    return $"Charging to {target}: {levelOwner.Label}";
                case AutoAction.Charge when level.ChargeUp && outcomes[t].SocStart < level.TargetKwh - LevelToleranceKwh:
                    return $"Charging to {target} while the car charges: {levelOwner.Label}";
                case AutoAction.Export when level.DischargeDown && aboveLevel:
                    return $"Discharging to {target}: {levelOwner.Label}";
                case AutoAction.SelfUse when level.DischargeDown && levelOwner.NoExport && aboveLevel:
                    return $"Using the battery down to {target} with no export: {levelOwner.Label}";
                case AutoAction.Hold when level.Hold && !slot.CarCharging && !(level.ChargeUp && !level.DischargeDown && aboveLevel)
                    && !(level.DischargeDown && !level.ChargeUp && outcomes[t].SocStart < level.TargetKwh - LevelToleranceKwh):
                    return $"Holding at {target}: {levelOwner.Label}";
            }
        }
        else if (slot.Rule is SlotRule.OwnerOverride { ByMode: true } fixedByOwner)
        {
            return fixedByOwner.Label;
        }

        // The first slot after a VPP event says whether the battery carries the evening (owner, 2026-12-03). The event comes first: what is
        // left after it is what the evening gets, and the plan says what is short.
        EveningStretch? startsHere = evening.FirstOrDefault(s => s.Start == t);
        if (startsHere != null && actions[t] is AutoAction.SelfUse or AutoAction.Hold)
        {
            double needKwh = 0;
            double importKwh = 0;
            for (int k = startsHere.Start; k < startsHere.End; k++)
            {
                needKwh += Math.Max(0, (slots[k].LoadKwh * b.LoadMargin) - (slots[k].SolarKwh * b.SolarMargin));
                importKwh += outcomes[k].Import;
            }

            double coveredKwh = Math.Max(0, needKwh - importKwh);
            string until = startsHere.End >= slots.Count
                ? "the plan ends"
                : slots[startsHere.End].SolarKwh > 0 && slots[startsHere.End].SolarKwh * b.SolarMargin >= slots[startsHere.End].LoadKwh * b.LoadMargin
                    ? $"the sun is up at {At(startsHere.End)}"
                    : $"{At(startsHere.End)}, when power is cheaper";
            return importKwh <= 0.05
                ? $"Keeping {coveredKwh:0.#} kWh for the evening: the battery carries the house after the VPP event until {until}"
                : $"Keeping {coveredKwh:0.#} of the evening's {needKwh:0.#} kWh for after the VPP event until {until}: {importKwh:0.#} kWh short, the event comes first";
        }

        // The event stays named wherever it is, even if the plan chose something else in it (nothing above the floor to export): the
        // plan prices an event as a very high export price, but it is still an event on the page.
        if (slot.IsVppExport && actions[t] != AutoAction.Export)
        {
            // The car comes first in the plan: a charging car (an Octopus dispatch, or one already running) may never be fed from the
            // battery, so the plan holds here however full the battery is. Said plainly, since "nothing above its floor" read as the
            // battery being empty while it sat at 100% (2026-12-03, an Octopus dispatch 12:30-16:00 covering a 15:00-16:00 event).
            // The controller still discharges in an event whatever the car says (VppPlanAction.Discharge), so the car takes most of
            // that and little reaches the grid.
            if (slot.CarCharging)
            {
                return "VPP export event, but the car is charging: the plan will not feed the car from the battery, and if the battery does discharge the car takes most of it, so little reaches the grid";
            }

            return "VPP export event, but the battery holds nothing above its floor to export";
        }

        switch (actions[t])
        {
            case AutoAction.Export when slot.IsVppExport:
                return slot.CarPaused
                    ? $"VPP export event: exporting at {VppPencePerKwh:F0}p + {slot.ExportPence:F1}p a kWh, with the car's charging paused for it"
                    : $"VPP export event: exporting at {VppPencePerKwh:F0}p + {slot.ExportPence:F1}p a kWh";

            case AutoAction.Export when arbitrageOk[t] && slot.ImportPence < slot.ExportPence:
                return $"Exporting at {slot.ExportPence:F1}p: worth buying the power for, it makes a profit of at least {b.MinArbitrageProfitPence:F0}p a kWh after losses";

            case AutoAction.Export:
            {
                double clipLater = outcomes.Skip(t + 1).Sum(o => o.Clipped);
                int? solarFull = NextWhere(i => slots[i].SolarKwh * b.SolarMargin > slots[i].LoadKwh * b.LoadMargin + (b.ExportLimitKw * slots[i].Hours));
                if (solarFull != null)
                {
                    return clipLater > 0.05
                        ? $"Making room for solar from {At(solarFull.Value)} that the house can't use or export ({clipLater:F1} kWh still lost)"
                        : $"Making room for solar from {At(solarFull.Value)} that the house can't use or export";
                }

                int? cheaper = NextWhere(i => slots[i].ImportPence < slot.ExportPence * b.ChargeEfficiency * b.DischargeEfficiency);
                return cheaper != null
                    ? $"Exporting at {slot.ExportPence:F1}p: it can be bought back at {slots[cheaper.Value].ImportPence:F1}p from {At(cheaper.Value)}"
                    : $"Exporting at {slot.ExportPence:F1}p: the battery won't need this energy before the plan ends";
            }

            case AutoAction.Charge when slot.CarCharging:
                // Octopus only where a dispatch really covers the slot: a charge running with no dispatch is billed at the day rate (2026-12-04).
                return slot.OctopusDispatch
                    ? $"Charging at {slot.ImportPence:F1}p while Octopus charges the car"
                    : $"Charging at {slot.ImportPence:F1}p while the car charges";

            case AutoAction.Charge:
            {
                int? vpp = NextWhere(i => slots[i].IsVppExport);
                if (vpp != null)
                {
                    EveningStretch? after = evening.FirstOrDefault(s => s.EventFirst == vpp.Value);
                    return after != null
                        ? $"Charging at {slot.ImportPence:F1}p for the VPP export event at {At(vpp.Value)} and the evening after it until {At(after.End < slots.Count ? after.End : after.End - 1)}"
                        : $"Charging at {slot.ImportPence:F1}p for the VPP export event at {At(vpp.Value)}";
                }

                int? session = NextWhere(i => slots[i].PowerDown != null && actions[i] == AutoAction.Export);
                if (session != null && slots[session.Value].Start - slot.Start <= BoostReasonHorizon && slot.ImportPence < slots[session.Value].ImportPence)
                {
                    return $"Charging at {slot.ImportPence:F1}p for the Power Down at {At(session.Value)}";
                }

                int? boost = NextBoost();
                if (boost != null)
                {
                    return $"Charging at {slot.ImportPence:F1}p for {UsageText(slots[boost.Value], At(boost.Value))}, when power costs {slots[boost.Value].ImportPence:F1}p";
                }

                // Buying to sell: the next export this charge is bought for, where the plan exports battery energy at a price the
                // 2026-12-01 rule would have capped (importing is cheaper than exporting there) and that makes a decent profit.
                int? goodExport = NextWhere(i => arbitrageOk[i] && slots[i].ImportPence < slots[i].ExportPence
                    && actions[i] == AutoAction.Export && outcomes[i].Export > 0.01);
                if (goodExport != null)
                {
                    return $"Charging at {slot.ImportPence:F1}p to export at {slots[goodExport.Value].ExportPence:F1}p from {At(goodExport.Value)}";
                }

                int? dearer = NextWhere(i => slots[i].ImportPence > slot.ImportPence + 1 && slots[i].LoadKwh > slots[i].SolarKwh);
                return dearer != null
                    ? $"Charging at {slot.ImportPence:F1}p for use from {At(dearer.Value)} at {slots[dearer.Value].ImportPence:F1}p"
                    : $"Charging at {slot.ImportPence:F1}p, the cheapest time ahead";
            }

            case AutoAction.FeedIn:
            {
                int? solarFull = NextWhere(i => slots[i].SolarKwh * b.SolarMargin > slots[i].LoadKwh * b.LoadMargin + (b.ExportLimitKw * slots[i].Hours));
                return solarFull != null || slot.SolarKwh * b.SolarMargin > slot.LoadKwh * b.LoadMargin + (b.ExportLimitKw * slot.Hours)
                    ? "Sending solar to the grid first, so the battery keeps room for the sun later"
                    : "Sending solar to the grid first";
            }

            case AutoAction.Hold when slot.CarCharging:
                return "Holding while the car charges, so the battery doesn't feed it";

            case AutoAction.Hold:
            {
                int? vpp = NextWhere(i => slots[i].IsVppExport);
                if (vpp != null)
                {
                    return $"Holding charge for the VPP export event at {At(vpp.Value)}";
                }

                int? boost = NextBoost();
                if (boost != null)
                {
                    return $"Keeping charge for {UsageText(slots[boost.Value], At(boost.Value))}, when power costs {slots[boost.Value].ImportPence:F1}p";
                }

                int? dearer = NextWhere(i => slots[i].ImportPence > slot.ImportPence + 1);
                return dearer != null
                    ? $"Holding charge for {At(dearer.Value)}, when power costs {slots[dearer.Value].ImportPence:F1}p"
                    : "Holding charge: using it now saves less than it will later";
            }

            default:
                if (IsFreeSlot(slot))
                {
                    // A dip below the soft target (2026-12-04): the battery covers the house rather than the plan buying at this price.
                    if (b.TargetKwh > b.FloorKwh + 1e-9 && outcomes[t].SocEnd < b.TargetKwh - 0.005 && outcomes[t].SocEnd < outcomes[t].SocStart - 0.005)
                    {
                        double targetPercent = b.TargetKwh / b.CapacityKwh * 100;
                        double floorPercent = b.FloorKwh / b.CapacityKwh * 100;
                        return $"Below the {targetPercent:0.#}% target: the battery covers the house rather than buying at {slot.ImportPence:F1}p (never lower than {floorPercent:0.#}%)";
                    }

                    if (slot.BoostKwh > 0)
                    {
                        return $"Self-use: the battery covers the house and {UsageText(slot, null)}";
                    }

                    if (slot.CarAbsorbsExport && !slot.IsVppExport && slot.Rule is SlotRule.Free)
                    {
                        return "Self-use: the car is plugged in and its charger follows surplus, so an export would go into the car, not the grid";
                    }

                    // The evening's use kept back from a sale that would only have made a few pence (2026-12-17).
                    if (slot.KeepForHouseKwh > 0.05 && outcomes[t].SocEnd <= Math.Max(b.FloorKwh, b.TargetKwh) + slot.KeepForHouseKwh + 0.15)
                    {
                        int? cheap = NextWhere(i => slots[i].ImportPence < slot.ImportPence * EveningCheapRatio && slots[i].ImportPence < slot.ExportPence - b.MinArbitrageProfitPence);
                        return cheap != null
                            ? $"Self-use: keeping {slot.KeepForHouseKwh:0.#} kWh for the house until {At(cheap.Value)}, when power is cheaper"
                            : $"Self-use: keeping {slot.KeepForHouseKwh:0.#} kWh for the house";
                    }

                    // Over what leaves room for the sun ("Aim no higher than"), so it is used rather than held.
                    if (slot.AimCapKwh is { } over && outcomes[t].SocStart > over + AimToleranceKwh
                        && outcomes[t].SocEnd < outcomes[t].SocStart - 0.005)
                    {
                        return $"Self-use: the battery covers the house, making room for the sun (aim no higher than {b.MaxKwh / b.CapacityKwh * 100:0.#}%)";
                    }

                    if (slot.RunFromBattery && slot.Rule is SlotRule.Free)
                    {
                        return "Self-use: the battery covers the house until the sun is up, to make room for solar";
                    }

                    return slot.Rule is SlotRule.OwnerOverride { NoExport: true } noExport
                        ? $"Self-use with no battery export: {(noExport.Inner is SlotRule.Level ? noExport.Label : noExport.Label[(noExport.Label.IndexOf(':') + 2)..])}"
                        : "Self-use: the battery covers the house";
                }

                return "Following the battery rule for this time";
        }
    }

    /// <summary>
    /// The planned usage(s) a slot belongs to, as a phrase that follows "for" or "and" in a reason (owner, 2026-12-14). With <paramref name="at"/>
    /// (a time, "18:00") it is placed after the name. A named one is the name and its size: "Oven at 18:00 (2 kWh)", "Oven (2 kWh)".
    /// An unnamed one is "your 2 kWh of planned usage at 18:00". Several in the slot: their names, "Oven and Kettle at 18:00 (5 kWh)", three
    /// as "Oven, Kettle and Iron", more as "Oven, Kettle and 2 more"; where some have no name "Oven and 1 other planned usage at 18:00
    /// (5 kWh)", and with none named "your 5 kWh of planned usage at 18:00".
    /// </summary>
    internal static string UsageText(AutoSlot slot, string? at)
    {
        string when = at == null ? string.Empty : $" at {at}";
        string total = $"{slot.BoostTotalKwh:0.#}";
        List<string> names = slot.BoostParts?.Where(p => p.Name != null).Select(p => p.Name!).ToList() ?? [];
        int count = slot.BoostParts?.Count ?? 0;
        int unnamed = Math.Max(1, count) - names.Count;

        if (names.Count == 0)
        {
            return $"your {total} kWh of planned usage{when}";
        }

        string who;
        if (unnamed > 0)
        {
            who = names.Count == 1
                ? $"{names[0]} and {unnamed} other planned usage"
                : $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]} and {unnamed} other planned usage";
        }
        else if (names.Count == 1)
        {
            who = names[0];
        }
        else if (names.Count <= 3)
        {
            who = $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]}";
        }
        else
        {
            who = $"{names[0]}, {names[1]} and {names.Count - 2} more";
        }

        return $"{who}{when} ({total} kWh)";
    }
}
