using HomeAssistant.Services.Energy.Auto;
using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Services.Energy.Vpp;

/// <summary>An Axle VPP grid event, as the battery planner sees it.</summary>
public record VppEvent(DateTimeOffset Start, DateTimeOffset End, VppEventDirection Direction, bool OptedOut)
{
    public bool IsRunningAt(DateTimeOffset at) => at >= Start && at < End;

    public TimeSpan Duration => End - Start;
}

public enum VppEventDirection
{
    Export,
    Import
}

/// <summary>An import and export price that holds from <see cref="At"/> until the next point. Pence per kWh.</summary>
public record PricePoint(DateTimeOffset At, double ImportPence, double ExportPence);

/// <summary>The battery's figures the planner works from.</summary>
/// <param name="Boosts">
/// The owner's usage boosts (2026-12-02), counted as house draw on top of <paramref name="HouseLoadKw"/>: one that overlaps
/// an event adds its energy there to what the event needs, and one in the lead-up adds to what the house draws from the
/// battery before it. Null: none.
/// </param>
public record VppBatteryFacts(
    double CapacityKwh,
    double ExportLimitW,
    double FloorPercent,
    double HouseLoadKw,
    double MaxChargeKw,
    IReadOnlyList<UsageBoost>? Boosts = null);

/// <summary>One step of the chart's reserve and hold levels ahead of an event (<see cref="VppEventPlanner.Forecast"/>).</summary>
/// <param name="ReserveCapped">The reserve wanted more than a full battery: what the house draws until the event plus the
/// event itself does not fit, so <see cref="ReservePercent"/> is cut to full and is not a target the battery could meet.</param>
public record VppForecastPoint(DateTimeOffset At, double ReservePercent, double HoldPercent, bool ReserveCapped);

public enum VppPlanAction
{
    /// <summary>No event to prepare for: the normal zone rules run untouched.</summary>
    None,

    /// <summary>An event is coming and the battery holds enough: the zone rules run, but must not export below <see cref="VppPlan.ReservePercent"/>.</summary>
    Reserve,

    /// <summary>Short of what the event needs and drawing more would only make it worse: stop the battery (the house runs from the grid).</summary>
    Hold,

    /// <summary>Charge now, up to <see cref="VppPlan.TargetPercent"/>.</summary>
    Charge,

    /// <summary>An export event is running: discharge at full power down to the floor.</summary>
    Discharge
}

/// <param name="ReservePercent">Export zones may not take the battery below this: what the event needs plus what the house
/// will draw from the battery until it starts (less what can be charged cheaply on the way).</param>
/// <param name="TargetPercent">For <see cref="VppPlanAction.Charge"/>, how far to charge; for <see cref="VppPlanAction.Discharge"/>, the floor.</param>
/// <param name="HoldPercent">Below this the battery is stopped: what the event itself needs, counting only cheap charging
/// ahead. Lower than the reserve, because a stopped battery feeds nothing to the house.</param>
public record VppPlan(VppPlanAction Action, double ReservePercent, double TargetPercent, double HoldPercent, VppEvent? Event, string Reason)
{
    public static VppPlan Nothing(string reason) => new(VppPlanAction.None, 0, 0, 0, null, reason);
}

