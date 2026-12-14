using HomeAssistant.Devices.CarChargers;
using HomeAssistant.Services;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Shared;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Energy;

/// <summary>
/// Solar the Auto plan predicts would be wasted over a run of half hours, and why (owner, 2026-12-14: "we are allowed to force charge the car
/// if the prediction is for us to waste solar").
/// </summary>
/// <param name="Kwh">All the wasted solar in the run (clipped plus sold cheaply).</param>
/// <param name="ClippedKwh">Lost for good: the battery is full and the export limit is reached.</param>
/// <param name="SoldKwh">Exported at a price under what charging the car later would cost.</param>
/// <param name="WindowStart">The start of the first slot of the run.</param>
/// <param name="WindowEnd">The end of the last contiguous slot of the run.</param>
/// <param name="ExportPence">The lowest export price among the slots that count as sold cheaply; null when none.</param>
/// <param name="ImportPence">The cheapest import price ahead those were compared with; null when none.</param>
public sealed record WastedSolar(double Kwh, double ClippedKwh, double SoldKwh, DateTimeOffset WindowStart, DateTimeOffset WindowEnd,
    double? ExportPence, double? ImportPence)
{
    /// <summary>The words the log and the decision record use: "1.4 kWh of solar that would otherwise be lost".</summary>
    public string Describe()
    {
        string lost = $"{ClippedKwh:0.#} kWh of solar that would otherwise be lost";
        string sold = ExportPence is { } export && ImportPence is { } import
            ? $"{SoldKwh:0.#} kWh of solar that would be sold at {export:0.#}p, less than charging the car later at {import:0.#}p"
            : $"{SoldKwh:0.#} kWh of solar that would be sold cheaply";
        if (ClippedKwh >= 0.05 && SoldKwh >= 0.05)
        {
            return $"{lost} and {sold}";
        }

        return SoldKwh >= 0.05 ? sold : lost;
    }
}

/// <summary>The rules for finding wasted solar in the Auto plan. Pure, so each is a test.</summary>
public static class CarSolarSoakRules
{
    /// <summary>
    /// A slot counts only if it wastes this much (kWh in a half hour, so an average of 1 kW). Chosen: a Hypervolt will not start charging under
    /// 6 A, about 1.4 kW, and a plan's slot is an average of a bursty surplus, so below about 70% of that the charger would rarely have
    /// enough to run and the switch would be churned for nothing. Scaled by the slot's length for any other slot size.
    /// </summary>
    public const double MinWastedKwhPerHalfHour = 0.5;

    /// <summary>A slot that starts this soon counts as "now": the charger takes up to 43 s to start (gotcha 59), and the plan's slot is an average, so the surplus starts mid-slot.</summary>
    public static readonly TimeSpan Lead = TimeSpan.FromMinutes(15);

    /// <summary>A sale must beat the cheapest later import by this much (pence) to count as cheap: pennies of difference are not worth switching a contactor for.</summary>
    public const double CheapExportMarginPence = 1;

    /// <summary>
    /// Switching it on must be worth at least this many pence per kWh the car takes: the value of that kWh (the cheapest import ahead, what charging
    /// the car later would cost) less what the export it takes would have earned. On Intelligent Go (12p out, 7.6p night) a slot with only a
    /// little clipping fails this, because the car also takes the exported surplus at 12p; it passes only when the clipping is at least about
    /// 0.82 kWh for each kWh exported (7.6C - 4.4E >= C + E), so at the 3.68 kW export limit (1.84 kWh a half hour) about 1.5 kWh clipped.
    /// </summary>
    public const double MinGainPencePerKwh = 1;

    /// <summary>Two slots join when one starts within this of the other's end (a plan's first slot can be part of a half hour).</summary>
    public static readonly TimeSpan JoinTolerance = TimeSpan.FromSeconds(60);

    /// <summary>"Charging the car later" looks this far ahead for its cheapest import.</summary>
    public static readonly TimeSpan ImportLookahead = TimeSpan.FromHours(24);

    /// <summary>A projection older than this is not trusted (the controller remakes it at least every 15 minutes).</summary>
    public static readonly TimeSpan MaxProjectionAge = TimeSpan.FromHours(1);

