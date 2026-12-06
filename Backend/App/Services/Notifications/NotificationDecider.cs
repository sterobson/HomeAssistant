using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared.Climate;
using HomeAssistant.Shared.Notifications;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace HomeAssistant.Services.Notifications;

/// <summary>One half hour of the projection, with what each notification needs from it.</summary>
public record ProjectedSlot(DateTimeOffset Start, double Hours, double ImportPence, double ExportPence, double ImportKwh, double ClippedKwh,
    double SocStartPercent, double SocEndPercent)
{
    public DateTimeOffset End => Start.AddHours(Hours);

    /// <summary>The codebase's definition of a cheap time (as the VPP planner has it): importing costs less than exporting earns.</summary>
    public bool IsCheap => ImportPence < ExportPence;
}

/// <param name="Slots">The projection's slots from now on, in order; empty when there is no (fresh) projection.</param>
/// <param name="Events">Events not cancelled that have not ended.</param>
/// <param name="FloorPercent">The charge the battery does not go below by choice.</param>
/// <param name="Facts">What the inverter, heating and devices are doing; none when not known.</param>
/// <param name="EpisodeStarts">
/// When each ongoing condition began, by <c>type|entity</c> (the <see cref="EpisodeLedger"/>). A condition missing from it began now.
/// </param>
public record NotificationInputs(DateTimeOffset Now, TimeZoneInfo Zone, NotificationSettings Settings, IReadOnlyList<VppEvent> Events,
    IReadOnlyList<ProjectedSlot> Slots, double FloorPercent, NotificationFacts? Facts = null,
    IReadOnlyDictionary<string, DateTimeOffset>? EpisodeStarts = null)
{
    public NotificationFacts FactsOrNone => Facts ?? NotificationFacts.None;

    public DateTimeOffset StartOf(string type, string entity) =>
        EpisodeStarts != null && EpisodeStarts.TryGetValue(NotificationDecider.EpisodeKey(type, entity), out DateTimeOffset start) ? start : Now;
}

/// <param name="Key">What makes this notification the same one again. Once sent it is never sent again.</param>
/// <param name="BypassQuietHours">Goes out during quiet hours (only the inverter alert, while a charge is wanted).</param>
/// <param name="AlsoMarkSent">Other keys this one stands for (several things told in one notification), recorded as sent with it.</param>
/// <param name="Detail">A short clause for merging several of the same type into one notification.</param>
public record NotificationCandidate(string Type, string Key, string Title, string Body, string Url, int TtlSeconds, bool BypassQuietHours = false,
    IReadOnlyList<string>? AlsoMarkSent = null, string? Detail = null);

/// <summary>
/// Decides which notifications to send now (owner, 2026-12-02; the rules are <c>docs/NOTIFICATIONS-PLAN.md</c>). Pure:
/// everything it needs is in the inputs, so each rule is tested against a London clock. Every notification has a key, and a
/// key already sent is never sent again; the caller records a key as sent only once the notification has been accepted for
/// delivery. Things that last (the inverter ignoring commands, a silent thermometer, an unavailable relay, a low battery)
/// are episodes: one alert for the outage, optionally a reminder, optionally one message when it clears, and a new alert
/// for the next outage. During quiet hours nothing is returned (except what bypasses them) and nothing is recorded: the
/// same decisions are made again every minute, so what still matters when quiet hours end goes out then, and what no longer
/// matters never does. A global cap of <see cref="MaxPerHour"/> an hour (<see cref="MaxPerTypePerHour"/> of one type) holds
/// the excess back to a later minute; it is still true then, or it is not sent.
/// </summary>
public static partial class NotificationDecider
{
    /// <summary>How far ahead of an event "starting soon" is sent.</summary>
    public static readonly TimeSpan SoonWindow = TimeSpan.FromMinutes(30);

    /// <summary>Tonight is from this local hour to midnight.</summary>
    public const int TonightStartHour = 17;

    /// <summary>"Tonight's import cost" is sent from this local hour (so there is time to act), until 23:00.</summary>
    public const int ImportCostFromHour = 12;

    public const int ImportCostUntilHour = 23;

    /// <summary>Less solar than this going to waste is rounding noise, not worth a buzz.</summary>
    public const double MinClippedKwh = 2.0;

    /// <summary>The battery counts as at its floor when within this many points of it.</summary>
    public const double FloorTolerancePercent = 1.5;

    /// <summary>Peak-rate import between the floor and the cheap rate must be at least this to be worth telling.</summary>
    public const double MinFloorImportKwh = 0.5;

    /// <summary>How far ahead the floor warning looks.</summary>
    public static readonly TimeSpan FloorLookAhead = TimeSpan.FromHours(24);

