using HomeAssistant.Shared.Notifications;
using System.Globalization;

namespace HomeAssistant.Functions.Services;

/// <summary>
/// What the NetDaemon app last reported about itself (<c>app-release/running</c>). Any field is null when it never said
/// (an older app, or a house that never reported).
/// </summary>
public record AppOfflineReport(string? Version, DateTimeOffset? ReportedAt, bool? Watchdog, string? Boot);

/// <summary>An update requested through the website that the app has not acknowledged yet (<c>app-release/desired</c>).</summary>
/// <param name="Version">The version asked for.</param>
/// <param name="RequestedAt">When it was asked for, or null when storage cannot say.</param>
public record AppOfflineRequestedUpdate(string Version, DateTimeOffset? RequestedAt);

/// <summary>
/// One house's outage, as stored in the <c>appofflinestate</c> table between runs.
/// <see cref="OutageStartedAt"/> is when a run first saw the app offline, null when no outage is open.
/// <see cref="LastNotifiedAt"/> and <see cref="NotifiedCount"/> cover notifications actually sent for the open outage.
/// <see cref="PendingFollowUp"/> is true after an outage closed during quiet hours that had been announced, so the next
/// run outside them sends the "reporting again" follow-up.
/// </summary>
public record AppOfflineState(DateTimeOffset? OutageStartedAt, DateTimeOffset? LastNotifiedAt, int NotifiedCount, bool PendingFollowUp)
{
    public static readonly AppOfflineState None = new(null, null, 0, false);
}

/// <summary>Everything one house's decision needs. Nothing here is read from the clock or the environment.</summary>
/// <param name="Now">The time of the run.</param>
/// <param name="LastHeartbeat">The newest sign of life the app has left in storage (battery history or room states), or null when there never was one.</param>
/// <param name="Report">The last <c>app-release/running</c> report, or null when none.</param>
/// <param name="RequestedUpdate">The update requested and not yet acknowledged, or null.</param>
/// <param name="Settings">The house's notification settings (quiet hours).</param>
/// <param name="State">The stored outage state.</param>
/// <param name="Zone">The house's local time zone (Europe/London), for the text and for quiet hours.</param>
public record AppOfflineInputs(
    DateTimeOffset Now,
    DateTimeOffset? LastHeartbeat,
    AppOfflineReport? Report,
    AppOfflineRequestedUpdate? RequestedUpdate,
    NotificationSettings Settings,
    AppOfflineState State,
    TimeZoneInfo Zone);

public record AppOfflineMessage(string Title, string Body);

/// <summary>
/// The outcome for one house at one run.
/// </summary>
/// <param name="Notification">What to send, or null.</param>
/// <param name="NewState">The state to store once the notification is delivered (or straight away when there is none).</param>
/// <param name="StateIfNotDelivered">The state to store if every device refused the notification, so the next run tries again.</param>
public record AppOfflineDecision(AppOfflineMessage? Notification, AppOfflineState NewState, AppOfflineState StateIfNotDelivered);

/// <summary>
/// Decides when a house's NetDaemon app has stopped reporting (owner, 2026-12-02; <c>docs/NOTIFICATIONS-PLAN.md</c>, type 9).
/// The app cannot report its own death, so a timer in the Functions app looks at the signs of life the app leaves in
/// storage. Pure: the run's time, what storage holds and the stored state come in, the decision comes out.
/// <list type="bullet">
/// <item>Offline: the newest heartbeat is more than <see cref="HeartbeatTimeout"/> old, or an update asked for through the
/// website is still not reported running <see cref="UpdateTimeout"/> after the request.</item>
/// <item>No heartbeat ever found: never an alarm (a house that has not started reporting yet).</item>
/// <item>One alarm when an outage is first seen, a reminder every <see cref="ReminderInterval"/> while it lasts, and one
/// follow-up when it ends, only if an alarm had gone out. Quiet hours hold all of them until the first run outside them.</item>
/// </list>
/// </summary>
public static class AppOfflineDecider
{
    /// <summary>
    /// How old the newest heartbeat may be at a run. The app writes one at least every 10 minutes (battery history) and one
    /// every evaluation pass (room states); an over-the-air restart and a Home Assistant restart both come back inside 30.
    /// </summary>
    public static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromMinutes(30);

    /// <summary>How long after an update was requested the app has to report the new version running.</summary>
    public static readonly TimeSpan UpdateTimeout = TimeSpan.FromHours(1);

    /// <summary>
    /// A reminder goes out this long after the last notification, "every fourth run" of a 6-hour timer. A little less than
    /// 24 hours, so that a run a few seconds early (timers jitter) does not push it a whole day later.
    /// </summary>
    public static readonly TimeSpan ReminderInterval = TimeSpan.FromHours(23.5);

    /// <summary>The tag of every notification of this type, so the follow-up replaces the alarm on a device.</summary>
    public const string Tag = "appOffline";

    public static TimeZoneInfo LondonTimeZone() => TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

    public static AppOfflineDecision Decide(AppOfflineInputs inputs)
    {
        AppOfflineState state = inputs.State;

        // A house that has never left a heartbeat is new, not dead: nothing to say, and whatever was stored stays.
        if (inputs.LastHeartbeat == null)
        {
            return Unchanged(state);
        }

        DateTimeOffset heartbeat = inputs.LastHeartbeat.Value;
        bool stale = inputs.Now - heartbeat > HeartbeatTimeout;
        bool updateStuck = IsUpdateStuck(inputs);
        bool offline = stale || updateStuck;

        DateTimeOffset localNow = TimeZoneInfo.ConvertTime(inputs.Now, inputs.Zone);
        bool quiet = inputs.Settings.IsQuiet(localNow.Hour * 60 + localNow.Minute);

        if (offline)
        {
            return DecideWhileOffline(inputs, state, stale, updateStuck, quiet, localNow);
        }

        return DecideWhileHealthy(inputs, state, heartbeat, quiet, localNow);
    }

