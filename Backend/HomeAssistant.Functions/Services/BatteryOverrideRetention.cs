using HomeAssistant.Functions.Models;
using System.Globalization;

namespace HomeAssistant.Functions.Services;

/// <summary>
/// Quick battery overrides are one-offs (owner, 2026-12-02): "finished ones disappear, with no history kept". Nothing else
/// writes the device settings when one ends, so the Functions app drops the ended ones itself, whenever it serves or saves
/// the settings, exactly as <see cref="UsageBoostRetention"/> does for usage boosts. The NetDaemon app asks for the
/// settings at least every ten minutes, so an override is gone from storage within about that long of ending. (The app
/// ignores an ended override whatever is stored; this is only about not keeping them.)
/// </summary>
public static class BatteryOverrideRetention
{
    /// <summary>
    /// Removes the overrides that have ended at <paramref name="now"/>, and any whose end cannot be read, from
    /// <paramref name="settings"/>. Returns true when something was removed. One that has not started, or is running, is kept.
    /// </summary>
    public static bool DropEnded(DeviceSettingsDto settings, DateTimeOffset now)
    {
        List<BatteryOverrideDto>? overrides = settings.Battery?.Overrides;
        if (overrides == null || overrides.Count == 0)
        {
            return false;
        }

        int before = overrides.Count;
        settings.Battery!.Overrides = [.. overrides.Where(o => o != null && IsStillToCome(o, now))];
        return settings.Battery.Overrides.Count != before;
    }

    private static bool IsStillToCome(BatteryOverrideDto battery, DateTimeOffset now) =>
        DateTimeOffset.TryParse(battery.End, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset end)
        && end > now;
}
