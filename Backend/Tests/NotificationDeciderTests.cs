using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Services.Notifications;
using HomeAssistant.Shared;
using HomeAssistant.Shared.Notifications;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Tests;

/// <summary>
/// When push notifications are sent (owner, 2026-12-02). Everything runs on a London clock: the shared FakeTimeProvider is
/// hard-wired to GMT, so it could never show a summer-time mistake, and 17:00 on a July evening is 16:00 UTC.
/// </summary>
[TestClass]
public sealed class NotificationDeciderTests
{
    private static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

    private static readonly IReadOnlyDictionary<string, DateTimeOffset> NothingSent = new Dictionary<string, DateTimeOffset>();

    /// <summary>Keys sent a while ago.</summary>
    internal static IReadOnlyDictionary<string, DateTimeOffset> SentKeys(params string[] keys) =>
        keys.ToDictionary(k => k, _ => new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    private static readonly NotificationSettings NoQuiet = NotificationSettings.Defaults with { QuietHoursEnabled = false };

    /// <summary>A London wall-clock time as an instant.</summary>
    internal static DateTimeOffset Local(int month, int day, int hour, int minute = 0)
    {
        DateTime local = new(2026, month, day, hour, minute, 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, London), TimeSpan.Zero);
    }

    private static NotificationInputs Inputs(DateTimeOffset now, NotificationSettings? settings = null, IReadOnlyList<VppEvent>? events = null,
        IReadOnlyList<ProjectedSlot>? slots = null, double floor = 20) =>
        new(now, London, settings ?? NoQuiet, events ?? [], slots ?? [], floor);

    private static VppEvent Export(DateTimeOffset start, double hours = 1, bool optedOut = false) =>
        new(start, start.AddHours(hours), VppEventDirection.Export, optedOut);

    /// <summary>A half-hour slot; peak rate 35p in, 12p out unless said.</summary>
    private static ProjectedSlot Slot(DateTimeOffset start, double importKwh = 0, double clippedKwh = 0, double socStart = 50, double socEnd = 50,
        double importPence = 35, double exportPence = 12) =>
        new(start, 0.5, importPence, exportPence, importKwh, clippedKwh, socStart, socEnd);

    /// <summary>Half-hour slots from <paramref name="from"/> for <paramref name="hours"/>, each shaped by <paramref name="shape"/>.</summary>
    private static List<ProjectedSlot> Slots(DateTimeOffset from, double hours, Func<DateTimeOffset, ProjectedSlot> shape)
    {
        List<ProjectedSlot> slots = [];
        for (int i = 0; i < (int)(hours * 2); i++)
        {
            slots.Add(shape(from.AddMinutes(30 * i)));
        }

        return slots;
    }

    // ---- Settings and quiet hours ----

    [TestMethod]
    public void NeverSavedSettings_AreTheDefaults()
    {
        NotificationSettings settings = NotificationSettingsMapper.From(null);

        settings.ShouldBe(NotificationSettings.Defaults);
        settings.QuietHoursEnabled.ShouldBeTrue();
        settings.QuietStartMinutes.ShouldBe(23 * 60);
        settings.QuietEndMinutes.ShouldBe(7 * 60);
        settings.ImportCostThresholdPence.ShouldBe(200);
    }

    [TestMethod]
    public void SavedSettings_AreReadAndABadFieldTakesItsDefault()
    {
        NotificationSettings settings = NotificationSettingsMapper.From(new NotificationSettingsDto
        {
            QuietHoursEnabled = false,
            QuietHoursStart = "22:30",
            QuietHoursEnd = "not a time",
            ImportCostThresholdPence = 250
        });

        settings.QuietHoursEnabled.ShouldBeFalse();
        settings.QuietStartMinutes.ShouldBe(22 * 60 + 30);
        settings.QuietEndMinutes.ShouldBe(7 * 60);
        settings.ImportCostThresholdPence.ShouldBe(250);
        NotificationSettingsMapper.From(new NotificationSettingsDto { ImportCostThresholdPence = -5 }).ImportCostThresholdPence.ShouldBe(200);
        NotificationSettingsMapper.From(new NotificationSettingsDto { QuietHoursStart = "24:00" }).QuietStartMinutes.ShouldBe(23 * 60);
    }

