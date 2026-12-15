using HomeAssistant.Devices.Batteries;
using HomeAssistant.Services;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Octoplus;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace HomeAssistant.Tests;

/// <summary>
/// The Power Down top-up export and the car pause for a joined session (owner, 2026-12-15). Everything here uses fakes: nothing writes to Home
/// Assistant, the inverter or the charger.
/// </summary>
[TestClass]
public sealed class PowerDownTopUpRulesTests
{
    private static readonly DateTimeOffset Half = PowerDownFixtures.Utc(12, 15, 17);

    private const double Baseline = 0.0139;

    private static TopUpInput Input(DateTimeOffset now, double baseline = Baseline, bool known = true, string? blocker = null, bool other = false, bool covers = true) =>
        new(now, covers, baseline, known, 3680, blocker, other);

    private static LivePowerReading Live(double import, double export) => new(0, 0, import, export);

    /// <summary>One half hour in 5 s steps: the house imports <paramref name="importW"/> outside bursts, and a burst exports at 3680 W.</summary>
    private static (PowerDownTopUpTracker Tracker, List<(int Start, int End)> Bursts, double ExportedKwh, double NetKwh, List<TopUpStep> Steps) Run(
        double importW, double baseline = Baseline, bool known = true, int seconds = 1800)
    {
        PowerDownTopUpTracker tracker = new();
        List<(int Start, int End)> bursts = [];
        List<TopUpStep> steps = [];
        LivePowerReading live = Live(importW, 0);
        double exported = 0;
        int? burstStart = null;
        for (int t = 0; t < seconds; t += 5)
        {
            DateTimeOffset now = Half.AddSeconds(t);
            tracker.Observe(now, live);
            TopUpStep step = tracker.Decide(Input(now, baseline, known));
            steps.Add(step);
            if (step.Export && burstStart == null)
            {
                burstStart = t;
            }
            else if (!step.Export && burstStart != null)
            {
                bursts.Add((burstStart.Value, t));
                burstStart = null;
            }

            live = step.Export ? Live(0, 3680) : Live(importW, 0);
            exported += step.Export ? 3.68 * 5 / 3600 : 0;
        }

        return (tracker, bursts, exported, tracker.NetKwh, steps);
    }

    [TestMethod]
    public void ABurstStartsOnlyOnceNinetySecondsIn_WhenTheNetIsAtTheBaseline()
    {
        (PowerDownTopUpTracker _, List<(int Start, int End)> bursts, double _, double _, List<TopUpStep> steps) = Run(12);

        bursts.ShouldNotBeEmpty();
        bursts[0].Start.ShouldBe(90, "the car pause has to be confirmed and the half hour's start measured first");
        steps.Take(18).ShouldAllBe(s => !s.Export);
    }

    [TestMethod]
    public void TheBurstIsSizedToTheBaselineLessTheMarginAndTheAllowance()
    {
        // 12 W of import outside bursts: the half hour must end at least 0.05 kWh under the baseline, and the burst itself must not run on.
        (PowerDownTopUpTracker _, List<(int Start, int End)> bursts, double exported, double net, List<TopUpStep> _) = Run(12);

        net.ShouldBeLessThanOrEqualTo(Baseline - PowerDownTopUpRules.MarginKwh, "the half hour ends under the baseline by the margin");
        net.ShouldBeGreaterThan(Baseline - PowerDownTopUpRules.MarginKwh - 0.06, "and the burst did not export far more than was needed");
        exported.ShouldBeInRange(0.05, 0.12);
        bursts.ShouldAllBe(b => b.End - b.Start >= 30 && b.End - b.Start <= 180);

        // At the start the burst is wanted to end where baseline - margin - the allowance for the 28 minutes left says.
        double expectedStop = PowerDownTopUpRules.StopAtNetKwh(Baseline, TimeSpan.FromMinutes(28.5), 12);
        expectedStop.ShouldBe(Baseline - 0.05 - (28.5 / 60.0 * 0.05), 1e-9, "the allowance is the time left at 50 W when the house imports less than that");
    }

    [TestMethod]
    public void TheAllowanceIsTheLargerOf50WAndTheImportSeenInSelfUse()
    {
        PowerDownTopUpRules.AllowanceKwh(TimeSpan.FromMinutes(30), 10).ShouldBe(0.025, 1e-9);
        PowerDownTopUpRules.AllowanceKwh(TimeSpan.FromMinutes(30), 200).ShouldBe(0.1, 1e-9);

        // A house importing 200 W in self-use needs a bigger top-up than one importing 12 W (the rest of the half hour will add that much), and still ends under the target.
        (PowerDownTopUpTracker _, List<(int Start, int End)> _, double quietExport, double quietNet, List<TopUpStep> _) = Run(12);
        (PowerDownTopUpTracker _, List<(int Start, int End)> _, double busyExport, double busyNet, List<TopUpStep> _) = Run(200);
        busyExport.ShouldBeGreaterThan(quietExport + 0.05);
        busyNet.ShouldBeLessThanOrEqualTo(Baseline - PowerDownTopUpRules.MarginKwh);
        quietNet.ShouldBeLessThanOrEqualTo(Baseline - PowerDownTopUpRules.MarginKwh);
    }

