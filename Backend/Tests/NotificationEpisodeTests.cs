using HomeAssistant.Services.Notifications;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared;
using HomeAssistant.Shared.Climate;
using HomeAssistant.Shared.Notifications;
using Shouldly;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace HomeAssistant.Tests;

/// <summary>
/// The notifications about things that last (the inverter ignoring commands, silent thermometers, valve faults, the boiler
/// relay, low device batteries), the VPP cancelled and result messages, the hourly cap, and the small stores behind them
/// (owner, 2026-12-02; <c>docs/NOTIFICATIONS-PLAN.md</c>). On a London clock, as the other notification tests.
/// </summary>
[TestClass]
public sealed class NotificationEpisodeTests
{
    private static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

    private static readonly NotificationSettings NoQuiet = NotificationSettings.Defaults with { QuietHoursEnabled = false };

    private static DateTimeOffset Local(int month, int day, int hour, int minute = 0) => NotificationDeciderTests.Local(month, day, hour, minute);

    private static readonly IReadOnlyDictionary<string, DateTimeOffset> NothingSent = new Dictionary<string, DateTimeOffset>();

    private static NotificationInputs Inputs(DateTimeOffset now, NotificationFacts facts, NotificationSettings? settings = null,
        IReadOnlyDictionary<string, DateTimeOffset>? starts = null, IReadOnlyList<VppEvent>? events = null) =>
        new(now, London, settings ?? NoQuiet, events ?? [], [], 20, facts, starts);

    private static IReadOnlyDictionary<string, DateTimeOffset> Starts(string type, string entity, DateTimeOffset start) =>
        new Dictionary<string, DateTimeOffset> { [NotificationDecider.EpisodeKey(type, entity)] = start };

    private static IReadOnlyDictionary<string, DateTimeOffset> SentAt(params (string Key, DateTimeOffset At)[] sent) =>
        sent.ToDictionary(s => s.Key, s => s.At);

    private static List<NotificationCandidate> Decide(NotificationInputs inputs, IReadOnlyDictionary<string, DateTimeOffset>? sent = null) =>
        NotificationDecider.Decide(inputs, sent ?? NothingSent);

    private static InverterFacts Reverting(bool locked = false, DateTimeOffset? chargeSince = null) =>
        new(true, locked, "ForceCharging", "NormalTOU", chargeSince, 40, 40);

    // ---- Inverter ignoring commands ----

    [TestMethod]
    public void AnInverterRevertingCommands_IsOneAlert_ForTheWholeOutage()
    {
        DateTimeOffset start = Local(12, 2, 23, 40);
        NotificationFacts facts = new(Inverter: Reverting(locked: true, chargeSince: start));
        NotificationInputs inputs = Inputs(Local(12, 2, 23, 45), facts, starts: Starts(NotificationTypes.InverterIgnoringCommands, "inverter", start));

        List<NotificationCandidate> first = Decide(inputs);

        first.Count.ShouldBe(1);
        first[0].Title.ShouldBe("Inverter ignoring the battery");
        first[0].Body.ShouldContain("reverted Force charge within 30 seconds");
        first[0].Body.ShouldContain("lock state is Locked");
        first[0].Body.ShouldContain("Unlock it");
        first[0].Key.ShouldBe("inverterIgnoringCommands:ep:inverter@202612022340");

        // Sent: the next minute says nothing, and nor does a restart (the ledger gives the same start).
        IReadOnlyDictionary<string, DateTimeOffset> sent = SentAt((first[0].Key, Local(12, 2, 23, 45)));
        Decide(Inputs(Local(12, 2, 23, 46), facts, starts: inputs.EpisodeStarts), sent).ShouldBeEmpty();
    }