    [TestMethod]
    public void QuietHours_CanCrossMidnight()
    {
        NotificationSettings settings = NotificationSettings.Defaults;

        settings.IsQuiet(23 * 60).ShouldBeTrue();
        settings.IsQuiet(0).ShouldBeTrue();
        settings.IsQuiet(6 * 60 + 59).ShouldBeTrue();
        settings.IsQuiet(7 * 60).ShouldBeFalse();
        settings.IsQuiet(12 * 60).ShouldBeFalse();
        settings.IsQuiet(22 * 60 + 59).ShouldBeFalse();
    }

    [TestMethod]
    public void QuietHours_WithinOneDay_AndWhenOffOrEmpty()
    {
        NotificationSettings afternoon = NotificationSettings.Defaults with { QuietStartMinutes = 13 * 60, QuietEndMinutes = 15 * 60 };
        afternoon.IsQuiet(14 * 60).ShouldBeTrue();
        afternoon.IsQuiet(15 * 60).ShouldBeFalse();
        afternoon.IsQuiet(23 * 60).ShouldBeFalse();

        NotificationSettings.Defaults.With(false).IsQuiet(2 * 60).ShouldBeFalse();
        (NotificationSettings.Defaults with { QuietStartMinutes = 600, QuietEndMinutes = 600 }).IsQuiet(600).ShouldBeFalse();
    }

    [TestMethod]
    public void QuietHours_AreInLocalTime_NotUtc()
    {
        // 22:30 UTC on a July night is 23:30 in London: quiet. 22:30 UTC in December is 22:30 in London: not quiet yet.
        DateTimeOffset summerNight = new(2026, 7, 15, 22, 30, 0, TimeSpan.Zero);
        DateTimeOffset winterNight = new(2026, 12, 2, 22, 30, 0, TimeSpan.Zero);
        IReadOnlyList<VppEvent> events = [Export(summerNight.AddDays(2))];

        NotificationDecider.Decide(Inputs(summerNight, NotificationSettings.Defaults, events), NothingSent).ShouldBeEmpty();
        NotificationDecider.Decide(Inputs(winterNight, NotificationSettings.Defaults, [Export(winterNight.AddDays(2))]), NothingSent).Count.ShouldBe(1);
    }

    // ---- VPP announced ----

    [TestMethod]
    public void AnAnnouncedEvent_IsNotifiedOnceAndNeverAgain()
    {
        DateTimeOffset now = Local(12, 2, 10);
        VppEvent vppEvent = Export(Local(12, 3, 17));
        NotificationInputs inputs = Inputs(now, events: [vppEvent]);

        List<NotificationCandidate> first = NotificationDecider.Decide(inputs, NothingSent);

        first.Count.ShouldBe(1);
        first[0].Type.ShouldBe(NotificationTypes.VppAnnounced);
        first[0].Body.ShouldContain("Thu 3 Dec 17:00 to 18:00");
        first[0].Body.ShouldContain("1 hour");
        NotificationDecider.Decide(inputs, SentKeys(first[0].Key)).ShouldBeEmpty();
    }

    [TestMethod]
    public void AnEventTheOwnerOptedOutOf_IsNotAnnounced()
    {
        NotificationDecider.Decide(Inputs(Local(12, 2, 10), events: [Export(Local(12, 3, 17), optedOut: true)]), NothingSent).ShouldBeEmpty();
    }

    [TestMethod]
    public void AnEventThatMoves_IsAnnouncedAgainAtItsNewTime()
    {
        DateTimeOffset now = Local(12, 2, 10);
        List<NotificationCandidate> before = NotificationDecider.Decide(Inputs(now, events: [Export(Local(12, 3, 17))]), NothingSent);
        List<NotificationCandidate> after = NotificationDecider.Decide(Inputs(now, events: [Export(Local(12, 3, 18))]), SentKeys(before[0].Key));

        after.Count.ShouldBe(1);
        after[0].Key.ShouldNotBe(before[0].Key);
    }

    [TestMethod]
    public void AnnouncedTimes_AreLocal_InSummerToo()
    {
        // 16:00 UTC in July is 17:00 in London.
        List<NotificationCandidate> found = NotificationDecider.Decide(
            Inputs(Local(7, 14, 10), events: [new VppEvent(new DateTimeOffset(2026, 7, 15, 16, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 7, 15, 17, 30, 0, TimeSpan.Zero), VppEventDirection.Export, false)]),
            NothingSent);

        found[0].Body.ShouldContain("Wed 15 Jul 17:00 to 18:30");
        found[0].Body.ShouldContain("90 minutes");
    }

