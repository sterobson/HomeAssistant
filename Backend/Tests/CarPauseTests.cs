using HomeAssistant.Devices.CarChargers;
using HomeAssistant.Services;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace HomeAssistant.Tests;

/// <summary>A car charger's charging switch and lock that remember what they were told, and can refuse or ignore commands.</summary>
internal sealed class FakeCarCharger : ICarChargerControl
{
    public string? SwitchEntityId { get; set; } = "switch.fake_charging";

    public bool? IsSwitchOn { get; set; } = true;

    /// <summary>Home Assistant reports success. False: it answered with an error.</summary>
    public bool Accept { get; set; } = true;

    /// <summary>The charger really changes when told. False: HA says yes and nothing happens (a command lost on the way to the cloud).</summary>
    public bool Obey { get; set; } = true;

    /// <summary>Commands sent to the charging switch (true is on).</summary>
    public List<bool> Commands { get; } = [];

    public string? LockEntityId { get; set; } = "switch.fake_lock";

    /// <summary>True is locked.</summary>
    public bool? IsLocked { get; set; } = false;

    /// <summary>Commands sent to the lock (true is lock).</summary>
    public List<bool> LockCommands { get; } = [];

    public List<(DateTimeOffset Start, DateTimeOffset End)> Dispatches { get; } = [];

    public Task<bool> SetSwitchAsync(bool on)
    {
        Commands.Add(on);
        if (Accept && Obey)
        {
            IsSwitchOn = on;
        }

        return Task.FromResult(Accept);
    }

    public Task<bool> SetLockAsync(bool locked)
    {
        LockCommands.Add(locked);
        if (Accept && Obey)
        {
            IsLocked = locked;
        }

        return Task.FromResult(Accept);
    }

    public IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> PlannedDispatches() => Dispatches;
}

/// <summary>
/// Keeping the car out of a VPP export event (owner, 2026-12-03): on 2026-12-03 an Octopus dispatch (12:30-16:00) covered a whole
/// 15:00-16:00 event and the car took most of the inverter's output, so about 50p reached the grid instead of about £4.10. Since 2026-12-15
/// the app locks the charger for the event instead of switching charging off, because in Super Eco the Hypervolt switches charging back on
/// by itself when it sees an export.
/// </summary>
[TestClass]
public sealed class CarPauseTests
{
    private static DateTimeOffset At(int hour, int minute, int second = 0) => new(2026, 12, 3, hour, minute, second, TimeSpan.Zero);

    private static readonly VppEvent Event = new(At(15, 0), At(16, 0), VppEventDirection.Export, false);

    private static VppPlan Running(VppEvent? e = null) =>
        new(VppPlanAction.Discharge, 20, 20, 20, e ?? Event, "VPP export event until 16:00: discharging to 20%");

    private static VppPlan NoEvent() => VppPlan.Nothing("No event");

    private sealed class Rig
    {
        public FakeCarCharger Charger { get; } = new();
        public FakeTimeProvider Time { get; } = new();
        public DeviceSettingsDto Settings { get; } = new() { CarCharger = new CarChargerSettingsDto() };
        public string? Path { get; set; }
        public CarChargerVppPause Sut { get; private set; }

        public Rig(string? path = null)
        {
            Path = path;
            Time.SetSpecificDateTime(At(14, 59));
            Charger.Dispatches.Add((At(12, 30), At(16, 0)));
            Sut = Build();
        }

        public CarChargerVppPause Build()
        {
            IDeviceSettingsPersistenceService settings = Substitute.For<IDeviceSettingsPersistenceService>();
            settings.GetSettingsAsync().Returns(_ => Task.FromResult(Settings));
            Sut = new CarChargerVppPause(Charger, settings, Time, Substitute.For<ILogger<CarChargerVppPause>>(), Path);
            return Sut;
        }

        public async Task<CarPauseOutcome> At_(DateTimeOffset at, VppPlan plan, bool hasEnergy = true, bool carCharging = true, bool boost = false,
            bool plugged = false)
        {
            Time.SetSpecificDateTime(at);
            CarPauseOutcome outcome = await Sut.EvaluateAsync(plan, hasEnergy, carCharging, boost, null, plugged);
            await outcome.Command;
            return outcome;
        }
    }

