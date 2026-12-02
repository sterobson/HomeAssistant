using HomeAssistant.Functions.Services;
using HomeAssistant.Shared.Notifications;
using Shouldly;
using System;

namespace HomeAssistant.Tests;

/// <summary>
/// When the house app is called offline, and what is said (owner, 2026-12-02; plan type 9). Everything runs on a London
/// clock, with real UTC instants: the shared FakeTimeProvider is hard-wired to GMT, so it could never show that quiet hours
/// follow the house's wall clock (08:30 on a July morning is 07:30 UTC, and 22:30 UTC in July is already 23:30 and quiet).
/// </summary>
[TestClass]
public sealed class AppOfflineDeciderTests
{
    private static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

    private static readonly NotificationSettings DefaultQuiet = NotificationSettings.Defaults;

    private static readonly NotificationSettings NoQuiet = NotificationSettings.Defaults with { QuietHoursEnabled = false };

    private static readonly AppOfflineReport WatchdogOn = new("20261201100000", null, true, "auto");

    private static readonly AppOfflineReport WatchdogOff = new("20261201100000", null, false, "auto");

    private const string TheAlarmText = "Nothing has been heard from it since 14:05, so heating and battery control may not be running.";

    private static DateTimeOffset Utc(int month, int day, int hour, int minute = 0) => new(2026, month, day, hour, minute, 0, TimeSpan.Zero);

    private static AppOfflineDecision Decide(
        DateTimeOffset now,
        DateTimeOffset? heartbeat,
        AppOfflineState? state = null,
        NotificationSettings? settings = null,
        AppOfflineReport? report = null,
        AppOfflineRequestedUpdate? requested = null) =>
        AppOfflineDecider.Decide(new AppOfflineInputs(now, heartbeat, report ?? WatchdogOn, requested, settings ?? DefaultQuiet, state ?? AppOfflineState.None, London));

    // ---------------------------------------------------------------- healthy

    [TestMethod]
    public void AHealthyHeartbeat_SaysNothingAndStoresNothing()
    {
        AppOfflineDecision decision = Decide(Utc(12, 2, 13, 30), Utc(12, 2, 13, 25));

        decision.Notification.ShouldBeNull();
        decision.NewState.ShouldBe(AppOfflineState.None);
    }

    [TestMethod]
    public void ARestartBlip_AHeartbeatTwentyMinutesOld_SaysNothing()
    {
        // An over-the-air restart or a Home Assistant restart at the moment of a run.
        AppOfflineDecision decision = Decide(Utc(12, 2, 13, 30), Utc(12, 2, 13, 10));

        decision.Notification.ShouldBeNull();
        decision.NewState.ShouldBe(AppOfflineState.None);
    }

    [TestMethod]
    public void AHeartbeatJustInsideThirtyMinutes_IsStillHealthy_AndJustOutsideIsNot()
    {
        Decide(Utc(12, 2, 13, 30), Utc(12, 2, 13, 0)).Notification.ShouldBeNull();
        Decide(Utc(12, 2, 13, 30), Utc(12, 2, 12, 59)).Notification.ShouldNotBeNull();
    }

    [TestMethod]
    public void NoHeartbeatEver_NeverAlarms()
    {
        Decide(Utc(12, 2, 13, 30), null).Notification.ShouldBeNull();

        // Not even with an update that has been waiting for days: with nothing to go on, a new house is not a dead one.
        AppOfflineRequestedUpdate old = new("20261201100000", Utc(11, 30, 10));
        AppOfflineDecision decision = Decide(Utc(12, 2, 13, 30), null, requested: old);
        decision.Notification.ShouldBeNull();
        decision.NewState.ShouldBe(AppOfflineState.None);
    }

    // ---------------------------------------------------------------- the alarm