    [TestMethod]
    public void NoBurstWhenTheNetAlreadyEndsUnderTheBaseline()
    {
        // A house that exports 3 kW in self-use (a solar surplus) is under the baseline's target before the first burst could start.
        PowerDownTopUpTracker tracker = new();
        LivePowerReading exporting = Live(0, 3000);
        TopUpStep last = TopUpStep.Idle;
        for (int t = 0; t < 600; t += 5)
        {
            tracker.Observe(Half.AddSeconds(t), exporting);
            last = tracker.Decide(Input(Half.AddSeconds(t)));
            last.Export.ShouldBeFalse();
        }

        tracker.Bursts.ShouldBe(0);
    }

    [TestMethod]
    public void AnUnknownBaselineIsTakenAsZero_AndTheReasonSaysSo()
    {
        (PowerDownTopUpTracker _, List<(int Start, int End)> bursts, double _, double net, List<TopUpStep> steps) = Run(12, baseline: 0, known: false);

        bursts.ShouldNotBeEmpty();
        net.ShouldBeLessThanOrEqualTo(-PowerDownTopUpRules.MarginKwh);
        steps.First(s => s.Started).Reason.ShouldContain("not known, taken as 0");
    }

    [TestMethod]
    public void TheReasonNamesTheBaselineInWattHours()
    {
        (PowerDownTopUpTracker _, List<(int Start, int End)> _, double _, double _, List<TopUpStep> steps) = Run(12);

        steps.First(s => s.Started).Reason.ShouldMatch(@"^exporting 0\.\d+ kWh so this half hour is below the baseline \(13\.9 Wh\)$");
    }

    [TestMethod]
    public void WhenSomethingElseIsAlreadyExporting_NoBurstStarts_AndOneInProgressEnds()
    {
        PowerDownTopUpTracker tracker = new();
        for (int t = 0; t < 90; t += 5)
        {
            tracker.Observe(Half.AddSeconds(t), Live(12, 0));
            tracker.Decide(Input(Half.AddSeconds(t)));
        }

        DateTimeOffset at = Half.AddSeconds(95);
        tracker.Observe(at, Live(12, 0));
        tracker.Decide(Input(at)).Started.ShouldBeTrue();

        TopUpStep other = tracker.Decide(Input(at.AddSeconds(5), other: true));
        other.Export.ShouldBeFalse();
        other.Ended.ShouldBeTrue("a burst of ours is over once something else exports: the export is not ours");
        other.Reason.ShouldBe("The battery is already exporting");

        PowerDownTopUpTracker fresh = new();
        for (int t = 0; t < 300; t += 5)
        {
            fresh.Observe(Half.AddSeconds(t), Live(12, 0));
            fresh.Decide(Input(Half.AddSeconds(t), other: true)).Export.ShouldBeFalse();
        }

        fresh.Bursts.ShouldBe(0);
    }

    [TestMethod]
    public void ABlockerStopsABurstAndKeepsOneFromStarting()
    {
        PowerDownTopUpTracker tracker = new();
        for (int t = 0; t < 95; t += 5)
        {
            tracker.Observe(Half.AddSeconds(t), Live(12, 0));
            tracker.Decide(Input(Half.AddSeconds(t)));
        }

        tracker.Bursting.ShouldBeTrue();
        TopUpStep blocked = tracker.Decide(Input(Half.AddSeconds(100), blocker: "The car is charging"));
        blocked.Export.ShouldBeFalse();
        blocked.Ended.ShouldBeTrue();
        blocked.Reason.ShouldBe("The car is charging");
    }

    [TestMethod]
    public void ABurstNeverRunsPastThreeMinutes_AndNeverMoreThanThreeInAHalfHour_TwoMinutesApart()
    {
        // The export never reaches the meter (the readings stay at 800 W of import): the burst is stopped at 3 minutes, and it is tried no more than three times.
        PowerDownTopUpTracker tracker = new();
        List<(int Start, int End)> bursts = [];
        int? start = null;
        for (int t = 0; t < 1800; t += 5)
        {
            DateTimeOffset now = Half.AddSeconds(t);
            tracker.Observe(now, Live(800, 0));
            TopUpStep step = tracker.Decide(Input(now));
            if (step.Export && start == null) start = t;
            else if (!step.Export && start != null)
            {
                bursts.Add((start.Value, t));
                start = null;
            }
        }

        bursts.Count.ShouldBeLessThanOrEqualTo(PowerDownTopUpRules.MaxBurstsPerHalfHour);
        bursts.ShouldAllBe(b => b.End - b.Start <= 185);
        for (int i = 1; i < bursts.Count; i++)
        {
            (bursts[i].Start - bursts[i - 1].End).ShouldBeGreaterThanOrEqualTo(120);
        }
    }