    [TestMethod]
    public void TheInverterAlert_BreaksThroughQuietHours_OnlyWhileAChargeIsWanted()
    {
        DateTimeOffset now = Local(12, 3, 1);
        NotificationSettings quiet = NotificationSettings.Defaults;

        Decide(Inputs(now, new NotificationFacts(Inverter: Reverting(chargeSince: Local(12, 3, 0, 30))), quiet)).Single().BypassQuietHours.ShouldBeTrue();
        // Locked, but nothing is asking for a charge: it waits for the morning like everything else.
        Decide(Inputs(now, new NotificationFacts(Inverter: new InverterFacts(false, true, null, null, null, null, 50)), quiet)).ShouldBeEmpty();
        Decide(Inputs(Local(12, 3, 7), new NotificationFacts(Inverter: new InverterFacts(false, true, null, null, null, null, 50)), quiet)).Count.ShouldBe(1);
    }

    [TestMethod]
    public void ABatteryToldToChargeThatDoesNotCharge_IsAlertedAfterTwentyMinutes_WithAGenericMessage()
    {
        DateTimeOffset since = Local(12, 3, 0, 0);
        InverterFacts notCharging = new(false, false, null, null, since, 41, 41.4);

        Decide(Inputs(since.AddMinutes(19), new NotificationFacts(Inverter: notCharging))).ShouldBeEmpty();

        List<NotificationCandidate> found = Decide(Inputs(since.AddMinutes(20), new NotificationFacts(Inverter: notCharging)));
        found.Single().Body.ShouldBe("The battery was told to charge and its charge has not risen for 20 minutes. Check the inverter.");

        // A battery that is charging is fine.
        Decide(Inputs(since.AddMinutes(30), new NotificationFacts(Inverter: notCharging with { ChargeNow = 44 }))).ShouldBeEmpty();
    }

    [TestMethod]
    public void TheInverterAlert_RepeatsEverySixHours_AndOnceWhenItClears()
    {
        DateTimeOffset start = Local(12, 2, 23, 40);
        NotificationFacts facts = new(Inverter: Reverting(chargeSince: start));
        IReadOnlyDictionary<string, DateTimeOffset> starts = Starts(NotificationTypes.InverterIgnoringCommands, "inverter", start);
        string key = "inverterIgnoringCommands:ep:inverter@202612022340";
        IReadOnlyDictionary<string, DateTimeOffset> sent = SentAt((key, start.AddMinutes(5)));

        Decide(Inputs(start.AddHours(5), facts, starts: starts), sent).ShouldBeEmpty();
        List<NotificationCandidate> reminder = Decide(Inputs(start.AddHours(6).AddMinutes(10), facts, starts: starts), sent);
        reminder.Single().Key.ShouldBe($"{key}:r1");
        Decide(Inputs(start.AddHours(6).AddMinutes(11), facts, starts: starts), SentAt((key, start.AddMinutes(5)), ($"{key}:r1", start.AddHours(6).AddMinutes(10)))).ShouldBeEmpty();

        // Obeying again: one message, once.
        NotificationFacts healthy = new(Inverter: new InverterFacts(false, false, null, null, null, null, 80));
        List<NotificationCandidate> cleared = Decide(Inputs(start.AddHours(1), healthy), sent);
        cleared.Single().Title.ShouldBe("The inverter is obeying again");
        cleared[0].Key.ShouldBe($"{key}:cleared");
        Decide(Inputs(start.AddHours(1).AddMinutes(1), healthy), SentAt((key, start.AddMinutes(5)), ($"{key}:cleared", start.AddHours(1)))).ShouldBeEmpty();
    }

    [TestMethod]
    public void NoAlertWasSent_MeansNoClearedMessage()
    {
        Decide(Inputs(Local(12, 3, 9), new NotificationFacts(Inverter: new InverterFacts(false, false, null, null, null, null, 80)))).ShouldBeEmpty();
    }

    [TestMethod]
    public void ANewOutage_GetsANewAlert_AndOneClearedMessageStandsForAllTheOldOnes()
    {
        // Two earlier outages of the same entity were alerted about and never cleared (the app was restarted in between).
        IReadOnlyDictionary<string, DateTimeOffset> sent = SentAt(
            ("inverterIgnoringCommands:ep:inverter@202612010100", Local(12, 1, 1)),
            ("inverterIgnoringCommands:ep:inverter@202612020100", Local(12, 2, 1)));
        NotificationFacts healthy = new(Inverter: new InverterFacts(false, false, null, null, null, null, 80));

        List<NotificationCandidate> cleared = Decide(Inputs(Local(12, 2, 9), healthy), sent);

        cleared.Count.ShouldBe(1);
        cleared[0].Key.ShouldBe("inverterIgnoringCommands:ep:inverter@202612020100:cleared");
        cleared[0].AlsoMarkSent.ShouldBe(["inverterIgnoringCommands:ep:inverter@202612010100:cleared"]);
    }

