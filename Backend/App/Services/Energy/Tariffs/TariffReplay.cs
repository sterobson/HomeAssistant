using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Shared.Energy;
using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Services.Energy.Tariffs;

/// <param name="StartKwh">The battery's charge when the month begins: the same for every tariff, so none starts ahead.</param>
/// <param name="CarKw">How fast the car charges (a Hypervolt at 28-31 A reads about 6.4-7 kW).</param>
/// <param name="ReplanEvery">Slots between plans (12 = every 6 hours). Each plan sees the real use and solar of the next <paramref name="Horizon"/> slots.</param>
public sealed record ReplaySettings(AutoBattery Battery, double StartKwh, TimeZoneInfo Zone, double CarKw = 7.0, int ReplanEvery = 12, int Horizon = 96);

/// <summary>
/// "With the battery planning for that tariff" (owner, 2026-12-02): the month's real solar and house use, half hour by half hour,
/// replayed through <see cref="AutoPlanner"/> against one tariff's prices. Pure, like <c>AutoReplay</c>, which it follows: plan from the
/// real charge, carry out the first slots of the plan on what really happened, plan again.
///
/// <list type="bullet">
/// <item>The planner is told the real solar and use of the next 48 hours (perfect foresight), where the live battery plans from forecasts.
/// The planned figure therefore flatters the battery by a few percent (AutoReplay: £669 against £697 for perfect forecasts over March to
/// November). It plans use at the usual 1.1x and executes the real use, as the live plan does.</item>
/// <item>The car: its energy (estimated from hours over 3 kWh) is taken out of the house use and charged in this tariff's cheapest half
/// hours between noon and noon (<see cref="PlaceCar"/>), up to <see cref="ReplaySettings.CarKw"/>, with the battery held while it charges. On
/// every tariff, the same way. Where the car really charged is not kept.</item>
/// <item>The last day or so of the month is planned with a shorter look-ahead than the live plan has, and the planner (which plans use at 1.1x and
/// values leftover charge at the cheapest price it can see) then sometimes buys a little charge at the dear rate; a few pence a month.</item>
/// <item>Half hours with no data are not in the sequence: the battery keeps its charge across a gap and nothing is priced there.</item>
/// <item>The battery's charge at the end is not the charge at the start, so the difference is valued at the cheapest import price of the
/// month (<see cref="TariffCostDto.ChargeAdjustmentPence"/>): a tariff is not rewarded for ending the month empty or charged for ending it full.</item>
/// </list>
/// </summary>
public static class TariffReplay
{
    public static RepriceResult Run(MonthInputs month, PricedTariff tariff, ReplaySettings settings, double[] importRates)
    {
        IReadOnlyList<MonthSlot> slots = month.Slots;
        double[] exportRates = TariffPricing.ExportRates(slots, tariff);
        double[] car = PlaceCar(slots, importRates, settings.Zone, settings.CarKw);

        List<AutoSlot> planSlots = new(slots.Count);
        for (int i = 0; i < slots.Count; i++)
        {
            MonthSlot s = slots[i];
            double houseWithoutCar = Math.Max(0, s.HouseKwh - s.CarKwh);
            planSlots.Add(new AutoSlot(s.Start, 0.5, importRates[i], exportRates[i], s.SolarKwh, houseWithoutCar + car[i], false, car[i] > 0.001, new SlotRule.Free()));
        }

        TariffCostDto cost = new() { StartChargePercent = settings.StartKwh / settings.Battery.CapacityKwh * 100 };
        Dictionary<DateOnly, double> daily = [];
        double soc = settings.StartKwh;
        AutoAction last = AutoAction.SelfUse;
        AutoPlan? plan = null;
        int planStart = 0;
        for (int i = 0; i < slots.Count; i++)
        {
            if (plan == null || i - planStart >= settings.ReplanEvery)
            {
                List<AutoSlot> ahead = planSlots.GetRange(i, Math.Min(settings.Horizon, slots.Count - i));
                plan = AutoPlanner.Plan(ahead, settings.Battery, soc, last, settings.Zone);
                planStart = i;
            }

            AutoAction wanted = plan.Slots[i - planStart].Action;
            (AutoAction action, double socEnd, double import, double export, double clipped, double pence) = AutoPlanner.Execute(planSlots[i], settings.Battery, soc, wanted);
            double importPence = import * importRates[i];
            double exportPence = export * exportRates[i];
            cost.ImportPence += importPence;
            cost.ExportPence += exportPence;
            cost.ImportKwh += import;
            cost.ExportKwh += export;
            cost.ClippedKwh += clipped;
            cost.CarPence += car[i] * importRates[i];
            daily[slots[i].LocalDate] = daily.GetValueOrDefault(slots[i].LocalDate) + importPence - exportPence;
            soc = socEnd;
            last = action;
        }

        double cheapest = importRates.Length > 0 ? importRates.Min() : 0;
        cost.EndChargePercent = soc / settings.Battery.CapacityKwh * 100;
        cost.ChargeAdjustmentPence = -(soc - settings.StartKwh) * cheapest;
        cost.StandingPence = TariffPricing.AddStanding(month, tariff.Import.Standing, settings.Zone, daily);
        cost.TotalPence = cost.ImportPence - cost.ExportPence + cost.StandingPence + cost.ChargeAdjustmentPence;
        return new RepriceResult(TariffPricing.Round(cost), daily);
    }

    /// <summary>
    /// Where the car charges on a tariff. The car energy of each noon-to-noon window (one night's charging stays in one window) is laid
    /// in the cheapest half hours of the same window that have data, cheapest first, up to <paramref name="carKw"/> a slot; among equal prices
    /// the ones nearest to 23:00 first, so a flat tariff still charges overnight. Returns each slot's car kWh. Total energy is kept: what does not fit
    /// (a window short of slots) goes into the cheapest slot beyond its limit.
    /// </summary>
    public static double[] PlaceCar(IReadOnlyList<MonthSlot> slots, double[] importRates, TimeZoneInfo zone, double carKw)
    {
        double[] placed = new double[slots.Count];
        double perSlot = carKw * 0.5;
        Dictionary<DateOnly, List<int>> windows = [];
        for (int i = 0; i < slots.Count; i++)
        {
            DateTime local = TimeZoneInfo.ConvertTime(slots[i].Start, zone).DateTime;
            DateOnly key = DateOnly.FromDateTime(local.AddHours(-12));
            if (!windows.TryGetValue(key, out List<int>? list))
            {
                windows[key] = list = [];
            }

            list.Add(i);
        }

        foreach (List<int> window in windows.Values)
        {
            double remaining = window.Sum(i => slots[i].CarKwh);
            if (remaining <= 0)
            {
                continue;
            }

            List<int> order = [.. window.OrderBy(i => importRates[i]).ThenBy(i => MinutesFrom2300(slots[i].Start, zone)).ThenBy(i => i)];
            foreach (int i in order)
            {
                double put = Math.Min(perSlot, remaining);
                placed[i] += put;
                remaining -= put;
                if (remaining <= 1e-9)
                {
                    break;
                }
            }

            if (remaining > 1e-9)
            {
                placed[order[0]] += remaining;
            }
        }

        return placed;
    }

    private static int MinutesFrom2300(DateTimeOffset start, TimeZoneInfo zone)
    {
        DateTime local = TimeZoneInfo.ConvertTime(start, zone).DateTime;
        return ((local.Hour * 60 + local.Minute) - 23 * 60 + 1440) % 1440;
    }
}