    [TestMethod]
    public void AStaleHeartbeat_RaisesOneAlarmWithTheTimeOfTheLastHeartbeat()
    {
        // 14:05 GMT in December is 14:05 local.
        AppOfflineDecision decision = Decide(Utc(12, 2, 19, 30), Utc(12, 2, 14, 5));

        decision.Notification.ShouldNotBeNull();
        decision.Notification!.Title.ShouldBe("The house app stopped reporting");
        decision.Notification.Body.ShouldBe(TheAlarmText);
        decision.NewState.ShouldBe(new AppOfflineState(Utc(12, 2, 19, 30), Utc(12, 2, 19, 30), 1, false));
    }

    [TestMethod]
    public void TheWatchdogSentence_IsAddedOnlyWhenTheLastReportSaidItWasOff()
    {
        Decide(Utc(12, 2, 19, 30), Utc(12, 2, 14, 5), report: WatchdogOff).Notification!.Body
            .ShouldBe(TheAlarmText + " The add-on watchdog is off.");

        Decide(Utc(12, 2, 19, 30), Utc(12, 2, 14, 5), report: WatchdogOn).Notification!.Body.ShouldBe(TheAlarmText);

        // Never reported, or an older app that did not say: not claimed.
        Decide(Utc(12, 2, 19, 30), Utc(12, 2, 14, 5), report: new AppOfflineReport(null, null, null, null)).Notification!.Body.ShouldBe(TheAlarmText);
    }

    [TestMethod]
    public void TheTimeIsOnTheHouseClock_NotUtc()
    {
        // 13:05 UTC in July is 14:05 in London.
        AppOfflineDecision decision = Decide(Utc(7, 15, 19, 30), Utc(7, 15, 13, 5));

        decision.Notification!.Body.ShouldBe(TheAlarmText);
    }

    [TestMethod]
    public void AHeartbeatFromAnotherDay_SaysWhichDay()
    {
        // Seen at 07:30 after quiet hours held it: "22:10" alone would not say which night.
        AppOfflineDecision yesterday = Decide(Utc(12, 3, 7, 30), Utc(12, 2, 22, 10));
        yesterday.Notification!.Body.ShouldContain("since 22:10 yesterday,");

        AppOfflineDecision older = Decide(Utc(12, 5, 7, 30), Utc(12, 2, 22, 10), state: new AppOfflineState(Utc(12, 3, 1, 30), null, 0, false));
        older.Notification!.Body.ShouldContain("since 22:10 on 2 Dec,");
    }

    // ---------------------------------------------------------------- while it lasts

    [TestMethod]
    public void WhileItIsStillDown_NothingIsSaidUntilADayHasPassed_ThenOneReminder()
    {
        // Runs every six hours. The alarm goes out at 19:30; the 01:30 run is in quiet hours but nothing would be due anyway.
        DateTimeOffset firstRun = Utc(12, 2, 19, 30);
        DateTimeOffset heartbeat = Utc(12, 2, 14, 5);
        AppOfflineState state = Decide(firstRun, heartbeat).NewState;
        state.NotifiedCount.ShouldBe(1);

        int[][] nextRuns = [[3, 1], [3, 7], [3, 13]];
        foreach (int[] run in nextRuns)
        {
            AppOfflineDecision decision = Decide(Utc(12, run[0], run[1], 30), heartbeat, state);
            decision.Notification.ShouldBeNull();
            decision.NewState.ShouldBe(state);
        }

        // The fourth run after the alarm: 24 hours on.
        AppOfflineDecision reminder = Decide(Utc(12, 3, 19, 30), heartbeat, state);
        reminder.Notification.ShouldNotBeNull();
        reminder.Notification!.Title.ShouldBe("The house app stopped reporting");
        // The same text, with the day now that the heartbeat was not today.
        reminder.Notification.Body.ShouldBe(TheAlarmText.Replace("14:05,", "14:05 yesterday,"));
        reminder.NewState.OutageStartedAt.ShouldBe(Utc(12, 2, 19, 30));
        reminder.NewState.LastNotifiedAt.ShouldBe(Utc(12, 3, 19, 30));
        reminder.NewState.NotifiedCount.ShouldBe(2);

        // And then another day of quiet.
        Decide(Utc(12, 4, 1, 30), heartbeat, reminder.NewState).Notification.ShouldBeNull();
    }