    /// <summary>
    /// The wasted solar from now, or null when the plan predicts none (or is too old to say). Looks at the slot now and any that starts
    /// within <see cref="Lead"/>, and joins the slots that follow without a gap, so the window's end is where the waste stops.
    /// Clipped solar is always wasted. Exported solar is wasted only where its price is under the cheapest import within a day, which
    /// charging the car later would cost; the charging loss is the same through the charger whether the kWh is solar or bought, so it
    /// does not change that comparison. A forced export (the plan's Export action, a VPP event) is battery energy, not solar, and is never counted.
    /// </summary>
    public static WastedSolar? FindWaste(AutoProjection? projection, DateTimeOffset now)
    {
        if (projection == null || now - projection.MadeAt > MaxProjectionAge)
        {
            return null;
        }

        int count = Math.Min(projection.Slots.Count, projection.Plan.Slots.Count);
        double clipped = 0;
        double sold = 0;
        double? lowestExport = null;
        double? cheapestImport = null;
        DateTimeOffset? windowStart = null;
        DateTimeOffset? windowEnd = null;

        for (int i = 0; i < count; i++)
        {
            PlannedSlot planned = projection.Plan.Slots[i];
            DateTimeOffset end = planned.Start.AddHours(planned.Hours);
            if (end <= now)
            {
                continue;
            }

            bool near = planned.Start <= now + Lead;
            if (windowEnd == null && !near)
            {
                // Nothing wasted in the slots up to here and this one is too far off to act on.
                break;
            }

            if (windowEnd != null && Math.Abs((planned.Start - windowEnd.Value).TotalSeconds) > JoinTolerance.TotalSeconds)
            {
                break;
            }

            AutoSlot input = projection.Slots[i];
            double slotClipped = Math.Max(0, planned.ClippedKwh);
            double slotSold = 0;
            double slotExported = 0;
            double? importAhead = CheapestImportFrom(projection, i, count);
            if (planned.Action != AutoAction.Export && !input.IsVppExport)
            {
                double surplus = Math.Max(0, planned.SolarKwh - planned.LoadKwh);
                slotExported = Math.Min(Math.Max(0, planned.ExportKwh), surplus);
                if (slotExported > 0 && importAhead is { } import && input.ExportPence < import - CheapExportMarginPence)
                {
                    slotSold = slotExported;
                }
            }

            double wasted = slotClipped + slotSold;
            bool worthIt = false;
            if (importAhead is { } later)
            {
                // A charger in Super Eco takes all of the surplus, not only the part that would be lost (gotcha 59), so the
                // export it takes is a cost: what that export would have earned. What it charges is worth what the same kWh would cost to buy later.
                double taken = slotClipped + slotExported;
                double gain = taken * later - slotExported * input.ExportPence;
                worthIt = taken > 0 && gain / taken >= MinGainPencePerKwh;
            }

            if (!worthIt || wasted < MinWastedKwhPerHalfHour * planned.Hours / 0.5)
            {
                if (windowEnd == null)
                {
                    continue;
                }

                break;
            }

            windowStart ??= planned.Start;
            windowEnd = end;
            clipped += slotClipped;
            sold += slotSold;
            if (slotSold > 0)
            {
                lowestExport = lowestExport == null ? input.ExportPence : Math.Min(lowestExport.Value, input.ExportPence);
                cheapestImport = importAhead;
            }
        }

        return windowStart == null || windowEnd == null
            ? null
            : new WastedSolar(clipped + sold, clipped, sold, windowStart.Value, windowEnd.Value, lowestExport, cheapestImport);
    }

    private static double? CheapestImportFrom(AutoProjection projection, int from, int count)
    {
        DateTimeOffset start = projection.Slots[from].Start;
        double? cheapest = null;
        for (int j = from; j < count; j++)
        {
            AutoSlot slot = projection.Slots[j];
            if (slot.Start >= start + ImportLookahead)
            {
                break;
            }

            cheapest = cheapest == null ? slot.ImportPence : Math.Min(cheapest.Value, slot.ImportPence);
        }

        return cheapest;
    }
}