    [TestMethod]
    public void AHouseImportingFarMoreThanATopUpCanUndo_GetsNoBurst()
    {
        PowerDownTopUpTracker tracker = new();
        TopUpStep step = TopUpStep.Idle;
        for (int t = 0; t < 120; t += 5)
        {
            tracker.Observe(Half.AddSeconds(t), Live(3000, 0));
            step = tracker.Decide(Input(Half.AddSeconds(t)));
        }

        step.Export.ShouldBeFalse();
        step.Reason.ShouldContain("importing too much");
    }

    [TestMethod]
    public void NoBurstStartsInTheLastMinuteOfAHalfHour()
    {
        PowerDownTopUpTracker tracker = new();
        TopUpStep step = tracker.Decide(Input(Half.AddSeconds(1745)));
        step.Export.ShouldBeFalse();
        tracker.Observe(Half.AddSeconds(1745), Live(12, 0));
        tracker.Decide(Input(Half.AddSeconds(1745))).Export.ShouldBeFalse();
    }

    [TestMethod]
    public void TheNewHalfHourStartsFromNothing()
    {
        (PowerDownTopUpTracker tracker, List<(int Start, int End)> _, double _, double _, List<TopUpStep> _) = Run(12);

        tracker.Observe(Half.AddMinutes(30).AddSeconds(5), Live(12, 0));
        tracker.NetKwh.ShouldBe(0, "a half hour is measured on its own");
        tracker.Bursts.ShouldBe(0);
    }

    [TestMethod]
    public void TheBaselineSensorsAreFoundByPattern_AndImportIsNotMistakenForExport()
    {
        PowerDownBaselineSensors.IsImportSensor("sensor.octopus_energy_electricity_21e5_1234_octoplus_power_down_baseline").ShouldBeTrue();
        PowerDownBaselineSensors.IsExportSensor("sensor.octopus_energy_electricity_21e5_1234_octoplus_power_down_baseline").ShouldBeFalse();
        PowerDownBaselineSensors.IsExportSensor("sensor.octopus_energy_electricity_21e5_1234_export_octoplus_power_down_baseline").ShouldBeTrue();
        PowerDownBaselineSensors.IsImportSensor("sensor.octopus_energy_electricity_21e5_1234_export_octoplus_power_down_baseline").ShouldBeFalse();
        PowerDownBaselineSensors.IsImportSensor("sensor.something_else_octoplus_power_down_baseline").ShouldBeFalse();

        string json = JsonSerializer.Serialize(new
        {
            baselines = new[]
            {
                new { start = "2026-12-15T17:00:00+00:00", end = "2026-12-15T17:30:00+00:00", baseline = 0.0139 },
                new { start = "2026-12-15T17:30:00+00:00", end = "2026-12-15T18:00:00+00:00", baseline = 0.0133 },
            },
        });
        NetDaemon.HassModel.Entities.EntityState state = new() { State = "0", AttributesJson = JsonDocument.Parse(json).RootElement };
        PowerDownBaselineSensors.Find(state, Half).ShouldBe(0.0139);
        PowerDownBaselineSensors.Find(state, Half.AddMinutes(30)).ShouldBe(0.0133);
        PowerDownBaselineSensors.Find(state, Half.AddMinutes(60)).ShouldBeNull("a half hour not listed is unknown, not zero");
        PowerDownBaselineSensors.Find(new NetDaemon.HassModel.Entities.EntityState { State = "unknown" }, Half).ShouldBeNull();
    }
}

/// <summary>The car charger's lock for a joined Power Down: the same record and rules as the VPP pause (owner, 2026-12-15).</summary>
[TestClass]
public sealed class PowerDownCarPauseTests
{
    private static DateTimeOffset At(int hour, int minute, int second = 0) => new(2026, 12, 15, hour, minute, second, TimeSpan.Zero);

