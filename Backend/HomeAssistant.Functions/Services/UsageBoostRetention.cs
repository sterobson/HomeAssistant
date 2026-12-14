using HomeAssistant.Functions.Models;
using System.Globalization;

namespace HomeAssistant.Functions.Services;

/// <summary>
/// Usage boosts are one-offs (owner, 2026-12-02): "a completed boost disappears by itself ... don't keep a history". Nothing
/// else writes the device settings when a boost ends, so the Functions app drops the ended ones itself, whenever it serves or
/// saves the settings. The NetDaemon app asks for them at least every ten minutes, so a boost is gone from storage within about
/// that long of ending. (The app ignores an ended boost whatever is stored; this is only about not keeping them.)
/// </summary>
public static class UsageBoostRetention
{
    /// <summary>
    /// Removes the boosts that have ended at <paramref name="now"/>, and any whose times cannot be read, from
    /// <paramref name="settings"/>. Returns true when something was removed. A boost that has not started, or is running, is kept.
    /// </summary>
    public static bool DropEnded(DeviceSettingsDto settings, DateTimeOffset now)
    {
        List<UsageBoostDto>? boosts = settings.Battery?.UsageBoosts;
        if (boosts == null || boosts.Count == 0)
        {
            return false;
        }

        int before = boosts.Count;
        settings.Battery!.UsageBoosts = [.. boosts.Where(b => b != null && IsStillToCome(b, now))];
        return settings.Battery.UsageBoosts.Count != before;
    }

    /// <summary>
    /// Tidies each entry's <c>Name</c> in place (owner, 2026-12-14, planned usage): trimmed, empty becomes none, and one over
    /// <see cref="HomeAssistant.Shared.UsageBoostName.MaxLength"/> characters is cut to that length, never refused, so a save cannot fail over a name.
    /// Entries are otherwise untouched (the name rides through <see cref="DropEnded"/> on the entries it keeps). Returns true when a
    /// name changed.
    /// </summary>
    public static bool NormalizeNames(DeviceSettingsDto settings)
    {
        bool changed = false;
        foreach (UsageBoostDto boost in settings.Battery?.UsageBoosts ?? [])
        {
            if (boost == null)
            {
                continue;
            }

            string? tidy = HomeAssistant.Shared.UsageBoostName.Normalize(boost.Name);
            if (tidy != boost.Name)
            {
                boost.Name = tidy;
                changed = true;
            }
        }

        return changed;
    }

    private static bool IsStillToCome(UsageBoostDto boost, DateTimeOffset now) =>
        DateTimeOffset.TryParse(boost.End, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset end)
        && end > now;
}
