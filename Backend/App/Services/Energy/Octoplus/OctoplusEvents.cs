using NetDaemon.HassModel.Entities;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace HomeAssistant.Services.Energy.Octoplus;

/// <summary>One event as an Octoplus events entity lists it. Joined entries carry no code.</summary>
public record OctoplusEvent(string Id, string? Code, DateTimeOffset Start, DateTimeOffset End, int? PointsPerKwh, IReadOnlyList<string> TargetRegions);

/// <summary>What one events entity says. <paramref name="Available"/> holds only events not yet started and not joined (the integration filters them).</summary>
public record OctoplusEntity(string EntityId, string? Region, IReadOnlyList<OctoplusEvent> Available, IReadOnlyList<OctoplusEvent> Joined);

/// <summary>
/// Reads the Octopus Energy integration's two Octoplus event entities, for any account. In version 19.2.1 both are fed from one
/// list and both join services call the same method, so they say the same thing (HOME-ASSISTANT.md).
/// </summary>
public static class OctoplusEvents
{
    private const string Prefix = "event.octopus_energy_";
    private const string PowerDownSuffix = "_octoplus_power_down_events";
    private const string SavingSessionSuffix = "_octoplus_saving_session_events";

    public static bool IsPowerDownEntity(string entityId) =>
        entityId.StartsWith(Prefix, StringComparison.Ordinal) && entityId.EndsWith(PowerDownSuffix, StringComparison.Ordinal);

    public static bool IsSavingSessionEntity(string entityId) =>
        entityId.StartsWith(Prefix, StringComparison.Ordinal) && entityId.EndsWith(SavingSessionSuffix, StringComparison.Ordinal);

    /// <summary>The entity's events, or null when it is unavailable or carries no lists.</summary>
    public static OctoplusEntity? Parse(string entityId, EntityState? state)
    {
        if (state?.State is null or "unavailable" || state.AttributesJson is not { ValueKind: JsonValueKind.Object } a)
        {
            return null;
        }

        bool hasAvailable = a.TryGetProperty("available_events", out JsonElement available) && available.ValueKind == JsonValueKind.Array;
        bool hasJoined = a.TryGetProperty("joined_events", out JsonElement joined) && joined.ValueKind == JsonValueKind.Array;
        if (!hasAvailable && !hasJoined)
        {
            return null;
        }

        string? region = a.TryGetProperty("account_region_id", out JsonElement r) ? Text(r) : null;
        return new OctoplusEntity(entityId, region, hasAvailable ? ParseList(available) : [], hasJoined ? ParseList(joined) : []);
    }

    private static List<OctoplusEvent> ParseList(JsonElement list)
    {
        List<OctoplusEvent> events = [];
        foreach (JsonElement e in list.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object
                || !e.TryGetProperty("id", out JsonElement id) || Text(id) is not { Length: > 0 } idText
                || !TryTime(e, "start", out DateTimeOffset start) || !TryTime(e, "end", out DateTimeOffset end) || end <= start)
            {
                continue;
            }

            string? code = e.TryGetProperty("code", out JsonElement c) ? Text(c) : null;
            int? points = e.TryGetProperty("octopoints_per_kwh", out JsonElement p) && p.ValueKind == JsonValueKind.Number
                ? (int)Math.Round(p.GetDouble())
                : null;
            List<string> regions = e.TryGetProperty("target_regions", out JsonElement t) && t.ValueKind == JsonValueKind.Array
                ? [.. t.EnumerateArray().Select(Text).OfType<string>()]
                : [];
            events.Add(new OctoplusEvent(idText, code, start, end, points, regions));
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