/// <summary>
/// What the app did to the car charger to soak up wasted solar, kept in the cache folder so a restart neither forgets an "on" it made nor
/// switches off one it did not. Its existence is the proof that the app switched the charger on itself.
/// </summary>
public sealed class SolarSoakRecord
{
    public DateTimeOffset StartedAt { get; set; }

    /// <summary>
    /// When the wasted solar the plan showed ends. Moved on while later plans still show waste after it; fixed once the charger has been
    /// switched off by someone else, so "the rest of the window" has a definite end.
    /// </summary>
    public DateTimeOffset WindowEnd { get; set; }

    /// <summary>The switch that was turned on, so it is the one turned off even if the setting has changed since.</summary>
    public string EntityId { get; set; } = string.Empty;

    /// <summary>The last time the plan showed waste in the window; the charger stays on a while after it.</summary>
    public DateTimeOffset LastWasteAt { get; set; }

    /// <summary>When the app last sent the switch a command: nothing is judged from the switch until a grace period after it.</summary>
    public DateTimeOffset LastCommandAt { get; set; }

    /// <summary>The switch has been read on since the app turned it on. Without it, an "off" reading means the command never landed; with it, someone switched the charger off.</summary>
    public bool SeenOn { get; set; }

    public int OnAttempts { get; set; }

    /// <summary>The app has decided the window is over and has sent (or is sending) "off".</summary>
    public bool Ending { get; set; }

    public int OffAttempts { get; set; }

    /// <summary>Someone else switched the charger off during the window: it is left off until <see cref="WindowEnd"/>.</summary>
    public bool LeftOff { get; set; }
}

public enum SolarSoakKind
{
    Nothing,
    /// <summary>Turn the charger on to take the wasted solar.</summary>
    SwitchOn,
    /// <summary>Turn the charger off: the window is over or something no longer holds.</summary>
    SwitchOff,
    /// <summary>Someone else switched it off: keep the record to leave it off until the window ends.</summary>
    LeaveOff,
    /// <summary>Forget the record and send nothing (the charger is already off, the car is gone, or Octopus has taken over).</summary>
    Release,
    /// <summary>Forget the record after a command that would not take: it needs doing by hand.</summary>
    Failed,
}

/// <param name="LogOnce">The reason is worth one log line for each stretch of waste, not one a pass.</param>
public sealed record SolarSoakStep(SolarSoakKind Kind, string Reason, TimeSpan? CheckAgainIn = null, bool LogOnce = false);

/// <param name="Enabled">The setting (null in the settings means on).</param>
/// <param name="HasSwitch">The house has a charger switch.</param>
/// <param name="SwitchOn">The switch reads on, off, or null (unreadable, or the charger is not reporting).</param>
/// <param name="PluggedIn">True, false, or null (unreadable, or the charger is not reporting).</param>
/// <param name="ChargeMode">The charge mode, or null when unreadable or the charger is not reporting.</param>
/// <param name="DispatchCoversNow">An Octopus dispatch covers this moment.</param>
/// <param name="VppEventNear">A VPP export event is running or is within <see cref="CarSolarSoak.VppLead"/> of now (or ended that recently).</param>
/// <param name="BatteryExporting">The battery is being force discharged (a zone's or boost's export, or a trimmed one): a charger following surplus would take it.</param>
/// <param name="Waste">The wasted solar the plan shows from now; null when none, or no fresh plan.</param>
/// <param name="SinceLastEnded">How long since the app last ended a soak (TimeSpan.MaxValue: never).</param>
public sealed record SolarSoakFacts(DateTimeOffset Now, bool Enabled, bool HasSwitch, bool? SwitchOn, bool? PluggedIn, string? ChargeMode,
    bool DispatchCoversNow, bool VppEventNear, bool BatteryExporting, WastedSolar? Waste, TimeSpan SinceLastEnded);

/// <summary>
/// Charging the car from solar that would be wasted (owner, 2026-12-14). Switches the charger on only while its mode already is Super Eco
/// (surplus only, never import; Eco tops up from the grid, per the vendor's description), so the car takes only what would otherwise be exported or lost; never changes the mode. Pure, so every
/// rule is a test; the service below keeps the record and sends the commands.
/// </summary>
public static class CarSolarSoak
{
    /// <summary>How long after a command the switch is left to settle before it is judged. The Hypervolt answers through the cloud.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(30);