    private static readonly CarPauseWindow Session = new(CarPauseSource.PowerDown, At(17, 0), At(18, 0));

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
            Time.SetSpecificDateTime(At(16, 59));
            Sut = Build();
        }

        public CarChargerVppPause Build()
        {
            IDeviceSettingsPersistenceService settings = Substitute.For<IDeviceSettingsPersistenceService>();
            settings.GetSettingsAsync().Returns(_ => Task.FromResult(Settings));
            Sut = new CarChargerVppPause(Charger, settings, Time, Substitute.For<ILogger<CarChargerVppPause>>(), Path);
            return Sut;
        }

        public async Task<CarPauseOutcome> At_(DateTimeOffset at, CarPauseWindow? powerDown, bool plugged = true, bool charging = false, VppPlan? plan = null)
        {
            Time.SetSpecificDateTime(at);
            CarPauseOutcome outcome = await Sut.EvaluateAsync(plan ?? NoEvent(), false, charging, false, powerDown, plugged);
            await outcome.Command;
            return outcome;
        }
    }

    [TestMethod]
    public async Task ASessionLocksAPluggedInCar_WhetherOrNotItIsDrawingCurrent_AndUnlocksAfter()
    {
        Rig rig = new();

        CarPauseOutcome start = await rig.At_(At(17, 0, 1), Session, plugged: true, charging: false);
        start.Step.Kind.ShouldBe(CarPauseKind.Pause);
        start.Note.ShouldBe("the car's charging is paused for the Power Down");
        rig.Charger.LockCommands.ShouldBe([true]);
        rig.Charger.Commands.ShouldBeEmpty("the charging switch is never touched");
        rig.Sut.Record!.Source.ShouldBe(CarPauseSource.PowerDown);
        rig.Sut.Record.Via.ShouldBe(CarPauseVia.Lock);

        (await rig.At_(At(17, 30), Session)).Step.Kind.ShouldBe(CarPauseKind.Nothing);
        rig.Charger.LockCommands.ShouldBe([true]);

        CarPauseOutcome end = await rig.At_(At(18, 0, 1), null);
        end.Step.Kind.ShouldBe(CarPauseKind.Resume);
        end.Step.Reason.ShouldContain("the Power Down is over");
        rig.Charger.LockCommands.ShouldBe([true, false]);
        rig.Charger.IsLocked.ShouldBe(false);

        (await rig.At_(At(18, 1), null)).Step.Kind.ShouldBe(CarPauseKind.Release);
        rig.Sut.Record.ShouldBeNull();
    }

    [TestMethod]
    public async Task ACarThatIsNotPluggedInIsNotLocked_AndNoWindowMeansNothingToDo()
    {
        Rig rig = new();

        (await rig.At_(At(17, 0, 1), Session, plugged: false, charging: false)).Step.Kind.ShouldBe(CarPauseKind.Nothing);
        rig.Charger.LockCommands.ShouldBeEmpty();
        rig.Sut.Record.ShouldBeNull();

        // No joined session (an offered one is never handed to the pause): nothing to read, nothing sent.
        (await rig.At_(At(17, 5), null)).Step.Kind.ShouldBe(CarPauseKind.Nothing);
        rig.Charger.LockCommands.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task AChargerWhoseChargingSwitchIsOff_IsStillLocked()
    {
        // The owner's case on 2026-12-15: charging off between dispatches with the car plugged in on Super Eco, where the Hypervolt turns it on
        // by itself when it sees an export. The lock does not depend on what the charging switch reads.
        Rig rig = new();
        rig.Charger.IsSwitchOn = false;

        (await rig.At_(At(17, 0, 1), Session)).Step.Kind.ShouldBe(CarPauseKind.Pause);

        rig.Charger.LockCommands.ShouldBe([true]);
        rig.Charger.Commands.ShouldBeEmpty();
        rig.Sut.IsPauseConfirmed(At(17, 1)).ShouldBeTrue();
    }

    [TestMethod]
    public async Task AChargerThatIsAlreadyLocked_IsNotTouched_AndNotProof()
    {
        Rig rig = new();
        rig.Charger.IsLocked = true;

        (await rig.At_(At(17, 0, 1), Session)).Step.Kind.ShouldBe(CarPauseKind.Nothing);
        rig.Charger.LockCommands.ShouldBeEmpty();
        rig.Sut.IsPauseConfirmed(At(17, 10)).ShouldBeFalse("only a lock of the app's own counts as proof that nothing is taking an export");
    }

    [TestMethod]
    public async Task TheChargerIsUnlockedAtTheEnd_WhateverTheDispatches()
    {
        // The switch-off pause was left off when the dispatch was over (a blind "on" would start a charge nothing stops). Unlocking starts none.
        Rig rig = new();
        rig.Charger.Dispatches.Add((At(16, 0), At(17, 30)));

        (await rig.At_(At(17, 0, 1), Session, charging: true)).Step.Kind.ShouldBe(CarPauseKind.Pause);
        rig.Sut.Record!.InDispatch.ShouldBeFalse("a lock record never reads the dispatches");

        CarPauseOutcome end = await rig.At_(At(18, 0, 1), null);
        end.Step.Kind.ShouldBe(CarPauseKind.Resume);
        rig.Charger.LockCommands.ShouldBe([true, false]);
    }

    [TestMethod]
    public async Task ASuperEcoChargerSwitchingItsChargingBackOn_DoesNotUndoTheLock_OrTriggerAReassert()
    {
        Rig rig = new();
        await rig.At_(At(17, 0, 1), Session);

        // The Hypervolt turns switch.hypervolt_charging on by itself in Super Eco; the lock is what holds, and nothing is fought.
        rig.Charger.IsSwitchOn = true;
        (await rig.At_(At(17, 5), Session)).Step.Kind.ShouldBe(CarPauseKind.Nothing);

        rig.Charger.LockCommands.ShouldBe([true]);
        rig.Charger.Commands.ShouldBeEmpty();
        rig.Sut.IsPauseConfirmed(At(17, 5)).ShouldBeTrue();
    }

    [TestMethod]
    public async Task UnlockedDuringTheSession_LockedOnceMore_ThenLeftAlone()
    {
        Rig rig = new();
        await rig.At_(At(17, 0, 1), Session);
        rig.Charger.IsLocked = false;

        (await rig.At_(At(17, 5), Session)).Step.Kind.ShouldBe(CarPauseKind.Reassert);
        rig.Charger.LockCommands.ShouldBe([true, true]);

        rig.Charger.IsLocked = false;
        (await rig.At_(At(17, 10), Session)).Step.Kind.ShouldBe(CarPauseKind.GiveUp);
        rig.Charger.LockCommands.ShouldBe([true, true]);
        rig.Sut.IsPauseConfirmed(At(17, 20)).ShouldBeFalse("a charger the app has given up on is not known to be locked");
    }

    [TestMethod]
    public async Task TheRecordSurvivesARestart_AndTheChargerIsStillUnlocked()
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"car-pause-{Guid.NewGuid():N}.json");
        try
        {
            Rig rig = new(path);
            await rig.At_(At(17, 0, 1), Session);
            rig.Sut.Record.ShouldNotBeNull();

            CarChargerVppPause restarted = rig.Build();
            restarted.Record.ShouldNotBeNull();
            restarted.Record!.Source.ShouldBe(CarPauseSource.PowerDown);
            restarted.Record.Via.ShouldBe(CarPauseVia.Lock);

            CarPauseOutcome end = await rig.At_(At(18, 0, 1), null);
            end.Step.Kind.ShouldBe(CarPauseKind.Resume);
            rig.Charger.LockCommands.ShouldBe([true, false]);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [TestMethod]
    public async Task TheSettingOffMeansNoLock_AndOneInForceIsLifted()
    {
        Rig rig = new();
        rig.Settings.CarCharger!.PauseForPowerDown = false;
        (await rig.At_(At(17, 0, 1), Session)).Step.Kind.ShouldBe(CarPauseKind.Nothing);
        rig.Charger.LockCommands.ShouldBeEmpty();

        rig.Settings.CarCharger.PauseForPowerDown = true;
        await rig.At_(At(17, 1), Session);
        rig.Charger.LockCommands.ShouldBe([true]);

        rig.Settings.CarCharger.PauseForPowerDown = false;
        CarPauseOutcome off = await rig.At_(At(17, 5), Session);
        off.Step.Kind.ShouldBe(CarPauseKind.Resume);
        off.Step.Reason.ShouldContain("switched off");
    }

    [TestMethod]
    public async Task TheVppSettingDoesNotSwitchOffTheSessionLock_AndTheReverse()
    {
        Rig rig = new();
        rig.Settings.CarCharger!.PauseForVpp = false;
        (await rig.At_(At(17, 0, 1), Session)).Step.Kind.ShouldBe(CarPauseKind.Pause);

        Rig other = new();
        other.Settings.CarCharger!.PauseForPowerDown = false;
        VppPlan running = new(VppPlanAction.Discharge, 20, 20, 20, new VppEvent(At(15, 0), At(16, 0), VppEventDirection.Export, false), "event");
        other.Time.SetSpecificDateTime(At(15, 0, 1));
        CarPauseOutcome outcome = await other.Sut.EvaluateAsync(running, true, true, false);
        await outcome.Command;
        outcome.Step.Kind.ShouldBe(CarPauseKind.Pause);
        outcome.Note.ShouldBe("the car's charging is paused for the event");
    }

    [TestMethod]
    public async Task ASessionRightAfterAnEvent_KeepsTheChargerLocked_WithoutUnlockingItBetween()
    {
        Rig rig = new();
        VppPlan running = new(VppPlanAction.Discharge, 20, 20, 20, new VppEvent(At(16, 0), At(17, 0), VppEventDirection.Export, false), "event");

        rig.Time.SetSpecificDateTime(At(16, 0, 1));
        CarPauseOutcome start = await rig.Sut.EvaluateAsync(running, true, true, false);
        await start.Command;
        start.Step.Kind.ShouldBe(CarPauseKind.Pause);

        CarPauseOutcome next = await rig.At_(At(17, 0, 1), Session);
        next.Step.Kind.ShouldBe(CarPauseKind.Extend);
        next.Note.ShouldBe("the car's charging is paused for the Power Down");
        rig.Charger.LockCommands.ShouldBe([true], "no unlock between the two");
        rig.Sut.Record!.Source.ShouldBe(CarPauseSource.PowerDown);
        rig.Sut.Record.EventEnd.ShouldBe(At(18, 0));

        (await rig.At_(At(18, 0, 1), null)).Step.Kind.ShouldBe(CarPauseKind.Resume);
    }

    [TestMethod]
    public async Task APauseIsConfirmedOnlyWhenTheLockReadsOn_ThirtySecondsAfterTheCommand_AndOnlyWhileTheWindowRuns()
    {
        Rig rig = new();
        await rig.At_(At(17, 0, 1), Session);

        rig.Sut.IsPauseConfirmed(At(17, 0, 10)).ShouldBeFalse("the command is 9 seconds old");
        rig.Sut.IsPauseConfirmed(At(17, 0, 31)).ShouldBeTrue();
        rig.Sut.IsPauseConfirmed(At(18, 0, 0)).ShouldBeFalse("the window is over");

        rig.Charger.IsLocked = false;
        rig.Sut.IsPauseConfirmed(At(17, 1)).ShouldBeFalse("the lock reads off again");
        rig.Charger.IsLocked = null;
        rig.Sut.IsPauseConfirmed(At(17, 1)).ShouldBeFalse("unreadable (or a quiet charger) is not proof");
    }

    [TestMethod]
    public async Task ALockThatNeverTakes_IsNeverConfirmed()
    {
        Rig rig = new();
        rig.Charger.Obey = false;
        await rig.At_(At(17, 0, 1), Session);

        rig.Sut.IsPauseConfirmed(At(17, 5)).ShouldBeFalse("Home Assistant said yes and the lock still reads off");
    }
}

