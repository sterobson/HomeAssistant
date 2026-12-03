using HomeAssistant.Devices.Batteries;

namespace HomeAssistant.Services.Energy;

/// <summary>What <see cref="FeedInGate.Check"/> decided.</summary>
public record FeedInVerdict(bool Allowed, string Reason);

/// <summary>
/// Decides, from live readings, whether the inverter may be put in (or left in) SolaX "Feedin Priority" (owner, 2026-12-03:
/// "we ordinarily NEVER need to import during expensive times"). Pure, so it can be tested without an inverter.
///
/// Measured from the recorder on 2026-12-03 (HOME-ASSISTANT.md gotcha 51): in that mode the battery does not discharge for the house,
/// so a house using more than the sun gives imports the difference, and below its upper charge limit the inverter grid-charges
/// the battery at up to 6 kW even with no sun. Together they bought 4.84 kWh at 35.6p that morning. The plan now models both
/// (<see cref="Auto.AutoPlanner"/>), so it rarely asks for the mode; this is the second line of defence, against a plan made from
/// a forecast the real house has already contradicted. Anything unknown is "no": self-use is always safe.
/// </summary>
public static class FeedInGate
{
    /// <summary>
    /// Below this the inverter grid-charges in feed-in mode (it did at 87–98%, up to 6 kW; at 99% with the battery full it did not).
    /// The battery shows 99% when it is as full as it gets, so 99, not 100.
    /// </summary>
    public const double MinimumChargePercent = 99;

    /// <summary>The sun must exceed the house by this much before the mode is entered, so a passing cloud or a kettle does not trip it.</summary>
    public const double EnterSurplusW = 300;

    /// <summary>Grid import below this does not count as importing (readings wander by a few watts); entering needs it lower still.</summary>
    public const double EnterImportW = 50;

    /// <summary>While in the mode, import above this means it is doing what it was kept out for: leave.</summary>
    public const double LeaveImportW = 150;

    /// <summary>After leaving because the house outgrew the sun, wait this long before trying again, so a load that comes and goes does not flip the inverter every pass.</summary>
    public static readonly TimeSpan ReentryDelay = TimeSpan.FromMinutes(5);

    /// <summary>How often to look again while the mode is on: an import is only seen by looking.</summary>
    public static readonly TimeSpan RecheckEvery = TimeSpan.FromSeconds(30);

    /// <summary>The house's use, from the balance of the flows: the sun and the grid in, less what went out and what the battery took.</summary>
    public static double? HouseLoadW(LivePowerReading? live)
    {
        if (live?.SolarW == null || live.GridImportW == null || live.GridExportW == null)
        {
            return null;
        }

        return live.SolarW.Value + live.GridImportW.Value - live.GridExportW.Value - (live.BatteryChargeW ?? 0);
    }

    public static FeedInVerdict Check(LivePowerReading? live, double? chargePercent, bool alreadyInFeedIn)
    {
        if (chargePercent == null)
        {
            return new FeedInVerdict(false, "the battery's charge is unknown");
        }

        if (chargePercent.Value < MinimumChargePercent)
        {
            return new FeedInVerdict(false,
                $"the battery is at {chargePercent.Value:F0}% and in that mode the inverter charges it from the grid below {MinimumChargePercent:F0}%");
        }

        double? load = HouseLoadW(live);
        if (load == null)
        {
            return new FeedInVerdict(false, "the live solar and grid readings are not available");
        }

        double solar = live!.SolarW!.Value;
        double import = live.GridImportW!.Value;
        if (alreadyInFeedIn)
        {
            return import > LeaveImportW
                ? new FeedInVerdict(false, $"the house is importing {import:F0} W, which the battery would have covered")
                : new FeedInVerdict(true, string.Empty);
        }

        if (solar - load.Value < EnterSurplusW)
        {
            return new FeedInVerdict(false, $"the sun ({solar:F0} W) is not {EnterSurplusW:F0} W above the house ({load.Value:F0} W)");
        }

        return import > EnterImportW
            ? new FeedInVerdict(false, $"the house is importing {import:F0} W")
            : new FeedInVerdict(true, string.Empty);
    }
}