    [TestMethod]
    public void AReminder_IsNotPushedAWholeDayLateByATimerThatRanAFewSecondsEarly()
    {
        AppOfflineState state = new(Utc(12, 2, 19, 30), Utc(12, 2, 19, 30).AddSeconds(5), 1, false);

        AppOfflineDecision decision = Decide(Utc(12, 3, 19, 30), Utc(12, 2, 14, 5), state);

        decision.Notification.ShouldNotBeNull();
    }

    // ---------------------------------------------------------------- recovery

    [TestMethod]
    public void WhenTheAppReportsAgain_AfterAnAlarm_OneFollowUpIsSentAndTheOutageClosed()
    {
        AppOfflineState state = new(Utc(12, 2, 19, 30), Utc(12, 2, 19, 30), 1, false);

        AppOfflineDecision decision = Decide(Utc(12, 3, 7, 30), Utc(12, 3, 7, 22), state);

        decision.Notification.ShouldNotBeNull();
        decision.Notification!.Title.ShouldBe("The house app is reporting again");
        decision.Notification.Body.ShouldContain("07:22");
        decision.NewState.ShouldBe(AppOfflineState.None);

        // And the run after that has nothing more to say.
        Decide(Utc(12, 3, 13, 30), Utc(12, 3, 13, 25), decision.NewState).Notification.ShouldBeNull();
    }

    [TestMethod]
    public void WhenTheAppReportsAgain_WithNoAlarmEverSent_ItIsSilent()
    {
        // Seen down at 01:30 in quiet hours (held), back by 07:30: nobody was told, so nobody is told it is over.
        AppOfflineState held = new(Utc(12, 3, 1, 30), null, 0, false);

        AppOfflineDecision decision = Decide(Utc(12, 3, 7, 30), Utc(12, 3, 7, 28), held);

        decision.Notification.ShouldBeNull();
        decision.NewState.ShouldBe(AppOfflineState.None);
    }

    [TestMethod]
    public void AFollowUpDuringQuietHours_IsHeldUntilTheFirstRunOutsideThem()
    {
        AppOfflineState alarmed = new(Utc(12, 2, 19, 30), Utc(12, 2, 19, 30), 1, false);

        // Back at 01:30: the outage is over, but the owner is asleep.
        AppOfflineDecision night = Decide(Utc(12, 3, 1, 30), Utc(12, 3, 1, 25), alarmed);
        night.Notification.ShouldBeNull();
        night.NewState.ShouldBe(new AppOfflineState(null, null, 0, true));

        // 07:30: sent, once.
        AppOfflineDecision morning = Decide(Utc(12, 3, 7, 30), Utc(12, 3, 7, 25), night.NewState);
        morning.Notification!.Title.ShouldBe("The house app is reporting again");
        morning.NewState.ShouldBe(AppOfflineState.None);
    }

    [TestMethod]
    public void AHeldFollowUp_IsDropped_IfTheAppGoesDownAgainBeforeItIsSent()
    {
        AppOfflineState pending = new(null, null, 0, true);

        AppOfflineDecision decision = Decide(Utc(12, 3, 7, 30), Utc(12, 3, 2, 0), pending);

        // The new outage's own alarm stands in for it, with the same tag, and the flag is gone.
        decision.Notification!.Title.ShouldBe("The house app stopped reporting");
        decision.NewState.PendingFollowUp.ShouldBeFalse();
        decision.NewState.NotifiedCount.ShouldBe(1);
    }

    // ---------------------------------------------------------------- quiet hours

