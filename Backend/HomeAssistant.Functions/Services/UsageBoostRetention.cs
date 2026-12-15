using HomeAssistant.Functions.Models;
using System.Globalization;

namespace HomeAssistant.Functions.Services;

/// <summary>
/// What is kept of the battery boost list (<c>battery.usageBoosts</c>, every kind). Until 2026-12-15 an entry vanished as soon as it
/// ended (owner, 2026-12-02: "don't keep a history"); the owner now wants a year of history (2026-12-15), so an entry is kept until
/// <see cref="History"/> after its end and dropped then, whenever the Functions app serves or saves the settings. The NetDaemon app asks at
/// least every ten minutes. The app ignores an ended entry whatever is stored (control, planning and the VPP planner all read only
/// those that have not ended), so keeping them changes nothing it does; any other reader of the list must filter ended ones itself.
/// Entries may start any distance ahead (the page allows up to 366 days): nothing here or in the app refuses a far one.
/// </summary>
public static class UsageBoostRetention
{
    /// <summary>How long an entry is kept after it ends (owner, 2026-12-15): a year.</summary>
    public static readonly TimeSpan History = TimeSpan.FromDays(365);

    /// <summary>
    /// Removes the entries that ended more than <see cref="History"/> before <paramref name="now"/>, and any whose times cannot be read
    /// (their age is unknown), from <paramref name="settings"/>. Returns true when something was removed. An entry that has not started, is
    /// running, or ended less than a year ago is kept, whatever its kind.
    /// </summary>
    public static bool DropExpired(DeviceSettingsDto settings, DateTimeOffset now)
    {
        List<UsageBoostDto>? boosts = settings.Battery?.UsageBoosts;
        if (boosts == null || boosts.Count == 0)
        {
            return false;
        }

        int before = boosts.Count;
        settings.Battery!.UsageBoosts = [.. boosts.Where(b => b != null && IsWithinHistory(b, now))];
        return settings.Battery.UsageBoosts.Count != before;
    }

    /// <summary>
    /// Tidies each entry's <c>Name</c> in place (owner, 2026-12-14, planned usage): trimmed, empty becomes none, and one over
    /// <see cref="HomeAssistant.Shared.UsageBoostName.MaxLength"/> characters is cut to that length, never refused, so a save cannot fail over a name.
    /// Entries are otherwise untouched (the name rides through <see cref="DropExpired"/> on the entries it keeps). Returns true when a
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

    private static bool IsWithinHistory(UsageBoostDto boost, DateTimeOffset now) =>
        DateTimeOffset.TryParse(boost.End, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset end)
        && end + History > now;
}