    private static AppOfflineDecision DecideWhileOffline(AppOfflineInputs inputs, AppOfflineState state, bool stale, bool updateStuck, bool quiet, DateTimeOffset localNow)
    {
        // Back down before a held follow-up was sent: the new outage's alarm replaces it, so the follow-up is dropped.
        AppOfflineState open = state.OutageStartedAt == null
            ? new AppOfflineState(inputs.Now, null, 0, false)
            : state with { PendingFollowUp = false };

        bool neverNotified = open.LastNotifiedAt == null;
        bool reminderDue = !neverNotified && inputs.Now - open.LastNotifiedAt!.Value >= ReminderInterval;

        // Not yet time to say anything, or held for quiet hours: the outage is recorded (so the next run past quiet hours
        // sends it), but LastNotifiedAt and the count stay as they were.
        if ((!neverNotified && !reminderDue) || quiet)
        {
            return new AppOfflineDecision(null, open, open);
        }

        AppOfflineMessage message = BuildOfflineMessage(inputs, stale, updateStuck, localNow);
        AppOfflineState sent = open with { LastNotifiedAt = inputs.Now, NotifiedCount = open.NotifiedCount + 1 };
        return new AppOfflineDecision(message, sent, open);
    }

    private static AppOfflineDecision DecideWhileHealthy(AppOfflineInputs inputs, AppOfflineState state, DateTimeOffset heartbeat, bool quiet, DateTimeOffset localNow)
    {
        // An outage that closed while its follow-up was held, or one that closes now after an alarm went out.
        bool followUpOwed = state.PendingFollowUp || (state.OutageStartedAt != null && state.NotifiedCount > 0);
        if (!followUpOwed)
        {
            // A quiet blip nobody was told about: close it silently. Nothing stored means nothing to save.
            return state.OutageStartedAt == null ? Unchanged(state) : new AppOfflineDecision(null, AppOfflineState.None, AppOfflineState.None);
        }

        if (quiet)
        {
            // Held, not dropped: the outage is closed, and the first run outside quiet hours says so.
            AppOfflineState held = new(null, null, 0, true);
            return new AppOfflineDecision(null, held, held);
        }

        AppOfflineMessage message = new("The house app is reporting again",
            $"It was last heard from at {FormatTime(heartbeat, localNow, inputs.Zone)}, so heating and battery control should be running again.");
        return new AppOfflineDecision(message, AppOfflineState.None, new AppOfflineState(null, null, 0, true));
    }

    private static AppOfflineMessage BuildOfflineMessage(AppOfflineInputs inputs, bool stale, bool updateStuck, DateTimeOffset localNow)
    {
        List<string> sentences = [];
        string title;

        if (updateStuck)
        {
            title = "The house app update did not come back";
            sentences.Add($"The update did not come back: version {inputs.RequestedUpdate!.Version} was requested but the app has not reported running it.");
        }
        else
        {
            title = "The house app stopped reporting";
        }

        if (stale)
        {
            // The time of the last heartbeat, not "N hours ago", so the text is true whenever it is read.
            sentences.Add($"Nothing has been heard from it since {FormatTime(inputs.LastHeartbeat!.Value, localNow, inputs.Zone)}, so heating and battery control may not be running.");
        }

        if (inputs.Report?.Watchdog == false)
        {
            sentences.Add("The add-on watchdog is off.");
        }

        return new AppOfflineMessage(title, string.Join(' ', sentences));
    }

    /// <summary>
    /// An update asked for through the website that the app has not reported running, an hour after the request. The
    /// request time is the desired-version row's own storage timestamp; with no time to count from, this basis never
    /// alarms on its own.
    /// </summary>
    private static bool IsUpdateStuck(AppOfflineInputs inputs)
    {
        AppOfflineRequestedUpdate? requested = inputs.RequestedUpdate;
        if (requested == null || string.IsNullOrWhiteSpace(requested.Version) || requested.RequestedAt == null)
        {
            return false;
        }

        if (string.Equals(inputs.Report?.Version, requested.Version, StringComparison.Ordinal))
        {
            return false;
        }

        return inputs.Now - requested.RequestedAt.Value >= UpdateTimeout;
    }

    /// <summary>"14:05" for today, "14:05 yesterday" or "14:05 on 1 Dec" otherwise, on the house's own clock.</summary>
    private static string FormatTime(DateTimeOffset instant, DateTimeOffset localNow, TimeZoneInfo zone)
    {
        DateTimeOffset local = TimeZoneInfo.ConvertTime(instant, zone);
        string time = local.ToString("HH:mm", CultureInfo.InvariantCulture);
        int daysAgo = localNow.Date.Subtract(local.Date).Days;
        return daysAgo switch
        {
            <= 0 => time,
            1 => $"{time} yesterday",
            _ => $"{time} on {local.ToString("d MMM", CultureInfo.InvariantCulture)}"
        };
    }

    private static AppOfflineDecision Unchanged(AppOfflineState state) => new(null, state, state);
}