/// <summary>
/// Decides how the battery prepares for and takes part in an Axle VPP export event (owner, 2026-12-01). Pure, so it can
/// be tested without a battery.
///
/// An event pays about £1 per kWh *exported* (net of anything imported in the window), on top of the export tariff,
/// and the inverter can only export at its export limit (3.68 kW, measured 2026-12-01), so an event can use only
/// (export limit + house load) × duration of the battery. The aim is to have exactly that much above the floor when it
/// starts, without paying more than needed for it:
/// <list type="bullet">
/// <item>The energy the battery must hold at each moment before the event is worked out backwards from the event's
/// start: what the event needs, plus what the house will draw from the battery in the meantime, less what can be
/// charged cheaply in the meantime. "Cheaply" means an import price below that slot's export price, which is when
/// charging beats holding back (holding a kWh back costs at least its export price). On Intelligent Octopus Go that
/// is the overnight window, which the owner's rules already use to fill the battery, so before that window nothing
/// changes; after it, the battery holds back what the event needs instead of exporting it at 12p.</item>
/// <item>Below that reserve the house may still run from the battery (self-use), until the battery is down to what the
/// event itself needs (counting only cheap charging ahead); then it stops, and the house runs from the grid. It does
/// not stop at the higher reserve, because a stopped battery feeds nothing to the house, so stopping there would only
/// import at the peak rate to protect energy the event cannot use. It charges at the expensive rate only when it can
/// no longer wait: "just in time", with every slot allowed. A kWh exported in an event is worth ~112p, far more than
/// any import price, so charging is always worth it when it is needed, but only the shortfall is ever charged.</item>
/// <item>During the event it discharges to the floor. More than the event needs is never charged for, because the
/// export limit caps what an event can earn.</item>
/// </list>
/// Solar is ignored, which errs towards holding a little too much in summer. Import events are not acted on: none has
/// been reported by any Axle user as of 2026-12-01, and how they would be paid is unknown.
/// </summary>
public static class VppEventPlanner
{
    /// <summary>Events further ahead than this are not prepared for yet (prices are not known that far ahead).</summary>
    public static readonly TimeSpan Horizon = TimeSpan.FromHours(48);

    /// <summary>Battery to grid, applied to the energy the event needs.</summary>
    public const double DischargeEfficiency = 0.95;

    /// <summary>Grid to battery, applied to energy charged.</summary>
    public const double ChargeEfficiency = 0.95;

    /// <summary>
    /// The kWh the battery must hold above its floor at the event's start to export at the limit throughout. A usage boost
    /// inside the event is house draw too: the export limit caps the grid, not the house, so the battery covers it as well.
    /// </summary>
    public static double EventEnergyKwh(VppEvent vppEvent, VppBatteryFacts facts) =>
        (((facts.ExportLimitW / 1000.0) + facts.HouseLoadKw) * vppEvent.Duration.TotalHours
            + UsageBoosts.KwhBetween(facts.Boosts, vppEvent.Start, vppEvent.End)) / DischargeEfficiency;

    /// <summary>The state of charge (%) the battery needs at the event's start.</summary>
    public static double RequiredAtStartPercent(VppEvent vppEvent, VppBatteryFacts facts) =>
        Math.Min(100, facts.FloorPercent + (EventEnergyKwh(vppEvent, facts) / facts.CapacityKwh * 100));

