namespace HomeAssistant.Functions.Models;

/// <summary>
/// The "outside zones" setting stored with the battery rules (owner, 2026-12-02): what the battery does at times no zone
/// covers. The Functions app only validates and keeps it; the NetDaemon app decides what it means.
/// </summary>
public static class BatteryDefaultSettings
{
    public static readonly string[] Behaviours = ["auto", "selfUse"];

    /// <summary>A reason the setting is not acceptable, or null.</summary>
    public static string? Validate(BatteryZoneRulesDto dto)
    {
        if (dto.DefaultBehaviour != null && !Behaviours.Contains(dto.DefaultBehaviour, StringComparer.OrdinalIgnoreCase))
        {
            return "defaultBehaviour must be \"auto\" or \"selfUse\"";
        }

        if (dto.DefaultAutoMinPercent is < 0 or > 100)
        {
            return "defaultAutoMinPercent must be between 0 and 100";
        }

        if (dto.DefaultAutoNeverBelowPercent is < 0 or > 100)
        {
            return "defaultAutoNeverBelowPercent must be between 0 and 100";
        }

        if (dto.DefaultAutoMaxPercent is < 0 or > 100)
        {
            return "defaultAutoMaxPercent must be between 0 and 100";
        }

        if (dto.Rules.Any(r => r.NeverBelowPercent is < 0 or > 100))
        {
            return "neverBelowPercent must be between 0 and 100";
        }

        if (dto.Rules.Any(r => r.MaxPercent is < 0 or > 100))
        {
            return "maxPercent must be between 0 and 100";
        }

        return null;
    }

    /// <summary>
    /// True when a save leaves any of the fields out, as one from an older page does (a page from before "Aim no higher than" sends the
    /// others but not that one, so each field is kept from what is stored on its own: <see cref="CopyStored"/> fills only the missing ones).
    /// </summary>
    public static bool IsOmitted(BatteryZoneRulesDto dto) => dto.DefaultBehaviour == null || dto.DefaultAutoMinPercent == null || dto.DefaultAutoNeverBelowPercent == null
        || dto.DefaultAutoMaxPercent == null;

    /// <summary>Fills the omitted fields of <paramref name="incoming"/> from what is stored (nothing stored: leaves them unset).</summary>
    public static void CopyStored(BatteryZoneRulesDto? stored, BatteryZoneRulesDto incoming)
    {
        if (stored == null)
        {
            return;
        }

        incoming.DefaultBehaviour ??= stored.DefaultBehaviour;
        incoming.DefaultAutoMinPercent ??= stored.DefaultAutoMinPercent;
        incoming.DefaultAutoNeverBelowPercent ??= stored.DefaultAutoNeverBelowPercent;
        incoming.DefaultAutoMaxPercent ??= stored.DefaultAutoMaxPercent;
    }
}
