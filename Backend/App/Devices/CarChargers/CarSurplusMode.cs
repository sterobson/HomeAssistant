namespace HomeAssistant.Devices.CarChargers;

/// <summary>
/// Whether a plugged-in car's charger would charge from whatever the battery sends to the grid (2026-12-04). A Hypervolt in "Super Eco" or
/// "Eco" follows surplus: its own sensors read the battery's forced export (3.68 kW) as solar generation and it starts charging the car
/// from it, so the export never reaches the grid and the car and the battery switch each other on and off. "Boost" (what Octopus puts
/// it in for a smart-charge dispatch) charges whatever the surplus.
/// </summary>
public static class CarSurplusMode
{
    /// <summary>True for a charge mode that follows surplus: "Eco" or "Super Eco" (any case, spaces, hyphens or underscores). Unknown or empty is not.</summary>
    public static bool FollowsSurplus(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode))
        {
            return false;
        }

        string normal = mode.Trim().Replace('_', ' ').Replace('-', ' ').ToLowerInvariant();
        return normal is "eco" or "super eco";
    }

    /// <summary>
    /// True only for "Super Eco" (same normalising). The wasted-solar soak acts only in this mode (owner: "surplus only, never import"): the vendor's
    /// description is that Super Eco charges from surplus alone and pauses otherwise, while Eco is solar with a grid top-up to keep its minimum
    /// charge rate. That is the vendor's description, not verified on this unit.
    /// </summary>
    public static bool IsSuperEco(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode))
        {
            return false;
        }

        return mode.Trim().Replace('_', ' ').Replace('-', ' ').ToLowerInvariant() == "super eco";
    }

    /// <summary>
    /// True when the car is known to be plugged in and its charger follows surplus, so a forced export would go into the car. Anything
    /// unknown (an unreadable sensor, a house with no such entities) is false: the battery then behaves exactly as it did before.
    /// </summary>
    public static bool AbsorbsExport(bool? pluggedIn, string? chargeMode) => pluggedIn == true && FollowsSurplus(chargeMode);
}
