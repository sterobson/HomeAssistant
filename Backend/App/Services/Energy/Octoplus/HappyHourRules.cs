using HomeAssistant.Services.Energy.Vpp;
using NetDaemon.HassModel.Entities;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace HomeAssistant.Services.Energy.Octoplus;

/// <summary>A weekend Happy Hour the app booked and Octopus lists: import is free in it.</summary>
public record HappyHourWindow(DateTimeOffset Start, DateTimeOffset End);

/// <summary>
/// A Saving Session Power Up the account has joined: import is billed as usual, and what is imported above the house's usual (net of
/// export) is paid back in points at the import unit rate (https://octopus.energy/Octoplus-terms-and-conditions/, read 2026-12-08).
/// The integration has no service to join one, so it is joined by hand and seen afterwards.
/// </summary>
public record PowerUpWindow(DateTimeOffset Start, DateTimeOffset End);

/// <summary>
/// One entry of the power-up events entity. <paramref name="Code"/> is null on the account's own joined events;
/// <paramref name="Availability"/> is only on offered ones.
/// </summary>
public record PowerUpEvent(string Id, string? Code, DateTimeOffset Start, DateTimeOffset End, string? Availability);

/// <summary>
/// What the power-up events entity says. <paramref name="Available"/> mixes Happy Hours with other turn-up events (no type is given).
/// <paramref name="Events"/> mixes the public free electricity sessions (they carry a code) with the account's joined events (no code).
/// </summary>
public record PowerUpEntity(string EntityId, IReadOnlyList<PowerUpEvent> Available, IReadOnlyList<PowerUpEvent> Events);

/// <summary>Reading the Octopus Energy integration's power-up entity, and the rules for booking Happy Hours (owner, 2026-12-08). Pure.</summary>
public static class HappyHours
{
    private const string EventPrefix = "event.octopus_energy_";
    private const string EventSuffix = "_octoplus_power_up_events";
    private const string SensorPrefix = "sensor.octopus_energy_";
    private const string SensorSuffix = "_octoplus_weekend_happy_hours";

    /// <summary>Import is free up to this much in each hour of a Happy Hour.</summary>
    public const double FreeKwhPerHour = 16;

    /// <summary>"Normally up to two per weekend", both on one day allowed.</summary>
    public const int MaxPerWeekend = 2;

    public static bool IsEventsEntity(string entityId) =>
        entityId.StartsWith(EventPrefix, StringComparison.Ordinal) && entityId.EndsWith(EventSuffix, StringComparison.Ordinal);

    public static bool IsHoursSensor(string entityId) =>
        entityId.StartsWith(SensorPrefix, StringComparison.Ordinal) && entityId.EndsWith(SensorSuffix, StringComparison.Ordinal);

    /// <summary>The sensor belonging to the same account as <paramref name="eventsEntityId"/>.</summary>
    public static string HoursSensorFor(string eventsEntityId) =>
        SensorPrefix + eventsEntityId[EventPrefix.Length..^EventSuffix.Length] + SensorSuffix;

    /// <summary>
    /// How many hours the account can book. The integration reports the token balance halved and rounded down, so it assumes two
    /// tokens an hour; a dearer weekend would make Octopus refuse the booking. Null when unknown.
    /// </summary>
    public static int? BookableHours(string? state) =>
        double.TryParse(state, NumberStyles.Float, CultureInfo.InvariantCulture, out double hours) && double.IsFinite(hours)
            ? Math.Max(0, (int)Math.Floor(hours))
            : null;

    /// <summary>The entity's lists, or null when it is unavailable or carries neither.</summary>
    public static PowerUpEntity? Parse(string entityId, EntityState? state)
    {
        if (state?.State is null or "unavailable" || state.AttributesJson is not { ValueKind: JsonValueKind.Object } a)
        {
            return null;
        }

        bool hasAvailable = a.TryGetProperty("available_events", out JsonElement available) && available.ValueKind == JsonValueKind.Array;
        bool hasEvents = a.TryGetProperty("events", out JsonElement events) && events.ValueKind == JsonValueKind.Array;
        return hasAvailable || hasEvents
            ? new PowerUpEntity(entityId, hasAvailable ? ParseList(available) : [], hasEvents ? ParseList(events) : [])
            : null;
    }