    /// <param name="now">The current instant.</param>
    /// <param name="vppEvent">The next event that has not ended, or null.</param>
    /// <param name="stateOfChargePercent">The battery's charge now.</param>
    /// <param name="prices">Price points covering now to the event's start, in any order. A stretch with none counts as expensive.</param>
    /// <param name="displayZone">The time zone the reasons give times in (the house's); UTC if null.</param>
    public static VppPlan Plan(DateTimeOffset now, VppEvent? vppEvent, double stateOfChargePercent, IReadOnlyList<PricePoint> prices,
        VppBatteryFacts facts, TimeZoneInfo? displayZone = null)
    {
        string Time(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, displayZone ?? TimeZoneInfo.Utc).ToString("HH:mm");

        if (vppEvent == null)
        {
            return VppPlan.Nothing("no event");
        }

        if (vppEvent.OptedOut)
        {
            return VppPlan.Nothing("opted out of the event");
        }

        if (vppEvent.Direction != VppEventDirection.Export)
        {
            return VppPlan.Nothing("import events are not acted on");
        }

        if (facts.CapacityKwh <= 0)
        {
            return VppPlan.Nothing("battery capacity not configured");
        }

        if (vppEvent.IsRunningAt(now))
        {
            return new VppPlan(VppPlanAction.Discharge, facts.FloorPercent, facts.FloorPercent, facts.FloorPercent, vppEvent,
                $"VPP export event until {Time(vppEvent.End)}: discharging to {facts.FloorPercent:F0}%");
        }

        if (now >= vppEvent.End || vppEvent.Start - now > Horizon)
        {
            return VppPlan.Nothing("no event within the horizon");
        }

        double requiredAtStart = RequiredAtStartPercent(vppEvent, facts);
        List<Slot> slots = BuildSlots(now, vppEvent.Start, prices);

        // With the house running from the battery until then (the export zones' floor).
        double reserve = NeededNowPercent(slots, requiredAtStart, facts, chargeInEverySlot: false, houseDraws: true);

        // With the battery stopped, so the house draws nothing from it (when to stop, and when to charge expensively).
        double hold = NeededNowPercent(slots, requiredAtStart, facts, chargeInEverySlot: false, houseDraws: false);
        double justInTime = NeededNowPercent(slots, requiredAtStart, facts, chargeInEverySlot: true, houseDraws: false);

        Slot? current = slots.Count > 0 ? slots[0] : null;
        if (current != null && current.IsCheap)
        {
            // In a cheap stretch: make sure it ends holding what the rest of the run-up needs, house included, since
            // charging the house's later draw now is cheaper than importing it then.
            double neededAtCheapEnd = NeededAtEndOfCheapStretchPercent(slots, requiredAtStart, facts);
            if (stateOfChargePercent < neededAtCheapEnd)
            {
                return new VppPlan(VppPlanAction.Charge, reserve, neededAtCheapEnd, hold, vppEvent,
                    $"Charging cheaply to {neededAtCheapEnd:F0}% for the VPP export event at {Time(vppEvent.Start)}");
            }
        }

        if (stateOfChargePercent < justInTime)
        {
            return new VppPlan(VppPlanAction.Charge, reserve, justInTime, hold, vppEvent,
                $"Charging: {justInTime:F0}% needed now to reach {requiredAtStart:F0}% by the VPP export event at {Time(vppEvent.Start)}, with no cheaper time left");
        }

        if (stateOfChargePercent < hold)
        {
            return new VppPlan(VppPlanAction.Hold, reserve, hold, hold, vppEvent,
                $"Holding the battery: down to the {hold:F0}% the VPP export event at {Time(vppEvent.Start)} needs");
        }

        return new VppPlan(VppPlanAction.Reserve, reserve, reserve, hold, vppEvent,
            $"Not exporting below {reserve:F0}% (holding at {hold:F0}%) for the VPP export event at {Time(vppEvent.Start)}, which needs {requiredAtStart:F0}% at its start");
    }

    /// <summary>
    /// The reserve and hold levels at each step from <paramref name="from"/> to the event's start, for the chart. They do
    /// not depend on the battery's charge, so they can be worked out ahead.
    /// </summary>
    public static List<VppForecastPoint> Forecast(
        DateTimeOffset from, VppEvent vppEvent, IReadOnlyList<PricePoint> prices, VppBatteryFacts facts, TimeSpan step)
    {
        List<VppForecastPoint> points = [];
        if (vppEvent.OptedOut || vppEvent.Direction != VppEventDirection.Export || facts.CapacityKwh <= 0 || from >= vppEvent.Start)
        {
            return points;
        }

        double requiredAtStart = RequiredAtStartPercent(vppEvent, facts);
        for (DateTimeOffset at = from; at < vppEvent.Start; at += step)
        {
            List<Slot> slots = BuildSlots(at, vppEvent.Start, prices);
            Need reserve = NeededNow(slots, requiredAtStart, facts, chargeInEverySlot: false, houseDraws: true);
            Need hold = NeededNow(slots, requiredAtStart, facts, chargeInEverySlot: false, houseDraws: false);
            points.Add(new VppForecastPoint(at, reserve.Percent, hold.Percent, reserve.Capped));
        }

        points.Add(new VppForecastPoint(vppEvent.Start, requiredAtStart, requiredAtStart, false));
        return points;
    }

    /// <summary>
    /// The event alone needs more than the battery holds above its floor, so even a full battery cannot export at the
    /// limit for the whole event (a small battery, or a high export limit). The levels are then cut to full.
    /// </summary>
    public static bool EventExceedsBattery(VppEvent vppEvent, VppBatteryFacts facts) =>
        facts.CapacityKwh > 0
        && facts.FloorPercent + (EventEnergyKwh(vppEvent, facts) / facts.CapacityKwh * 100) > 100 + 1e-9;

    private sealed record Slot(DateTimeOffset From, DateTimeOffset To, bool IsCheap)
    {
        public double Hours => (To - From).TotalHours;
    }