    [TestMethod]
    public void AnOutageThatEnded_AndComesBackLater_IsANewAlertNotASilentRepeat()
    {
        string first = "inverterIgnoringCommands:ep:inverter@202612010100";
        DateTimeOffset second = Local(12, 4, 2);
        NotificationFacts facts = new(Inverter: Reverting(chargeSince: second));

        List<NotificationCandidate> found = Decide(Inputs(second.AddMinutes(1), facts, starts: Starts(NotificationTypes.InverterIgnoringCommands, "inverter", second)),
            SentAt((first, Local(12, 1, 1)), ($"{first}:cleared", Local(12, 1, 6))));

        found.Single().Key.ShouldBe("inverterIgnoringCommands:ep:inverter@202612040200");
    }

    // ---- Heating ----

    [TestMethod]
    public void ASilentThermometer_IsOneAlertPerRoom_WithAReminderADay_AndNoClearedMessage()
    {
        DateTimeOffset since = Local(12, 2, 10);
        NotificationFacts facts = new(SilentThermometers: [new SilentThermometer("bedroom3", "Bedroom 3", since)]);
        IReadOnlyDictionary<string, DateTimeOffset> starts = Starts(NotificationTypes.ThermometerSilent, "bedroom3", Local(12, 2, 11, 30));

        List<NotificationCandidate> found = Decide(Inputs(Local(12, 2, 11, 30), facts, starts: starts));

        found.Single().Body.ShouldBe("Bedroom 3 has not reported for 90 minutes, so its heating is off. Check its battery.");
        string key = found[0].Key;
        Decide(Inputs(Local(12, 3, 10), facts, starts: starts), SentAt((key, Local(12, 2, 11, 30)))).ShouldBeEmpty();
        Decide(Inputs(Local(12, 3, 11, 31), facts, starts: starts), SentAt((key, Local(12, 2, 11, 30)))).Single().Key.ShouldBe($"{key}:r1");
        Decide(Inputs(Local(12, 2, 20), new NotificationFacts(), starts: starts), SentAt((key, Local(12, 2, 11, 30)))).ShouldBeEmpty();
    }

    [TestMethod]
    public void SeveralSilentThermometers_AreOneNotification_ThatMarksAllTheirKeys()
    {
        DateTimeOffset since = Local(12, 2, 10);
        NotificationFacts facts = new(SilentThermometers:
        [
            new SilentThermometer("bedroom3", "Bedroom 3", since),
            new SilentThermometer("hallway", "Hallway", since.AddMinutes(5)),
            new SilentThermometer("den", "Den", since.AddMinutes(10))
        ]);

        List<NotificationCandidate> found = Decide(Inputs(Local(12, 2, 11, 40), facts));

        found.Count.ShouldBe(1);
        found[0].Title.ShouldBe("Thermometers have gone silent");
        found[0].Body.ShouldStartWith("3 thermometers have gone silent");
        found[0].Body.ShouldContain("Bedroom 3 has not reported for 100 minutes");
        found[0].Body.ShouldContain("Hallway has not reported for 95 minutes");
        found[0].AlsoMarkSent!.Count.ShouldBe(2);
    }

