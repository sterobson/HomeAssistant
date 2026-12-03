using NetDaemon.HassModel.Entities;
using System.Collections.Generic;
using System.Text.Json;

namespace HomeAssistant.Services.Energy.Auto;

/// <summary>
/// Octopus's planned car-charging windows, read from any intelligent dispatching sensor that is available. Shared by the Auto plan (which
/// prices and holds the battery for them) and the car pause for VPP events (which needs to know whether one covers a moment).
/// </summary>
internal static class OctopusDispatches
{
    public static List<(DateTimeOffset Start, DateTimeOffset End)> ReadPlanned(IHaContext ha, ILogger logger)
    {
        List<(DateTimeOffset, DateTimeOffset)> windows = [];
        try
        {
            foreach (Entity entity in ha.GetAllEntities())
            {
                if (!entity.EntityId.StartsWith("binary_sensor.octopus_energy_", StringComparison.Ordinal)
                    || !entity.EntityId.EndsWith("_intelligent_dispatching", StringComparison.Ordinal)
                    || entity.EntityState?.State is null or "unavailable")
                {
                    continue;
                }

                JsonElement? attributes = entity.EntityState?.AttributesJson;
                if (attributes is not { ValueKind: JsonValueKind.Object } a || !a.TryGetProperty("planned_dispatches", out JsonElement planned)
                    || planned.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (JsonElement d in planned.EnumerateArray())
                {
                    if (d.TryGetProperty("start", out JsonElement s) && d.TryGetProperty("end", out JsonElement e)
                        && DateTimeOffset.TryParse(s.GetString(), out DateTimeOffset start) && DateTimeOffset.TryParse(e.GetString(), out DateTimeOffset end))
                    {
                        windows.Add((start, end));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not read Octopus's planned dispatches");
        }

        return windows;
    }
}