    /// <summary>The stretch from now to the event's start, cut at every price change.</summary>
    private static List<Slot> BuildSlots(DateTimeOffset now, DateTimeOffset start, IReadOnlyList<PricePoint> prices)
    {
        List<PricePoint> ordered = [.. prices.OrderBy(p => p.At)];
        List<DateTimeOffset> cuts = [now];
        cuts.AddRange(ordered.Select(p => p.At).Where(at => at > now && at < start));
        cuts.Add(start);

        List<Slot> slots = [];
        for (int i = 0; i < cuts.Count - 1; i++)
        {
            if (cuts[i + 1] <= cuts[i])
            {
                continue;
            }

            PricePoint? price = ordered.LastOrDefault(p => p.At <= cuts[i]);
            bool isCheap = price != null && price.ImportPence < price.ExportPence;
            slots.Add(new Slot(cuts[i], cuts[i + 1], isCheap));
        }

        return slots;
    }

    /// <summary>
    /// Works backwards from the event's start: each slot adds what the house draws over it and, where charging is
    /// allowed, takes off what can be charged in it. Kept between the floor and full.
    /// </summary>
    private static double NeededNowPercent(List<Slot> slots, double requiredAtStartPercent, VppBatteryFacts facts, bool chargeInEverySlot, bool houseDraws) =>
        NeededNow(slots, requiredAtStartPercent, facts, chargeInEverySlot, houseDraws).Percent;

    /// <summary>
    /// The same, and whether the figure is cut to full: only if the earliest step, the one that gives the figure, wanted more
    /// than a full battery. A clamp further on that a cheap stretch has since brought back down does not count, or a 20%
    /// figure the evening before would be called "cut to 100%".
    /// </summary>
    private static Need NeededNow(List<Slot> slots, double requiredAtStartPercent, VppBatteryFacts facts, bool chargeInEverySlot, bool houseDraws)
    {
        double needKwh = requiredAtStartPercent / 100 * facts.CapacityKwh;
        bool capped = false;
        for (int i = slots.Count - 1; i >= 0; i--)
        {
            (needKwh, capped) = StepBack(needKwh, slots[i], facts, chargeInEverySlot || slots[i].IsCheap, houseDraws);
        }

        return new Need(needKwh / facts.CapacityKwh * 100, capped);
    }

    private readonly record struct Need(double Percent, bool Capped);

    /// <summary>What must be in the battery when the cheap stretch that is running now ends.</summary>
    private static double NeededAtEndOfCheapStretchPercent(List<Slot> slots, double requiredAtStartPercent, VppBatteryFacts facts)
    {
        int firstAfter = slots.FindIndex(s => !s.IsCheap);
        double needKwh = requiredAtStartPercent / 100 * facts.CapacityKwh;
        if (firstAfter < 0)
        {
            return requiredAtStartPercent;
        }

        for (int i = slots.Count - 1; i >= firstAfter; i--)
        {
            needKwh = StepBack(needKwh, slots[i], facts, slots[i].IsCheap, houseDraws: true).NeedKwh;
        }

        return needKwh / facts.CapacityKwh * 100;
    }

    /// <returns>What the battery must hold at the slot's start, and whether that was more than a full battery.</returns>
    private static (double NeedKwh, bool Clamped) StepBack(double needAfterKwh, Slot slot, VppBatteryFacts facts, bool canCharge, bool houseDraws)
    {
        double floorKwh = facts.FloorPercent / 100 * facts.CapacityKwh;

        // Nothing needed above the floor by the end of the slot: the house can run the battery down to the floor and
        // then import, which takes nothing from the event, so the house's draw adds nothing here.
        if (needAfterKwh <= floorKwh + 1e-9)
        {
            return (floorKwh, false);
        }

        double needKwh = needAfterKwh + (houseDraws ? (facts.HouseLoadKw * slot.Hours) + UsageBoosts.KwhBetween(facts.Boosts, slot.From, slot.To) : 0);
        if (canCharge)
        {
            needKwh -= facts.MaxChargeKw * slot.Hours * ChargeEfficiency;
        }

        return (Math.Clamp(needKwh, floorKwh, facts.CapacityKwh), needKwh > facts.CapacityKwh + 1e-9);
    }
}