/// <summary>The controller's top-up export over a joined session, against the real controller with fakes.</summary>
[TestClass]
public sealed class PowerDownTopUpControlTests
{
    private static readonly DateTimeOffset Five = PowerDownFixtures.Utc(12, 8, 17);

    private sealed class Setup
    {
        public FakeCarCharger Charger { get; } = new();
        public DeviceSettingsDto CarSettings { get; } = new() { CarCharger = new CarChargerSettingsDto() };
        public CarLoopControlTests.Rig Rig { get; }
        public IPowerDownBaselines Baselines { get; } = Substitute.For<IPowerDownBaselines>();

        public Setup(double soc = 60, bool joined = true, bool plugged = true, string mode = "Super Eco", bool known = true)
        {
            Baselines.NetBaseline(Arg.Any<DateTimeOffset>()).Returns(new PowerDownBaseline(known ? 0.0139 : 0, known));
            IPowerDownExport powerDown = Substitute.For<IPowerDownExport>();
            powerDown.Running(Arg.Any<DateTimeOffset>()).Returns(call =>
                joined && call.Arg<DateTimeOffset>() >= Five && call.Arg<DateTimeOffset>() < Five.AddHours(1) ? PowerDownFixtures.Session(Five, joined: true) : null);
            powerDown.Sessions.Returns(_ => [PowerDownFixtures.Session(Five, joined: joined)]);
            Rig = new CarLoopControlTests.Rig(Five, realPlans: false, powerDown, carPause: time =>
            {
                IDeviceSettingsPersistenceService settings = Substitute.For<IDeviceSettingsPersistenceService>();
                settings.GetSettingsAsync().Returns(_ => Task.FromResult(CarSettings));
                return new CarChargerVppPause(Charger, settings, time, Substitute.For<ILogger<CarChargerVppPause>>(), null);
            }, baselines: Baselines)
            {
                Soc = soc,
            };
            Rig.PlanSays(AutoAction.SelfUse);
            Rig.CarIs(plugged, mode);
            Rig.Live = new LivePowerReading(0, 0, 12, 0);
        }

