using HomeAssistant.Shared;
using HomeAssistant.Shared.Notifications;

namespace HomeAssistant.Services.Notifications;

internal static class NotificationSettingsMapper
{
    /// <summary>The house's notification settings from its device settings; never saved means the defaults.</summary>
    public static NotificationSettings From(NotificationSettingsDto? dto) =>
        NotificationSettings.From(dto?.QuietHoursEnabled, dto?.QuietHoursStart, dto?.QuietHoursEnd, dto?.ImportCostThresholdPence);
}
