using System.Threading.Tasks;

namespace HomeAssistant.Devices.Batteries;

/// <summary>The inverter's export-limit number as Home Assistant has it: its value and the most it accepts (watts; null unknown).</summary>
public record ExportLimitReading(double? ValueW, double? MaxW);

/// <summary>
/// Reading and setting the inverter's export limit. Home Assistant refuses a value above the entity's own maximum, so whoever
/// lowers the limit must first see that the maximum lets it be put back.
/// </summary>
public interface IExportLimitControl
{
    /// <summary>The entity named in device settings, or null.</summary>
    string? ExportLimitEntityId { get; }

    ExportLimitReading ReadExportLimit(string entityId);

    /// <summary>True if Home Assistant reported success. That is not proof the inverter took it: read it again later.</summary>
    Task<bool> SetExportLimitAsync(string entityId, int watts);
}