    [TestMethod]
    public void AValveFault_IsAlertedOncePerFinding()
    {
        NotificationFacts facts = new(ValveFindings: [new ValveFinding("climate.den_radiator_2_thermostat", "Den radiator 2", "Den", ValveHealthKinds.LeaksWhenShut)]);

        IReadOnlyDictionary<string, DateTimeOffset> starts = Starts(NotificationTypes.ValveFault, "climate.den_radiator_2_thermostat.leaksWhenShut", Local(12, 2, 12));
        List<NotificationCandidate> found = Decide(Inputs(Local(12, 2, 12), facts, starts: starts));

        found.Single().Body.ShouldBe("Den radiator 2 lets hot water through while shut.");
        found[0].Title.ShouldBe("Valve fault");
        Decide(Inputs(Local(12, 2, 13), facts, starts: starts), SentAt((found[0].Key, Local(12, 2, 12)))).ShouldBeEmpty();
        Decide(Inputs(Local(12, 3, 13), facts, starts: starts), SentAt((found[0].Key, Local(12, 2, 12)))).ShouldBeEmpty(); // no reminders
    }

    [TestMethod]
    public void TheBoilerRelay_MustBeUnavailableTenMinutes_AndOnlyInRelayMode()
    {
        DateTimeOffset since = Local(12, 2, 18);
        NotificationFacts down = new(RelayInRelayMode: true, RelayUnavailable: true);
        IReadOnlyDictionary<string, DateTimeOffset> starts = Starts(NotificationTypes.BoilerRelayUnavailable, "relay", since);

        Decide(Inputs(since.AddMinutes(9), down, starts: starts)).ShouldBeEmpty();
        List<NotificationCandidate> found = Decide(Inputs(since.AddMinutes(10), down, starts: starts));
        found.Single().Body.ShouldBe("The app cannot switch the boiler, so there may be no heating.");

        // Not in relay mode: the relay is not the app's business.
        Decide(Inputs(since.AddMinutes(30), new NotificationFacts(RelayInRelayMode: false, RelayUnavailable: true), starts: starts)).ShouldBeEmpty();

        // Back: one message.
        Decide(Inputs(since.AddHours(1), new NotificationFacts(RelayInRelayMode: true, RelayUnavailable: false)), SentAt((found[0].Key, since.AddMinutes(10))))
            .Single().Title.ShouldBe("The boiler relay is available again");
    }

    [TestMethod]
    public void ActiveEpisodeKeys_ListEveryOngoingCondition_BeforeTheRelayDebounce()
    {
        NotificationFacts facts = new(
            Inverter: Reverting(),
            SilentThermometers: [new SilentThermometer("den", "Den", Local(12, 2, 8))],
            ValveFindings: [new ValveFinding("climate.x", "X", "Den", ValveHealthKinds.DoesNotWarm)],
            RelayInRelayMode: true, RelayUnavailable: true,
            LowBatteries: [new LowBattery("sensor.a_battery", "A", 12)]);

        List<string> keys = NotificationDecider.ActiveEpisodeKeys(Inputs(Local(12, 2, 12), facts));

        keys.ShouldBe(
        [
            "inverterIgnoringCommands|inverter",
            "thermometerSilent|den",
            "valveFault|climate.x.doesNotWarm",
            "boilerRelayUnavailable|relay",
            "deviceBatteryLow|sensor.a_battery"
        ], ignoreOrder: true);
    }

    // ---- Device batteries ----

    [TestMethod]
    public void ALowBattery_NeedsTwoLowDays_ThenStaysListedUntilItIsReplaced()
    {
        List<DeviceLevelHistory> oneLowDay = [new("sensor.a_battery", "Den - Multibutton", [40, 18])];
        List<DeviceLevelHistory> twoLowDays = [new("sensor.a_battery", "Den - Multibutton", [40, 19, 15])];
        List<DeviceLevelHistory> wobble = [new("sensor.a_battery", "Den - Multibutton", [15, 24])];
        List<DeviceLevelHistory> replaced = [new("sensor.a_battery", "Den - Multibutton", [15, 98])];

        LowBatteryRule.Find(oneLowDay, _ => false).ShouldBeEmpty();
        LowBatteryRule.Find(twoLowDays, _ => false).Single().Percent.ShouldBe(15);
        LowBatteryRule.Find(wobble, _ => false).ShouldBeEmpty();
        LowBatteryRule.Find(wobble, _ => true).Count.ShouldBe(1); // was listed and is still under 30
        LowBatteryRule.Find(replaced, _ => true).ShouldBeEmpty();
        LowBatteryRule.Find([new("sensor.b_battery", "B", [10, null])], _ => false).ShouldBeEmpty(); // unavailable today
    }