        /// <summary>Passes every 15 s from the session's start, with the house importing 12 W and an export reaching the meter at 3680 W.</summary>
        public async Task RunAsync(int fromSecond, int toSecond)
        {
            for (int t = fromSecond; t <= toSecond; t += 15)
            {
                await Rig.PassAtAsync(Five.AddSeconds(t));
                Rig.Live = Rig.Current == BatteryState.ForceDischarging ? new LivePowerReading(0, 0, 0, 3680) : new LivePowerReading(0, 0, 12, 0);
            }
        }
    }

    private static async Task<string> LastReasonAsync(CarLoopControlTests.Rig rig, Func<string, bool>? match = null)
    {
        for (int i = 0; i < 100; i++)
        {
            lock (rig.Posted)
            {
                string? found = rig.Posted.Select(p => p.Reason).LastOrDefault(r => match == null || match(r));
                if (found != null)
                {
                    return found;
                }
            }

            await Task.Delay(20);
        }

        return string.Empty;
    }

    [TestMethod]
    public async Task InAJoinedSession_TheCarIsPaused_ThenABurstExportsAndStops_WithTheReasonRecorded()
    {
        Setup s = new();

        await s.RunAsync(5, 85);
        s.Charger.LockCommands.ShouldBe([true], "the charger is locked at the start of the session");
        s.Charger.Commands.ShouldBeEmpty();
        s.Rig.Sent.ShouldNotContain(BatteryState.ForceDischarging, "no burst in the first 90 seconds");

        await s.RunAsync(95, 95);
        s.Rig.Sent.ShouldContain(BatteryState.ForceDischarging);
        string reason = await LastReasonAsync(s.Rig, r => r.Contains("below the baseline"));
        reason.ShouldStartWith("Power Down 17:00-18:00: exporting ");
        reason.ShouldEndWith("so this half hour is below the baseline (13.9 Wh)");

        await s.RunAsync(110, 300);
        s.Rig.Current.ShouldBe(BatteryState.NormalTOU, "the burst ended");
        s.Rig.Sent.Count(x => x == BatteryState.ForceDischarging).ShouldBe(1);
        s.Charger.LockCommands.ShouldBe([true], "the charger stays locked through the session");
    }

