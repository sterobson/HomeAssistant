using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Shared.Notifications;

/// <summary>
/// The kinds of push notification the house can send (owner, 2026-12-02; the list and defaults are
/// <c>docs/NOTIFICATIONS-PLAN.md</c>). The ids are the contract between the NetDaemon app and the Functions timer (which decide
/// when to send), the Functions app (which filters on each device's choices) and the web app (which offers a switch for each).
/// Keep them in step with <c>NOTIFICATION_TYPES</c> in <c>Frontend/src/utils/pushNotifications.js</c>. Linked into the
/// Functions app.
/// </summary>
public static class NotificationTypes
{
    // Energy (Axle VPP)

    /// <summary>An Axle VPP event has been announced.</summary>
    public const string VppAnnounced = "vppAnnounced";

    /// <summary>An event we announced was withdrawn before it started.</summary>
    public const string VppCancelled = "vppCancelled";

    /// <summary>A VPP event starts within about 30 minutes; says what the battery is predicted to hold then.</summary>
    public const string VppStartingSoon = "vppStartingSoon";

    /// <summary>An event has ended: what it exported and about what it earned.</summary>
    public const string VppResult = "vppResult";

    // Battery and inverter

    /// <summary>The inverter reverts the battery's commands, reads Locked, or the battery was told to charge and did not.</summary>
    public const string InverterIgnoringCommands = "inverterIgnoringCommands";

    /// <summary>The battery is predicted to reach its floor, and the house to import at peak rate until the cheap rate.</summary>
    public const string BatteryFloorBeforeCheap = "batteryFloorBeforeCheap";

    /// <summary>Tonight's predicted grid import cost is above the house's threshold.</summary>
    public const string ImportCostHigh = "importCostHigh";

    /// <summary>The projection expects solar to be wasted today (battery full, export at its limit).</summary>
    public const string SolarWasted = "solarWasted";

    /// <summary>The prices the battery plans with are missing, NaN, zero for hours or impossible.</summary>
    public const string PricesMissing = "pricesMissing";

    // System

    /// <summary>The NetDaemon app has stopped reporting. Decided by a timer in the Functions app.</summary>
    public const string AppOffline = "appOffline";

    // Heating

    /// <summary>A room thermometer has been silent, so its zone's heating is off.</summary>
    public const string ThermometerSilent = "thermometerSilent";

    /// <summary>A radiator valve leaks when shut or stays cold when open.</summary>
    public const string ValveFault = "valveFault";

    /// <summary>In relay mode, the boiler relay is unavailable.</summary>
    public const string BoilerRelayUnavailable = "boilerRelayUnavailable";

    // Devices

    /// <summary>A replaceable cell is low.</summary>
    public const string DeviceBatteryLow = "deviceBatteryLow";

    /// <summary>The web app's "Send test notification" button. Not a preference: it always reaches the device that asked.</summary>
    public const string Test = "test";

    /// <summary>Every type a device can choose, in the order the web app lists them. The default is on unless listed in <see cref="OffByDefault"/>.</summary>
    public static readonly IReadOnlyList<string> All =
    [
        VppAnnounced,
        VppCancelled,
        VppStartingSoon,
        VppResult,
        InverterIgnoringCommands,
        BatteryFloorBeforeCheap,
        ImportCostHigh,
        SolarWasted,
        PricesMissing,
        AppOffline,
        ThermometerSilent,
        ValveFault,
        BoilerRelayUnavailable,
        DeviceBatteryLow
    ];

    /// <summary>
    /// Types a device does not receive until it turns them on (owner, 2026-12-02): the evening import cost, because
    /// the threshold is the owner's to choose, and solar being wasted, because it is summer-only and not actionable.
    /// </summary>
    public static readonly IReadOnlySet<string> OffByDefault = new HashSet<string> { ImportCostHigh, SolarWasted };

    /// <summary>Whether a device that has never chosen receives <paramref name="type"/>.</summary>
    public static bool DefaultOn(string type) => !OffByDefault.Contains(type);

    public static bool IsKnown(string? type) => type != null && (type == Test || All.Contains(type));
}

/// <summary>
/// One device's choice of which notification types it receives. A type with no entry takes its default
/// (<see cref="NotificationTypes.DefaultOn"/>: on, except the two the owner opts into), so a type added later arrives with
/// its own default and never buzzes a device that did not ask.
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

        return Types.TryGetValue(type, out bool enabled) ? enabled : NotificationTypes.DefaultOn(type);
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
    /// used as the push service's topic when it is short and URL-safe, so a notification the device was offline for is
    /// replaced, not queued twice.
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