    /// <summary>A battery told to charge for this long without its charge rising a point is not charging.</summary>
    public static readonly TimeSpan NotChargingAfter = TimeSpan.FromMinutes(20);

    /// <summary>A relay unavailable for less than this is a blip.</summary>
    public static readonly TimeSpan RelayUnavailableAfter = TimeSpan.FromMinutes(10);

    /// <summary>The inverter alert is repeated this often while it lasts.</summary>
    public static readonly TimeSpan InverterReminderEvery = TimeSpan.FromHours(6);

    /// <summary>A silent thermometer is repeated this often while it lasts.</summary>
    public static readonly TimeSpan ThermometerReminderEvery = TimeSpan.FromHours(24);

    /// <summary>A cell is low at or under this level, on two daily readings in a row.</summary>
    public const double LowBatteryPercent = 20;

    /// <summary>A cell that was low stays on the list until it is over this (replaced), so a reading that wobbles does not alert again.</summary>
    public const double LowBatteryRecoveredPercent = 30;

    /// <summary>A result is told within this long of the event ending.</summary>
    public static readonly TimeSpan ResultValidFor = TimeSpan.FromHours(24);

    /// <summary>A "cleared" message is sent only for an alert sent within this long.</summary>
    public static readonly TimeSpan ClearedValidFor = TimeSpan.FromDays(3);

    /// <summary>Prices must be bad this long before it is worth a message: they are re-read often and a failed fetch usually mends itself.</summary>
    public static readonly TimeSpan PricesMissingAfter = TimeSpan.FromMinutes(15);

    public static readonly TimeSpan PricesReminderEvery = TimeSpan.FromHours(12);

    public const int MaxPerHour = 6;

    public const int MaxPerTypePerHour = 2;

    public const string BatteryUrl = "/battery";

    public const string HeatingUrl = "/heating";

    private const int ThreeHours = 3 * 3600;

    private const int OneDay = 24 * 3600;

    [GeneratedRegex(@":r\d+$")]
    private static partial Regex ReminderSuffix();

    public static string EpisodeKey(string type, string entity) => $"{type}|{entity}";

    /// <summary>
    /// The conditions that are ongoing now, as <c>type|entity</c> keys, before any debounce: what the caller tells the
    /// <see cref="EpisodeLedger"/> so it can say when each began.
    /// </summary>
    public static List<string> ActiveEpisodeKeys(NotificationInputs inputs) =>
    [
        .. InverterEpisodes(inputs).Select(e => EpisodeKey(NotificationTypes.InverterIgnoringCommands, e.Entity)),
        .. ThermometerEpisodes(inputs).Select(e => EpisodeKey(NotificationTypes.ThermometerSilent, e.Entity)),
        .. ValveEpisodes(inputs).Select(e => EpisodeKey(NotificationTypes.ValveFault, e.Entity)),
        .. RelayEpisodes(inputs, debounce: false).Select(e => EpisodeKey(NotificationTypes.BoilerRelayUnavailable, e.Entity)),
        .. PriceEpisodes(inputs, debounce: false).Select(e => EpisodeKey(NotificationTypes.PricesMissing, e.Entity)),
        .. LowBatteryEpisodes(inputs).Select(e => EpisodeKey(NotificationTypes.DeviceBatteryLow, e.Entity))
    ];