    [TestMethod]
    public async Task APluggedInSuperEcoCar_WhoseChargingIsNotPaused_GetsNoTopUp()
    {
        Setup s = new();
        s.CarSettings.CarCharger!.PauseForPowerDown = false;

        await s.RunAsync(5, 300);

        s.Charger.LockCommands.ShouldBeEmpty();
        s.Rig.Sent.ShouldNotContain(BatteryState.ForceDischarging);
    }

    [TestMethod]
    public async Task ACarInBoostMode_IsNotAbsorbingAnExport_SoTheTopUpRunsWithoutAPause()
    {
        Setup s = new(mode: "Boost");
        s.CarSettings.CarCharger!.PauseForPowerDown = false;

        await s.RunAsync(5, 120);

        s.Rig.Sent.ShouldContain(BatteryState.ForceDischarging);
    }

    [TestMethod]
    public async Task APlannedExport_IsBlockedByASurplusCar_UntilTheAppsPauseIsConfirmed_ThenItGoesAhead()
    {
        Setup s = new();
        s.Rig.PlanSays(AutoAction.Export);

        await s.Rig.PassAtAsync(Five.AddSeconds(5));
        s.Rig.Current.ShouldBe(BatteryState.NormalTOU, "the charger is only just locked: the export would still go into the car");
        s.Charger.LockCommands.ShouldBe([true]);

        await s.Rig.PassAtAsync(Five.AddSeconds(40));
        s.Rig.Current.ShouldBe(BatteryState.ForceDischarging, "the app's pause is confirmed, so the plan's export no longer needs holding back");

        // After the session the car counts again: the export would go into it.
        s.Rig.Time.SetSpecificDateTime(Five.AddHours(1).AddSeconds(5));
        s.Rig.PlanSays(AutoAction.Export);
        await s.Rig.PassAtAsync(Five.AddHours(1).AddSeconds(5));
        s.Rig.Current.ShouldBe(BatteryState.NormalTOU);
    }

    [TestMethod]
    public async Task WhenThePlanAlreadyExports_NoTopUpIsAddedOrDescribed()
    {
        Setup s = new();
        s.Rig.PlanSays(AutoAction.Export);

        await s.RunAsync(5, 300);

        s.Rig.Sent.Count(x => x == BatteryState.ForceDischarging).ShouldBe(1);
        (await LastReasonAsync(s.Rig, r => r.Contains("Power Down"))).ShouldNotContain("below the baseline");
    }