    // ----- The lock and the unlock -----

    [TestMethod]
    public async Task ItLocksAtTheStartOfTheEvent_AndUnlocksAtTheEnd()
    {
        Rig rig = new();

        CarPauseOutcome start = await rig.At_(At(15, 0, 1), Running());
        start.Step.Kind.ShouldBe(CarPauseKind.Pause);
        start.Note.ShouldBe("the car's charging is paused for the event");
        rig.Charger.LockCommands.ShouldBe([true]);
        rig.Charger.IsLocked.ShouldBe(true);
        rig.Charger.Commands.ShouldBeEmpty("the charging switch is never touched");
        rig.Sut.Record.ShouldNotBeNull();
        rig.Sut.Record!.Via.ShouldBe(CarPauseVia.Lock);

        // Through the event: nothing more is sent.
        (await rig.At_(At(15, 30), Running())).Step.Kind.ShouldBe(CarPauseKind.Nothing);
        rig.Charger.LockCommands.ShouldBe([true]);

        // After it: unlocked.
        CarPauseOutcome end = await rig.At_(At(16, 0, 1), NoEvent());
        end.Step.Kind.ShouldBe(CarPauseKind.Resume);
        rig.Charger.LockCommands.ShouldBe([true, false]);
        rig.Charger.IsLocked.ShouldBe(false);

        // Once it reads unlocked, the record is forgotten.
        (await rig.At_(At(16, 1), NoEvent())).Step.Kind.ShouldBe(CarPauseKind.Release);
        rig.Sut.Record.ShouldBeNull();
        rig.Charger.LockCommands.Count.ShouldBe(2);
        rig.Charger.Commands.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task TheChargerIsUnlocked_WhateverTheDispatches_BecauseUnlockingStartsNothing()
    {
        // The switch-off pause was left off between dispatches (a blind "on" would start a charge at the day rate that nothing stops). A
        // lock is different: unlocking starts no charge, Octopus and the charge mode decide that, so the dispatch plays no part.
        Rig rig = new();
        rig.Charger.Dispatches.Clear();
        await rig.At_(At(15, 0, 1), Running());

        (await rig.At_(At(16, 0, 1), NoEvent())).Step.Kind.ShouldBe(CarPauseKind.Resume);

        rig.Charger.LockCommands.ShouldBe([true, false]);
        rig.Charger.Commands.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task AnEventThatIsCancelledMidway_UnlocksAtOnce()
    {
        Rig rig = new();
        await rig.At_(At(15, 0, 1), Running());

        CarPauseOutcome cancelled = await rig.At_(At(15, 20), NoEvent());

        cancelled.Step.Kind.ShouldBe(CarPauseKind.Resume);
        rig.Charger.IsLocked.ShouldBe(false);
    }

    // ----- When it does nothing -----

    [TestMethod]
    public async Task ItDoesNotLock_WhenTheCarIsNeitherPluggedInNorCharging()
    {
        Rig rig = new();

        (await rig.At_(At(15, 0, 1), Running(), carCharging: false, plugged: false)).Step.Kind.ShouldBe(CarPauseKind.Nothing);

        rig.Charger.LockCommands.ShouldBeEmpty();
        rig.Sut.Record.ShouldBeNull();
    }

    [TestMethod]
    public async Task ItLocksAPluggedInCar_WhateverTheChargingSwitchReads_EvenWhenItIsNotCharging()
    {
        // 2026-12-15: since the dispatch ended the charging switch has been off with the car plugged in on Super Eco, and the Hypervolt turns it
        // on by itself when it sees an export (gotcha 59). So the lock does not wait for the switch to read on, or for a dispatch, or for current.
        Rig rig = new();
        rig.Charger.IsSwitchOn = false;
        rig.Charger.Dispatches.Clear();

        (await rig.At_(At(15, 0, 1), Running(), carCharging: false, plugged: true)).Step.Kind.ShouldBe(CarPauseKind.Pause);

        rig.Charger.LockCommands.ShouldBe([true]);
        rig.Charger.Commands.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task ItLocksACarThatIsDrawingCurrent_EvenIfThePlugSensorIsUnreadable()
    {
        Rig rig = new();

        (await rig.At_(At(15, 0, 1), Running(), carCharging: true, plugged: false)).Step.Kind.ShouldBe(CarPauseKind.Pause);
    }

    [TestMethod]
    public async Task ItDoesNotLock_WhenTheChargerIsAlreadyLocked_AndSoNeverUnlocksIt()
    {
        Rig rig = new();
        rig.Charger.IsLocked = true;

        await rig.At_(At(15, 0, 1), Running());
        await rig.At_(At(15, 30), Running());
        await rig.At_(At(16, 0, 1), NoEvent());

        rig.Charger.LockCommands.ShouldBeEmpty();
        rig.Sut.Record.ShouldBeNull();
        rig.Sut.IsPauseConfirmed(At(15, 30)).ShouldBeFalse("a lock someone else put on is not proof that the app has the car out of the export");
    }

    [TestMethod]
    public async Task ItDoesNotUnlockAChargerItDidNotLock_EvenOneSomeoneLockedDuringTheEvent()
    {
        // The battery had nothing to export, so the app did not lock. The owner locks the charger at 15:20 themselves.
        Rig rig = new();
        await rig.At_(At(15, 0, 1), Running(), hasEnergy: false);
        rig.Charger.IsLocked = true;
        await rig.At_(At(15, 20), Running(), hasEnergy: false);

        (await rig.At_(At(16, 0, 1), NoEvent())).Step.Kind.ShouldBe(CarPauseKind.Nothing);

        rig.Charger.LockCommands.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task ItDoesNotLock_WhenTheBatteryHasNothingAboveItsFloorToExport()
    {
        Rig rig = new();

        (await rig.At_(At(15, 0, 1), Running(), hasEnergy: false)).Step.Kind.ShouldBe(CarPauseKind.Nothing);

        rig.Charger.LockCommands.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task AHouseWithNoChargerLock_DoesNothing_AndTheSettingSaysSo()
    {
        Rig rig = new();
        rig.Charger.LockEntityId = null;
        rig.Charger.IsLocked = null;

        (await rig.At_(At(15, 0, 1), Running())).Step.Kind.ShouldBe(CarPauseKind.Nothing);
        (await rig.Sut.IsActiveAsync()).ShouldBeFalse();
        rig.Charger.LockCommands.ShouldBeEmpty();
        rig.Charger.Commands.ShouldBeEmpty("a charging switch alone is not enough to pause the car");
    }

    [TestMethod]
    public async Task AChargerWhoseLockCannotBeRead_IsNotLockedBlind()
    {
        Rig rig = new();
        rig.Charger.IsLocked = null;

        (await rig.At_(At(15, 0, 1), Running())).Step.Kind.ShouldBe(CarPauseKind.Nothing);

        rig.Charger.LockCommands.ShouldBeEmpty();
    }

    // ----- Boosts and the setting -----

    [TestMethod]
    public async Task ABoostThatStopsTheExport_MeansNoLock()
    {
        Rig rig = new();

        (await rig.At_(At(15, 0, 1), Running(), boost: true)).Step.Kind.ShouldBe(CarPauseKind.Nothing);

        rig.Charger.LockCommands.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task ABoostThatStartsDuringTheLock_UnlocksTheCharger()
    {
        Rig rig = new();
        await rig.At_(At(15, 0, 1), Running());

        CarPauseOutcome boosted = await rig.At_(At(15, 10), Running(), boost: true);

        boosted.Step.Kind.ShouldBe(CarPauseKind.Resume);
        boosted.Step.Reason.ShouldContain("a battery boost stops the event exporting");
        rig.Charger.LockCommands.ShouldBe([true, false]);
    }

    [TestMethod]
    public async Task SwitchingTheSettingOff_DisablesIt()
    {
        Rig rig = new();
        rig.Settings.CarCharger!.PauseForVpp = false;

        (await rig.At_(At(15, 0, 1), Running())).Step.Kind.ShouldBe(CarPauseKind.Nothing);
        (await rig.Sut.IsActiveAsync()).ShouldBeFalse();
        rig.Charger.LockCommands.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task SwitchingTheSettingOffDuringTheLock_UnlocksTheCharger()
    {
        Rig rig = new();
        await rig.At_(At(15, 0, 1), Running());

        rig.Settings.CarCharger!.PauseForVpp = false;
        CarPauseOutcome off = await rig.At_(At(15, 10), Running());

        off.Step.Kind.ShouldBe(CarPauseKind.Resume);
        rig.Charger.IsLocked.ShouldBe(false);
    }

    [TestMethod]
    public async Task TheSettingDefaultsToOn()
    {
        Rig rig = new();
        rig.Settings.CarCharger = null;

        (await rig.Sut.IsActiveAsync()).ShouldBeTrue();
        (await rig.At_(At(15, 0, 1), Running())).Step.Kind.ShouldBe(CarPauseKind.Pause);
    }

    // ----- When the charger is unlocked during the event -----

    [TestMethod]
    public async Task IfTheChargerIsUnlocked_ItIsLockedOnceMore_ThenLeftAlone()
    {
        Rig rig = new();
        await rig.At_(At(15, 0, 1), Running());

        // A person, in the Hypervolt app, unlocks it at 15:10.
        rig.Charger.IsLocked = false;
        (await rig.At_(At(15, 10), Running())).Step.Kind.ShouldBe(CarPauseKind.Reassert);
        rig.Charger.LockCommands.ShouldBe([true, true]);
        rig.Charger.IsLocked.ShouldBe(true);

        // And again at 15:20: the app does not fight.
        rig.Charger.IsLocked = false;
        (await rig.At_(At(15, 20), Running())).Step.Kind.ShouldBe(CarPauseKind.GiveUp);
        (await rig.At_(At(15, 30), Running())).Step.Kind.ShouldBe(CarPauseKind.Nothing);
        rig.Charger.LockCommands.ShouldBe([true, true]);
        rig.Sut.Record!.GaveUp.ShouldBeTrue();
        rig.Sut.IsPauseConfirmed(At(15, 30)).ShouldBeFalse("the app has given up on the lock, so it is not known to be held");

        // At the end it is already unlocked, so nothing is sent and the record goes.
        (await rig.At_(At(16, 0, 1), NoEvent())).Step.Kind.ShouldBe(CarPauseKind.Release);
        rig.Charger.LockCommands.ShouldBe([true, true]);
        rig.Sut.Record.ShouldBeNull();
    }

    [TestMethod]
    public async Task AChargerTheAppGaveUpOn_IsNotUnlockedAtTheEnd_EvenIfSomeoneLockedItAgain()
    {
        Rig rig = new();
        await rig.At_(At(15, 0, 1), Running());
        rig.Charger.IsLocked = false;
        await rig.At_(At(15, 10), Running());
        rig.Charger.IsLocked = false;
        await rig.At_(At(15, 20), Running());
        rig.Charger.IsLocked = true;

        (await rig.At_(At(16, 0, 1), NoEvent())).Step.Kind.ShouldBe(CarPauseKind.Release);

        rig.Charger.LockCommands.ShouldBe([true, true]);
    }

    [TestMethod]
    public async Task ACommandThatHasNotSettledYet_IsNotJudged()
    {
        Rig rig = new();
        rig.Charger.Obey = false;
        await rig.At_(At(15, 0, 1), Running());

        // 10 s on, the lock still reads off: the cloud may simply be slow.
        CarPauseOutcome early = await rig.At_(At(15, 0, 11), Running());

        early.Step.Kind.ShouldBe(CarPauseKind.Nothing);
        early.CheckAgainIn.ShouldNotBeNull();
        rig.Charger.LockCommands.ShouldBe([true]);

        // Past the settling time it did not take: one more try.
        (await rig.At_(At(15, 0, 40), Running())).Step.Kind.ShouldBe(CarPauseKind.Reassert);
    }

    [TestMethod]
    public async Task ACommandHomeAssistantRefuses_LeavesNothingLocked_AndIsNotRepeatedEveryPass()
    {
        Rig rig = new();
        rig.Charger.Accept = false;

        await rig.At_(At(15, 0, 1), Running());

        rig.Sut.Record.ShouldBeNull();
        rig.Charger.LockCommands.ShouldBe([true]);

        // Not again within the settling time, so a refusing integration is not hammered.
        await rig.At_(At(15, 0, 10), Running());
        rig.Charger.LockCommands.ShouldBe([true]);

        // Later it tries again.
        rig.Charger.Accept = true;
        (await rig.At_(At(15, 2), Running())).Step.Kind.ShouldBe(CarPauseKind.Pause);
    }

    [TestMethod]
    public async Task AnUnlockThatDoesNotTake_IsRetriedAFewTimes_ThenLeftToThePerson()
    {
        Rig rig = new();
        await rig.At_(At(15, 0, 1), Running());
        rig.Charger.Obey = false;

        DateTimeOffset t = At(16, 0, 1);
        for (int i = 0; i < 3; i++)
        {
            (await rig.At_(t, NoEvent())).Step.Kind.ShouldBe(CarPauseKind.Resume);
            t = t.AddMinutes(1);
        }

        CarPauseOutcome last = await rig.At_(t, NoEvent());
        last.Step.Kind.ShouldBe(CarPauseKind.Release);
        last.Step.Reason.ShouldContain("needs unlocking by hand");
        rig.Charger.LockCommands.Count(c => !c).ShouldBe(3);
        rig.Sut.Record.ShouldBeNull();
    }

    [TestMethod]
    public async Task AChargerThatCannotBeRead_IsNeverSentAnythingBlind_AndIsNotForgottenWhileItMayStillBeLocked()
    {
        Rig rig = new();
        await rig.At_(At(15, 0, 1), Running());
        rig.Charger.IsLocked = null;

        (await rig.At_(At(16, 0, 1), NoEvent())).Step.Kind.ShouldBe(CarPauseKind.Nothing);
        rig.Charger.LockCommands.ShouldBe([true]);
        rig.Sut.Record.ShouldNotBeNull();

        // Long after: a locked charger stops the owner charging at all, so the record is kept (unlike a switched-off charger, which is let go).
        CarPauseOutcome later = await rig.At_(At(17, 0), NoEvent());
        later.Step.Kind.ShouldBe(CarPauseKind.Nothing);
        later.Step.Reason.ShouldContain("may still be locked");
        rig.Sut.Record.ShouldNotBeNull();

        // As soon as it can be read, it is unlocked.
        rig.Charger.IsLocked = true;
        (await rig.At_(At(17, 1), NoEvent())).Step.Kind.ShouldBe(CarPauseKind.Resume);
        rig.Charger.LockCommands.ShouldBe([true, false]);
    }

    // ----- Surviving a restart -----

    [TestMethod]
    public async Task TheLockSurvivesARestart_AndIsLiftedAfterTheEvent()
    {
        string path = Path.Combine(Path.GetTempPath(), $"car-pause-{Guid.NewGuid():N}.json");
        try
        {
            Rig rig = new(path);
            await rig.At_(At(15, 0, 1), Running());
            File.Exists(path).ShouldBeTrue();

            // The app restarts after the event: a new service reads what the old one recorded.
            rig.Build();
            rig.Sut.Record.ShouldNotBeNull();
            rig.Sut.Record!.EntityId.ShouldBe("switch.fake_lock");
            rig.Sut.Record.Via.ShouldBe(CarPauseVia.Lock);

            CarPauseOutcome after = await rig.At_(At(16, 5), NoEvent());

            after.Step.Kind.ShouldBe(CarPauseKind.Resume);
            rig.Charger.LockCommands.ShouldBe([true, false]);
            (await rig.At_(At(16, 6), NoEvent())).Step.Kind.ShouldBe(CarPauseKind.Release);
            File.Exists(path).ShouldBeFalse();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task ARestartMidEvent_KeepsTheChargerLocked_AndDoesNotLockItTwice()
    {
        string path = Path.Combine(Path.GetTempPath(), $"car-pause-{Guid.NewGuid():N}.json");
        try
        {
            Rig rig = new(path);
            await rig.At_(At(15, 0, 1), Running());
            rig.Build();

            (await rig.At_(At(15, 30), Running())).Step.Kind.ShouldBe(CarPauseKind.Nothing);
            rig.Charger.LockCommands.ShouldBe([true]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task ATrulyOldRecord_WithNoEventAnyMore_IsStillLifted()
    {
        // The app was off over the whole event and comes back long after: the record says what to do.
        string path = Path.Combine(Path.GetTempPath(), $"car-pause-{Guid.NewGuid():N}.json");
        try
        {
            Rig rig = new(path);
            await rig.At_(At(15, 0, 1), Running());
            rig.Build();

            (await rig.At_(At(19, 0), NoEvent())).Step.Kind.ShouldBe(CarPauseKind.Resume);
            rig.Charger.LockCommands.ShouldBe([true, false]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ----- A record made before the lock: the charging switch was turned off -----

    /// <summary>What an app of 2026-12-03 to 12-15 wrote: no "via", so it reads as the charging switch.</summary>
    private static string OldRecordJson(bool inDispatch) => $$"""
        {
          "Source": 0,
          "EventStart": "{{At(15, 0):O}}",
          "EventEnd": "{{At(16, 0):O}}",
          "EntityId": "switch.fake_charging",
          "PausedAt": "{{At(15, 0):O}}",
          "LastCommandAt": "{{At(15, 0):O}}",
          "InDispatch": {{(inDispatch ? "true" : "false")}},
          "Reasserts": 0,
          "GaveUp": false,
          "ResumeAttempts": 0
        }
        """;

    private static async Task<(Rig Rig, string Path)> RigWithAnOldRecordAsync(bool inDispatch, bool switchOn)
    {
        string path = Path.Combine(Path.GetTempPath(), $"car-pause-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(path, OldRecordJson(inDispatch));
        Rig rig = new(path);
        rig.Charger.IsSwitchOn = switchOn;
        return (rig, path);
    }

    [TestMethod]
    public async Task AnOldRecord_ReadsAsTheChargingSwitch_AndIsPutBackTheOldWay_Once()
    {
        (Rig rig, string path) = await RigWithAnOldRecordAsync(inDispatch: false, switchOn: false);
        try
        {
            rig.Sut.Record!.Via.ShouldBe(CarPauseVia.ChargingSwitch);

            // Still inside the event: left as it was. No lock is sent, and nothing is re-asserted.
            (await rig.At_(At(15, 30), Running())).Step.Kind.ShouldBe(CarPauseKind.Nothing);
            rig.Charger.Commands.ShouldBeEmpty();
            rig.Charger.LockCommands.ShouldBeEmpty();
            rig.Sut.IsPauseConfirmed(At(15, 30)).ShouldBeFalse("a switched-off charger is not a lock: Super Eco turns itself back on");

            // After it: the charging switch goes back on, and only that.
            (await rig.At_(At(16, 0, 1), NoEvent())).Step.Kind.ShouldBe(CarPauseKind.Resume);
            rig.Charger.Commands.ShouldBe([true]);
            rig.Charger.LockCommands.ShouldBeEmpty();
            (await rig.At_(At(16, 1), NoEvent())).Step.Kind.ShouldBe(CarPauseKind.Release);
            rig.Sut.Record.ShouldBeNull();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task AnOldRecord_ThatPausedAnOctopusCharge_IsLeftOffBetweenDispatches()
    {
        (Rig rig, string path) = await RigWithAnOldRecordAsync(inDispatch: true, switchOn: false);
        try
        {
            rig.Charger.Dispatches.Clear();

            CarPauseOutcome end = await rig.At_(At(16, 0, 1), NoEvent());

            end.Step.Kind.ShouldBe(CarPauseKind.Release);
            end.Step.Reason.ShouldContain("leaving the car charger off");
            rig.Charger.Commands.ShouldBeEmpty();
            rig.Sut.Record.ShouldBeNull();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task AnOldRecord_IsLiftedBeforeTheNextEventIsLocked()
    {
        (Rig rig, string path) = await RigWithAnOldRecordAsync(inDispatch: false, switchOn: false);
        try
        {
            // A second event straight after: the old record is lifted first (the charging switch goes back on), then the next pass may lock.
            VppEvent next = new(At(16, 0), At(17, 0), VppEventDirection.Export, false);
            (await rig.At_(At(16, 0, 1), Running(next))).Step.Kind.ShouldBe(CarPauseKind.Resume);
            rig.Charger.Commands.ShouldBe([true]);
            (await rig.At_(At(16, 0, 40), Running(next))).Step.Kind.ShouldBe(CarPauseKind.Release);
            (await rig.At_(At(16, 0, 50), Running(next))).Step.Kind.ShouldBe(CarPauseKind.Pause);
            rig.Charger.LockCommands.ShouldBe([true]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ----- The plan and the projection -----

    private static readonly IReadOnlyDictionary<DateOnly, double?[]> NoPast = new Dictionary<DateOnly, double?[]>();
    private static readonly IReadOnlyDictionary<DateTime, double> NoHours = new Dictionary<DateTime, double>();

    private static AutoPlanRequest Request(bool pause) =>
        new(At(12, 0), 100, AutoAction.SelfUse, 20, [new PricePoint(At(0, 0), 35.6, 12), new PricePoint(At(12, 30), 7.6, 12), new PricePoint(At(16, 0), 35.6, 12)],
            [Event], _ => new SlotRule.Free(), true, 20.4, 3680, 5, 8, null, pause);

    [TestMethod]
    public void WithThePauseOn_AnEventUnderADispatchIsPlannedCarFree_AndExports()
    {
        List<(DateTimeOffset Start, DateTimeOffset End)> dispatches = [(At(12, 30), At(16, 0))];
        AutoBattery battery = new(20.4, 4.08, 5, 8, 3.68);

        (List<AutoSlot> paused, _) = AutoPlanService.BuildSlotsWithCar(Request(pause: true), TimeZoneInfo.Utc, 1, NoPast, NoPast, NoHours, NoHours, dispatches, null);
        (List<AutoSlot> unpaused, _) = AutoPlanService.BuildSlotsWithCar(Request(pause: false), TimeZoneInfo.Utc, 1, NoPast, NoPast, NoHours, NoHours, dispatches, null);

        List<AutoSlot> eventSlots = paused.Where(s => s.IsVppExport).ToList();
        eventSlots.Count.ShouldBe(2);
        eventSlots.ShouldAllBe(s => !s.CarCharging && s.CarPaused);
        eventSlots.ShouldAllBe(s => s.ImportPence == 7.6);
        // Before the event the car still charges, and without the pause the event slots are car slots as before.
        paused.Where(s => s.Start >= At(12, 30) && s.Start < At(15, 0)).ShouldAllBe(s => s.CarCharging && !s.CarPaused);
        unpaused.Where(s => s.IsVppExport).ShouldAllBe(s => s.CarCharging && !s.CarPaused);

        AutoPlan withPause = AutoPlanner.Plan(paused, battery, 20.4);
        AutoPlan without = AutoPlanner.Plan(unpaused, battery, 20.4);

        int first = paused.FindIndex(s => s.IsVppExport);
        withPause.Slots[first].Action.ShouldBe(AutoAction.Export);
        withPause.Slots[first].ExportKwh.ShouldBeGreaterThan(1.5);
        withPause.Slots[first].Reason.ShouldContain("the car's charging paused");
        withPause.Slots.Where((_, i) => paused[i].IsVppExport).Sum(s => s.ExportKwh).ShouldBeGreaterThan(3.2);
        without.Slots[first].Action.ShouldBe(AutoAction.Hold);
        without.Slots[first].Reason.ShouldStartWith("VPP export event, but the car is charging");
    }
}