    /// <summary>A soak runs at least this long: a charger contactor and a cloud round trip are not worth a switch for less.</summary>
    public static readonly TimeSpan MinOn = TimeSpan.FromMinutes(10);

    /// <summary>After the plan stops showing waste the charger stays on this long: a forecast that wobbles for one re-plan must not switch it. Also the plan has to be clear, now and in the next slot, for all of it.</summary>
    public static readonly TimeSpan ClearHold = TimeSpan.FromMinutes(10);

    /// <summary>After a soak ends the app waits this long before starting another.</summary>
    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(10);

    /// <summary>
    /// No soak starts while a VPP export event is running or this close, and one in progress stops this far ahead of it. The event pauses the car
    /// itself (<see cref="Vpp.VppCarPause"/>) and would put it back afterwards, so a soak still on at the start would be adopted by it and left on with
    /// no owner. Also applies for this long after an event, so the resume has finished first.
    /// </summary>
    public static readonly TimeSpan VppLead = TimeSpan.FromMinutes(10);

    public const int MaxOnAttempts = 2;

    public const int MaxOffAttempts = 3;

    /// <summary>A record whose charger cannot be read this long after its window is dropped: nothing is sent blind.</summary>
    public static readonly TimeSpan GiveUpReadingAfter = TimeSpan.FromMinutes(30);

    /// <summary>
    /// After the app (or someone) ends a soak the car's current takes a while to reach zero, and the damper holds "charging" for 30 s more: the
    /// battery keeps ignoring the car for this long so it does not stop for a charge that is ending.
    /// </summary>
    public static readonly TimeSpan MaskGrace = TimeSpan.FromSeconds(90);

    /// <summary>Updates what the record knows from what the facts say, before <see cref="Decide"/> reads it: the switch has been seen on, and the window is extended while waste still shows.</summary>
    public static void Observe(SolarSoakFacts f, SolarSoakRecord record)
    {
        if (f.SwitchOn == true)
        {
            record.SeenOn = true;
        }

        if (f.Waste != null && !record.Ending && !record.LeftOff)
        {
            record.LastWasteAt = f.Now;
            if (f.Waste.WindowEnd > record.WindowEnd)
            {
                record.WindowEnd = f.Waste.WindowEnd;
            }
        }
    }

