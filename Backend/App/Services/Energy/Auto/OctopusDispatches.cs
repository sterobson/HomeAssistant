using NetDaemon.HassModel.Entities;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace HomeAssistant.Services.Energy.Auto;

/// <summary>
/// Octopus's planned car-charging windows, read from any intelligent dispatching sensor that is available. Shared by the Auto plan (which
/// prices and holds the battery for them) and the car pause for VPP events (which needs to know whether one covers a moment).
/// </summary>
internal static class OctopusDispatches
{
    /// <summary>True for an Octopus intelligent dispatching sensor (<c>binary_sensor.octopus_energy_*_intelligent_dispatching</c>).</summary>
    public static bool IsDispatchingSensor(string entityId) =>
        entityId.StartsWith("binary_sensor.octopus_energy_", StringComparison.Ordinal)
        && entityId.EndsWith("_intelligent_dispatching", StringComparison.Ordinal);

    public static List<(DateTimeOffset Start, DateTimeOffset End)> ReadPlanned(IHaContext ha, ILogger logger)
    {
        List<(DateTimeOffset, DateTimeOffset)> windows = [];
        try
        {
            foreach (Entity entity in ha.GetAllEntities())
            {
                if (IsDispatchingSensor(entity.EntityId))
                {
                    windows.AddRange(PlannedIn(entity.EntityState));
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not read Octopus's planned dispatches");
        }

        return windows;
    }

    /// <summary>The planned windows one dispatching sensor's state carries; none when it is unavailable, unknown or has no list.</summary>
    public static List<(DateTimeOffset Start, DateTimeOffset End)> PlannedIn(EntityState? state)
    {
        List<(DateTimeOffset, DateTimeOffset)> windows = [];
        if (state?.State is null or "unavailable")
        {
            return windows;
        }

        JsonElement? attributes = state.AttributesJson;
        if (attributes is not { ValueKind: JsonValueKind.Object } a || !a.TryGetProperty("planned_dispatches", out JsonElement planned)
            || planned.ValueKind != JsonValueKind.Array)
        {
            return windows;
        }

        foreach (JsonElement d in planned.EnumerateArray())
        {
            if (d.TryGetProperty("start", out JsonElement s) && d.TryGetProperty("end", out JsonElement e)
                && DateTimeOffset.TryParse(s.GetString(), out DateTimeOffset start) && DateTimeOffset.TryParse(e.GetString(), out DateTimeOffset end))
            {
                windows.Add((start, end));
            }
        }

        return windows;
    }

    /// <summary>
    /// A comparable fingerprint of a list of planned windows (order and formatting do not matter), to tell whether Octopus changed its plan
    /// (2026-12-04: it re-plans at about :28 and :58 each half hour). Empty for no windows.
    /// </summary>
    public static string Key(IEnumerable<(DateTimeOffset Start, DateTimeOffset End)> windows) =>
        string.Join(";", windows.OrderBy(w => w.Start).ThenBy(w => w.End)
            .Select(w => $"{w.Start.UtcDateTime:yyyyMMddHHmmss}-{w.End.UtcDateTime:yyyyMMddHHmmss}"));
}