    /// <summary>The same weekend: Saturday and Sunday of one ISO week of the house's calendar (other days of that week count with them).</summary>
    public static (int Year, int Week) WeekendOf(DateTimeOffset at, TimeZoneInfo zone)
    {
        DateTime local = TimeZoneInfo.ConvertTime(at, zone).DateTime;
        return (ISOWeek.GetYear(local), ISOWeek.GetWeekOfYear(local));
    }

    public static bool IsSaturdayOrSunday(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;

    public static bool IsFull(PowerUpEvent offered) => string.Equals(offered.Availability?.Trim(), "full", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The free import allowance of a stretch: <see cref="FreeKwhPerHour"/> for its length where it lies wholly inside a booked hour,
    /// and none otherwise. None over a VPP export event (it always comes first) or a joined Power Down (which comes second).
    /// </summary>
    public static double FreeImportKwh(IReadOnlyList<HappyHourWindow> booked, DateTimeOffset start, DateTimeOffset end,
        IEnumerable<VppEvent> events, bool inPowerDown) =>
        !inPowerDown && booked.Any(w => w.Start <= start && w.End >= end) && !PowerDownRules.VppExportBetween(events, start, end)
            ? FreeKwhPerHour * (end - start).TotalHours
            : 0;

    /// <summary>
    /// The joined Power Ups: the account's own events (no code; the public sessions carry one), less the Happy Hours the app asked for,
    /// which look the same. A Happy Hour booked by hand cannot be told apart and counts as a Power Up, which the plan treats much alike.
    /// </summary>
    public static IReadOnlyList<PowerUpWindow> JoinedPowerUps(PowerUpEntity entity, IReadOnlyCollection<HappyHourWindow> askedFor,
        DateTimeOffset since) =>
        [
            .. entity.Events.Where(e => e.Code == null && e.End > since && !askedFor.Any(h => h.Start < e.End && h.End > e.Start))
                .Select(e => new PowerUpWindow(e.Start, e.End)).Distinct().OrderBy(w => w.Start)
        ];

    /// <summary>
    /// The Power Up the slot is inside, or null. A VPP export event comes first, then a Power Down, and a Happy Hour (whose import is
    /// free already) comes before a Power Up.
    /// </summary>
    public static PowerUpWindow? PowerUpAt(IReadOnlyList<PowerUpWindow> joined, DateTimeOffset start, DateTimeOffset end,
        IEnumerable<VppEvent> events, bool inPowerDown, double freeImportKwh) =>
        inPowerDown || freeImportKwh > 0 || PowerDownRules.VppExportBetween(events, start, end)
            ? null
            : joined.FirstOrDefault(w => w.Start <= start && w.End >= end);

    /// <summary>
    /// Which offered slot to book: the one where free import is worth most (<paramref name="worthKwh"/>: what the battery and the car
    /// could take in it), the earliest of equals, so with nothing known it is simply the earliest.
    /// </summary>
    public static PowerUpEvent? Pick(IEnumerable<PowerUpEvent> candidates, Func<PowerUpEvent, double> worthKwh) =>
        candidates.OrderByDescending(c => Math.Round(worthKwh(c), 1)).ThenBy(c => c.Start).FirstOrDefault();

    private static List<PowerUpEvent> ParseList(JsonElement list)
    {
        List<PowerUpEvent> events = [];
        foreach (JsonElement e in list.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object
                || !e.TryGetProperty("id", out JsonElement id) || Text(id) is not { Length: > 0 } idText
                || !TryTime(e, "start", out DateTimeOffset start) || !TryTime(e, "end", out DateTimeOffset end) || end <= start)
            {
                continue;
            }

            string? code = e.TryGetProperty("code", out JsonElement c) ? Text(c) : null;
            string? availability = e.TryGetProperty("availability", out JsonElement v) ? Text(v) : null;
            events.Add(new PowerUpEvent(idText, code, start, end, availability));
        }

        return events;
    }

    private static string? Text(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.GetRawText(),
        _ => null,
    };

    private static bool TryTime(JsonElement e, string name, out DateTimeOffset time)
    {
        time = default;
        return e.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
    }
}