    public static SolarSoakStep Decide(SolarSoakFacts f, SolarSoakRecord? record)
    {
        if (record == null)
        {
            return DecideStart(f);
        }

        // The car is gone, or Octopus has taken the charger over: nothing of ours to undo. This comes before anything that reads the mode, because
        // Octopus puts the charger in Boost for a dispatch and that must not read as "no longer following surplus".
        if (f.PluggedIn == false)
        {
            return new SolarSoakStep(SolarSoakKind.Release, "The car was unplugged: nothing to switch off");
        }

        if (f.DispatchCoversNow)
        {
            return new SolarSoakStep(SolarSoakKind.Release,
                "An Octopus dispatch covers now: the charge is Octopus's now, so the car charger is left as it is");
        }

        // The charger is not reporting: what it says is as old as its last report. Keep the record and send nothing blind.
        if (f.SwitchOn == null || f.PluggedIn == null || string.IsNullOrWhiteSpace(f.ChargeMode))
        {
            return f.Now - record.WindowEnd > GiveUpReadingAfter
                ? new SolarSoakStep(SolarSoakKind.Release, "The car charger cannot be read: not sending anything blind, leaving it as it is")
                : new SolarSoakStep(SolarSoakKind.Nothing, "The car charger is not reporting: keeping what the app did and sending nothing", TimeSpan.FromMinutes(1));
        }

        // A mode that is no longer Super Eco (Boost, or Eco, which tops up from the grid): the charger is no longer ours to judge, whoever changed
        // it. Sending "off" would stop a charge the owner or Octopus wants, so nothing is sent; the battery is held for the car again
        // (SuppressesCarHold reads the live mode).
        if (!CarSurplusMode.IsSuperEco(f.ChargeMode))
        {
            return new SolarSoakStep(SolarSoakKind.Release,
                $"The charge mode is now {f.ChargeMode}, which is not Super Eco: the car charger is left as it is");
        }

        if (record.LeftOff)
        {
            return f.Now >= record.WindowEnd
                ? new SolarSoakStep(SolarSoakKind.Release, "The window of wasted solar is over")
                : new SolarSoakStep(SolarSoakKind.Nothing, $"The car charger was switched off during the window: leaving it off until {record.WindowEnd:HH:mm}", record.WindowEnd - f.Now);
        }

        TimeSpan since = f.Now - record.LastCommandAt;

        if (record.Ending)
        {
            if (f.SwitchOn == false)
            {
                return new SolarSoakStep(SolarSoakKind.Release, "The car charger is off again");
            }

            if (since < Settle)
            {
                return new SolarSoakStep(SolarSoakKind.Nothing, "Waiting to see whether the charger took the last command", Settle - since);
            }

            return record.OffAttempts >= MaxOffAttempts
                ? new SolarSoakStep(SolarSoakKind.Failed, $"The car charger would not switch off after {record.OffAttempts} tries: it needs switching off by hand")
                : new SolarSoakStep(SolarSoakKind.SwitchOff, "Switching the car charger off again", Settle);
        }

        string? stop = StopReason(f, record);

        if (f.SwitchOn == false)
        {
            if (!record.SeenOn)
            {
                if (since < Settle)
                {
                    return new SolarSoakStep(SolarSoakKind.Nothing, "Waiting to see whether the charger took the last command", Settle - since);
                }

                if (stop != null)
                {
                    return new SolarSoakStep(SolarSoakKind.Release, $"The car charger never switched on and {stop}: nothing to switch off");
                }

                return record.OnAttempts >= MaxOnAttempts
                    ? new SolarSoakStep(SolarSoakKind.Failed, $"The car charger would not switch on after {record.OnAttempts} tries")
                    : new SolarSoakStep(SolarSoakKind.SwitchOn, "The car charger has not switched on: sending the command again", Settle);
            }

            // Seen on, now off, and not by us: a person, or Octopus. Left off for the rest of the window.
            return stop != null
                ? new SolarSoakStep(SolarSoakKind.Release, $"The car charger was switched off and {stop}")
                : new SolarSoakStep(SolarSoakKind.LeaveOff,
                    "The car charger was switched off during the window (by a person or Octopus): leaving it off for the rest of it");
        }

        // The switch is on, and it is ours.
        if (stop != null)
        {
            return new SolarSoakStep(SolarSoakKind.SwitchOff, $"Switching the car charger off: {stop}", Settle);
        }

        return new SolarSoakStep(SolarSoakKind.Nothing, "The car is taking solar that would otherwise be wasted", TimeSpan.FromMinutes(1));
    }

    private static string? StopReason(SolarSoakFacts f, SolarSoakRecord record)
    {
        if (!f.Enabled)
        {
            return "the setting is off";
        }

        if (f.VppEventNear)
        {
            return "a VPP export event is running or about to";
        }

        if (f.BatteryExporting)
        {
            return "the battery is exporting by rule, and the car would take it";
        }

        if (f.Waste == null && f.Now - record.LastWasteAt >= ClearHold && f.Now - record.StartedAt >= MinOn)
        {
            return "the plan no longer shows wasted solar";
        }

        return null;
    }

