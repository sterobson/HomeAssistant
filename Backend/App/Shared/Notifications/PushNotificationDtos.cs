using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Shared.Notifications;

/// <summary>
/// The kinds of push notification the house can send (owner, 2026-12-02). The ids are the contract between the
/// NetDaemon app (which decides when to send), the Functions app (which filters on each device's choices) and the web
/// app (which offers a switch for each). Keep them in step with <c>NOTIFICATION_TYPES</c> in
/// <c>Frontend/src/utils/pushNotifications.js</c>. Linked into the Functions app.
/// </summary>
public static class NotificationTypes
{
    /// <summary>An Axle VPP event has been announced.</summary>
    public const string VppAnnounced = "vppAnnounced";

    /// <summary>A VPP event starts within about 30 minutes; says what the battery is predicted to hold then.</summary>
    public const string VppStartingSoon = "vppStartingSoon";

    /// <summary>Tonight's predicted grid import cost is above the house's threshold.</summary>
    public const string ImportCostHigh = "importCostHigh";

    /// <summary>The projection expects solar to be wasted today (battery full, export at its limit).</summary>
    public const string SolarWasted = "solarWasted";

    /// <summary>The battery is predicted to reach its floor, and the house to import at peak rate until the cheap rate.</summary>
    public const string BatteryFloorBeforeCheap = "batteryFloorBeforeCheap";

    /// <summary>The web app's "Send test notification" button. Not a preference: it always reaches the device that asked.</summary>
    public const string Test = "test";

    public static readonly IReadOnlyList<string> All =
    [
        VppAnnounced,
        VppStartingSoon,
        ImportCostHigh,
        SolarWasted,
        BatteryFloorBeforeCheap
    ];

    public static bool IsKnown(string? type) => type != null && (type == Test || All.Contains(type));
}

/// <summary>
/// One device's choice of which notification types it receives. A type with no entry counts as ON, so a type added
/// later reaches existing devices until their owner turns it off.
/// </summary>
public class PushPreferencesDto
{
    public Dictionary<string, bool> Types { get; set; } = [];

    /// <summary>Whether a device with these preferences receives <paramref name="type"/>. The test type is always wanted.</summary>
    public bool Wants(string type)
    {
        if (type == NotificationTypes.Test)
        {
            return true;
        }

        return !Types.TryGetValue(type, out bool enabled) || enabled;
    }

    /// <summary>Keeps only known types, so the stored blob cannot grow with whatever a client sends.</summary>
    public static PushPreferencesDto Clean(PushPreferencesDto? preferences)
    {
        PushPreferencesDto cleaned = new();
        foreach (string type in NotificationTypes.All)
        {
            if (preferences != null && preferences.Types.TryGetValue(type, out bool enabled))
            {
                cleaned.Types[type] = enabled;
            }
        }

        return cleaned;
    }
}

/// <summary>What the NetDaemon app posts to <c>push-send</c>: one notification for every device that wants its type.</summary>
public class PushSendRequestDto
{
    /// <summary>One of <see cref="NotificationTypes"/>.</summary>
    public string Type { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Body { get; set; } = string.Empty;

    /// <summary>Where tapping it goes, a path on the web app (default: the app's root).</summary>
    public string? Url { get; set; }

    /// <summary>
    /// Replaces an earlier notification with the same tag on the device instead of stacking. Defaults to the type. Also
    /// used as the push service's topic, so a notification the device was offline for is replaced, not queued twice.
    /// </summary>
    public string? Tag { get; set; }

    /// <summary>How long the push service holds it for a device that is offline. Default 1 hour, at most 1 day.</summary>
    public int? TtlSeconds { get; set; }

    /// <summary>"low", "normal" or "high". Default "normal".</summary>
    public string? Urgency { get; set; }
}

/// <summary>The result of a <c>push-send</c>.</summary>
public class PushSendResultDto
{
    /// <summary>Devices the push service accepted the notification for.</summary>
    public int Sent { get; set; }

    /// <summary>Devices left out because their owner turned the type off.</summary>
    public int Skipped { get; set; }

    /// <summary>Devices whose subscription the push service reported gone (404 or 410): deleted.</summary>
    public int Removed { get; set; }

    /// <summary>Devices the push service refused or could not be reached for, which are kept to try again.</summary>
    public int Failed { get; set; }
}
