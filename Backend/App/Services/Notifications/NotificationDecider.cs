using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared;
using HomeAssistant.Shared.Notifications;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace HomeAssistant.Services.Notifications;

/// <summary>
/// The house-wide notification settings the NetDaemon app needs (owner, 2026-12-02): quiet hours and the evening import
/// cost threshold. Which types each device receives is the Functions app's business (per subscription). Never saved
/// means the defaults: quiet from 23:00 to 07:00, threshold 100p.
/// </summary>
public record NotificationSettings(bool QuietHoursEnabled, int QuietStartMinutes, int QuietEndMinutes, double ImportCostThresholdPence)
{
    public const double DefaultImportCostThresholdPence = 100;

    public static readonly NotificationSettings Defaults = new(true, 23 * 60, 7 * 60, DefaultImportCostThresholdPence);

    /// <summary>Any field that is missing or unreadable takes its default, so a half-saved blob still works.</summary>
    public static NotificationSettings From(NotificationSettingsDto? dto)
    {
        if (dto == null)
        {
            return Defaults;
        }

        bool enabled = dto.QuietHoursEnabled ?? Defaults.QuietHoursEnabled;
        int start = TryParseMinutes(dto.QuietHoursStart, out int s) ? s : Defaults.QuietStartMinutes;
        int end = TryParseMinutes(dto.QuietHoursEnd, out int e) ? e : Defaults.QuietEndMinutes;
        double threshold = dto.ImportCostThresholdPence is >= 0 and < 1_000_000 ? dto.ImportCostThresholdPence.Value : Defaults.ImportCostThresholdPence;
        return new NotificationSettings(enabled, start, end, threshold);
    }

    /// <summary>Whether quiet hours are on and <paramref name="localMinutes"/> (minutes since local midnight) is inside them. They may cross midnight; equal start and end is no quiet time at all.</summary>
    public bool IsQuiet(int localMinutes)
    {
        if (!QuietHoursEnabled || QuietStartMinutes == QuietEndMinutes)
        {
            return false;
        }

        return QuietStartMinutes < QuietEndMinutes
            ? localMinutes >= QuietStartMinutes && localMinutes < QuietEndMinutes
            : localMinutes >= QuietStartMinutes || localMinutes < QuietEndMinutes;
    }

    internal static bool TryParseMinutes(string? time, out int minutes)
    {
        minutes = 0;
        if (!TimeSpan.TryParseExact(time?.Trim(), @"h\:mm", CultureInfo.InvariantCulture, out TimeSpan span) &&
            !TimeSpan.TryParseExact(time?.Trim(), @"hh\:mm", CultureInfo.InvariantCulture, out span))
        {
            return false;
        }

        if (span < TimeSpan.Zero || span >= TimeSpan.FromHours(24))
        {
            return false;
        }

        minutes = (int)span.TotalMinutes;
        return true;
    }
}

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
public record NotificationInputs(DateTimeOffset Now, TimeZoneInfo Zone, NotificationSettings Settings, IReadOnlyList<VppEvent> Events,
    IReadOnlyList<ProjectedSlot> Slots, double FloorPercent);

/// <param name="Key">What makes this notification the same one again. Once sent it is never sent again.</param>
public record NotificationCandidate(string Type, string Key, string Title, string Body, string Url, int TtlSeconds);