    [TestMethod]
    public void LowBatteries_AreOneNotification_WhenSeveralAppearTogether()
    {
        NotificationFacts one = new(LowBatteries: [new LowBattery("sensor.a_battery", "Den - Multibutton", 15)]);
        NotificationFacts two = new(LowBatteries: [new LowBattery("sensor.a_battery", "Den - Multibutton", 15), new LowBattery("sensor.b_battery", "Hallway thermometer", 12)]);

        Decide(Inputs(Local(12, 2, 9), one)).Single().Body.ShouldBe("Den - Multibutton is at 15%.");
        List<NotificationCandidate> merged = Decide(Inputs(Local(12, 2, 9), two));
        merged.Count.ShouldBe(1);
        merged[0].Body.ShouldBe("2 device batteries are low: Den - Multibutton (15%), Hallway thermometer (12%).");
        merged[0].AlsoMarkSent!.Count.ShouldBe(1);
    }

    // ---- VPP cancelled and result ----

    [TestMethod]
    public void ACancelledEvent_IsToldAboutOnlyIfItWasAnnounced_AndOnlyOnce()
    {
        VppEvent vppEvent = new(Local(12, 3, 17), Local(12, 3, 18), VppEventDirection.Export, false);
        NotificationFacts facts = new(CancelledEvents: [vppEvent]);
        string announced = $"vppAnnounced:{NotificationDecider.KeyTime(vppEvent.Start)}";

        Decide(Inputs(Local(12, 2, 12), facts)).ShouldBeEmpty(); // never announced to the owner
        List<NotificationCandidate> found = Decide(Inputs(Local(12, 2, 12), facts), SentAt((announced, Local(12, 2, 9))));
        found.Single().Body.ShouldBe("The Axle export event on Thu 3 Dec 17:00 to 18:00 is no longer announced. The battery is back on its normal rules.");
        Decide(Inputs(Local(12, 2, 13), facts), SentAt((announced, Local(12, 2, 9)), (found[0].Key, Local(12, 2, 12)))).ShouldBeEmpty();
        // Once it has started there is nothing to cancel.
        Decide(Inputs(Local(12, 3, 17, 30), facts), SentAt((announced, Local(12, 2, 9)))).ShouldBeEmpty();
    }

    [TestMethod]
    public void AnEndedEvent_ReportsWhatItExported_OrThatItExportedNothing_OrThatTheOwnerOptedOut()
    {
        VppEvent vppEvent = new(Local(12, 3, 17), Local(12, 3, 18), VppEventDirection.Export, false);
        DateTimeOffset after = Local(12, 3, 19, 5);

        Decide(Inputs(after, new NotificationFacts(VppResults: [new VppResultFact(vppEvent, 3.24, 324)]))).Single().Body
            .ShouldBe("The Axle event on Thu 3 Dec 17:00 to 18:00 finished. About 3.2 kWh was exported, roughly £3.24 from Axle. It is an estimate from the inverter's readings, not Axle's figure.");
        Decide(Inputs(after, new NotificationFacts(VppResults: [new VppResultFact(vppEvent, 0.01, 1)]))).Single().Body
            .ShouldContain("no energy was exported");
        Decide(Inputs(after, new NotificationFacts(VppResults: [new VppResultFact(vppEvent with { OptedOut = true }, null, null)]))).Single().Body
            .ShouldContain("opted out");
        // The hours are not all in yet: wait. A day later: too late to matter.
        Decide(Inputs(after, new NotificationFacts(VppResults: [new VppResultFact(vppEvent, null, null)]))).ShouldBeEmpty();
        Decide(Inputs(Local(12, 4, 19), new NotificationFacts(VppResults: [new VppResultFact(vppEvent, 3, 300)]))).ShouldBeEmpty();
        // Not yet ended.
        Decide(Inputs(Local(12, 3, 17, 30), new NotificationFacts(VppResults: [new VppResultFact(vppEvent, 1, 100)]))).ShouldBeEmpty();
    }