    [TestMethod]
    public async Task NoTopUp_WithinTwoPercentOfTheFloor_ButOneAboveIt()
    {
        Setup low = new(soc: 21);
        await low.RunAsync(5, 300);
        low.Rig.Sent.ShouldNotContain(BatteryState.ForceDischarging);

        // 20% is the floor; Auto's Never below is 15%. 22.5 is more than 2% over the floor.
        Setup ok = new(soc: 22.5);
        await ok.RunAsync(5, 300);
        ok.Rig.Sent.ShouldContain(BatteryState.ForceDischarging);
    }

    [TestMethod]
    public async Task NoTopUp_OverAnOwnersBatteryAction_ThatHoldsOrForbidsExport()
    {
        foreach (string kind in new[] { "hold", "noExport" })
        {
            Setup s = new();
            s.Rig.Held.Battery!.UsageBoosts =
            [
                new UsageBoostDto { Id = "x", Kind = kind, Start = Five.AddHours(-1).ToString("O"), End = Five.AddHours(3).ToString("O"), Created = Five.AddHours(-1).ToString("O") },
            ];

            await s.RunAsync(5, 300);

            s.Rig.Sent.ShouldNotContain(BatteryState.ForceDischarging, $"a {kind} action of the owner's decides");
        }
    }

    [TestMethod]
    public async Task NoTopUp_InAHalfHourAVppExportEventTouches()
    {
        Setup s = new();
        VppEvent evt = new(Five.AddMinutes(20), Five.AddMinutes(40), VppEventDirection.Export, false);
        s.Rig.Vpp.EventsBetween(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>()).Returns([evt]);

        await s.RunAsync(5, 300);

        s.Rig.Sent.Count(x => x == BatteryState.ForceDischarging).ShouldBe(0);
    }

    [TestMethod]
    public async Task NoTopUp_WhenItIsSwitchedOff_OrTheSessionIsOnlyOffered()
    {
        Setup off = new();
        off.Rig.Held.Battery!.PowerDownTopUp = false;
        await off.RunAsync(5, 300);
        off.Rig.Sent.ShouldNotContain(BatteryState.ForceDischarging);
        off.Charger.LockCommands.ShouldBe([true], "the car pause is a setting of its own");

        Setup offered = new(joined: false);
        await offered.RunAsync(5, 300);
        offered.Rig.Sent.ShouldNotContain(BatteryState.ForceDischarging);
        offered.Charger.LockCommands.ShouldBeEmpty("an offered session that is not joined locks nothing");
    }

    [TestMethod]
    public async Task NoTopUp_WithoutGridReadings()
    {
        Setup s = new();
        for (int t = 5; t <= 300; t += 15)
        {
            s.Rig.Live = null;
            await s.Rig.PassAtAsync(Five.AddSeconds(t));
        }

        s.Rig.Sent.ShouldNotContain(BatteryState.ForceDischarging);
    }

    [TestMethod]
    public async Task AnUnknownBaseline_IsTakenAsZero_AndTheTopUpStillRuns()
    {
        Setup s = new(known: false);

        await s.RunAsync(5, 200);

        s.Rig.Sent.ShouldContain(BatteryState.ForceDischarging);
        (await LastReasonAsync(s.Rig, r => r.Contains("below the baseline"))).ShouldContain("not known, taken as 0");
    }

    [TestMethod]
    public async Task ASuperEcoCharger_TurningItsChargingSwitchOn_DuringATopUp_DoesNotStopIt_BecauseTheLockHolds()
    {
        // The Hypervolt turns switch.hypervolt_charging back on by itself within seconds of seeing an export (gotcha 59), which is why the pause is
        // a lock and not a switched-off charger. The top-up neither reads that switch nor fights it.
        Setup s = new();
        await s.RunAsync(5, 95);
        s.Rig.Sent.ShouldContain(BatteryState.ForceDischarging);

        s.Charger.IsSwitchOn = true;
        await s.RunAsync(110, 125);
        s.Rig.Current.ShouldBe(BatteryState.ForceDischarging, "the burst carries on");

        await s.RunAsync(140, 300);
        s.Rig.Current.ShouldBe(BatteryState.NormalTOU, "and ends when it has exported enough, as without the switch");
        s.Rig.Sent.Count(x => x == BatteryState.ForceDischarging).ShouldBe(1);
        s.Charger.LockCommands.ShouldBe([true], "the lock was neither undone nor re-sent");
        s.Charger.Commands.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task ALockThatDoesNotReadBack_MeansNoTopUp()
    {
        // Home Assistant accepts the command and the lock still reads off (or the charger is quiet): nothing is proven, so the car may take the export.
        Setup s = new();
        s.Charger.Obey = false;

        await s.RunAsync(5, 300);

        s.Rig.Sent.ShouldNotContain(BatteryState.ForceDischarging);
        s.Charger.LockCommands.ShouldContain(true);
        s.Charger.Commands.ShouldBeEmpty();
    }
}