/// <summary>
/// Decides which notifications to send now (owner, 2026-12-02). Pure: everything it needs is in the inputs, so each
/// rule is tested against a London clock. Each of the five types has its own key, so none can be sent twice; the
/// caller records a key as sent only once the notification has been accepted for delivery. During quiet hours nothing
/// is returned and nothing is recorded: the same decisions are made again every minute, so what still matters when
/// quiet hours end goes out then, and what no longer matters (an event that has started) simply never does.
/// </summary>
public static class NotificationDecider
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

    public const string BatteryUrl = "/battery";

    private const int ThreeHours = 3 * 3600;

    public static List<NotificationCandidate> Decide(NotificationInputs inputs, IReadOnlySet<string> alreadySent)
    {
        DateTime local = TimeZoneInfo.ConvertTime(inputs.Now, inputs.Zone).DateTime;
        if (inputs.Settings.IsQuiet(local.Hour * 60 + local.Minute))
        {
            return [];
        }

        List<NotificationCandidate> candidates = [];
        candidates.AddRange(VppStartingSoon(inputs));
        candidates.AddRange(VppAnnounced(inputs));

        NotificationCandidate? importCost = ImportCostHigh(inputs);
        if (importCost != null)
        {
            candidates.Add(importCost);
        }

        NotificationCandidate? solar = SolarWasted(inputs);
        if (solar != null)
        {
            candidates.Add(solar);
        }

        NotificationCandidate? floor = BatteryFloorBeforeCheap(inputs);
        if (floor != null)
        {
            candidates.Add(floor);
        }

        return [.. candidates.Where(c => !alreadySent.Contains(c.Key))];
    }

    /// <summary>(a) Every event that has not started and is not opted out, except one that is about to start, which "starting soon" covers.</summary>
    internal static List<NotificationCandidate> VppAnnounced(NotificationInputs inputs)
    {
        List<NotificationCandidate> found = [];
        foreach (VppEvent vppEvent in inputs.Events.Where(e => !e.OptedOut && e.Start > inputs.Now + SoonWindow).OrderBy(e => e.Start))
        {
            string kind = DirectionWord(vppEvent);
            string window = $"{FormatDayTime(vppEvent.Start, inputs.Zone)} to {FormatTime(vppEvent.End, inputs.Zone)} ({FormatDuration(vppEvent.Duration)})";
            string body = vppEvent.Direction == VppEventDirection.Export
                ? $"Axle has announced an {kind} event, {window}. The battery will be run down to export."
                : $"Axle has announced an {kind} event, {window}.";
            found.Add(new NotificationCandidate(NotificationTypes.VppAnnounced, $"{NotificationTypes.VppAnnounced}:{KeyTime(vppEvent.Start)}",
                "VPP event announced", body, BatteryUrl, 6 * 3600));
        }

        return found;
    }

    /// <summary>(b) An event starting within <see cref="SoonWindow"/>, with the charge the projection has the battery at then.</summary>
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

    /// <summary>(c) Tonight (17:00 to midnight, local): what the projection has the house importing, at its prices, over the threshold.</summary>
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

    /// <summary>(d) Solar the projection expects to lose for the rest of today (battery full, export at its limit).</summary>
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

    /// <summary>
    /// (e) The battery reaches its floor while importing at a non-cheap rate, and the cheap rate is still ahead. A battery
    /// that merely reaches the floor does not count: the owner's rules run it down on purpose every evening, to the cheap
    /// rate, and that must not fire daily. What counts is peak-rate import while it sits at the floor.
    /// </summary>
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

        string when = floorSlot.Start <= inputs.Now ? "is at" : $"is predicted to reach";
        string reaching = floorSlot.Start <= inputs.Now ? string.Empty : $" at {FormatTime(floorSlot.Start, inputs.Zone)}";
        string body = $"The battery {when} its floor ({Math.Round(inputs.FloorPercent):F0}%){reaching}. The house would then import about {kwh:F1} kWh at the peak rate " +
            $"({Pounds(pence)}) until the cheap rate starts at {FormatTime(slots[cheap].Start, inputs.Zone)}.";
        DateTime floorDay = TimeZoneInfo.ConvertTime(floorSlot.Start > inputs.Now ? floorSlot.Start : inputs.Now, inputs.Zone).DateTime;
        return new NotificationCandidate(NotificationTypes.BatteryFloorBeforeCheap, $"{NotificationTypes.BatteryFloorBeforeCheap}:{floorDay:yyyy-MM-dd}",
            "Battery will run flat before the cheap rate", body, BatteryUrl, ThreeHours);
    }

    private static string DirectionWord(VppEvent vppEvent) => vppEvent.Direction == VppEventDirection.Export ? "export" : "import";

    /// <summary>The key for an event: its start, so Axle moving it makes a new notification.</summary>
    private static string KeyTime(DateTimeOffset start) => start.UtcDateTime.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture);

    private static string FormatTime(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("HH:mm", CultureInfo.InvariantCulture);

    private static string FormatDayTime(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("ddd d MMM HH:mm", CultureInfo.InvariantCulture);

    private static string FormatDuration(TimeSpan duration) => duration.TotalMinutes % 60 == 0
        ? duration.TotalHours == 1 ? "1 hour" : $"{duration.TotalHours:F0} hours"
        : $"{duration.TotalMinutes:F0} minutes";

    private static string Pounds(double pence) => "£" + (pence / 100).ToString("F2", CultureInfo.InvariantCulture);
}