    [TestMethod]
    public void QuietHours_HoldAnAnnouncement_UntilTheyEnd_ThenItGoesOut()
    {
        VppEvent vppEvent = Export(Local(12, 3, 17));
        NotificationSettings quiet = NotificationSettings.Defaults;

        // Announced at 02:00: held. Nothing is returned, so the caller records nothing as sent.
        NotificationDecider.Decide(Inputs(Local(12, 3, 2), quiet, [vppEvent]), NothingSent).ShouldBeEmpty();

        // The same decision at 07:00, when quiet hours end: it goes out.
        NotificationDecider.Decide(Inputs(Local(12, 3, 7), quiet, [vppEvent]), NothingSent).Count.ShouldBe(1);
    }

    // ---- VPP starting soon ----

    [TestMethod]
    public void AnEventStartingWithinThirtyMinutes_IsNotifiedWithTheChargePredictedForItsStart()
    {
        DateTimeOffset now = Local(12, 3, 16, 40);
        VppEvent vppEvent = Export(Local(12, 3, 17));
        List<ProjectedSlot> slots = Slots(Local(12, 3, 16, 30), 2, start => Slot(start, socStart: start == Local(12, 3, 17) ? 63.4 : 70, socEnd: 60));

        List<NotificationCandidate> found = NotificationDecider.Decide(Inputs(now, events: [vppEvent], slots: slots), NothingSent);

        found.Count.ShouldBe(1);
        found[0].Type.ShouldBe(NotificationTypes.VppStartingSoon);
        found[0].Body.ShouldContain("starts at 17:00 (in 20 min)");
        found[0].Body.ShouldContain("predicted to be at 63% when it starts");
    }

    [TestMethod]
    public void StartingSoon_WithoutAProjection_StillNotifiesButGivesNoCharge()
    {
        List<NotificationCandidate> found = NotificationDecider.Decide(Inputs(Local(12, 3, 16, 40), events: [Export(Local(12, 3, 17))]), NothingSent);

        found.Count.ShouldBe(1);
        found[0].Body.ShouldNotContain("predicted");
    }

    [TestMethod]
    public void AnEventFurtherAwayThanThirtyMinutes_IsOnlyAnnounced_AndOneAboutToStartIsOnlySoon()
    {
        VppEvent vppEvent = Export(Local(12, 3, 17));

        NotificationDecider.Decide(Inputs(Local(12, 3, 16, 30), events: [vppEvent]), NothingSent)
            .Select(c => c.Type).ShouldBe([NotificationTypes.VppStartingSoon]);
        NotificationDecider.Decide(Inputs(Local(12, 3, 16, 29), events: [vppEvent]), NothingSent)
            .Select(c => c.Type).ShouldBe([NotificationTypes.VppAnnounced]);
        NotificationDecider.Decide(Inputs(Local(12, 3, 17, 1), events: [vppEvent]), NothingSent).ShouldBeEmpty();
    }

    [TestMethod]
    public void StartingSoon_HeldByQuietHours_IsDroppedWhenTheEventHasStarted()
    {
        VppEvent vppEvent = Export(Local(12, 3, 6, 30));
        NotificationSettings quiet = NotificationSettings.Defaults;

        NotificationDecider.Decide(Inputs(Local(12, 3, 6, 15), quiet, [vppEvent]), NothingSent).ShouldBeEmpty();

        // At 07:00 quiet hours end, but the event began half an hour ago: nothing to say any more.
        NotificationDecider.Decide(Inputs(Local(12, 3, 7), quiet, [vppEvent]), NothingSent).ShouldBeEmpty();
    }

    // ---- Tonight's import cost ----

    [TestMethod]
    public void TonightsImportCost_OverTheThreshold_IsNotifiedOncePerDay()
    {
        DateTimeOffset now = Local(12, 2, 15);
        // 17:00 to 20:00: 6 half hours of 1 kWh at 35p = 210p.
        List<ProjectedSlot> slots = Slots(Local(12, 2, 15), 9, start => Local(12, 2, 17) <= start && start < Local(12, 2, 20) ? Slot(start, importKwh: 1) : Slot(start));

        List<NotificationCandidate> found = NotificationDecider.Decide(Inputs(now, slots: slots), NothingSent);

        found.Count.ShouldBe(1);
        found[0].Type.ShouldBe(NotificationTypes.ImportCostHigh);
        found[0].Key.ShouldBe("importCostHigh:2026-12-02");
        found[0].Body.ShouldContain("£2.10");
        found[0].Body.ShouldContain("6.0 kWh");
        NotificationDecider.Decide(Inputs(Local(12, 2, 15, 30), slots: slots), SentKeys(found[0].Key)).ShouldBeEmpty();
        // The next day is a new key.
        NotificationDecider.Decide(Inputs(Local(12, 3, 15), slots: Slots(Local(12, 3, 15), 9, start => Slot(start, importKwh: 1))), SentKeys(found[0].Key))
            .Single().Key.ShouldBe("importCostHigh:2026-12-03");
    }

