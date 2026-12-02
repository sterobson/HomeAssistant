using HomeAssistant.Shared.Energy;
using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Services.Energy.Auto;

/// <summary>The projection as the battery page wants it: the planner's slots added up into hours. Pure.</summary>
internal static class ProjectionPoints
{
    /// <summary>An action as the strings the battery page reads, the same as <see cref="BatteryPlanSlotDto.Action"/>.</summary>
    internal static string ActionName(AutoAction action) => action switch
    {
        AutoAction.Charge => "charge",
        AutoAction.Hold => "hold",
        AutoAction.Export => "export",
        AutoAction.FeedIn => "feedIn",
        _ => "selfUse",
    };

    /// <summary>
    /// One point per UTC hour that holds at least one slot. Energy and cost are summed; the charge is the last slot's;
    /// the action (and its reason) is the one that held for the most of the hour, the earlier winning a tie.
    /// </summary>
    internal static List<BatteryProjectionPointDto> Hourly(AutoProjection projection, double capacityKwh)
    {
        List<BatteryProjectionPointDto> points = [];
        if (capacityKwh <= 0)
        {
            return points;
        }

        IReadOnlyList<PlannedSlot> planned = projection.Plan.Slots;
        int count = Math.Min(planned.Count, projection.Slots.Count);
        int i = 0;
        while (i < count)
        {
            DateTimeOffset hour = HourStart(planned[i].Start);
            List<int> inHour = [];
            while (i < count && HourStart(planned[i].Start) == hour)
            {
                inHour.Add(i);
                i++;
            }

            int main = MainSlot(inHour, planned);
            DateTimeOffset half = hour.AddMinutes(30);
            List<int> firstHalf = inHour.Where(k => planned[k].Start.ToUniversalTime() < half).ToList();
            List<int> secondHalf = inHour.Where(k => planned[k].Start.ToUniversalTime() >= half).ToList();
            int? firstMain = firstHalf.Count > 0 ? MainSlot(firstHalf, planned) : null;
            int? secondMain = secondHalf.Count > 0 ? MainSlot(secondHalf, planned) : null;

            points.Add(new BatteryProjectionPointDto
            {
                At = hour.UtcDateTime.ToString("O"),
                SocPercent = Math.Round(planned[inHour[^1]].SocEndKwh / capacityKwh * 100, 1),
                SocMidPercent = inHour
                    .Where(k => Math.Abs((planned[k].Start.AddHours(planned[k].Hours) - hour.AddMinutes(30)).TotalSeconds) < 1)
                    .Select(k => (double?)Math.Round(planned[k].SocEndKwh / capacityKwh * 100, 1))
                    .FirstOrDefault(),
                SolarKwh = Math.Round(inHour.Sum(k => planned[k].SolarKwh), 3),
                LoadKwh = Math.Round(inHour.Sum(k => planned[k].LoadKwh), 3),
                CarKwh = Math.Round(inHour.Sum(k => projection.CarKwh != null && k < projection.CarKwh.Count ? projection.CarKwh[k] : 0), 3),
                BoostKwh = Math.Round(inHour.Sum(k => projection.Slots[k].BoostKwh), 3),
                ImportKwh = Math.Round(inHour.Sum(k => planned[k].ImportKwh), 3),
                ExportKwh = Math.Round(inHour.Sum(k => planned[k].ExportKwh), 3),
                ClippedKwh = Math.Round(inHour.Sum(k => planned[k].ClippedKwh), 3),
                CostPence = Math.Round(inHour.Sum(k => planned[k].CostPence), 2),
                Action = ActionName(planned[main].Action),
                Reason = planned[main].Reason,
                ActionFirstHalf = firstMain.HasValue ? ActionName(planned[firstMain.Value].Action) : null,
                ReasonFirstHalf = firstMain.HasValue ? planned[firstMain.Value].Reason : null,
                ActionSecondHalf = secondMain.HasValue ? ActionName(planned[secondMain.Value].Action) : null,
                ReasonSecondHalf = secondMain.HasValue ? planned[secondMain.Value].Reason : null,
                Vpp = inHour.Any(k => projection.Slots[k].IsVppExport),
            });
        }

        return points;
    }

    /// <summary>The slot whose action held longest among <paramref name="slotIndexes"/>, the earlier winning a tie.</summary>
    private static int MainSlot(List<int> slotIndexes, IReadOnlyList<PlannedSlot> planned) => slotIndexes
        .GroupBy(k => planned[k].Action)
        .Select(g => (Action: g.Key, Hours: g.Sum(k => planned[k].Hours), First: g.First()))
        .OrderByDescending(g => g.Hours).ThenBy(g => g.First)
        .First().First;

    private static DateTimeOffset HourStart(DateTimeOffset at)
    {
        DateTimeOffset utc = at.ToUniversalTime();
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero);
    }
}
