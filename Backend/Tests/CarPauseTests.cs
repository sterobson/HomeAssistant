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

/// <summary>A car charger switch that remembers what it was told, and can refuse or ignore commands.</summary>
internal sealed class FakeCarCharger : ICarChargerControl
{
    public string? SwitchEntityId { get; set; } = "switch.fake_charging";

    public bool? IsSwitchOn { get; set; } = true;

    /// <summary>Home Assistant reports success. False: it answered with an error.</summary>
    public bool Accept { get; set; } = true;

    /// <summary>The charger really changes when told. False: HA says yes and nothing happens (a command lost on the way to the cloud).</summary>
    public bool Obey { get; set; } = true;

    public List<bool> Commands { get; } = [];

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

    public IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> PlannedDispatches() => Dispatches;
}

/// <summary>
/// Pausing the car's charging for a VPP export event (owner, 2026-12-03): on 2026-12-03 an Octopus dispatch (12:30-16:00) covered a whole
/// 15:00-16:00 event and the car took most of the inverter's output, so about 50p reached the grid instead of about £4.10.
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

        public async Task<CarPauseOutcome> At_(DateTimeOffset at, VppPlan plan, bool hasEnergy = true, bool carCharging = true, bool boost = false)
        {
            Time.SetSpecificDateTime(at);
            CarPauseOutcome outcome = await Sut.EvaluateAsync(plan, hasEnergy, carCharging, boost);
            await outcome.Command;
            return outcome;
        }
    }

    // ----- The pause and the resume -----

    [TestMethod]
    public async Task ItPausesAtTheStartOfTheEvent_AndPutsTheChargerBackAtTheEnd_WhenADispatchIsStillOn()
    {
        Rig rig = new();
        rig.Charger.Dispatches.Clear();
        rig.Charger.Dispatches.Add((At(12, 30), At(17, 0)));

        CarPauseOutcome start = await rig.At_(At(15, 0, 1), Running());
        start.Step.Kind.ShouldBe(CarPauseKind.Pause);
        start.Note.ShouldBe("the car's charging is paused for the event");
        rig.Charger.Commands.ShouldBe([false]);
        rig.Charger.IsSwitchOn.ShouldBe(false);
        rig.Sut.Record.ShouldNotBeNull();

        // Through the event: nothing more is sent.
        (await rig.At_(At(15, 30), Running())).Step.Kind.ShouldBe(CarPauseKind.Nothing);
        rig.Charger.Commands.ShouldBe([false]);

        // After it, with Octopus's dispatch still running until 17:00: the charger goes back on.
        CarPauseOutcome end = await rig.At_(At(16, 0, 1), NoEvent());
        end.Step.Kind.ShouldBe(CarPauseKind.Resume);
        rig.Charger.Commands.ShouldBe([false, true]);
        rig.Charger.IsSwitchOn.ShouldBe(true);

        // Once it reads on, the record is forgotten.
        (await rig.At_(At(16, 1), NoEvent())).Step.Kind.ShouldBe(CarPauseKind.Release);
        rig.Sut.Record.ShouldBeNull();
        rig.Charger.Commands.Count.ShouldBe(2);
    }

    [TestMethod]
    public async Task WhenTheDispatchIsOverByTheEndOfTheEvent_TheChargerIsLeftOff_AsTheHypervoltLeavesItBetweenDispatches()
    {
        // Today's shape: the dispatch and the event both end at 16:00. The Hypervolt switches itself off at the end of a dispatch and on at the
        // start of the next (checked on its history, 2026-12-03), so a blind "on" would start a charge at the day rate that nothing stops.
        Rig rig = new();
        await rig.At_(At(15, 0, 1), Running());
        rig.Charger.Commands.ShouldBe([false]);

        CarPauseOutcome end = await rig.At_(At(16, 0, 1), NoEvent());

        end.Step.Kind.ShouldBe(CarPauseKind.Release);
        end.Step.Reason.ShouldContain("leaving the car charger off");
        rig.Charger.Commands.ShouldBe([false]);
        rig.Sut.Record.ShouldBeNull();
    }

    [TestMethod]
    public async Task ACharge_ThatWasNotOctopus_IsPutBack_WhateverTheDispatches()
    {
        // The owner started it in the Hypervolt app: no dispatch covered it when it was paused, so it goes back on afterwards.
        Rig rig = new();
        rig.Charger.Dispatches.Clear();

        await rig.At_(At(15, 0, 1), Running());
        rig.Charger.Commands.ShouldBe([false]);

        (await rig.At_(At(16, 0, 1), NoEvent())).Step.Kind.ShouldBe(CarPauseKind.Resume);
        rig.Charger.Commands.ShouldBe([false, true]);
    }

    [TestMethod]
    public async Task AnEventThatIsCancelledMidway_PutsTheChargerBackAtOnce_WhileADispatchIsOn()
    {
        Rig rig = new();
        await rig.At_(At(15, 0, 1), Running());

        CarPauseOutcome cancelled = await rig.At_(At(15, 20), NoEvent());

        cancelled.Step.Kind.ShouldBe(CarPauseKind.Resume);
        rig.Charger.IsSwitchOn.ShouldBe(true);
    }

    // ----- When it does nothing -----

    [TestMethod]
    public async Task ItDoesNotPause_WhenTheCarIsNotCharging_AndNoDispatchCoversTheEvent()
    {
        Rig rig = new();
        rig.Charger.Dispatches.Clear();

        (await rig.At_(At(15, 0, 1), Running(), carCharging: false)).Step.Kind.ShouldBe(CarPauseKind.Nothing);

        rig.Charger.Commands.ShouldBeEmpty();
        rig.Sut.Record.ShouldBeNull();
    }

    [TestMethod]
    public async Task ItPauses_ForADispatchThatCoversTheEvent_EvenBeforeTheCarDrawsAnything()
    {
        Rig rig = new();

        (await rig.At_(At(15, 0, 1), Running(), carCharging: false)).Step.Kind.ShouldBe(CarPauseKind.Pause);
    }

    [TestMethod]
    public async Task ItDoesNotPause_WhenTheChargerIsAlreadyOff_AndSoNeverPutsItBack()
    {
        Rig rig = new();
        rig.Charger.IsSwitchOn = false;

        await rig.At_(At(15, 0, 1), Running());
        await rig.At_(At(15, 30), Running());
        await rig.At_(At(16, 0, 1), NoEvent());

        rig.Charger.Commands.ShouldBeEmpty();
        rig.Sut.Record.ShouldBeNull();
    }

    [TestMethod]
    public async Task ItDoesNotResumeAChargerItDidNotPause_EvenOneSomeoneSwitchedOffDuringTheEvent()
    {
        // The battery had nothing to export, so the app did not pause. The owner switches the charger off at 15:20 themselves.
        Rig rig = new();
        await rig.At_(At(15, 0, 1), Running(), hasEnergy: false);
        rig.Charger.IsSwitchOn = false;
        await rig.At_(At(15, 20), Running(), hasEnergy: false);
        rig.Charger.Dispatches.Clear();
        rig.Charger.Dispatches.Add((At(12, 30), At(17, 0)));

        (await rig.At_(At(16, 0, 1), NoEvent())).Step.Kind.ShouldBe(CarPauseKind.Nothing);

        rig.Charger.Commands.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task ItDoesNotPause_WhenTheBatteryHasNothingAboveItsFloorToExport()
    {
        Rig rig = new();

        (await rig.At_(At(15, 0, 1), Running(), hasEnergy: false)).Step.Kind.ShouldBe(CarPauseKind.Nothing);

        rig.Charger.Commands.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task AHouseWithNoChargerSwitch_DoesNothing_AndTheSettingSaysSo()
    {
        Rig rig = new();
        rig.Charger.SwitchEntityId = null;
        rig.Charger.IsSwitchOn = null;

        (await rig.At_(At(15, 0, 1), Running())).Step.Kind.ShouldBe(CarPauseKind.Nothing);
        (await rig.Sut.IsActiveAsync()).ShouldBeFalse();
        rig.Charger.Commands.ShouldBeEmpty();
    }

    // ----- Boosts and the setting -----

    [TestMethod]
    public async Task ABoostThatStopsTheExport_MeansNoPause()
    {
        Rig rig = new();

        (await rig.At_(At(15, 0, 1), Running(), boost: true)).Step.Kind.ShouldBe(CarPauseKind.Nothing);

        rig.Charger.Commands.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task ABoostThatStartsDuringThePause_PutsTheChargerBack()
    {
        Rig rig = new();
        await rig.At_(At(15, 0, 1), Running());

        CarPauseOutcome boosted = await rig.At_(At(15, 10), Running(), boost: true);

        boosted.Step.Kind.ShouldBe(CarPauseKind.Resume);
        boosted.Step.Reason.ShouldContain("a battery boost stops the event exporting");
        rig.Charger.Commands.ShouldBe([false, true]);
    }

    [TestMethod]
    public async Task SwitchingTheSettingOff_DisablesIt()
    {
        Rig rig = new();
        rig.Settings.CarCharger!.PauseForVpp = false;

        (await rig.At_(At(15, 0, 1), Running())).Step.Kind.ShouldBe(CarPauseKind.Nothing);
        (await rig.Sut.IsActiveAsync()).ShouldBeFalse();
        rig.Charger.Commands.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task SwitchingTheSettingOffDuringAPause_PutsTheChargerBack()
    {
        Rig rig = new();
        await rig.At_(At(15, 0, 1), Running());

        rig.Settings.CarCharger!.PauseForVpp = false;
        CarPauseOutcome off = await rig.At_(At(15, 10), Running());

        off.Step.Kind.ShouldBe(CarPauseKind.Resume);
        rig.Charger.IsSwitchOn.ShouldBe(true);
    }

    [TestMethod]
    public async Task TheSettingDefaultsToOn()
    {
        Rig rig = new();
        rig.Settings.CarCharger = null;

        (await rig.Sut.IsActiveAsync()).ShouldBeTrue();
        (await rig.At_(At(15, 0, 1), Running())).Step.Kind.ShouldBe(CarPauseKind.Pause);
    }

    // ----- When the charger is switched back on during the event -----

    [TestMethod]
    public async Task IfTheChargerIsSwitchedBackOn_ItIsPausedOnceMore_ThenLeftAlone()
    {
        Rig rig = new();
        await rig.At_(At(15, 0, 1), Running());

        // Octopus's smart control (or a person) switches it on at 15:10.
        rig.Charger.IsSwitchOn = true;
        (await rig.At_(At(15, 10), Running())).Step.Kind.ShouldBe(CarPauseKind.Reassert);
        rig.Charger.Commands.ShouldBe([false, false]);
        rig.Charger.IsSwitchOn.ShouldBe(false);

        // And again at 15:20: the app cannot tell which it is, so it does not fight.
        rig.Charger.IsSwitchOn = true;
        (await rig.At_(At(15, 20), Running())).Step.Kind.ShouldBe(CarPauseKind.GiveUp);
        (await rig.At_(At(15, 30), Running())).Step.Kind.ShouldBe(CarPauseKind.Nothing);
        rig.Charger.Commands.ShouldBe([false, false]);
        rig.Sut.Record!.GaveUp.ShouldBeTrue();

        // At the end it is already on, so nothing is sent and the record goes.
        (await rig.At_(At(16, 0, 1), NoEvent())).Step.Kind.ShouldBe(CarPauseKind.Release);
        rig.Charger.Commands.ShouldBe([false, false]);
        rig.Sut.Record.ShouldBeNull();
    }

    [TestMethod]
    public async Task ACommandThatHasNotSettledYet_IsNotJudged()
    {
        Rig rig = new();
        rig.Charger.Obey = false;
        await rig.At_(At(15, 0, 1), Running());

        // 10 s on, the switch still reads on: the cloud may simply be slow.
        CarPauseOutcome early = await rig.At_(At(15, 0, 11), Running());

        early.Step.Kind.ShouldBe(CarPauseKind.Nothing);
        early.CheckAgainIn.ShouldNotBeNull();
        rig.Charger.Commands.ShouldBe([false]);

        // Past the settling time it did not take: one more try.
        (await rig.At_(At(15, 0, 40), Running())).Step.Kind.ShouldBe(CarPauseKind.Reassert);
    }

    [TestMethod]
    public async Task ACommandHomeAssistantRefuses_LeavesNothingPaused_AndIsNotRepeatedEveryPass()
    {
        Rig rig = new();
        rig.Charger.Accept = false;

        await rig.At_(At(15, 0, 1), Running());

        rig.Sut.Record.ShouldBeNull();
        rig.Charger.Commands.ShouldBe([false]);

        // Not again within the settling time, so a refusing integration is not hammered.
        await rig.At_(At(15, 0, 10), Running());
        rig.Charger.Commands.ShouldBe([false]);

        // Later it tries again.
        rig.Charger.Accept = true;
        (await rig.At_(At(15, 2), Running())).Step.Kind.ShouldBe(CarPauseKind.Pause);
    }

    [TestMethod]
    public async Task APutBackThatDoesNotTake_IsRetriedAFewTimes_ThenLeftToThePerson()
    {
        Rig rig = new();
        rig.Charger.Dispatches.Clear();
        rig.Charger.Dispatches.Add((At(12, 30), At(17, 0)));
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
        last.Step.Reason.ShouldContain("needs switching on by hand");
        rig.Charger.Commands.Count(c => c).ShouldBe(3);
        rig.Sut.Record.ShouldBeNull();
    }

    [TestMethod]
    public async Task AChargerThatCannotBeRead_IsNeverSentAnythingBlind()
    {
        Rig rig = new();
        await rig.At_(At(15, 0, 1), Running());
        rig.Charger.IsSwitchOn = null;

        (await rig.At_(At(16, 0, 1), NoEvent())).Step.Kind.ShouldBe(CarPauseKind.Nothing);
        rig.Charger.Commands.ShouldBe([false]);
        rig.Sut.Record.ShouldNotBeNull();
    }

    // ----- Surviving a restart -----

    [TestMethod]
    public async Task ThePauseSurvivesARestart_AndIsLiftedAfterTheEvent()
    {
        string path = Path.Combine(Path.GetTempPath(), $"car-pause-{Guid.NewGuid():N}.json");
        try
        {
            Rig rig = new(path);
            rig.Charger.Dispatches.Clear();
            rig.Charger.Dispatches.Add((At(12, 30), At(17, 0)));
            await rig.At_(At(15, 0, 1), Running());
            File.Exists(path).ShouldBeTrue();

            // The app restarts after the event: a new service reads what the old one recorded.
            rig.Build();
            rig.Sut.Record.ShouldNotBeNull();
            rig.Sut.Record!.EntityId.ShouldBe("switch.fake_charging");

            CarPauseOutcome after = await rig.At_(At(16, 5), NoEvent());

            after.Step.Kind.ShouldBe(CarPauseKind.Resume);
            rig.Charger.Commands.ShouldBe([false, true]);
            (await rig.At_(At(16, 6), NoEvent())).Step.Kind.ShouldBe(CarPauseKind.Release);
            File.Exists(path).ShouldBeFalse();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task ARestartMidEvent_KeepsTheChargerPaused_AndDoesNotPauseItTwice()
    {
        string path = Path.Combine(Path.GetTempPath(), $"car-pause-{Guid.NewGuid():N}.json");
        try
        {
            Rig rig = new(path);
            await rig.At_(At(15, 0, 1), Running());
            rig.Build();

            (await rig.At_(At(15, 30), Running())).Step.Kind.ShouldBe(CarPauseKind.Nothing);
            rig.Charger.Commands.ShouldBe([false]);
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
            rig.Charger.Dispatches.Clear();
            await rig.At_(At(15, 0, 1), Running());
            rig.Build();

            (await rig.At_(At(19, 0), NoEvent())).Step.Kind.ShouldBe(CarPauseKind.Resume);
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