    /// <param name="inputs">What is known now.</param>
    /// <param name="sent">The keys already sent, with when.</param>
    /// <param name="onCapped">Told of a notification held back by the cap, so the caller can log it.</param>
    public static List<NotificationCandidate> Decide(NotificationInputs inputs, IReadOnlyDictionary<string, DateTimeOffset> sent,
        Action<NotificationCandidate>? onCapped = null)
    {
        List<NotificationCandidate> candidates = [];
        candidates.AddRange(VppStartingSoon(inputs));
        candidates.AddRange(VppAnnounced(inputs));
        candidates.AddRange(VppCancelled(inputs, sent));
        candidates.AddRange(VppResults(inputs));
        candidates.AddRange(InverterNotifications(inputs, sent));
        AddIfNotNull(candidates, BatteryFloorBeforeCheap(inputs));
        AddIfNotNull(candidates, ImportCostHigh(inputs));
        AddIfNotNull(candidates, SolarWasted(inputs));
        candidates.AddRange(Merge(Episodes(inputs, sent, NotificationTypes.ThermometerSilent, ThermometerEpisodes(inputs),
            ThermometerReminderEvery, followUp: null, ThreeHours * 8), MergeThermometers));
        candidates.AddRange(Episodes(inputs, sent, NotificationTypes.ValveFault, ValveEpisodes(inputs), reminderEvery: null, followUp: null, OneDay));
        candidates.AddRange(Episodes(inputs, sent, NotificationTypes.BoilerRelayUnavailable, RelayEpisodes(inputs, debounce: true), reminderEvery: null,
            followUp: _ => ("The boiler relay is available again", "The app can switch the boiler again."), ThreeHours));
        candidates.AddRange(Episodes(inputs, sent, NotificationTypes.PricesMissing, PriceEpisodes(inputs, debounce: true), PricesReminderEvery,
            followUp: _ => ("Prices are back", "The battery has import and export prices to plan with again."), 6 * 3600));
        candidates.AddRange(Merge(Episodes(inputs, sent, NotificationTypes.DeviceBatteryLow, LowBatteryEpisodes(inputs), reminderEvery: null, followUp: null, OneDay),
            MergeLowBatteries));

        candidates = [.. candidates.Where(c => !sent.ContainsKey(c.Key))];

        DateTime local = TimeZoneInfo.ConvertTime(inputs.Now, inputs.Zone).DateTime;
        if (inputs.Settings.IsQuiet(local.Hour * 60 + local.Minute))
        {
            candidates = [.. candidates.Where(c => c.BypassQuietHours)];
        }

        return ApplyCap(candidates, inputs.Now, sent, onCapped);
    }

    private static void AddIfNotNull(List<NotificationCandidate> list, NotificationCandidate? candidate)
    {
        if (candidate != null)
        {
            list.Add(candidate);
        }
    }

    /// <summary>At most <see cref="MaxPerHour"/> in the hour, <see cref="MaxPerTypePerHour"/> of a type; the bypassing ones first, then in order.</summary>
    private static List<NotificationCandidate> ApplyCap(List<NotificationCandidate> candidates, DateTimeOffset now,
        IReadOnlyDictionary<string, DateTimeOffset> sent, Action<NotificationCandidate>? onCapped)
    {
        List<DateTimeOffset> lastHour = [.. sent.Where(kv => now - kv.Value < TimeSpan.FromHours(1) && now >= kv.Value).Select(kv => kv.Value)];
        Dictionary<string, int> perType = sent.Where(kv => now - kv.Value < TimeSpan.FromHours(1) && now >= kv.Value)
            .GroupBy(kv => TypeOfKey(kv.Key)).ToDictionary(g => g.Key, g => g.Count());
        int total = lastHour.Count;

        List<NotificationCandidate> allowed = [];
        foreach (NotificationCandidate candidate in candidates.OrderByDescending(c => c.BypassQuietHours))
        {
            perType.TryGetValue(candidate.Type, out int ofType);
            if (total >= MaxPerHour || ofType >= MaxPerTypePerHour)
            {
                onCapped?.Invoke(candidate);
                continue;
            }

            total++;
            perType[candidate.Type] = ofType + 1;
            allowed.Add(candidate);
        }

        return [.. candidates.Where(allowed.Contains)];
    }

    internal static string TypeOfKey(string key)
    {
        int colon = key.IndexOf(':');
        return colon < 0 ? key : key[..colon];
    }

    // ---- VPP ----

    /// <summary>(1) Every event that has not started and is not opted out, except one that is about to start, which "starting soon" covers.</summary>
    internal static List<NotificationCandidate> VppAnnounced(NotificationInputs inputs)
    {
        List<NotificationCandidate> found = [];
        foreach (VppEvent vppEvent in inputs.Events.Where(e => !e.OptedOut && e.Start > inputs.Now + SoonWindow).OrderBy(e => e.Start))
        {
            string kind = DirectionWord(vppEvent);
            string window = $"{FormatDayTime(vppEvent.Start, inputs.Zone)} to {FormatTime(vppEvent.End, inputs.Zone)} ({FormatDuration(vppEvent.Duration)})";
            string body = vppEvent.Direction == VppEventDirection.Export
                ? $"Axle has announced an {kind} event, {window}."
                : $"Axle has announced an {kind} event, {window}.";
            ProjectedSlot? slot = inputs.Slots.FirstOrDefault(s => s.Start <= vppEvent.Start && vppEvent.Start < s.End);
            if (slot != null && vppEvent.Direction == VppEventDirection.Export)
            {
                body += $" The battery is predicted to be at {Math.Round(slot.SocStartPercent):F0}% when it starts.";
            }

            found.Add(new NotificationCandidate(NotificationTypes.VppAnnounced, $"{NotificationTypes.VppAnnounced}:{KeyTime(vppEvent.Start)}",
                "VPP event announced", body, BatteryUrl, 6 * 3600));
        }

        return found;
    }