    // ---- The hourly cap ----

    [TestMethod]
    public void AtMostSixAnHour_AndTwoOfAType_TheRestHeldForALaterMinute()
    {
        DateTimeOffset now = Local(12, 2, 12);
        List<SilentThermometer> many = [.. Enumerable.Range(0, 3).Select(i => new SilentThermometer($"r{i}", $"R{i}", now.AddHours(-3)))];
        // Three separate reminders would be 3 of a type; use three types instead: the cap on a type is 2, and 6 an hour overall.
        IReadOnlyDictionary<string, DateTimeOffset> sentRecently = SentAt(
            ("vppAnnounced:1", now.AddMinutes(-5)), ("vppAnnounced:2", now.AddMinutes(-6)),
            ("valveFault:a", now.AddMinutes(-7)), ("valveFault:b", now.AddMinutes(-8)));
        NotificationFacts facts = new(
            ValveFindings: [new ValveFinding("climate.v", "V", "Den", ValveHealthKinds.LeaksWhenShut)],
            LowBatteries: [new LowBattery("sensor.a_battery", "A", 12)],
            RelayInRelayMode: true, RelayUnavailable: true);
        List<NotificationCandidate> held = [];

        List<NotificationCandidate> sent = NotificationDecider.Decide(
            Inputs(now, facts, starts: Starts(NotificationTypes.BoilerRelayUnavailable, "relay", now.AddHours(-1))), sentRecently, held.Add);

        // valveFault already has two this hour, so it is held; the battery and the relay go (4 + 2 = 6).
        sent.Select(c => c.Type).ShouldBe([NotificationTypes.BoilerRelayUnavailable, NotificationTypes.DeviceBatteryLow], ignoreOrder: true);
        held.Select(c => c.Type).ShouldBe([NotificationTypes.ValveFault]);

        // An hour on, the held one goes.
        NotificationDecider.Decide(Inputs(now.AddHours(1).AddMinutes(1), facts), SentAt(("x:1", now.AddHours(1).AddMinutes(-30))))
            .Select(c => c.Type).ShouldContain(NotificationTypes.ValveFault);
        _ = many;
    }

    [TestMethod]
    public void WhenTheHourIsFull_NothingElseGoes_ButTheInverterAlertGoesFirst()
    {
        DateTimeOffset now = Local(12, 2, 12);
        Dictionary<string, DateTimeOffset> five = Enumerable.Range(0, 5).ToDictionary(i => $"t{i}:{i}", i => now.AddMinutes(-i - 1));
        NotificationFacts facts = new(
            Inverter: Reverting(chargeSince: now.AddMinutes(-30)),
            LowBatteries: [new LowBattery("sensor.a_battery", "A", 12)]);

        List<NotificationCandidate> sent = NotificationDecider.Decide(Inputs(now, facts), five);

        sent.Count.ShouldBe(1);
        sent[0].Type.ShouldBe(NotificationTypes.InverterIgnoringCommands);
    }

    // ---- The stores ----