    private static SolarSoakStep DecideStart(SolarSoakFacts f)
    {
        if (!f.Enabled || !f.HasSwitch)
        {
            return Nothing(!f.Enabled ? "The setting is off" : "The house has no car charger switch");
        }

        if (f.Waste == null)
        {
            return Nothing("The plan shows no wasted solar");
        }

        if (f.PluggedIn != true)
        {
            return Nothing("The car is not plugged in, or the charger is not reporting");
        }

        if (f.SwitchOn != false)
        {
            // On: not ours to touch (a charge is already running). Unreadable: the charger is not reporting.
            return Nothing(f.SwitchOn == true ? "The car charger is already on" : "The car charger is not reporting");
        }

        if (string.IsNullOrWhiteSpace(f.ChargeMode))
        {
            return Nothing("The charge mode cannot be read");
        }

        if (!CarSurplusMode.IsSuperEco(f.ChargeMode))
        {
            // Only Super Eco charges from surplus alone (owner: "surplus only, never import"; the vendor's description, not verified on this unit).
            // Eco tops up from the grid to keep its minimum rate, Boost charges whatever the surplus. The mode is never changed: the owner chose it.
            // One line in the log, not one a pass.
            string why = CarSurplusMode.FollowsSurplus(f.ChargeMode) ? "Eco tops up from the grid" : "it would not take only surplus";
            return new SolarSoakStep(SolarSoakKind.Nothing,
                $"The plan shows wasted solar, but the car charger is in {f.ChargeMode} ({why}), so it is left alone (the mode is never changed; only Super Eco is used)", null, LogOnce: true);
        }

        if (f.DispatchCoversNow)
        {
            return Nothing("An Octopus dispatch covers now");
        }

        if (f.VppEventNear)
        {
            return Nothing("A VPP export event is running or about to");
        }

        if (f.BatteryExporting)
        {
            return Nothing("The battery is exporting by rule: the car would take it");
        }

        if (f.SinceLastEnded < Cooldown)
        {
            return new SolarSoakStep(SolarSoakKind.Nothing, "Waiting a little since the last soak ended", Cooldown - f.SinceLastEnded);
        }

        return new SolarSoakStep(SolarSoakKind.SwitchOn, $"Car charger switched on to take {f.Waste.Describe()}", Settle);
    }

    private static SolarSoakStep Nothing(string reason) => new(SolarSoakKind.Nothing, reason);
}

/// <summary>What <see cref="ICarSolarSoak.EvaluateAsync"/> decided and the command it sent (which the battery pass does not await).</summary>
/// <param name="Note">A sentence for the battery decision while the car soaks wasted solar, else null.</param>
/// <param name="HoldsCharger">The app has a record for the charger, so another actor (the VPP pause) must not act on it this pass.</param>
/// <param name="Command">The switch command in flight, or a completed task when none was needed. Tests await it; the controller does not.</param>
public sealed record SolarSoakOutcome(SolarSoakStep Step, string? Note, bool HoldsCharger, TimeSpan? CheckAgainIn, Task Command)
{
    public static SolarSoakOutcome Idle { get; } =
        new(new SolarSoakStep(SolarSoakKind.Nothing, "Not applicable"), null, false, null, Task.CompletedTask);
}

public interface ICarSolarSoak
{
    /// <summary>
    /// True while the app is soaking wasted solar into the car (or has just stopped), and the charger's <paramref name="mode"/> still follows
    /// surplus: the car then takes only export, never the battery's energy, so the battery need not be held for it and keeps its plan.
    /// </summary>
    bool SuppressesCarHold(string? mode);

    /// <summary>
    /// Looks at the plan, the charger and the battery, decides, and sends any command without waiting for it to land. Run on every pass, so
    /// a soak is always ended, and before the VPP pause, which must not be handed a charger the soak owns.
    /// </summary>
    Task<SolarSoakOutcome> EvaluateAsync(AutoProjection? projection, bool batteryExporting, bool vppEventNear);
}

/// <summary>Runs <see cref="CarSolarSoak"/> against the charger and keeps its record in the cache folder.</summary>
public sealed class CarChargerSolarSoak : ICarSolarSoak
{
    internal const string FileName = "car-solar-soak.json";

    /// <summary>After a command the app could not send (Home Assistant refused it), nothing more is tried for this long: the charger's cloud link is probably down.</summary>
    internal static readonly TimeSpan FailedBackOff = TimeSpan.FromMinutes(2);

    private static readonly JsonSerializerOptions _json = new() { WriteIndented = true };

    private readonly ICarChargerControl _control;
    private readonly ICarCharger _charger;
    private readonly IDeviceSettingsPersistenceService _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<CarChargerSolarSoak> _logger;
    private readonly string? _path;
    private readonly object _lock = new();
    private SolarSoakRecord? _record;
    private DateTimeOffset _failedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastEndedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _maskUntil = DateTimeOffset.MinValue;
    private bool _lastEnabled;
    private string? _lastLoggedOnce;
    private string? _lastReasonLogged;