    /// <summary>(3) An event starting within <see cref="SoonWindow"/>, with the charge the projection has the battery at then.</summary>
    internal static List<NotificationCandidate> VppStartingSoon(NotificationInputs inputs)
    {
        List<NotificationCandidate> found = [];
        foreach (VppEvent vppEvent in inputs.Events.Where(e => !e.OptedOut && e.Start > inputs.Now && e.Start <= inputs.Now + SoonWindow).OrderBy(e => e.Start))
        {
            int minutes = (int)Math.Ceiling((vppEvent.Start - inputs.Now).TotalMinutes);
            string kind = DirectionWord(vppEvent);
            string body = $"The {kind} event starts at {FormatTime(vppEvent.Start, inputs.Zone)} (in {minutes} min) and runs until {FormatTime(vppEvent.End, inputs.Zone)}.";

            ProjectedSlot? slot = inputs.Slots.FirstOrDefault(s => s.Start <= vppEvent.Start && vppEvent.Start < s.End);
            if (slot != null)
            {
                body += $" The battery is predicted to be at {Math.Round(slot.SocStartPercent):F0}% when it starts.";
            }

            found.Add(new NotificationCandidate(NotificationTypes.VppStartingSoon, $"{NotificationTypes.VppStartingSoon}:{KeyTime(vppEvent.Start)}",
                "VPP event starting soon", body, BatteryUrl, (int)Math.Max(300, (vppEvent.Start - inputs.Now).TotalSeconds)));
        }

        return found;
    }

    /// <summary>(2) An event we told the owner about (announced or starting soon) is withdrawn before it starts. Never for one we never announced.</summary>
    internal static List<NotificationCandidate> VppCancelled(NotificationInputs inputs, IReadOnlyDictionary<string, DateTimeOffset> sent)
    {
        List<NotificationCandidate> found = [];
        foreach (VppEvent vppEvent in inputs.FactsOrNone.CancelledEventsOrEmpty.Where(e => e.Start > inputs.Now).OrderBy(e => e.Start))
        {
            string time = KeyTime(vppEvent.Start);
            if (!sent.ContainsKey($"{NotificationTypes.VppAnnounced}:{time}") && !sent.ContainsKey($"{NotificationTypes.VppStartingSoon}:{time}"))
            {
                continue;
            }

            string body = $"The Axle {DirectionWord(vppEvent)} event on {FormatDayTime(vppEvent.Start, inputs.Zone)} to {FormatTime(vppEvent.End, inputs.Zone)} is no longer announced. " +
                "The battery is back on its normal rules.";
            found.Add(new NotificationCandidate(NotificationTypes.VppCancelled, $"{NotificationTypes.VppCancelled}:{time}",
                "VPP event cancelled", body, BatteryUrl, 6 * 3600));
        }

        return found;
    }

    /// <summary>(4) An event that has ended, within a day of it, with what it exported, or that nothing was exported.</summary>
    internal static List<NotificationCandidate> VppResults(NotificationInputs inputs)
    {
        List<NotificationCandidate> found = [];
        foreach (VppResultFact result in inputs.FactsOrNone.VppResultsOrEmpty.Where(r => r.Event.End <= inputs.Now && inputs.Now - r.Event.End <= ResultValidFor))
        {
            string when = $"{FormatDayTime(result.Event.Start, inputs.Zone)} to {FormatTime(result.Event.End, inputs.Zone)}";
            string body;
            if (result.Event.OptedOut)
            {
                body = $"You opted out of the Axle event on {when}, so the battery was not dispatched and nothing was earned.";
            }
            else if (result.ExportKwh == null)
            {
                continue;
            }
            else if (result.ExportKwh < 0.05)
            {
                body = $"The Axle event on {when} finished, but no energy was exported, so nothing is earned. Check the battery and inverter.";
            }
            else
            {
                body = $"The Axle event on {when} finished. About {result.ExportKwh:F1} kWh was exported, roughly {Pounds(result.EarningsPence ?? result.ExportKwh.Value * 100)} from Axle. " +
                    "It is an estimate from the inverter's readings, not Axle's figure.";
            }

            found.Add(new NotificationCandidate(NotificationTypes.VppResult, $"{NotificationTypes.VppResult}:{KeyTime(result.Event.Start)}",
                "VPP event finished", body, BatteryUrl, OneDay));
        }

        return found;
    }

    // ---- Battery and inverter ----

    private sealed record Episode(string Entity, string Title, string Body, string Url, string? Detail = null, bool Bypass = false);

    /// <summary>The episode entity for the write guard's revert and the lock state: the inverter is the thing at fault, so it says it is obeying again.</summary>
    internal const string InverterEntity = "inverter";