    [TestMethod]
    public void TonightsImportCost_UnderTheOwnersThreshold_IsNotNotified()
    {
        List<ProjectedSlot> slots = Slots(Local(12, 2, 15), 9, start => Slot(start, importKwh: 0.5)); // 14 slots from 17:00 to midnight, 0.5 kWh at 35p each: 245p

        NotificationDecider.Decide(Inputs(Local(12, 2, 15), NoQuiet with { ImportCostThresholdPence = 500 }, slots: slots), NothingSent).ShouldBeEmpty();
        NotificationDecider.Decide(Inputs(Local(12, 2, 15), NoQuiet with { ImportCostThresholdPence = 100 }, slots: slots), NothingSent).Count.ShouldBe(1);
    }

    [TestMethod]
    public void TonightsImportCost_CountsOnlyTonight_AndOnlyBetweenNoonAndEleven()
    {
        // Imports before 17:00 and after midnight do not count.
        List<ProjectedSlot> daytimeOnly = Slots(Local(12, 2, 12), 5, start => Slot(start, importKwh: 3)); // 12:00-17:00
        List<ProjectedSlot> tomorrowOnly = Slots(Local(12, 3, 0), 3, start => Slot(start, importKwh: 3));
        NotificationDecider.Decide(Inputs(Local(12, 2, 12), slots: daytimeOnly), NothingSent).ShouldBeEmpty();
        NotificationDecider.Decide(Inputs(Local(12, 2, 15), slots: tomorrowOnly), NothingSent).ShouldBeEmpty();

        List<ProjectedSlot> evening = Slots(Local(12, 2, 17), 7, start => Slot(start, importKwh: 3));
        NotificationDecider.Decide(Inputs(Local(12, 2, 11, 59), slots: evening), NothingSent).ShouldBeEmpty();
        NotificationDecider.Decide(Inputs(Local(12, 2, 12), slots: evening), NothingSent).Count.ShouldBe(1);
        NotificationDecider.Decide(Inputs(Local(12, 2, 23), slots: evening), NothingSent).ShouldBeEmpty();
    }

    [TestMethod]
    public void TonightsImportCost_UsesLocalTonightInSummer()
    {
        // 17:00 BST is 16:00 UTC. Imports from 16:00 UTC are tonight's; an hour earlier is not.
        List<ProjectedSlot> slots = [Slot(Local(7, 15, 16, 30), importKwh: 10), Slot(Local(7, 15, 17), importKwh: 10)];

        List<NotificationCandidate> found = NotificationDecider.Decide(Inputs(Local(7, 15, 14), slots: slots), NothingSent);

        found.Single().Body.ShouldContain("10.0 kWh"); // only the 17:00 slot
    }

    // ---- Solar being wasted ----

    [TestMethod]
    public void SolarGoingToWaste_IsNotifiedWhenTheProjectionClipsEnoughToday()
    {
        List<ProjectedSlot> slots = Slots(Local(6, 10, 9), 8, start => Local(6, 10, 13) <= start && start < Local(6, 10, 15) ? Slot(start, clippedKwh: 1.0) : Slot(start));

        List<NotificationCandidate> found = NotificationDecider.Decide(Inputs(Local(6, 10, 9), slots: slots), NothingSent);

        found.Count.ShouldBe(1);
        found[0].Type.ShouldBe(NotificationTypes.SolarWasted);
        found[0].Key.ShouldBe("solarWasted:2026-06-10");
        found[0].Body.ShouldContain("4.0 kWh");
        found[0].Body.ShouldContain("between 13:00 and 15:00");
    }

    [TestMethod]
    public void SolarWaste_BelowTheMinimum_OrTomorrows_IsNotNotified()
    {
        List<ProjectedSlot> small = Slots(Local(6, 10, 9), 8, start => start == Local(6, 10, 13) ? Slot(start, clippedKwh: 1.9) : Slot(start));
        List<ProjectedSlot> tomorrow = Slots(Local(6, 10, 20), 10, start => start >= Local(6, 11, 0) ? Slot(start, clippedKwh: 5) : Slot(start));

        NotificationDecider.Decide(Inputs(Local(6, 10, 9), slots: small), NothingSent).ShouldBeEmpty();
        NotificationDecider.Decide(Inputs(Local(6, 10, 20), slots: tomorrow), NothingSent).ShouldBeEmpty();
    }