    [TestMethod]
    public void AnEpisode_KeepsItsStart_WhileItIsSeenAndAcrossARestart_AndBeginsAgainAfterAGap()
    {
        string path = Path.Combine(Path.GetTempPath(), "episodes-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            DateTimeOffset t0 = Local(12, 2, 10);
            EpisodeLedger ledger = new(null, path);
            ledger.Update(["a|x"], t0)["a|x"].ShouldBe(t0);
            ledger.Update(["a|x"], t0.AddMinutes(5))["a|x"].ShouldBe(t0);
            ledger.WasActive("a|x", t0.AddMinutes(10)).ShouldBeTrue();

            // A restart: a new ledger on the same file, a couple of minutes later.
            EpisodeLedger restarted = new(null, path);
            restarted.Update(["a|x"], t0.AddMinutes(8))["a|x"].ShouldBe(t0);

            // Not reported for longer than the grace: the outage ended, and the next sighting is a new one.
            restarted.WasActive("a|x", t0.AddMinutes(8).Add(EpisodeLedger.Grace).AddMinutes(1)).ShouldBeFalse();
            DateTimeOffset later = t0.AddHours(3);
            restarted.Update(["a|x"], later)["a|x"].ShouldBe(later);
            restarted.Update([], later.AddMinutes(1)).ShouldBeEmpty();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void TheVppHourLedger_TotalsAnEventOnlyOnceEveryHourItTouchesIsIn()
    {
        VppHourLedger ledger = new(null, null);
        DateTimeOffset start = Local(12, 3, 17, 30); // 17:30 UTC in December
        DateTimeOffset end = start.AddHours(1).AddMinutes(30); // 19:00

        ledger.Record(Local(12, 3, 17), 1.0, 100);
        ledger.Total(start, end).ShouldBeNull(); // 18:00 is missing
        ledger.Record(Local(12, 3, 18), 2.0, 200);
        (double ExportKwh, double EarningsPence)? total = ledger.Total(start, end);

        total.ShouldNotBeNull();
        total.Value.ExportKwh.ShouldBe(3.0, 0.0001);
        total.Value.EarningsPence.ShouldBe(300, 0.0001);
    }

    [TestMethod]
    public void TheDeviceBatteryStore_KeepsAFewDays_AndSurvivesARestart()
    {
        string path = Path.Combine(Path.GetTempPath(), "levels-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            DeviceBatteryLevelStore store = new(null, path);
            for (int day = 1; day <= 6; day++)
            {
                store.Record(new DateOnly(2026, 12, day),
                [
                    new DeviceBatteryReadingDto { EntityId = "sensor.a_battery", Name = "A", Percent = 30 - day, IsAvailable = true },
                    new DeviceBatteryReadingDto { EntityId = "sensor.b_battery", Name = "B", Percent = null, IsAvailable = false }
                ]);
            }

            DeviceLevelHistory a = new DeviceBatteryLevelStore(null, path).History().Single(h => h.EntityId == "sensor.a_battery");

            a.Days.ShouldBe([27, 26, 25, 24]); // four days kept
            a.Name.ShouldBe("A");
            new DeviceBatteryLevelStore(null, path).History().Single(h => h.EntityId == "sensor.b_battery").Days.ShouldAllBe(d => d == null);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void TheChargeWatch_StartsOver_WhenTheWishForAChargeStops()
    {
        ChargeWatch watch = new();
        DateTimeOffset t0 = Local(12, 3, 0);

        watch.Observe(t0, true, 40);
        watch.Observe(t0.AddMinutes(10), true, 40.2);
        watch.Snapshot.Since.ShouldBe(t0);
        watch.Snapshot.AtStart.ShouldBe(40);
        watch.Snapshot.Now.ShouldBe(40.2);

        watch.Observe(t0.AddMinutes(11), false, 40.2);
        watch.Snapshot.Since.ShouldBeNull();

        watch.Observe(t0.AddMinutes(12), true, 41);
        watch.Snapshot.Since.ShouldBe(t0.AddMinutes(12));
        watch.Snapshot.AtStart.ShouldBe(41);
    }

    /// <summary>The facts the controller reports after the charge watch has seen <paramref name="atStart"/> then <paramref name="minutes"/> minutes at <paramref name="now"/>.</summary>
    private static InverterFacts Watched(double atStart, double now, int minutes, DateTimeOffset t0)
    {
        ChargeWatch watch = new();
        watch.Observe(t0, true, atStart);
        watch.Observe(t0.AddMinutes(minutes), true, now);
        (DateTimeOffset? since, double? first, double? latest) = watch.Snapshot;
        return new InverterFacts(false, false, null, null, since, first, latest);
    }

    [TestMethod]
    public void ABatteryThatStartedItsChargeAt99Percent_IsNeverAccusedOfNotCharging()
    {
        // 2026-12-05 and 06: held at 100%, drifted to 99%, told to force-charge at 05:01, 0 W until 05:30. The inverter did nothing wrong.
        DateTimeOffset t0 = Local(12, 6, 5, 1);

        Decide(Inputs(t0.AddMinutes(25), new NotificationFacts(Inverter: Watched(99, 99, 25, t0)))).ShouldBeEmpty();
        Decide(Inputs(t0.AddMinutes(25), new NotificationFacts(Inverter: Watched(97, 97, 25, t0)))).ShouldBeEmpty(); // the start of the quiet part
    }

    [TestMethod]
    public void ABatteryThatStallsLowerDown_StillAlerts_At60And96Percent()
    {
        DateTimeOffset t0 = Local(12, 6, 3, 0);

        foreach (double percent in new[] { 60.0, 96.0 })
        {
            List<NotificationCandidate> found = Decide(Inputs(t0.AddMinutes(25), new NotificationFacts(Inverter: Watched(percent, percent, 25, t0))));

            found.Count.ShouldBe(1, $"a stall at {percent}% should alert");
            found[0].Type.ShouldBe(NotificationTypes.InverterIgnoringCommands);
        }
    }

    [TestMethod]
    public void ANotChargingAlert_HasItsOwnTitleAndEntity_AndSaysNothingWhenItEnds()
    {
        DateTimeOffset t0 = Local(12, 6, 3, 0);
        NotificationFacts stalled = new(Inverter: Watched(60, 60, 25, t0));

        IReadOnlyDictionary<string, DateTimeOffset> starts = Starts(NotificationTypes.InverterIgnoringCommands, "inverter-charge", t0);
        NotificationCandidate alert = Decide(Inputs(t0.AddMinutes(25), stalled, starts: starts)).Single();

        alert.Title.ShouldBe("Battery not charging");
        alert.Body.ShouldBe("The battery was told to charge and its charge has not risen for 20 minutes. Check the inverter.");
        alert.Key.ShouldBe("inverterIgnoringCommands:ep:inverter-charge@202612060300");
        NotificationDecider.ActiveEpisodeKeys(Inputs(t0.AddMinutes(25), stalled)).ShouldBe(["inverterIgnoringCommands|inverter-charge"]);

        // The wish for a charge stopped (the next price): not "obeying again", which would be wrong, and not "charging again", which would be too.
        NotificationFacts over = new(Inverter: new InverterFacts(false, false, null, null, null, null, 60));
        Decide(Inputs(t0.AddMinutes(40), over), SentAt((alert.Key, t0.AddMinutes(25)))).ShouldBeEmpty();
    }

    [TestMethod]
    public void AWriteGuardEpisode_StillSaysTheInverterIsObeyingAgain_BesideAStallThatSaysNothing()
    {
        string revert = "inverterIgnoringCommands:ep:inverter@202612052330";
        string stall = "inverterIgnoringCommands:ep:inverter-charge@202612060300";
        NotificationFacts healthy = new(Inverter: new InverterFacts(false, false, null, null, null, null, 80));

        List<NotificationCandidate> found = Decide(Inputs(Local(12, 6, 9), healthy), SentAt((revert, Local(12, 5, 23, 35)), (stall, Local(12, 6, 3, 25))));

        found.Count.ShouldBe(1);
        found[0].Title.ShouldBe("The inverter is obeying again");
        found[0].Key.ShouldBe($"{revert}:cleared");
    }

    [TestMethod]
    public void ARevertingInverter_IsReportedAsTheInverter_EvenWhileTheChargeAlsoStalls()
    {
        DateTimeOffset t0 = Local(12, 6, 3, 0);
        InverterFacts both = Reverting(chargeSince: t0) with { ChargeAtStart = 60, ChargeNow = 60 };

        NotificationCandidate alert = Decide(Inputs(t0.AddMinutes(25), new NotificationFacts(Inverter: both))).Single();

        alert.Title.ShouldBe("Inverter ignoring the battery");
        alert.Key.ShouldContain(":ep:inverter@");
    }

    [TestMethod]
    public void RoomNaming_UsesTheDisplayNameAndAStableKey()
    {
        RoomNaming.Label("dining desk", "Ruth's desk").ShouldBe("Ruth's desk");
        RoomNaming.Label("den", null).ShouldBe("Den");
        RoomNaming.Key("Dining Desk").ShouldBe("diningdesk");
    }
}