    /// <summary>The episode entity for a battery that was told to charge and did not: a different cause, its own wording, and no "obeying again".</summary>
    internal const string ChargeStallEntity = "inverter-charge";

    /// <summary>
    /// A battery told to force-charge for <see cref="NotChargingAfter"/> whose charge has not risen a point. Not when the charge began within the
    /// taper of full (<see cref="ChargeTaper.NoStallAlertFromPercent"/>): there the battery takes next to nothing and a point in 20 minutes is
    /// not to be expected, so a full battery, held at 100% and drifted to 99%, was accused of ignoring the inverter at 05:21 on 2026-12-05 and 06
    /// (HOME-ASSISTANT.md gotcha 61). A real stall lower down still alerts.
    /// </summary>
    internal static bool IsNotCharging(NotificationInputs inputs, InverterFacts facts) =>
        facts.ChargeWantedSince is { } since && inputs.Now - since >= NotChargingAfter && facts.ChargeAtStart is { } atStart && facts.ChargeNow is { } now
        && atStart < ChargeTaper.NoStallAlertFromPercent && now - atStart < 1;

    private static List<Episode> InverterEpisodes(NotificationInputs inputs)
    {
        InverterFacts? inverter = inputs.FactsOrNone.Inverter;
        if (inverter == null)
        {
            return [];
        }

        // It breaks through quiet hours only while a charge is wanted: a night's charge can still be saved at 23:45, not at 07:00.
        if (inverter.IgnoringCommands || inverter.Locked)
        {
            string body;
            if (inverter.IgnoringCommands)
            {
                string wanted = DescribeState(inverter.Wanted);
                body = $"The inverter is ignoring the battery. It reverted {wanted} within 30 seconds" + (inverter.Locked ? " and its lock state is Locked. " : ". ") +
                    "Unlock it in Home Assistant or the SolaX app.";
            }
            else
            {
                body = "The inverter's lock state is Locked, so it is likely to ignore the battery's commands. Unlock it in Home Assistant or the SolaX app.";
            }

            return [new Episode(InverterEntity, "Inverter ignoring the battery", body, BatteryUrl, Bypass: inverter.ChargeWanted)];
        }

        if (IsNotCharging(inputs, inverter))
        {
            return [new Episode(ChargeStallEntity, "Battery not charging",
                "The battery was told to charge and its charge has not risen for 20 minutes. Check the inverter.", BatteryUrl, Bypass: inverter.ChargeWanted)];
        }

        return [];
    }

    /// <summary>
    /// (5) The inverter ignoring commands (reverting them, locked) and the battery not charging when told to. Only the first two say "obeying again"
    /// when they end: a stall ends because the wish for a charge stopped (the next price, the charge target), not because the battery charged, so
    /// "charging again" would be as wrong as the old text, and the alert simply stands as sent.
    /// </summary>
    internal static List<NotificationCandidate> InverterNotifications(NotificationInputs inputs, IReadOnlyDictionary<string, DateTimeOffset> sent) =>
        Episodes(inputs, sent, NotificationTypes.InverterIgnoringCommands, InverterEpisodes(inputs), InverterReminderEvery,
            followUp: entity => entity == InverterEntity
                ? ("The inverter is obeying again", "The inverter is obeying the battery's commands again.")
                : null, ThreeHours);

    /// <summary>(6) The battery reaches its floor while importing at a non-cheap rate, and the cheap rate is still ahead.</summary>
    internal static NotificationCandidate? BatteryFloorBeforeCheap(NotificationInputs inputs)
    {
        double atFloor = inputs.FloorPercent + FloorTolerancePercent;
        List<ProjectedSlot> slots = [.. inputs.Slots.Where(s => s.End > inputs.Now).OrderBy(s => s.Start)];
        int hit = slots.FindIndex(s => s.Start < inputs.Now + FloorLookAhead && s.SocEndPercent <= atFloor && s.ImportKwh > 0 && !s.IsCheap);
        if (hit < 0)
        {
            return null;
        }

        int cheap = slots.FindIndex(hit, s => s.IsCheap);
        if (cheap < 0)
        {
            return null;
        }

        ProjectedSlot floorSlot = slots[hit];
        double kwh = 0;
        double pence = 0;
        for (int i = hit; i < cheap; i++)
        {
            kwh += slots[i].ImportKwh;
            pence += slots[i].ImportKwh * slots[i].ImportPence;
        }

        if (kwh < MinFloorImportKwh)
        {
            return null;
        }

        string when = floorSlot.Start <= inputs.Now ? "is at" : "is predicted to reach";
        string reaching = floorSlot.Start <= inputs.Now ? string.Empty : $" at {FormatTime(floorSlot.Start, inputs.Zone)}";
        string body = $"The battery {when} its floor ({Math.Round(inputs.FloorPercent):F0}%){reaching}. The house would then import about {kwh:F1} kWh at the peak rate " +
            $"({Pounds(pence)}) until the cheap rate starts at {FormatTime(slots[cheap].Start, inputs.Zone)}.";
        DateTime floorDay = TimeZoneInfo.ConvertTime(floorSlot.Start > inputs.Now ? floorSlot.Start : inputs.Now, inputs.Zone).DateTime;
        return new NotificationCandidate(NotificationTypes.BatteryFloorBeforeCheap, $"{NotificationTypes.BatteryFloorBeforeCheap}:{floorDay:yyyy-MM-dd}",
            "Battery will run out before the cheap rate", body, BatteryUrl, ThreeHours);
    }