    // ---- Battery hits its floor before the cheap rate ----

    /// <summary>Only the floor warnings: other types may fire on the same slots, which these tests are not about.</summary>
    private static List<NotificationCandidate> FloorNotifications(DateTimeOffset now, List<ProjectedSlot> slots) =>
        [.. NotificationDecider.Decide(Inputs(now, slots: slots), NothingSent).Where(c => c.Type == NotificationTypes.BatteryFloorBeforeCheap)];

    /// <summary>The owner's usual evening: run down to 30% by the 23:30 cheap rate, importing nothing.</summary>
    private static List<ProjectedSlot> UsualEvening(DateTimeOffset from) =>
        Slots(from, 9, start => start >= Local(12, 2, 23, 30)
            ? Slot(start, importPence: 7.6, exportPence: 12, socStart: 30, socEnd: 35)
            : Slot(start, socStart: 60, socEnd: 60));

    [TestMethod]
    public void TheUsualEveningRunDown_ThatStaysAboveTheFloor_DoesNotNotify()
    {
        FloorNotifications(Local(12, 2, 18), UsualEvening(Local(12, 2, 18))).ShouldBeEmpty();
    }

    [TestMethod]
    public void ReachingTheFloorWhileImportingAtPeak_BeforeTheCheapRate_Notifies()
    {
        // Floor 20%. From 22:00 the battery sits at 20.5% and the house imports 0.6 kWh a slot at 35p until 23:30.
        List<ProjectedSlot> slots = Slots(Local(12, 2, 18), 8, start =>
            start >= Local(12, 2, 23, 30) ? Slot(start, importKwh: 1, importPence: 7.6, exportPence: 12, socStart: 20.5, socEnd: 30)
            : start >= Local(12, 2, 22) ? Slot(start, importKwh: 0.6, socStart: 20.5, socEnd: 20.5)
            : Slot(start, socStart: 40, socEnd: 25));

        List<NotificationCandidate> found = NotificationDecider.Decide(Inputs(Local(12, 2, 18), slots: slots), NothingSent);

        NotificationCandidate floor = found.Single(c => c.Type == NotificationTypes.BatteryFloorBeforeCheap);
        floor.Key.ShouldBe("batteryFloorBeforeCheap:2026-12-02");
        floor.Body.ShouldContain("(20%) at 22:00");
        floor.Body.ShouldContain("cheap rate starts at 23:30");
        floor.Body.ShouldContain("1.8 kWh"); // 22:00, 22:30 and 23:00, 0.6 kWh each
    }

    [TestMethod]
    public void AtTheFloorWithNoPeakImport_OrImportingCheaply_OrImportingTrivially_DoesNotNotify()
    {
        // At the floor, but solar and the house balance: no import.
        List<ProjectedSlot> noImport = Slots(Local(12, 2, 18), 8, start => start >= Local(12, 2, 23, 30)
            ? Slot(start, importPence: 7.6, socStart: 20, socEnd: 30) : Slot(start, socStart: 20, socEnd: 20));
        // Importing, but at the cheap rate throughout.
        List<ProjectedSlot> cheap = Slots(Local(12, 2, 18), 8, start => Slot(start, importKwh: 1, importPence: 7.6, exportPence: 12, socStart: 20, socEnd: 20));
        // 0.1 kWh at peak before the cheap rate.
        List<ProjectedSlot> trivial = Slots(Local(12, 2, 18), 8, start => start >= Local(12, 2, 23, 30)
            ? Slot(start, importPence: 7.6, exportPence: 12, socStart: 20, socEnd: 30)
            : start == Local(12, 2, 23) ? Slot(start, importKwh: 0.1, socStart: 20, socEnd: 20) : Slot(start, socStart: 60, socEnd: 60));

        FloorNotifications(Local(12, 2, 18), noImport).ShouldBeEmpty();
        FloorNotifications(Local(12, 2, 18), cheap).ShouldBeEmpty();
        FloorNotifications(Local(12, 2, 18), trivial).ShouldBeEmpty();
    }

