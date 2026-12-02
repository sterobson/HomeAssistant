using System.Globalization;

namespace HomeAssistant.Shared.Notifications;


/// <summary>
/// The house-wide notification settings the NetDaemon app needs (owner, 2026-12-02): quiet hours and the evening import
/// cost threshold. Which types each device receives is the Functions app's business (per subscription). Never saved
/// means the defaults: quiet from 23:00 to 07:00, threshold 200p (the evening import cost type is off until a device turns it on).
/// </summary>
public record NotificationSettings(bool QuietHoursEnabled, int QuietStartMinutes, int QuietEndMinutes, double ImportCostThresholdPence)
{
    public const double DefaultImportCostThresholdPence = 200;

    public static readonly NotificationSettings Defaults = new(true, 23 * 60, 7 * 60, DefaultImportCostThresholdPence);

    /// <summary>Any field that is missing or unreadable takes its default, so a half-saved blob still works.</summary>
    public static NotificationSettings From(bool? quietHoursEnabled, string? quietHoursStart, string? quietHoursEnd, double? importCostThresholdPence)
    {
        bool enabled = quietHoursEnabled ?? Defaults.QuietHoursEnabled;
        int start = TryParseMinutes(quietHoursStart, out int s) ? s : Defaults.QuietStartMinutes;
        int end = TryParseMinutes(quietHoursEnd, out int e) ? e : Defaults.QuietEndMinutes;
        double threshold = importCostThresholdPence is >= 0 and < 1_000_000 ? importCostThresholdPence.Value : Defaults.ImportCostThresholdPence;
        return new NotificationSettings(enabled, start, end, threshold);
    }

    /// <summary>Whether quiet hours are on and <paramref name="localMinutes"/> (minutes since local midnight) is inside them. They may cross midnight; equal start and end is no quiet time at all.</summary>
    public bool IsQuiet(int localMinutes)
    {
        if (!QuietHoursEnabled || QuietStartMinutes == QuietEndMinutes)
        {
            return false;
        }

        return QuietStartMinutes < QuietEndMinutes
            ? localMinutes >= QuietStartMinutes && localMinutes < QuietEndMinutes
            : localMinutes >= QuietStartMinutes || localMinutes < QuietEndMinutes;
    }

    internal static bool TryParseMinutes(string? time, out int minutes)
    {
        minutes = 0;
        if (!TimeSpan.TryParseExact(time?.Trim(), @"h\:mm", CultureInfo.InvariantCulture, out TimeSpan span) &&
            !TimeSpan.TryParseExact(time?.Trim(), @"hh\:mm", CultureInfo.InvariantCulture, out span))
        {
            return false;
        }

        if (span < TimeSpan.Zero || span >= TimeSpan.FromHours(24))
        {
            return false;
        }

        minutes = (int)span.TotalMinutes;
        return true;
    }
}