    /// <summary>(7) Tonight (17:00 to midnight, local): what the projection has the house importing, at its prices, over the threshold.</summary>
    internal static NotificationCandidate? ImportCostHigh(NotificationInputs inputs)
    {
        DateTime local = TimeZoneInfo.ConvertTime(inputs.Now, inputs.Zone).DateTime;
        if (local.Hour < ImportCostFromHour || local.Hour >= ImportCostUntilHour)
        {
            return null;
        }

        DateTime tonightStartLocal = local.Date.AddHours(TonightStartHour);
        DateTime tonightEndLocal = local.Date.AddDays(1);
        double pence = 0;
        double kwh = 0;
        foreach (ProjectedSlot slot in inputs.Slots)
        {
            DateTime slotLocal = TimeZoneInfo.ConvertTime(slot.Start, inputs.Zone).DateTime;
            if (slotLocal >= tonightStartLocal && slotLocal < tonightEndLocal)
            {
                pence += slot.ImportKwh * slot.ImportPence;
                kwh += slot.ImportKwh;
            }
        }

        double threshold = inputs.Settings.ImportCostThresholdPence;
        if (pence <= 0 || pence < threshold)
        {
            return null;
        }

        string body = $"Tonight's grid import is predicted to cost about {Pounds(pence)} ({kwh:F1} kWh between {TonightStartHour}:00 and midnight). " +
            $"Your threshold is {Pounds(threshold)}.";
        return new NotificationCandidate(NotificationTypes.ImportCostHigh, $"{NotificationTypes.ImportCostHigh}:{local:yyyy-MM-dd}",
            "High import cost tonight", body, BatteryUrl, ThreeHours);
    }

    /// <summary>(8) Solar the projection expects to lose for the rest of today (battery full, export at its limit).</summary>
    internal static NotificationCandidate? SolarWasted(NotificationInputs inputs)
    {
        DateTime local = TimeZoneInfo.ConvertTime(inputs.Now, inputs.Zone).DateTime;
        double clipped = 0;
        DateTimeOffset? first = null;
        DateTimeOffset? last = null;
        foreach (ProjectedSlot slot in inputs.Slots)
        {
            if (TimeZoneInfo.ConvertTime(slot.Start, inputs.Zone).Date != local.Date || slot.ClippedKwh <= 0)
            {
                continue;
            }

            clipped += slot.ClippedKwh;
            first ??= slot.Start;
            last = slot.End;
        }

        if (clipped < MinClippedKwh || first == null || last == null)
        {
            return null;
        }

        string body = $"About {clipped:F1} kWh of solar is predicted to be wasted today, between {FormatTime(first.Value, inputs.Zone)} and {FormatTime(last.Value, inputs.Zone)}: " +
            "the battery will be full and export is at its limit.";
        return new NotificationCandidate(NotificationTypes.SolarWasted, $"{NotificationTypes.SolarWasted}:{local:yyyy-MM-dd}",
            "Solar going to waste", body, BatteryUrl, ThreeHours);
    }

    // ---- Heating and devices (episodes) ----

    private static List<Episode> ThermometerEpisodes(NotificationInputs inputs) =>
    [
        .. inputs.FactsOrNone.SilentThermometersOrEmpty.Select(t =>
        {
            int minutes = (int)Math.Max(1, (inputs.Now - t.SilentSince).TotalMinutes);
            string detail = $"{t.RoomName} has not reported for {FormatMinutes(minutes)}";
            return new Episode(t.RoomKey, "A thermometer has gone silent", $"{detail}, so its heating is off. Check its battery.", HeatingUrl, detail);
        })
    ];

    private static List<Episode> ValveEpisodes(NotificationInputs inputs) =>
    [
        .. inputs.FactsOrNone.ValveFindingsOrEmpty.Select(v => new Episode($"{v.ValveEntityId}.{v.Kind}", "Valve fault",
            $"{v.DeviceName} {ValveHealthKinds.Describe(v.Kind)}.", HeatingUrl))
    ];