    public CarChargerSolarSoak(ICarChargerControl control, ICarCharger charger, IDeviceSettingsPersistenceService settings, TimeProvider time,
        ILogger<CarChargerSolarSoak> logger)
        : this(control, charger, settings, time, logger, Path.Combine(LocalStorageFolder.Resolve(), FileName))
    {
    }

    /// <summary>For tests: <paramref name="path"/> null keeps nothing on disk.</summary>
    internal CarChargerSolarSoak(ICarChargerControl control, ICarCharger charger, IDeviceSettingsPersistenceService settings, TimeProvider time,
        ILogger<CarChargerSolarSoak> logger, string? path)
    {
        _control = control;
        _charger = charger;
        _settings = settings;
        _time = time;
        _logger = logger;
        _path = path;
        _record = Load();
    }

    /// <summary>The record, for tests.</summary>
    internal SolarSoakRecord? Record
    {
        get
        {
            lock (_lock)
            {
                return _record;
            }
        }
    }

    public bool SuppressesCarHold(string? mode)
    {
        if (!CarSurplusMode.IsSuperEco(mode))
        {
            return false;
        }

        lock (_lock)
        {
            return _record is { LeftOff: false } || _time.GetUtcNow() < _maskUntil;
        }
    }

    private async Task<bool> IsEnabledAsync()
    {
        try
        {
            DeviceSettingsDto settings = await _settings.GetSettingsAsync();
            _lastEnabled = settings.CarCharger?.ChargeFromWastedSolar ?? true;
        }
        catch (Exception ex)
        {
            // Unreadable settings change nothing: what was last read stands, and with none read the soak does not start.
            _logger.LogDebug(ex, "Could not read the wasted-solar setting; keeping what was last read ({Enabled})", _lastEnabled);
        }

        return _lastEnabled;
    }