    [TestMethod]
    public void AFloorMoreThanADayAway_OrWithNoCheapRateAfterIt_DoesNotNotify()
    {
        List<ProjectedSlot> farAway = Slots(Local(12, 2, 18), 40, start => start >= Local(12, 3, 20)
            ? Slot(start, importKwh: 1, socStart: 20, socEnd: 20) : start >= Local(12, 3, 23, 30)
            ? Slot(start, importPence: 7.6, socStart: 50, socEnd: 50) : Slot(start, socStart: 60, socEnd: 60));
        List<ProjectedSlot> noCheapAhead = Slots(Local(12, 2, 18), 4, start => Slot(start, importKwh: 1, socStart: 20, socEnd: 20));

        FloorNotifications(Local(12, 2, 18), farAway).ShouldBeEmpty();
        FloorNotifications(Local(12, 2, 18), noCheapAhead).ShouldBeEmpty();
    }

    [TestMethod]
    public void AlreadyAtTheFloorAndImportingAtPeak_SaysSoWithoutAPredictedTime()
    {
        List<ProjectedSlot> slots = Slots(Local(12, 2, 18), 6, start => start >= Local(12, 2, 23, 30)
            ? Slot(start, importPence: 7.6, exportPence: 12, socStart: 20, socEnd: 30) : Slot(start, importKwh: 0.5, socStart: 20, socEnd: 20));

        NotificationCandidate floor = FloorNotifications(Local(12, 2, 18), slots).Single();

        floor.Body.ShouldContain("is at its floor (20%)");
        floor.Body.ShouldNotContain("predicted to reach");
    }

    // ---- Several at once, and the preferences the server filters on ----

    [TestMethod]
    public void EachTypeHasItsOwnKey_SoSendingOneNeverBlocksAnother()
    {
        DateTimeOffset now = Local(12, 2, 15);
        List<ProjectedSlot> slots = Slots(Local(12, 2, 15), 9, start => Local(12, 2, 17) <= start && start < Local(12, 2, 20) ? Slot(start, importKwh: 1, clippedKwh: 1) : Slot(start, clippedKwh: 1));
        NotificationInputs inputs = Inputs(now, events: [Export(Local(12, 3, 17))], slots: slots);

        List<NotificationCandidate> all = NotificationDecider.Decide(inputs, NothingSent);

        all.Select(c => c.Type).ShouldBe([NotificationTypes.VppAnnounced, NotificationTypes.ImportCostHigh, NotificationTypes.SolarWasted], ignoreOrder: true);
        all.Select(c => c.Key).Distinct().Count().ShouldBe(all.Count);
        NotificationDecider.Decide(inputs, SentKeys(all[0].Key)).Count.ShouldBe(all.Count - 1);
    }

    [TestMethod]
    public void ADevice_TakesEachTypesDefaultUntilItChooses_AndAlwaysWantsTheTest()
    {
        PushPreferencesDto preferences = new() { Types = new Dictionary<string, bool> { [NotificationTypes.SolarWasted] = false, [NotificationTypes.VppAnnounced] = true } };

        preferences.Wants(NotificationTypes.SolarWasted).ShouldBeFalse();
        preferences.Wants(NotificationTypes.VppAnnounced).ShouldBeTrue();
        preferences.Wants(NotificationTypes.ImportCostHigh).ShouldBeFalse(); // never chosen: off by default
        preferences.Wants(NotificationTypes.ThermometerSilent).ShouldBeTrue(); // never chosen: on by default
        new PushPreferencesDto { Types = new Dictionary<string, bool> { [NotificationTypes.ImportCostHigh] = true } }.Wants(NotificationTypes.ImportCostHigh).ShouldBeTrue();
        new PushPreferencesDto { Types = NotificationTypes.All.ToDictionary(t => t, _ => false) }.Wants(NotificationTypes.Test).ShouldBeTrue();
    }

    [TestMethod]
    public void CleaningPreferences_DropsUnknownTypes()
    {
        PushPreferencesDto cleaned = PushPreferencesDto.Clean(new PushPreferencesDto
        {
            Types = new Dictionary<string, bool> { [NotificationTypes.SolarWasted] = false, ["junk"] = true, [NotificationTypes.Test] = false }
        });

        cleaned.Types.Keys.ShouldBe([NotificationTypes.SolarWasted]);
        PushPreferencesDto.Clean(null).Types.ShouldBeEmpty();
    }
}

internal static class NotificationSettingsExtensions
{
    public static NotificationSettings With(this NotificationSettings settings, bool quietHoursEnabled) => settings with { QuietHoursEnabled = quietHoursEnabled };
}
