using NetDaemon.HassModel.Entities;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace HomeAssistant.Services.Energy.Octoplus;

/// <summary>
/// Octopus's baseline for one half hour of a Power Down, net (import less export), in kWh. <paramref name="Known"/> is false when neither
/// sensor listed the half hour, and the baseline is then taken as 0 (owner, 2026-12-15).
/// </summary>
public record PowerDownBaseline(double NetKwh, bool Known);

/// <summary>Reads Octopus's Power Down baselines from Home Assistant.</summary>
public interface IPowerDownBaselines
{
    /// <summary>The net baseline of the half hour starting at <paramref name="halfHourStart"/>; never null: an unknown one is 0 and says so.</summary>
    PowerDownBaseline NetBaseline(DateTimeOffset halfHourStart);
}

/// <summary>
/// The Octopus Energy integration's two Power Down baseline sensors, found by pattern so any account works:
/// <c>sensor.octopus_energy_electricity_*_octoplus_power_down_baseline</c> (import) and <c>..._export_octoplus_power_down_baseline</c>. Each
/// carries a <c>baselines</c> attribute, a list of <c>{start, end, baseline}</c> per half hour, in kWh (HOME-ASSISTANT.md; read with
/// <c>tools/ha/octoplus.cjs</c>). The list is only filled while a session is joined.
/// </summary>
public static class PowerDownBaselineSensors
{
    private const string Prefix = "sensor.octopus_energy_electricity_";
    private const string ImportSuffix = "_octoplus_power_down_baseline";
    private const string ExportSuffix = "_export_octoplus_power_down_baseline";

    public static bool IsExportSensor(string entityId) =>
        entityId.StartsWith(Prefix, StringComparison.Ordinal) && entityId.EndsWith(ExportSuffix, StringComparison.Ordinal);

    public static bool IsImportSensor(string entityId) =>
        entityId.StartsWith(Prefix, StringComparison.Ordinal) && entityId.EndsWith(ImportSuffix, StringComparison.Ordinal) && !IsExportSensor(entityId);

    /// <summary>The baseline for the half hour starting at <paramref name="halfHourStart"/> in a sensor's state, or null when it is not listed.</summary>
    public static double? Find(EntityState? state, DateTimeOffset halfHourStart)
    {
        if (state?.AttributesJson is not { ValueKind: JsonValueKind.Object } a
            || !a.TryGetProperty("baselines", out JsonElement list) || list.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (JsonElement item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("start", out JsonElement start) || start.ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(start.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset at) || at != halfHourStart
                || !item.TryGetProperty("baseline", out JsonElement value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.Number)
            {
                return value.GetDouble();
            }

            if (value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
            {
                return parsed;
            }
        }

        return null;
    }
}

/// <summary><see cref="IPowerDownBaselines"/> from Home Assistant's entities.</summary>
public sealed class PowerDownBaselines : IPowerDownBaselines
{
    private readonly NetDaemon.HassModel.IHaContext _ha;
    private readonly ILogger<PowerDownBaselines> _logger;

    public PowerDownBaselines(NetDaemon.HassModel.IHaContext ha, ILogger<PowerDownBaselines> logger)
    {
        _ha = ha;
        _logger = logger;
    }

    public PowerDownBaseline NetBaseline(DateTimeOffset halfHourStart)
    {
        try
        {
            double? import = null;
            double? export = null;
            foreach (Entity entity in _ha.GetAllEntities())
            {
                if (PowerDownBaselineSensors.IsImportSensor(entity.EntityId))
                {
                    import ??= PowerDownBaselineSensors.Find(_ha.GetState(entity.EntityId), halfHourStart);
                }
                else if (PowerDownBaselineSensors.IsExportSensor(entity.EntityId))
                {
                    export ??= PowerDownBaselineSensors.Find(_ha.GetState(entity.EntityId), halfHourStart);
                }
            }

            return new PowerDownBaseline((import ?? 0) - (export ?? 0), import != null || export != null);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read the Power Down baselines; taking the baseline as 0");
            return new PowerDownBaseline(0, false);
        }
    }
}