    public async Task<SolarSoakOutcome> EvaluateAsync(AutoProjection? projection, bool batteryExporting, bool vppEventNear)
    {
        DateTimeOffset now = _time.GetUtcNow();
        WastedSolar? waste = CarSolarSoakRules.FindWaste(projection, now);
        bool hasRecord;
        lock (_lock)
        {
            hasRecord = _record != null;
        }

        // With nothing in hand and nothing to soak, there is nothing to read.
        if (!hasRecord && waste == null)
        {
            _lastLoggedOnce = null;
            return SolarSoakOutcome.Idle;
        }

        bool enabled = await IsEnabledAsync();
        string? entity = _control.SwitchEntityId;
        bool dispatchCovers = _control.PlannedDispatches().Any(d => d.Start <= now && now < d.End);
        TimeSpan sinceEnded = _lastEndedAt == DateTimeOffset.MinValue ? TimeSpan.MaxValue : now - _lastEndedAt;

        SolarSoakFacts facts = new(now, enabled, entity != null, _control.IsSwitchOn, _charger.IsPluggedIn, _charger.ChargeMode,
            dispatchCovers, vppEventNear, batteryExporting, waste, sinceEnded);

        SolarSoakStep step;
        Task command = Task.CompletedTask;
        string? note = null;
        bool holds;
        lock (_lock)
        {
            SolarSoakRecord? record = _record;
            if (record == null && now - _failedAt < FailedBackOff)
            {
                return SolarSoakOutcome.Idle;
            }

            if (record != null)
            {
                CarSolarSoak.Observe(facts, record);
            }

            step = CarSolarSoak.Decide(facts, record);
            switch (step.Kind)
            {
                case SolarSoakKind.SwitchOn:
                    if (record == null)
                    {
                        record = new SolarSoakRecord
                        {
                            StartedAt = now,
                            WindowEnd = waste!.WindowEnd,
                            EntityId = entity!,
                            LastWasteAt = now,
                            LastCommandAt = now,
                            OnAttempts = 1,
                        };
                        _record = record;
                        Save();
                        _logger.LogInformation("{Reason} until about {End:HH:mm} ({Entity} on)", step.Reason, waste.WindowEnd, entity);
                        command = SendAsync(record.EntityId, true, "switching the car charger on for wasted solar", rollBackOnFailure: record);
                    }
                    else
                    {
                        record.OnAttempts++;
                        record.LastCommandAt = now;
                        Save();
                        _logger.LogWarning("{Reason} ({Entity}, try {Try})", step.Reason, record.EntityId, record.OnAttempts);
                        command = SendAsync(record.EntityId, true, "switching the car charger on again", rollBackOnFailure: null);
                    }

                    break;

                case SolarSoakKind.SwitchOff:
                    if (!record!.Ending)
                    {
                        _logger.LogInformation("{Reason} ({Entity} off)", step.Reason, record.EntityId);
                    }
                    else
                    {
                        _logger.LogWarning("{Reason} ({Entity}, try {Try})", step.Reason, record.EntityId, record.OffAttempts + 1);
                    }

                    record.Ending = true;
                    record.OffAttempts++;
                    record.LastCommandAt = now;
                    _maskUntil = now + CarSolarSoak.MaskGrace;
                    Save();
                    command = SendAsync(record.EntityId, false, "switching the car charger off after the wasted solar", rollBackOnFailure: null);
                    break;

                case SolarSoakKind.LeaveOff:
                    record!.LeftOff = true;
                    _maskUntil = now + CarSolarSoak.MaskGrace;
                    Save();
                    _logger.LogInformation("{Reason} (until about {End:HH:mm})", step.Reason, record.WindowEnd);
                    break;

                case SolarSoakKind.Release:
                case SolarSoakKind.Failed:
                    _logger.Log(step.Kind == SolarSoakKind.Failed ? LogLevel.Error : LogLevel.Information, "{Reason}", step.Reason);
                    _lastEndedAt = now;
                    _record = null;
                    Save();
                    break;

                default:
                    if (step.LogOnce)
                    {
                        if (_lastLoggedOnce != step.Reason)
                        {
                            _lastLoggedOnce = step.Reason;
                            _logger.LogInformation("{Reason}", step.Reason);
                        }
                    }
                    else if (step.Reason != _lastReasonLogged && _record != null)
                    {
                        _lastReasonLogged = step.Reason;
                        _logger.LogDebug("{Reason}", step.Reason);
                    }

                    break;
            }

            // A LeftOff record does not suppress the car hold (SuppressesCarHold), so it must not keep the VPP pause away either.
            holds = _record is { LeftOff: false };
            if (_record is { LeftOff: false, Ending: false } && step.Kind != SolarSoakKind.Failed)
            {
                note = waste != null
                    ? $"the car charger is taking {waste.Describe()}, so the battery follows its plan"
                    : "the car charger is taking solar that would otherwise be wasted, so the battery follows its plan";
            }
            else if (step.Kind is SolarSoakKind.SwitchOff or SolarSoakKind.LeaveOff)
            {
                note = step.Reason;
            }
        }

        return new SolarSoakOutcome(step, note, holds, step.CheckAgainIn, command);
    }

    private async Task SendAsync(string entityId, bool on, string what, SolarSoakRecord? rollBackOnFailure)
    {
        bool ok;
        try
        {
            ok = await _control.SetSwitchAsync(on);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error {What} ({Entity})", what, entityId);
            ok = false;
        }

        if (ok)
        {
            return;
        }

        _logger.LogWarning("Home Assistant did not accept the command for {What} ({Entity})", what, entityId);
        if (rollBackOnFailure != null)
        {
            // The first command did not go, so nothing was switched on: forget it rather than "switch off" a charger that never started, and
            // do not try again for a little (the next pass would otherwise send it every few seconds).
            lock (_lock)
            {
                if (ReferenceEquals(_record, rollBackOnFailure))
                {
                    _record = null;
                    _failedAt = _time.GetUtcNow();
                    Save();
                }
            }
        }
    }

    private SolarSoakRecord? Load()
    {
        if (_path == null || !File.Exists(_path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<SolarSoakRecord>(File.ReadAllText(_path), _json);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read {Path}; assuming the app has not switched the car charger on", _path);
            return null;
        }
    }

    private void Save()
    {
        if (_path == null)
        {
            return;
        }

        try
        {
            if (_record == null)
            {
                if (File.Exists(_path))
                {
                    File.Delete(_path);
                }

                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(_record, _json));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save {Path}", _path);
        }
    }
}