    private static List<Episode> RelayEpisodes(NotificationInputs inputs, bool debounce)
    {
        NotificationFacts facts = inputs.FactsOrNone;
        if (!facts.RelayInRelayMode || !facts.RelayUnavailable)
        {
            return [];
        }

        if (debounce && inputs.Now - inputs.StartOf(NotificationTypes.BoilerRelayUnavailable, "relay") < RelayUnavailableAfter)
        {
            return [];
        }

        return [new Episode("relay", "The boiler relay is unavailable", "The app cannot switch the boiler, so there may be no heating.", HeatingUrl)];
    }

    /// <summary>
    /// (9b) The prices the battery plans with are missing or unusable (<see cref="PriceHealth"/>), for 15 minutes (a failed fetch
    /// often mends itself). One episode for the lot. It breaks through quiet hours when an import price is at fault, because
    /// without import prices the cheap-window charge cannot be planned, and that is what an owner can still act on at night.
    /// </summary>
    private static List<Episode> PriceEpisodes(NotificationInputs inputs, bool debounce)
    {
        PriceFacts? prices = inputs.FactsOrNone.Prices;
        if (prices == null)
        {
            return [];
        }

        DateTime local = TimeZoneInfo.ConvertTime(inputs.Now, inputs.Zone).DateTime;
        List<PriceProblem> problems = PriceHealth.Assess(prices, local.Hour * 60 + local.Minute, PriceHealth.IsTomorrowDue(local.Hour));
        if (problems.Count == 0 || (debounce && inputs.Now - inputs.StartOf(NotificationTypes.PricesMissing, "prices") < PricesMissingAfter))
        {
            return [];
        }

        bool import = problems.Any(p => p.Import);
        string listed = string.Join("; ", problems.Take(3).Select(p => p.Description)) + (problems.Count > 3 ? $"; and {problems.Count - 3} more" : string.Empty);
        string body = $"{listed}. " + (import ? "The battery can't plan the cheap window until they are back." : "The battery plans with what it has until they are back.");
        return [new Episode("prices", "Electricity prices are missing", body, BatteryUrl, Bypass: import)];
    }

    private static List<Episode> LowBatteryEpisodes(NotificationInputs inputs) =>
    [
        .. inputs.FactsOrNone.LowBatteriesOrEmpty.Select(b => new Episode(b.EntityId, "A device battery is low",
            $"{b.Name} is at {b.Percent:F0}%.", HeatingUrl, $"{b.Name} ({b.Percent:F0}%)"))
    ];

    private static string MergeThermometers(List<NotificationCandidate> parts) =>
        $"{parts.Count} thermometers have gone silent, so their zones' heating is off: {string.Join("; ", parts.Select(p => p.Detail))}. Check their batteries.";

    private static string MergeLowBatteries(List<NotificationCandidate> parts) =>
        $"{parts.Count} device batteries are low: {string.Join(", ", parts.Select(p => p.Detail))}.";

    /// <summary>
    /// One alert for each ongoing condition, a reminder while it lasts (if it has one), and one message when it clears (if it
    /// has one). Keys: <c>type:ep:entity@start</c>, <c>…:rN</c> for the Nth reminder, <c>…:cleared</c>.
    /// </summary>
    private static List<NotificationCandidate> Episodes(NotificationInputs inputs, IReadOnlyDictionary<string, DateTimeOffset> sent, string type,
        List<Episode> active, TimeSpan? reminderEvery, Func<string, (string Title, string Body)?>? followUp, int ttlSeconds)
    {
        List<NotificationCandidate> found = [];
        foreach (Episode episode in active)
        {
            string key = $"{type}:ep:{episode.Entity}@{inputs.StartOf(type, episode.Entity).UtcDateTime:yyyyMMddHHmm}";
            if (!sent.TryGetValue(key, out DateTimeOffset sentAt))
            {
                found.Add(new NotificationCandidate(type, key, episode.Title, episode.Body, episode.Url, ttlSeconds, episode.Bypass, Detail: episode.Detail));
            }
            else if (reminderEvery is { } every)
            {
                int n = (int)((inputs.Now - sentAt) / every);
                if (n >= 1)
                {
                    found.Add(new NotificationCandidate(type, $"{key}:r{n}", episode.Title, episode.Body, episode.Url, ttlSeconds, episode.Bypass));
                }
            }
        }

        if (followUp != null)
        {
            found.AddRange(Cleared(inputs, sent, type, active, followUp, ttlSeconds));
        }

        return found;
    }

