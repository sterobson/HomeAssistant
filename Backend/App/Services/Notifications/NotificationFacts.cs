using HomeAssistant.Services.Energy.Vpp;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace HomeAssistant.Services.Notifications;

/// <summary>What the inverter has been doing with the battery's commands, as the battery controller sees it.</summary>
/// <param name="IgnoringCommands">A command was sent, read back 30 s later and found reverted (<c>BatteryWriteGuard</c>), and none has held since.</param>
/// <param name="Locked">The inverter's lock state reads Locked.</param>
/// <param name="Wanted">For <paramref name="IgnoringCommands"/>: the state the controller wanted, e.g. "ForceCharging".</param>
/// <param name="Read">For <paramref name="IgnoringCommands"/>: the state the inverter read back.</param>
/// <param name="ChargeWantedSince">Since when the controller has wanted the battery to force-charge, without a break; null when it does not.</param>
/// <param name="ChargeAtStart">The battery's charge, in percent, when that began.</param>
/// <param name="ChargeNow">The battery's charge, in percent, now.</param>
public record InverterFacts(bool IgnoringCommands, bool Locked, string? Wanted, string? Read, DateTimeOffset? ChargeWantedSince, double? ChargeAtStart,
    double? ChargeNow)
{
    public bool ChargeWanted => ChargeWantedSince != null;
}

/// <param name="RoomKey">A stable identifier for the zone: its canonical name, lower case.</param>
/// <param name="RoomName">What the zone is called on screen.</param>
/// <param name="SilentSince">When its thermometer last reported (the app's clock).</param>
public record SilentThermometer(string RoomKey, string RoomName, DateTimeOffset SilentSince);

/// <param name="ValveEntityId">The valve's climate entity.</param>
/// <param name="Kind">One of <c>ValveHealthKinds</c>.</param>
public record ValveFinding(string ValveEntityId, string DeviceName, string RoomName, string Kind);

/// <summary>The heating, as the notification service needs it. Written by the heating controller after each pass.</summary>
/// <param name="InRelayMode">The app runs the boiler through its relay (otherwise the relay is not its business).</param>
/// <param name="RelayUnavailable">The relay reads unavailable.</param>
public record HeatingFactsSnapshot(bool InRelayMode, bool RelayUnavailable, IReadOnlyList<SilentThermometer> SilentThermometers,
    IReadOnlyList<ValveFinding> ValveFindings)
{
    public static readonly HeatingFactsSnapshot Empty = new(false, false, [], []);
}

internal interface IHeatingFacts
{
    HeatingFactsSnapshot Current { get; }

    void Set(HeatingFactsSnapshot snapshot);
}

/// <summary>Holds the latest <see cref="HeatingFactsSnapshot"/> between the heating controller and the notification service.</summary>
internal sealed class HeatingFacts : IHeatingFacts
{
    private HeatingFactsSnapshot _current = HeatingFactsSnapshot.Empty;

    public HeatingFactsSnapshot Current => Volatile.Read(ref _current);

    public void Set(HeatingFactsSnapshot snapshot) => Volatile.Write(ref _current, snapshot);
}

/// <summary>A replaceable cell that is low, by the daily readings.</summary>
public record LowBattery(string EntityId, string Name, double Percent);

/// <summary>An ended export event and what it paid, by the hourly energy history (null when the hours are not all recorded).</summary>
public record VppResultFact(VppEvent Event, double? ExportKwh, double? EarningsPence);

/// <summary>Everything the decider needs beyond the projection and the events; each part is empty when not known.</summary>
public record NotificationFacts(
    InverterFacts? Inverter = null,
    IReadOnlyList<SilentThermometer>? SilentThermometers = null,
    IReadOnlyList<ValveFinding>? ValveFindings = null,
    bool RelayInRelayMode = false,
    bool RelayUnavailable = false,
    IReadOnlyList<LowBattery>? LowBatteries = null,
    IReadOnlyList<VppResultFact>? VppResults = null,
    IReadOnlyList<VppEvent>? CancelledEvents = null,
    PriceFacts? Prices = null)
{
    public static readonly NotificationFacts None = new();

    public IReadOnlyList<SilentThermometer> SilentThermometersOrEmpty => SilentThermometers ?? [];

    public IReadOnlyList<ValveFinding> ValveFindingsOrEmpty => ValveFindings ?? [];

    public IReadOnlyList<LowBattery> LowBatteriesOrEmpty => LowBatteries ?? [];

    public IReadOnlyList<VppResultFact> VppResultsOrEmpty => VppResults ?? [];

    public IReadOnlyList<VppEvent> CancelledEventsOrEmpty => CancelledEvents ?? [];
}

/// <summary>Where the battery controller says how the inverter is behaving (implemented by <c>BatteryControlService</c>).</summary>
internal interface IInverterHealthSource
{
    InverterFacts GetInverterFacts();
}

/// <summary>
/// Notices a battery that has been told to force-charge and has not charged. Pure: time and charge are passed in. A break in
/// the wish (the controller stops wanting a charge) starts it over, so a battery that is simply full, or paused for the car,
/// is never accused.
/// </summary>
internal sealed class ChargeWatch
{
    private DateTimeOffset? _since;
    private double? _atStart;
    private double? _now;

    public void Observe(DateTimeOffset now, bool chargeWanted, double? chargePercent)
    {
        if (!chargeWanted)
        {
            _since = null;
            _atStart = null;
            _now = chargePercent;
            return;
        }

        if (_since == null)
        {
            _since = now;
            _atStart = chargePercent;
        }

        _now = chargePercent;
    }

    public (DateTimeOffset? Since, double? AtStart, double? Now) Snapshot => (_since, _atStart, _now);
}

/// <summary>Names the zone for a notification: its display name if it has one, else its canonical name, first letter capital.</summary>
internal static class RoomNaming
{
    public static string Label(string name, string? displayName)
    {
        string label = string.IsNullOrWhiteSpace(displayName) ? name.Trim() : displayName.Trim();
        return label.Length == 0 ? label : char.ToUpperInvariant(label[0]) + label[1..];
    }

    public static string Key(string name) => string.Concat(name.Trim().ToLowerInvariant().Where(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
}