    [TestMethod]
    public void AnOutageSeenAt0130InDecember_IsHeldUntil0730()
    {
        DateTimeOffset heartbeat = Utc(12, 3, 0, 10);

        AppOfflineDecision night = Decide(Utc(12, 3, 1, 30), heartbeat);
        night.Notification.ShouldBeNull();
        // Recorded as an outage, but nothing counted as sent.
        night.NewState.ShouldBe(new AppOfflineState(Utc(12, 3, 1, 30), null, 0, false));

        AppOfflineDecision morning = Decide(Utc(12, 3, 7, 30), heartbeat, night.NewState);
        morning.Notification.ShouldNotBeNull();
        morning.Notification!.Body.ShouldBe("Nothing has been heard from it since 00:10, so heating and battery control may not be running.");
        morning.NewState.ShouldBe(new AppOfflineState(Utc(12, 3, 1, 30), Utc(12, 3, 7, 30), 1, false));
    }

    [TestMethod]
    public void QuietHoursFollowTheLocalClock_InSummer()
    {
        // July, BST: UTC + 1. Default quiet hours are 23:00 to 07:00 local.
        DateTimeOffset heartbeat = Utc(7, 15, 0, 10);

        // 01:30 UTC is 02:30 BST: quiet.
        Decide(Utc(7, 15, 1, 30), heartbeat).Notification.ShouldBeNull();

        // 22:30 UTC is 23:30 BST: quiet, though 22:30 on a UTC clock would not be.
        Decide(Utc(7, 14, 22, 30), Utc(7, 14, 20, 0)).Notification.ShouldBeNull();

        // 06:30 UTC is 07:30 BST: quiet hours are over, though 06:30 on a UTC clock would still be inside them.
        AppOfflineDecision earlyMorning = Decide(Utc(7, 15, 6, 30), heartbeat);
        earlyMorning.Notification.ShouldNotBeNull();

        // The scheduled 07:30 UTC run is 08:30 BST.
        Decide(Utc(7, 15, 7, 30), heartbeat, new AppOfflineState(Utc(7, 15, 1, 30), null, 0, false)).Notification.ShouldNotBeNull();
    }

    [TestMethod]
    public void WithQuietHoursSwitchedOff_AnAlarmGoesOutAtOnce()
    {
        AppOfflineDecision decision = Decide(Utc(12, 3, 1, 30), Utc(12, 3, 0, 10), settings: NoQuiet);

        decision.Notification.ShouldNotBeNull();
    }

    [TestMethod]
    public void AReminderThatFallsInQuietHours_IsHeldAndSentAtTheNextRun()
    {
        NotificationSettings quietAtOneThirty = NotificationSettings.Defaults with { QuietStartMinutes = 13 * 60, QuietEndMinutes = 14 * 60 };
        DateTimeOffset heartbeat = Utc(12, 1, 8, 0);
        AppOfflineState state = new(Utc(12, 2, 13, 30).AddMinutes(-360), Utc(12, 2, 13, 30), 1, false);

        AppOfflineDecision held = Decide(Utc(12, 3, 13, 30), heartbeat, state, quietAtOneThirty);
        held.Notification.ShouldBeNull();
        held.NewState.ShouldBe(state);

        Decide(Utc(12, 3, 19, 30), heartbeat, held.NewState, quietAtOneThirty).Notification.ShouldNotBeNull();
    }

    // ---------------------------------------------------------------- delivery trouble

    [TestMethod]
    public void WhenEveryDeviceRefusesTheAlarm_TheOutageIsKeptButNotMarkedNotified_SoTheNextRunTriesAgain()
    {
        DateTimeOffset heartbeat = Utc(12, 2, 14, 5);

        AppOfflineDecision first = Decide(Utc(12, 2, 19, 30), heartbeat);
        first.StateIfNotDelivered.ShouldBe(new AppOfflineState(Utc(12, 2, 19, 30), null, 0, false));

        Decide(Utc(12, 3, 1, 30), heartbeat, first.StateIfNotDelivered, NoQuiet).Notification.ShouldNotBeNull();
    }