    /// <summary>For each entity that was alerted about and is no longer reported: one message, however many outages it left behind.</summary>
    private static List<NotificationCandidate> Cleared(NotificationInputs inputs, IReadOnlyDictionary<string, DateTimeOffset> sent, string type,
        List<Episode> active, Func<string, (string Title, string Body)?> followUp, int ttlSeconds)
    {
        string prefix = $"{type}:ep:";
        HashSet<string> stillActive = [.. active.Select(e => e.Entity)];
        List<(string Key, string Entity, DateTimeOffset At)> alerts = [];
        foreach (KeyValuePair<string, DateTimeOffset> entry in sent)
        {
            if (!entry.Key.StartsWith(prefix, StringComparison.Ordinal) || entry.Key.EndsWith(":cleared", StringComparison.Ordinal) || ReminderSuffix().IsMatch(entry.Key))
            {
                continue;
            }

            string rest = entry.Key[prefix.Length..];
            int at = rest.LastIndexOf('@');
            if (at > 0)
            {
                alerts.Add((entry.Key, rest[..at], entry.Value));
            }
        }

        List<NotificationCandidate> found = [];
        foreach (IGrouping<string, (string Key, string Entity, DateTimeOffset At)> group in alerts.GroupBy(a => a.Entity))
        {
            if (stillActive.Contains(group.Key))
            {
                continue;
            }

            List<(string Key, string Entity, DateTimeOffset At)> pending = [.. group.Where(a => !sent.ContainsKey($"{a.Key}:cleared")).OrderByDescending(a => a.At)];
            if (pending.Count == 0 || inputs.Now - pending[0].At > ClearedValidFor)
            {
                continue;
            }

            if (followUp(group.Key) is not { } message)
            {
                continue; // an entity with no "it is fine again" message
            }

            (string title, string body) = message;
            found.Add(new NotificationCandidate(type, $"{pending[0].Key}:cleared", title, body, BatteryOrHeating(type),
                ttlSeconds, AlsoMarkSent: [.. pending.Skip(1).Select(a => $"{a.Key}:cleared")]));
        }

        return found;
    }

    private static string BatteryOrHeating(string type) =>
        type is NotificationTypes.BoilerRelayUnavailable or NotificationTypes.ThermometerSilent or NotificationTypes.ValveFault ? HeatingUrl : BatteryUrl;

    /// <summary>Several new alerts of one type in the same check become one notification listing them, standing for all their keys. Reminders are never merged.</summary>
    private static List<NotificationCandidate> Merge(List<NotificationCandidate> candidates, Func<List<NotificationCandidate>, string> body)
    {
        List<NotificationCandidate> single = [.. candidates.Where(c => c.Detail != null && !ReminderSuffix().IsMatch(c.Key))];
        if (single.Count < 2)
        {
            return candidates;
        }

        NotificationCandidate first = single[0];
        NotificationCandidate merged = first with
        {
            Body = body(single),
            Title = first.Type == NotificationTypes.ThermometerSilent ? "Thermometers have gone silent" : "Device batteries are low",
            AlsoMarkSent = [.. single.Skip(1).Select(c => c.Key)]
        };
        return [merged, .. candidates.Where(c => !single.Contains(c))];
    }

    // ---- Formatting ----

    private static string DirectionWord(VppEvent vppEvent) => vppEvent.Direction == VppEventDirection.Export ? "export" : "import";

    /// <summary>The key for an event: its start, so Axle moving it makes a new notification.</summary>
    internal static string KeyTime(DateTimeOffset start) => start.UtcDateTime.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture);

    private static string FormatTime(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("HH:mm", CultureInfo.InvariantCulture);

    private static string FormatDayTime(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("ddd d MMM HH:mm", CultureInfo.InvariantCulture);

    private static string FormatDuration(TimeSpan duration) => duration.TotalMinutes % 60 == 0
        ? duration.TotalHours == 1 ? "1 hour" : $"{duration.TotalHours:F0} hours"
        : $"{duration.TotalMinutes:F0} minutes";

    private static string FormatMinutes(int minutes) => minutes < 120 ? $"{minutes} minutes" : $"{minutes / 60} hours";

    private static string Pounds(double pence) => "£" + (pence / 100).ToString("F2", CultureInfo.InvariantCulture);

    /// <summary>"ForceCharging" as the owner knows it.</summary>
    private static string DescribeState(string? state) => state switch
    {
        "ForceCharging" => "Force charge",
        "ForceDischarging" => "Force discharge",
        "NormalTOU" => "Normal",
        "Stopped" => "Stop",
        null or "" => "the last command",
        _ => state
    };
}
