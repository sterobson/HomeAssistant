using HomeAssistant.Devices.Batteries;
using HomeAssistant.Devices.CarChargers;
using HomeAssistant.Services;
using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared;
using Microsoft.Extensions.Logging;
using NetDaemon.HassModel;
using NetDaemon.HassModel.Entities;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace HomeAssistant.Tests;

/// <summary>
/// 2026-12-06: the Hypervolt lost its cloud link at 13:13 and Home Assistant kept every one of its entities at the last value (27.7 A, 6322 W)
/// with no report at all until 16:57. The car really charged until 16:00 (the meter drew 6.6 to 8.6 kW), then stopped, and the controller held
/// the battery for the hour after while the house imported at 35.6p with the battery full. Everything here uses fakes: nothing writes to Home
/// Assistant, the inverter or the charger.
/// </summary>
[TestClass]
public sealed class CarReadingGuardTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 6, 13, 0, 0, TimeSpan.Zero);

    private const double Amps = 27.7;

    private static async Task<bool> WaitFor(Func<bool> condition)
    {
        for (int i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(20);
        }

        return condition();
    }

    /// <summary>A charger that is reporting: its sensors updated as of each pass, as they are every few seconds.</summary>
    private static async Task FreshPassAsync(CarLoopControlTests.Rig rig, DateTimeOffset at, double? meterWatts)
    {
        rig.CarLastReported = at;
        if (meterWatts is { } watts)
        {
            rig.MeterShows(watts);
        }

        await rig.PassAtAsync(at);
    }

    /// <summary>An hour of the car really charging while the charger reports and the meter agrees, so the app has seen the meter see the car.</summary>
    private static async Task<DateTimeOffset> RealChargeAsync(CarLoopControlTests.Rig rig, double meterWatts = 6600)
    {
        rig.CarAmps = Amps;
        DateTimeOffset at = Start;
        for (int i = 0; i < 7; i++)
        {
            await FreshPassAsync(rig, at, meterWatts);
            at = at.AddSeconds(10);
        }

        rig.Current.ShouldBe(BatteryState.Stopped);
        return at;
    }

    // ===================================================================================================================
    // The controller
    // ===================================================================================================================

    [TestMethod]
    public async Task AChargerThatStopsReporting_HoldsTheBatteryUntilTheLimit_ThenSelfUses_AndTheDecisionSaysWhy()
    {
        CarLoopControlTests.Rig rig = new(Start, realPlans: false);
        rig.PlanSays(AutoAction.SelfUse);
        rig.CarAmps = Amps;
        rig.Live = null;

        // 13:13: the last report. No meter to check it against, as in a house without one.
        rig.CarLastReported = Start;
        await rig.PassAtAsync(Start);
        rig.Current.ShouldBe(BatteryState.Stopped);

        // Silent for 4 minutes: still within what a working charger does.
        await rig.PassAtAsync(Start.AddMinutes(4));
        rig.Current.ShouldBe(BatteryState.Stopped);
        rig.Sent.ShouldBe([BatteryState.Stopped]);

        // Over the limit: the reading is old and nothing confirms it, so the car does not count.
        await rig.PassAtAsync(Start.AddMinutes(5).AddSeconds(2));
        rig.Current.ShouldBe(BatteryState.NormalTOU);
        rig.Sent.ShouldBe([BatteryState.Stopped, BatteryState.NormalTOU]);

        (await WaitFor(() => rig.Posted.Count >= 2)).ShouldBeTrue();
        string reason = rig.Posted.Last().Reason;
        reason.ShouldContain("the car charger has not reported since 13:00");
        reason.ShouldContain("its reading is ignored");
    }

    [TestMethod]
    public async Task AStaleReading_WhileTheMeterStillShowsTheCar_KeepsHoldingTheBattery_ThroughTheRealCharge()
    {
        // 13:13 to 16:00 on 2026-12-06: the charger was silent and the car drew 6.6 kW the whole time. Releasing the battery there would have fed it.
        CarLoopControlTests.Rig rig = new(Start, realPlans: false);
        rig.PlanSays(AutoAction.SelfUse);
        DateTimeOffset at = await RealChargeAsync(rig);
        DateTimeOffset lastReport = rig.CarLastReported!.Value;

        for (int minutes = 6; minutes <= 160; minutes += 10)
        {
            rig.MeterShows(6600 + minutes);
            await rig.PassAtAsync(lastReport.AddMinutes(minutes));
        }

        rig.Current.ShouldBe(BatteryState.Stopped);
        rig.Sent.ShouldBe([BatteryState.Stopped]);

        // 16:00: the car stops. The meter drops to the house alone, and two minutes later the battery is released.
        rig.MeterShows(450);
        DateTimeOffset stopped = lastReport.AddMinutes(170);
        await rig.PassAtAsync(stopped);
        await rig.PassAtAsync(stopped.AddSeconds(100));
        rig.Current.ShouldBe(BatteryState.Stopped);
        await rig.PassAtAsync(stopped.AddSeconds(125));
        rig.Current.ShouldBe(BatteryState.NormalTOU);

        (await WaitFor(() => rig.Posted.Count >= 2)).ShouldBeTrue();
        rig.Posted.Last().Reason.ShouldContain("has not reported since");
        at.ShouldBeGreaterThan(Start);
    }

    [TestMethod]
    public async Task AFreshReading_OfAFullChargeThatTheMeterDoesNotShow_IsIgnoredAfterTwoMinutes()
    {
        CarLoopControlTests.Rig rig = new(Start, realPlans: false);
        rig.PlanSays(AutoAction.SelfUse);
        DateTimeOffset at = await RealChargeAsync(rig);

        // The charger still says 27.7 A and reports every few seconds, but the house draws 300 W.
        await FreshPassAsync(rig, at, 300);
        await FreshPassAsync(rig, at.AddSeconds(60), 300);
        await FreshPassAsync(rig, at.AddSeconds(119), 300);
        rig.Current.ShouldBe(BatteryState.Stopped);
        rig.Sent.ShouldBe([BatteryState.Stopped]);

        await FreshPassAsync(rig, at.AddSeconds(122), 300);
        rig.Current.ShouldBe(BatteryState.NormalTOU);

        (await WaitFor(() => rig.Posted.Count >= 2)).ShouldBeTrue();
        string reason = rig.Posted.Last().Reason;
        reason.ShouldContain("the car charger says 6371 W but the meter shows 300 W");
        reason.ShouldContain("its reading is ignored");
    }

    [TestMethod]
    public async Task AFreshReading_WithTheMeterShowingTheCar_HoldsForAsLongAsItLasts()
    {
        CarLoopControlTests.Rig rig = new(Start, realPlans: false);
        rig.PlanSays(AutoAction.SelfUse);
        DateTimeOffset at = await RealChargeAsync(rig, 6500);

        for (int minutes = 1; minutes <= 180; minutes += 3)
        {
            await FreshPassAsync(rig, at.AddMinutes(minutes), 6500);
        }

        rig.Current.ShouldBe(BatteryState.Stopped);
        rig.Sent.ShouldBe([BatteryState.Stopped]);
    }

    [TestMethod]
    public async Task AHouseWhoseMeterHasNeverSeenTheCar_IsNotJudgedByTheMeter()
    {
        // A car that is not behind the inverter's meter reads a quiet house however hard it charges: it must keep holding the battery.
        CarLoopControlTests.Rig rig = new(Start, realPlans: false);
        rig.PlanSays(AutoAction.SelfUse);
        rig.CarAmps = Amps;
        DateTimeOffset at = Start;
        for (int i = 0; i < 40; i++)
        {
            await FreshPassAsync(rig, at, 300);
            at = at.AddSeconds(30);
        }

        rig.Current.ShouldBe(BatteryState.Stopped);
        rig.Sent.ShouldBe([BatteryState.Stopped]);
    }

    [TestMethod]
    public async Task ReadingsThatResume_RestoreNormalBehaviour()
    {
        CarLoopControlTests.Rig rig = new(Start, realPlans: false);
        rig.PlanSays(AutoAction.SelfUse);
        DateTimeOffset at = await RealChargeAsync(rig);
        DateTimeOffset lastReport = rig.CarLastReported!.Value;

        // Silent, and the meter shows the house alone: released.
        rig.MeterShows(400);
        await rig.PassAtAsync(lastReport.AddMinutes(6));
        await rig.PassAtAsync(lastReport.AddMinutes(9));
        rig.Current.ShouldBe(BatteryState.NormalTOU);

        // The charger comes back and the car is charging (a new dispatch): once the meter has shown the claim for 30 s the reading counts
        // again, and the usual 10 s start applies.
        DateTimeOffset back = lastReport.AddMinutes(20);
        rig.CarAmps = Amps;
        await FreshPassAsync(rig, back, 6600);
        await FreshPassAsync(rig, back.AddSeconds(12), 6600);
        rig.Current.ShouldBe(BatteryState.NormalTOU);
        await FreshPassAsync(rig, back.AddSeconds(33), 6600);
        await FreshPassAsync(rig, back.AddSeconds(48), 6600);
        rig.Current.ShouldBe(BatteryState.Stopped);
        rig.Sent.ShouldBe([BatteryState.Stopped, BatteryState.NormalTOU, BatteryState.Stopped]);
        at.ShouldBeGreaterThan(Start);
    }

    [TestMethod]
    public async Task AReleasedStaleReading_IsNotBelievedAgain_WhenTheHouseLoadClimbsOverAThirdOfTheClaim()
    {
        // 16:20 on 2026-12-06: an oven took the house to 2.5 kW, more than a third of the frozen 6.4 kW. The battery must stay released for it.
        CarLoopControlTests.Rig rig = new(Start, realPlans: false);
        rig.PlanSays(AutoAction.SelfUse);
        await RealChargeAsync(rig);
        DateTimeOffset lastReport = rig.CarLastReported!.Value;

        rig.MeterShows(450);
        await rig.PassAtAsync(lastReport.AddMinutes(6));
        await rig.PassAtAsync(lastReport.AddMinutes(9));
        rig.Current.ShouldBe(BatteryState.NormalTOU);

        for (int minutes = 10; minutes <= 15; minutes++)
        {
            rig.MeterShows(2650);
            await rig.PassAtAsync(lastReport.AddMinutes(minutes));
        }

        for (int minutes = 16; minutes <= 20; minutes++)
        {
            rig.MeterShows(450);
            await rig.PassAtAsync(lastReport.AddMinutes(minutes));
        }

        rig.Current.ShouldBe(BatteryState.NormalTOU);
        rig.Sent.ShouldBe([BatteryState.Stopped, BatteryState.NormalTOU]);
    }

    [TestMethod]
    public async Task AReleasedFreshReading_IsNotBelievedAgain_WhenTheHouseLoadClimbsOverAThirdOfTheClaim()
    {
        CarLoopControlTests.Rig rig = new(Start, realPlans: false);
        rig.PlanSays(AutoAction.SelfUse);
        DateTimeOffset at = await RealChargeAsync(rig);

        await FreshPassAsync(rig, at, 300);
        await FreshPassAsync(rig, at.AddSeconds(125), 300);
        rig.Current.ShouldBe(BatteryState.NormalTOU);

        for (int minutes = 3; minutes <= 8; minutes++)
        {
            await FreshPassAsync(rig, at.AddMinutes(minutes), 2650);
        }

        await FreshPassAsync(rig, at.AddMinutes(9), 450);
        rig.Current.ShouldBe(BatteryState.NormalTOU);
        rig.Sent.ShouldBe([BatteryState.Stopped, BatteryState.NormalTOU]);
    }

    [TestMethod]
    public async Task ARealRestart_WithTheChargerStillSilent_IsBelievedOnceTheMeterShowsTheCarForHalfAMinute()
    {
        CarLoopControlTests.Rig rig = new(Start, realPlans: false);
        rig.PlanSays(AutoAction.SelfUse);
        await RealChargeAsync(rig);
        DateTimeOffset lastReport = rig.CarLastReported!.Value;

        rig.MeterShows(450);
        await rig.PassAtAsync(lastReport.AddMinutes(6));
        await rig.PassAtAsync(lastReport.AddMinutes(9));
        rig.Current.ShouldBe(BatteryState.NormalTOU);

        // A new dispatch starts the car on its own schedule while the cloud link is still down: the meter shows 6.6 kW again.
        DateTimeOffset restart = lastReport.AddMinutes(30);
        rig.MeterShows(6600);
        await rig.PassAtAsync(restart);
        await rig.PassAtAsync(restart.AddSeconds(20));
        rig.Current.ShouldBe(BatteryState.NormalTOU);
        await rig.PassAtAsync(restart.AddSeconds(35));
        await rig.PassAtAsync(restart.AddSeconds(50));
        rig.Current.ShouldBe(BatteryState.Stopped);
    }

    [TestMethod]
    public async Task AChargerWithNoFreshnessToJudge_IsTakenAsBefore()
    {
        // A house without the Hypervolt's companion sensors reports no time: a steady current holds the battery as it always did.
        CarLoopControlTests.Rig rig = new(Start, realPlans: false);
        rig.PlanSays(AutoAction.SelfUse);
        rig.CarAmps = Amps;
        rig.CarLastReported = null;

        await rig.PassAtAsync(Start);
        await rig.PassAtAsync(Start.AddHours(3));

        rig.Sent.ShouldBe([BatteryState.Stopped]);
    }

    [TestMethod]
    public async Task APlannedDispatchCarSlot_StillHolds_WithTheChargerStale()
    {
        // The plan's car slot comes from Octopus's planned dispatches, not from the charger: a stale charger takes nothing from it.
        CarLoopControlTests.Rig rig = new(Start, realPlans: true);
        rig.Dispatches((Start.AddMinutes(-30), Start.AddHours(3)));
        rig.Sut.SetCachedPricingSlots(
        [
            new PricingSlot { TimeMinutes = 0, ImportPrice = 7.6, ExportPrice = 12 },
            new PricingSlot { TimeMinutes = 330, ImportPrice = 35.6, ExportPrice = 12 },
            new PricingSlot { TimeMinutes = 1410, ImportPrice = 7.6, ExportPrice = 12 },
        ]);
        rig.CarAmps = Amps;
        rig.CarLastReported = Start.AddMinutes(-20);
        rig.Soc = 99;

        await rig.PassAtAsync(Start);

        // The battery is full, so the slot holds: not self-use, which would feed the car, and not an export.
        rig.Current.ShouldBe(BatteryState.Stopped);
        rig.Sent.ShouldBe([BatteryState.Stopped]);
    }

    [TestMethod]
    public async Task APassIsScheduled_ForTheMomentAChargerWouldGoStale_AndWhileABigClaimIsWatched()
    {
        CarLoopControlTests.Rig rig = new(Start, realPlans: false);
        rig.PlanSays(AutoAction.SelfUse);
        rig.CarAmps = 0;
        rig.CarLastReported = Start;
        rig.Scheduler.ClearReceivedCalls();
        await rig.PassAtAsync(Start);

        // Nothing wakes the controller when a charger goes quiet, so a pass is asked for at the limit.
        rig.Scheduler.ReceivedCalls().ShouldNotBeEmpty();
    }

    // ===================================================================================================================
    // The charger: what its other entities read when it has gone quiet
    // ===================================================================================================================

    private sealed class ChargerRig
    {
        public FakeTimeProvider Time { get; } = new();
        public IHaContext Ha { get; } = Substitute.For<IHaContext>();
        public HypervoltPro3 Charger { get; }

        public ChargerRig(DateTimeOffset now, bool withCompanions = true)
        {
            Time.SetSpecificDateTime(now);
            IDeviceSettingsPersistenceService settings = Substitute.For<IDeviceSettingsPersistenceService>();
            settings.GetSettingsAsync().Returns(Task.FromResult(new DeviceSettingsDto
            {
                CarCharger = new CarChargerSettingsDto { ChargerCurrentSensorId = "sensor.hypervolt_charger_current" },
            }));
            Set("sensor.hypervolt_charger_current", "27.7", now.AddMinutes(-1));
            Set("binary_sensor.hypervolt_car_plugged", "on", now.AddDays(-2));
            Set("select.hypervolt_charge_mode", "Super Eco", now.AddDays(-2));
            Set("switch.hypervolt_charging", "on", now.AddHours(-3));
            Set("switch.hypervolt_lock_state", "off", now.AddDays(-10));
            if (withCompanions)
            {
                foreach (string id in HypervoltPro3.FreshnessEntityIds)
                {
                    Set(id, "1234", now.AddSeconds(-3));
                }
            }

            Charger = new HypervoltPro3(Ha, new HistoryService(new HomeAssistantConfiguration(), Substitute.For<ILogger<HistoryService>>()), settings,
                Substitute.For<ILogger<HypervoltPro3>>(), Time);
        }

        public void Set(string id, string? state, DateTimeOffset updated) =>
            Ha.GetState(id).Returns(new EntityState { EntityId = id, State = state, LastUpdated = updated.UtcDateTime, LastChanged = updated.UtcDateTime, AttributesJson = JsonDocument.Parse("{}").RootElement });
    }

    [TestMethod]
    public void AReportingCharger_ReadsItsPlugModeAndSwitch()
    {
        ChargerRig rig = new(Start);

        rig.Charger.LastReportedAt.ShouldBe(Start.AddSeconds(-3));
        rig.Charger.IsPluggedIn.ShouldBe(true);
        rig.Charger.ChargeMode.ShouldBe("Super Eco");
        rig.Charger.IsSwitchOn.ShouldBe(true);
        CarSurplusMode.AbsorbsExport(rig.Charger.IsPluggedIn, rig.Charger.ChargeMode).ShouldBeTrue();
    }

    [TestMethod]
    public void TheChargerLock_IsTheHypervoltsOwnWhenTheSettingsNameNone_AndReadsNullWhileTheChargerIsQuiet()
    {
        ChargerRig rig = new(Start);

        rig.Charger.LockEntityId.ShouldBe("switch.hypervolt_lock_state");
        rig.Charger.IsLocked.ShouldBe(false);

        rig.Set("switch.hypervolt_lock_state", "on", Start.AddSeconds(-5));
        rig.Charger.IsLocked.ShouldBe(true);

        // A quiet charger keeps its entities at their last value, so a lock reading proves nothing about it.
        foreach (string id in HypervoltPro3.FreshnessEntityIds)
        {
            rig.Set(id, "1234", Start.AddMinutes(-6));
        }

        rig.Set("sensor.hypervolt_charger_current", "27.7", Start.AddMinutes(-6));
        rig.Charger.IsLocked.ShouldBeNull();
    }

    [TestMethod]
    public void ACharger_WithNoLockEntityInHomeAssistant_HasNoLock()
    {
        ChargerRig rig = new(Start);
        rig.Ha.GetState("switch.hypervolt_lock_state").Returns((EntityState?)null);

        rig.Charger.LockEntityId.ShouldBeNull();
        rig.Charger.IsLocked.ShouldBeNull();
    }

    [TestMethod]
    public async Task LockingTheCharger_TurnsItsLockSwitchOn_AndNeverTouchesTheChargingSwitch()
    {
        ChargerRig rig = new(Start);

        (await rig.Charger.SetLockAsync(true)).ShouldBeTrue();
        (await rig.Charger.SetLockAsync(false)).ShouldBeTrue();

        rig.Ha.Received(1).CallService("switch", "turn_on", Arg.Is<ServiceTarget>(t => t.EntityIds!.Contains("switch.hypervolt_lock_state")));
        rig.Ha.Received(1).CallService("switch", "turn_off", Arg.Is<ServiceTarget>(t => t.EntityIds!.Contains("switch.hypervolt_lock_state")));
        rig.Ha.DidNotReceive().CallService(Arg.Any<string>(), Arg.Any<string>(), Arg.Is<ServiceTarget>(t => t.EntityIds!.Contains("switch.hypervolt_charging")));
    }

    [TestMethod]
    public void AStaleCharger_IsUnknown_ToCarSurplusMode_AndToTheVppPause()
    {
        ChargerRig rig = new(Start);
        foreach (string id in HypervoltPro3.FreshnessEntityIds)
        {
            rig.Set(id, "1234", Start.AddMinutes(-6));
        }

        rig.Set("sensor.hypervolt_charger_current", "27.7", Start.AddMinutes(-6));

        rig.Charger.ChargerCurrent.ShouldBe(27.7);
        rig.Charger.IsPluggedIn.ShouldBeNull();
        rig.Charger.ChargeMode.ShouldBeNull();
        rig.Charger.IsSwitchOn.ShouldBeNull();
        CarSurplusMode.AbsorbsExport(rig.Charger.IsPluggedIn, rig.Charger.ChargeMode).ShouldBeFalse();

        // The live reads stay null, but what Home Assistant still holds is there for the export guard, which must not take a quiet charger for
        // "no car" (2026-12-14, gotcha 68): plugged in and in Super Eco is still what it says.
        rig.Charger.LastKnownIsPluggedIn.ShouldBe(true);
        rig.Charger.LastKnownChargeMode.ShouldBe("Super Eco");
        CarSurplusMode.AbsorbsExport(rig.Charger.LastKnownIsPluggedIn, rig.Charger.LastKnownChargeMode).ShouldBeTrue();

        // An export event with a stale charger: its lock reads null, so the pause neither sends "lock" to a charger that cannot hear it nor claims a pause.
        rig.Charger.IsLocked.ShouldBeNull();
        VppEvent evt = new(Start, Start.AddHours(1), VppEventDirection.Export, false);
        CarPauseStep step = VppCarPause.Decide(new CarPauseFacts(Start, true, true, rig.Charger.IsLocked, new CarPauseWindow(CarPauseSource.VppEvent, evt.Start, evt.End), false, true, false, true, true), null);
        step.Kind.ShouldBe(CarPauseKind.Nothing);
        step.Reason.ShouldContain("cannot be read");
    }

    [TestMethod]
    public void TheLastKnownPlugAndMode_AreWhatHomeAssistantHolds_QuietOrNot_AndNullWhenUnreadable()
    {
        ChargerRig rig = new(Start);
        rig.Charger.LastKnownIsPluggedIn.ShouldBe(rig.Charger.IsPluggedIn);
        rig.Charger.LastKnownChargeMode.ShouldBe(rig.Charger.ChargeMode);

        rig.Set("binary_sensor.hypervolt_car_plugged", "off", Start.AddDays(-2));
        rig.Charger.LastKnownIsPluggedIn.ShouldBe(false);

        // Unknown or unavailable (an integration reloaded with the charger offline) is no information, not "plugged in".
        rig.Set("binary_sensor.hypervolt_car_plugged", "unavailable", Start);
        rig.Set("select.hypervolt_charge_mode", "unknown", Start);
        rig.Charger.LastKnownIsPluggedIn.ShouldBeNull();
        rig.Charger.LastKnownChargeMode.ShouldBeNull();

        // A house without the entities: nothing to read.
        ChargerRig bare = new(Start);
        bare.Ha.GetState("binary_sensor.hypervolt_car_plugged").Returns((EntityState?)null);
        bare.Ha.GetState("select.hypervolt_charge_mode").Returns((EntityState?)null);
        bare.Charger.LastKnownIsPluggedIn.ShouldBeNull();
        bare.Charger.LastKnownChargeMode.ShouldBeNull();
    }

    [TestMethod]
    public void TheNewestOfTheFastSensorsDecides_AndAnUnknownOneProvesNothing()
    {
        ChargerRig rig = new(Start);
        rig.Set("sensor.hypervolt_grid_power", "1234", Start.AddMinutes(-9));
        rig.Set("sensor.hypervolt_house_power", "1234", Start.AddMinutes(-9));
        rig.Set("sensor.hypervolt_ct_power", "1234", Start.AddMinutes(-9));
        rig.Set("sensor.hypervolt_ev_power", "6322", Start.AddSeconds(-30));

        // One sensor that is still moving keeps the charger fresh.
        rig.Charger.LastReportedAt.ShouldBe(Start.AddSeconds(-30));
        rig.Charger.IsPluggedIn.ShouldBe(true);

        // An unknown entity (an integration just reloaded) says nothing about when the charger last spoke.
        rig.Set("sensor.hypervolt_ev_power", "unknown", Start);
        rig.Charger.LastReportedAt.ShouldBe(Start.AddMinutes(-1));
    }

    [TestMethod]
    public void AHouseWithoutTheCompanionSensors_HasNoFreshnessToJudge()
    {
        ChargerRig rig = new(Start, withCompanions: false);
        rig.Set("sensor.hypervolt_charger_current", "27.7", Start.AddHours(-3));

        rig.Charger.LastReportedAt.ShouldBeNull();
        rig.Charger.IsPluggedIn.ShouldBe(true);
        rig.Charger.ChargeMode.ShouldBe("Super Eco");
    }

    // ===================================================================================================================
    // The guard on its own
    // ===================================================================================================================

    [TestMethod]
    public void TheLimit_IsFiveMinutes_AndAnUnknownReportIsNotStale()
    {
        CarReadingGuard.IsStale(Start, Start.AddMinutes(-4).AddSeconds(-59)).ShouldBeFalse();
        CarReadingGuard.IsStale(Start, Start.AddMinutes(-5).AddSeconds(-1)).ShouldBeTrue();
        CarReadingGuard.IsStale(Start, null).ShouldBeFalse();
    }

    [TestMethod]
    public void TheGuard_SaysOnce_WhenTheChargerGoesQuietAndComesBack_AndWhenTheMeterStopsAgreeing()
    {
        CarReadingGuard guard = new();
        CarReading first = guard.Observe(Start, Amps, Start, 6600);
        first.Event.ShouldBe(CarReadingEvent.None);

        CarReading quiet = guard.Observe(Start.AddMinutes(6), Amps, Start, null);
        quiet.Event.ShouldBe(CarReadingEvent.WentStale);
        quiet.Believed.ShouldBeFalse();
        guard.Observe(Start.AddMinutes(7), Amps, Start, null).Event.ShouldBe(CarReadingEvent.None);

        CarReading back = guard.Observe(Start.AddMinutes(8), Amps, Start.AddMinutes(8), null);
        back.Event.ShouldBe(CarReadingEvent.ReportingAgain);
        back.Believed.ShouldBeTrue();
    }

    [TestMethod]
    public void AClaimUnderTwoKilowatts_IsNeverJudgedByTheMeter_AndAStaleOneIsNotKept()
    {
        CarReadingGuard guard = new();
        const double sixAmps = 6;

        // 1.4 kW against a house of 300 W: the meter cannot tell, so it does not contradict.
        for (int i = 0; i < 20; i++)
        {
            guard.Observe(Start.AddSeconds(i * 10), sixAmps, Start.AddSeconds(i * 10), 1500).Believed.ShouldBeTrue();
        }

        guard.Observe(Start.AddMinutes(5), sixAmps, Start.AddMinutes(5), 300).Believed.ShouldBeTrue();
        guard.Observe(Start.AddMinutes(10), sixAmps, Start.AddMinutes(4), 1500).Believed.ShouldBeFalse();
    }

    [TestMethod]
    public void AMeterThatCannotBeRead_NeverContradicts_AFreshReading()
    {
        CarReadingGuard guard = new();
        for (int i = 0; i < 6; i++)
        {
            guard.Observe(Start.AddSeconds(i * 10), Amps, Start.AddSeconds(i * 10), 6600);
        }

        for (int i = 0; i < 20; i++)
        {
            guard.Observe(Start.AddMinutes(1 + i), Amps, Start.AddMinutes(1 + i), null).Believed.ShouldBeTrue();
        }
    }

    [TestMethod]
    public void ABriefDipInTheLoad_AtTheEndOfASession_IsNotAContradiction()
    {
        // 10 to 20 seconds under a third of the claim at the start or end of a session is all the recorder showed in 794 minutes of charging.
        CarReadingGuard guard = new();
        for (int i = 0; i < 6; i++)
        {
            guard.Observe(Start.AddSeconds(i * 10), Amps, Start.AddSeconds(i * 10), 6600);
        }

        DateTimeOffset at = Start.AddMinutes(1);
        guard.Observe(at, Amps, at, 300).Believed.ShouldBeTrue();
        guard.Observe(at.AddSeconds(20), Amps, at.AddSeconds(20), 300).Believed.ShouldBeTrue();
        guard.Observe(at.AddSeconds(30), Amps, at.AddSeconds(30), 6600).Believed.ShouldBeTrue();

        // And the clock starts again: another 100 seconds low is still under two minutes.
        guard.Observe(at.AddSeconds(40), Amps, at.AddSeconds(40), 300).Believed.ShouldBeTrue();
        guard.Observe(at.AddSeconds(140), Amps, at.AddSeconds(140), 300).Believed.ShouldBeTrue();
        guard.Observe(at.AddSeconds(165), Amps, at.AddSeconds(165), 300).Believed.ShouldBeFalse();
    }

    [TestMethod]
    public void TheDamper_CanBeToldTheReadingIsWrong_WithoutTheThirtySecondWait()
    {
        FakeTimeProvider time = new();
        time.SetSpecificDateTime(Start);
        CarChargeDamper damper = new(time);
        damper.Observe(Amps).ShouldBeTrue();

        damper.Distrust().ShouldBeFalse();
        damper.Observe(null).ShouldBeFalse();

        // A reading that comes back has to last 10 s like any start.
        time.SetSpecificDateTime(Start.AddMinutes(1));
        damper.Observe(Amps).ShouldBeFalse();
        time.SetSpecificDateTime(Start.AddMinutes(1).AddSeconds(11));
        damper.Observe(Amps).ShouldBeTrue();
    }
}