    [TestMethod]
    public void WhenEveryDeviceRefusesTheFollowUp_ItIsKeptPending()
    {
        AppOfflineState alarmed = new(Utc(12, 2, 19, 30), Utc(12, 2, 19, 30), 1, false);

        AppOfflineDecision decision = Decide(Utc(12, 3, 7, 30), Utc(12, 3, 7, 25), alarmed);

        decision.StateIfNotDelivered.ShouldBe(new AppOfflineState(null, null, 0, true));
    }

    // ---------------------------------------------------------------- an update that did not come back

    [TestMethod]
    public void AnUpdateRequestedAndStillNotRunningAnHourLater_IsOfflineEvenWithAFreshHeartbeat()
    {
        AppOfflineRequestedUpdate requested = new("20261202100000", Utc(12, 2, 11, 0));

        AppOfflineDecision decision = Decide(Utc(12, 2, 13, 30), Utc(12, 2, 13, 28), requested: requested);

        decision.Notification.ShouldNotBeNull();
        decision.Notification!.Title.ShouldBe("The house app update did not come back");
        decision.Notification.Body.ShouldBe("The update did not come back: version 20261202100000 was requested but the app has not reported running it.");
        decision.NewState.NotifiedCount.ShouldBe(1);
    }

    [TestMethod]
    public void AnUpdateRequestedLessThanAnHourAgo_IsGivenTime()
    {
        AppOfflineRequestedUpdate requested = new("20261202100000", Utc(12, 2, 12, 45));

        Decide(Utc(12, 2, 13, 30), Utc(12, 2, 13, 28), requested: requested).Notification.ShouldBeNull();
    }

    [TestMethod]
    public void AnUpdateTheAppHasReportedRunning_IsNotAProblem()
    {
        AppOfflineRequestedUpdate requested = new("20261202100000", Utc(12, 2, 11, 0));
        AppOfflineReport running = new("20261202100000", Utc(12, 2, 13, 0), true, "auto");

        Decide(Utc(12, 2, 13, 30), Utc(12, 2, 13, 28), report: running, requested: requested).Notification.ShouldBeNull();
    }

    [TestMethod]
    public void AnUpdateWithNoKnownRequestTime_NeverAlarmsOnItsOwn()
    {
        AppOfflineRequestedUpdate requested = new("20261202100000", null);

        Decide(Utc(12, 2, 13, 30), Utc(12, 2, 13, 28), requested: requested).Notification.ShouldBeNull();
    }

    [TestMethod]
    public void AStaleHeartbeatAndAnUpdateThatDidNotComeBack_AreOneAlarmThatSaysBoth()
    {
        AppOfflineRequestedUpdate requested = new("20261202100000", Utc(12, 2, 11, 0));

        AppOfflineDecision decision = Decide(Utc(12, 2, 19, 30), Utc(12, 2, 14, 5), report: WatchdogOff, requested: requested);

        decision.Notification!.Body.ShouldBe(
            "The update did not come back: version 20261202100000 was requested but the app has not reported running it. "
            + TheAlarmText + " The add-on watchdog is off.");
    }

    [TestMethod]
    public void AnUpdateOutage_ClosesLikeAnyOther_WhenTheAppReportsTheNewVersion()
    {
        AppOfflineState state = new(Utc(12, 2, 13, 30), Utc(12, 2, 13, 30), 1, false);

        AppOfflineDecision decision = Decide(Utc(12, 2, 19, 30), Utc(12, 2, 19, 28), state, report: new AppOfflineReport("20261202100000", Utc(12, 2, 19, 20), true, "auto"));

        decision.Notification!.Title.ShouldBe("The house app is reporting again");
        decision.NewState.ShouldBe(AppOfflineState.None);
    }
}
