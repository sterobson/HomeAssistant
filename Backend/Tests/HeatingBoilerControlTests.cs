using HomeAssistant.apps;
using HomeAssistant.Devices.Batteries;
using HomeAssistant.Devices.Meters;
using HomeAssistant.Services;
using HomeAssistant.Services.Climate;
using HomeAssistant.Shared;
using HomeAssistant.Shared.Climate;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NetDaemon.HassModel.Entities;
using NSubstitute;
using Shouldly;
using System.Reactive.Concurrency;

namespace HomeAssistant.Tests;

/// <summary>
/// The boiler is run either by the app through its relay, or by hand with the boiler thermostat (portable,
/// normally in the kitchen), chosen in device settings. These tests cover the app's boiler decision, the relay
/// being kept in the state it wants at every check, and the gate that keeps the app's hands off the boiler on the
/// thermostat. Until 2026-10-31 the relay was a fingerbot pressing the boiler's button.
/// </summary>
[TestClass]
public sealed class HeatingBoilerControlTests
{
    private const string DisabledLogFragment = "Boiler control is DISABLED";
    private const string EnabledLogFragment = "Boiler control is ENABLED";

    [TestMethod]
    public async Task Batteries_GoUpWithTheRoomStates_AndAChangedLevelIsReasonEnoughToUpload()
    {
        // The UI's low-battery icons come from the room-state upload (owner, 2026-10-20). Levels move slowly and
        // without touching the heating, so a changed battery has to trigger an upload by itself.
        FakeBatteryOverview batteries = new();
        batteries.Batteries.Add(new BatteryDeviceDto
        {
            EntityId = "sensor.desk_button_battery", Name = "Dining Room - Desk - Button", Percent = 22, Area = "Dining Room",
            DeviceEntityIds = ["sensor.desk_button_battery"]
        });
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, 10, 10, batteries: batteries);

        await context.Service.EvaluateAllSchedules("first pass");
        await context.Service.EvaluateAllSchedules("settled");
        context.LastUploadedBatteries()!.Single().Percent.ShouldBe(22);
        int uploads = context.UploadCount();

        await context.Service.EvaluateAllSchedules("nothing changed");
        context.UploadCount().ShouldBe(uploads, "nothing changed, so nothing to send");

        batteries.Batteries[0].Percent = 19;
        await context.Service.EvaluateAllSchedules("the button's battery dropped");
        context.UploadCount().ShouldBe(uploads + 1);
        context.LastUploadedBatteries()!.Single().Percent.ShouldBe(19);
    }

    /// <summary>Batteries as the test sets them; each read returns copies, as the real overview builds new ones.</summary>
    private sealed class FakeBatteryOverview : IBatteryOverview
    {
        public List<BatteryDeviceDto> Batteries { get; } = [];

        public List<BatteryDeviceDto> Read() => [.. Batteries.Select(battery => new BatteryDeviceDto
        {
            EntityId = battery.EntityId, Name = battery.Name, Percent = battery.Percent, Area = battery.Area,
            DeviceEntityIds = [.. battery.DeviceEntityIds]
        })];
    }

    [TestMethod]
    public async Task BoilerThermostatMode_DoesNotSwitchTheRelay()
    {
        BoilerTestContext context = BoilerTestContext.Create(BoilerControlPath.BoilerThermostat);

        await context.Service.EvaluateAllSchedules("unit test");

        context.BoilerRelay.ToggleCount.ShouldBe(0, "the boiler is run by hand with its thermostat in that mode");
    }

    [TestMethod]
    public async Task BoilerThermostatMode_StillControlsRoomsNormally()
    {
        BoilerTestContext context = BoilerTestContext.Create(BoilerControlPath.BoilerThermostat);

        await context.Service.EvaluateAllSchedules("unit test");

        // Only the boiler actuator is gated - valves and heater plugs carry on.
        context.LivingRoomThermostat.TargetTemperature.GetValueOrDefault().ShouldBeGreaterThan(context.LivingRoomThermostat.CurrentTemperature.GetValueOrDefault());
        context.Bedroom2Thermostat.TargetTemperature.GetValueOrDefault().ShouldBeGreaterThan(context.Bedroom2Thermostat.CurrentTemperature.GetValueOrDefault());
    }

    [TestMethod]
    public async Task BoilerThermostatMode_LogsOnlyOnceAcrossRepeatedEvaluations()
    {
        BoilerTestContext context = BoilerTestContext.Create(BoilerControlPath.BoilerThermostat);

        await context.Service.EvaluateAllSchedules("first evaluation");
        await context.Service.EvaluateAllSchedules("second evaluation");
        await context.Service.EvaluateAllSchedules("third evaluation");

        context.Logger.CountMessagesContaining(DisabledLogFragment).ShouldBe(1, "the mode is logged per transition, not per evaluation cycle");
    }

    [TestMethod]
    public async Task RelayMode_SwitchesTheRelayOnWhenRoomsCallForHeat()
    {
        BoilerTestContext context = BoilerTestContext.Create(BoilerControlPath.Relay);

        await context.Service.EvaluateAllSchedules("unit test");

        context.BoilerRelay.TurnOnCount.ShouldBe(1);
        context.BoilerRelay.IsOn().ShouldBeTrue();
        context.LastUploadedBoiler()!.BelievedOn.ShouldBeTrue();
    }

    [TestMethod]
    public async Task RelayMode_LeavesTheRelayOffWhenNoRoomCallsForHeat()
    {
        BoilerTestContext context = BoilerTestContext.Create(BoilerControlPath.Relay, roomsCallForHeat: false);

        await context.Service.EvaluateAllSchedules("unit test");

        context.BoilerRelay.ToggleCount.ShouldBe(0, "it is already off");
        context.BoilerRelay.IsOff().ShouldBeTrue();
    }

    [TestMethod]
    public async Task ARoomWhoseThermometerHasGoneSilent_ShutsItsValve_AndNoLongerCallsForTheBoiler()
    {
        // HOME-ASSISTANT.md gotcha 32: a silent thermometer's last reading is not the room's temperature.
        BoilerTestContext context = BoilerTestContext.Create(BoilerControlPath.Relay);
        await context.Service.EvaluateAllSchedules("both rooms cold");
        context.BoilerRelay.IsOn().ShouldBeTrue();
        context.ValvesAreOpen().ShouldBeTrue();
        TimeSpan silent = HeatingControlService.ThermometerSilentAfter + TimeSpan.FromMinutes(1);

        context.Thermometers.SilentFor(context.LivingRoomTemperature.EntityId, silent);
        await context.Service.EvaluateAllSchedules("living room thermometer silent");
        context.LivingRoomThermostat.TargetTemperature!.Value.ShouldBeLessThan(context.LivingRoomThermostat.CurrentTemperature!.Value, "its valve is shut");
        context.BoilerRelay.IsOn().ShouldBeTrue("bedroom 2 still wants heat");

        context.Thermometers.SilentFor(context.Bedroom2Temperature.EntityId, silent);
        await context.Service.EvaluateAllSchedules("bedroom 2 thermometer silent too");
        context.BoilerRelay.IsOff().ShouldBeTrue("no room with a reading is calling");
        context.Logger.CountMessagesContaining("has not been heard from since", LogLevel.Warning).ShouldBe(2, "once per thermometer");
    }

    // At every check the relay is put in the state the app wants the boiler in (owner, 2026-10-31). Its commands can be
    // repeated without harm, unlike the fingerbot's presses of a toggle, which needed a belief, checks and corrections.

    [TestMethod]
    [DataRow(true, DisplayName = "Switched off while the boiler should be on")]
    [DataRow(false, DisplayName = "Switched on while the boiler should be off")]
    public async Task ARelaySwitchedOutsideTheApp_IsPutBackAtTheNextCheck(bool boilerWanted)
    {
        BoilerTestContext context = BoilerTestContext.Create(BoilerControlPath.Relay, roomsCallForHeat: boilerWanted);
        await context.Service.EvaluateAllSchedules("first check");
        context.BoilerRelay.IsOn().ShouldBe(boilerWanted);
        int commands = context.BoilerRelay.ToggleCount;

        // From the HA UI, or the relay coming back from a power cut the other way.
        await context.BoilerRelay.SetStateFromOutsideTheApp(!boilerWanted);
        context.AdvanceMinutes(1);
        await context.Service.EvaluateAllSchedules("next check");

        context.BoilerRelay.IsOn().ShouldBe(boilerWanted);
        context.BoilerRelay.ToggleCount.ShouldBe(commands + 1);
        context.Logger.CountMessagesContaining($"The boiler relay reads {(boilerWanted ? "off" : "on")}, but the boiler should be {(boilerWanted ? "on" : "off")}", LogLevel.Warning).ShouldBe(1);
    }

    [TestMethod]
    public async Task ACommandHomeAssistantHasNotYetReported_IsNotSentAgain()
    {
        // HA reports a Zigbee device's new state a moment after the command, so a check straight after still reads the old one.
        BoilerTestContext context = BoilerTestContext.Create(BoilerControlPath.Relay);
        context.BoilerRelay.ReportsLate = true;

        await context.Service.EvaluateAllSchedules("first check");
        await context.Service.EvaluateAllSchedules("a moment later");
        context.BoilerRelay.TurnOnCount.ShouldBe(1);

        // Still not reported half a minute on: the command was lost, so it is sent again.
        context.AdvanceSeconds((int)HeatingControlService.RelayReportGrace.TotalSeconds);
        await context.Service.EvaluateAllSchedules("later check");
        context.BoilerRelay.TurnOnCount.ShouldBe(2);
    }

    [TestMethod]
    public async Task ARelayCommandHomeAssistantRejects_IsSentAgainAtALaterCheck()
    {
        BoilerTestContext context = BoilerTestContext.Create(BoilerControlPath.Relay);
        context.BoilerRelay.FailNextCommands = 1;

        await context.Service.EvaluateAllSchedules("first check");
        context.BoilerRelay.IsOff().ShouldBeTrue();
        context.Logger.CountMessagesContaining("reported switching the boiler relay on as failed").ShouldBe(1);

        context.AdvanceSeconds((int)HeatingControlService.RelayReportGrace.TotalSeconds);
        await context.Service.EvaluateAllSchedules("later check");
        context.BoilerRelay.IsOn().ShouldBeTrue();
    }

    [TestMethod]
    public async Task RelayMode_TurnsOnWhenTheCombinedDeficitReachesThreeDegrees()
    {
        // Living room 2 degrees short plus bedroom 2 one degree short: neither would do it alone.
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 17, bedroom2Target: 16);

        await context.Service.EvaluateAllSchedules("unit test");

        context.BoilerRelay.ToggleCount.ShouldBe(1);
        context.Logger.CountMessagesContaining("Boiler turned ON").ShouldBe(1);
    }

    [TestMethod]
    public async Task RelayMode_StaysOffWhenTheCombinedDeficitIsUnderThreeDegrees()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 17, bedroom2Target: 15.8);

        await context.Service.EvaluateAllSchedules("unit test");

        context.BoilerRelay.ToggleCount.ShouldBe(0, "2.8 degrees in total is under the threshold");
    }

    [TestMethod]
    public async Task RelayMode_OneRoomThreeDegreesShortIsEnough()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 18, bedroom2Target: 15);

        await context.Service.EvaluateAllSchedules("unit test");

        context.BoilerRelay.ToggleCount.ShouldBe(1, "the threshold is inclusive");
    }

    [TestMethod]
    public async Task RelayMode_ARoomWhoseValveItsRulesHoldOffAddsNoDemand()
    {
        // The living room alone is 3 degrees short, enough to start the boiler, but its valve's rules
        // need someone in the den and nobody is, so the valve cannot take heat and the room adds nothing.
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 18, bedroom2Target: 15);
        context.DeviceSettings.Settings.Heating!.DeviceRules = new()
        {
            [context.LivingRoomThermostat.EntityId] = new DeviceRulesDto { Presence = new PresenceRuleDto { Sources = ["den"] } }
        };

        await context.Service.EvaluateAllSchedules("unit test");

        context.BoilerRelay.ToggleCount.ShouldBe(0);
        context.LivingRoomThermostat.TargetTemperature.ShouldBe(10, "the held-off valve is left closed");
    }

    [TestMethod]
    public async Task RelayMode_ARoomThatIsTooHotIsDisregardedNotSubtracted()
    {
        // Living room is 5 degrees over target. If that counted as -5 it would cancel the bedroom's
        // 3-degree deficit and the boiler would stay off.
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 10, bedroom2Target: 18);

        await context.Service.EvaluateAllSchedules("unit test");

        context.BoilerRelay.ToggleCount.ShouldBe(1);
    }

    [TestMethod]
    public async Task RelayMode_StaysOnUntilEveryRoomIsAtItsTarget()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 18, bedroom2Target: 15);

        await context.Service.EvaluateAllSchedules("cold");
        context.BoilerRelay.ToggleCount.ShouldBe(1);

        // Down to a 1 degree deficit: well under the 3 degrees it took to start, but not zero.
        context.AdvanceMinutes(30);
        context.LivingRoomTemperature.State = 17;
        await context.Service.EvaluateAllSchedules("warming");
        context.BoilerRelay.ToggleCount.ShouldBe(1, "the boiler only turns off when the deficit is gone");

        context.AdvanceMinutes(15);
        context.LivingRoomTemperature.State = 18;
        await context.Service.EvaluateAllSchedules("at target");
        context.BoilerRelay.ToggleCount.ShouldBe(1, "at its target the room still calls, until 0.2 above it");

        context.LivingRoomTemperature.State = 18.2;
        await context.Service.EvaluateAllSchedules("at the top of its band");
        context.BoilerRelay.ToggleCount.ShouldBe(2, "no room is calling any more");
        context.Logger.CountMessagesContaining("Boiler turned OFF").ShouldBe(1);
    }

    // TRV battery (owner, 2026-10-19): a valve opened with the boiler off heats nothing.

    [TestMethod]
    public async Task RelayMode_ValvesStayShutWhileTheBoilerStaysOff()
    {
        // 2.8 degrees short in total: under the threshold, so no boiler and no hot water.
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 17, bedroom2Target: 15.8);

        await context.Service.EvaluateAllSchedules("rooms short, under the threshold");
        await context.Service.EvaluateAllSchedules("next cycle");

        context.BoilerRelay.ToggleCount.ShouldBe(0);
        context.ValvesAreShut().ShouldBeTrue("opening a valve the boiler is not feeding only spends its battery");
        context.LivingRoomThermostat.SetCount.ShouldBe(0, "the valves were not touched at all");
        context.Bedroom2Thermostat.SetCount.ShouldBe(0);
    }

    [TestMethod]
    public async Task RelayMode_ValvesOpenInThePassThatTurnsTheBoilerOn()
    {
        BoilerTestContext context = BoilerTestContext.Create(BoilerControlPath.Relay);

        await context.Service.EvaluateAllSchedules("cold");

        context.BoilerRelay.ToggleCount.ShouldBe(1);
        context.ValvesAreOpen().ShouldBeTrue("they open straight after the press, not on the next cycle");
    }

    [TestMethod]
    public async Task BoilerThermostatMode_OpensValvesWithoutWaitingForTheBoiler()
    {
        // The boiler thermostat may be running the boiler, and the app cannot tell, so valves follow their
        // rooms as they always have.
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.BoilerThermostat, livingRoomTarget: 17, bedroom2Target: 15.8);

        await context.Service.EvaluateAllSchedules("rooms short");

        context.ValvesAreOpen().ShouldBeTrue();
    }

    [TestMethod]
    public async Task WaitingForTheBoiler_NeverShutsAValveThatIsAlreadyOpen()
    {
        // The valves opened under the boiler thermostat. Switching to the relay with the rooms 2.8
        // degrees short leaves the boiler off, but shutting the valves for that would be a wasted move.
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.BoilerThermostat, livingRoomTarget: 17, bedroom2Target: 15.8);
        await context.Service.EvaluateAllSchedules("on the boiler thermostat");
        context.ValvesAreOpen().ShouldBeTrue();
        int setsBefore = context.LivingRoomThermostat.SetCount + context.Bedroom2Thermostat.SetCount;

        context.DeviceSettings.SetBoilerControlPath(BoilerControlPath.Relay);
        await context.Service.EvaluateAllSchedules("switched to the relay");
        await context.Service.EvaluateAllSchedules("next cycle");

        context.BoilerRelay.ToggleCount.ShouldBe(0);
        context.ValvesAreOpen().ShouldBeTrue();
        (context.LivingRoomThermostat.SetCount + context.Bedroom2Thermostat.SetCount).ShouldBe(setsBefore);
    }

    [TestMethod]
    public async Task ARestartWithTheRelayOn_DoesNotShutAndReopenTheValves()
    {

        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 20, bedroom2Target: 20, relayOn: true);

        await context.Service.EvaluateAllSchedules("app startup");

        context.BoilerRelay.ToggleCount.ShouldBe(0, "the boiler is already on");
        context.ValvesAreOpen().ShouldBeTrue();
        context.LivingRoomThermostat.SetCount.ShouldBe(1, "opened once, the boiler being on already, with no shut-then-open on the way");
    }

    // The boiler goes off once no room is calling, and valves are only moved when there may be hot water
    // behind them (owner, 2026-10-19).

    [TestMethod]
    public async Task TheBoilerTurnsOff_WhenNoRoomIsCalling_EvenWithOneAFractionShort()
    {
        // As on 2026-10-19: a boost ends and Bedroom 3 is left 0.1 degrees short. Too little to open its
        // valve, so it must not hold the boiler on with every valve shut.
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 18, bedroom2Target: 15.1);
        await context.Service.EvaluateAllSchedules("living room 3 degrees short");
        context.BoilerRelay.ToggleCount.ShouldBe(1);

        context.AdvanceMinutes(30);
        context.LivingRoomTemperature.State = 18.2;
        await context.Service.EvaluateAllSchedules("living room at the top of its band, bedroom 2 still 0.1 short");

        context.BoilerRelay.ToggleCount.ShouldBe(2, "bedroom 2 never started calling, so nothing needs the boiler");
        context.Logger.CountMessagesContaining("Boiler turned OFF").ShouldBe(1);
    }

    [TestMethod]
    public async Task ARoomThatStartedCalling_KeepsTheBoilerOnUntilItReachesItsTarget()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 18, bedroom2Target: 15);
        await context.Service.EvaluateAllSchedules("cold");

        context.LivingRoomTemperature.State = 17.9;
        await context.Service.EvaluateAllSchedules("0.1 short, still calling");

        context.BoilerRelay.ToggleCount.ShouldBe(1, "a room that is warming carries on until it gets there");
    }

    // The boiler follows the room's valve: on at the target less 0.2, off at the target plus 0.2 (owner, 2026-11-14). It
    // used to stop at the target, so a small room in use (Bedroom 3, overnight) started the boiler 5-7 times a night.
    [TestMethod]
    public async Task ARoomThatStartedCalling_KeepsTheBoilerOnPastItsTarget_UntilTheTopOfItsBand()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 18, bedroom2Target: 15);
        await context.Service.EvaluateAllSchedules("cold");
        context.BoilerRelay.ToggleCount.ShouldBe(1);

        context.AdvanceMinutes(30);
        context.LivingRoomTemperature.State = 18;
        await context.Service.EvaluateAllSchedules("at its target");
        context.BoilerRelay.ToggleCount.ShouldBe(1, "still calling: its valve would still be open");

        context.LivingRoomTemperature.State = 18.1;
        await context.Service.EvaluateAllSchedules("just over its target");
        context.BoilerRelay.ToggleCount.ShouldBe(1);

        context.LivingRoomTemperature.State = 18.2;
        await context.Service.EvaluateAllSchedules("at the top of its band");
        context.BoilerRelay.ToggleCount.ShouldBe(2, "its valve shuts here, so it stops calling");
    }

    [TestMethod]
    public async Task ARoomBetweenItsTargetAndTheTopOfItsBand_DoesNotStartTheBoiler()
    {
        // Calling carries a run on; it is not a reason to begin one. This room is above its target with the boiler off.
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 18, bedroom2Target: 15);
        await context.Service.EvaluateAllSchedules("cold");
        context.AdvanceMinutes(30);
        context.LivingRoomTemperature.State = 18.2;
        await context.Service.EvaluateAllSchedules("done");
        context.BoilerRelay.ToggleCount.ShouldBe(2);

        context.AdvanceMinutes(30);
        context.LivingRoomTemperature.State = 18.1;
        await context.Service.EvaluateAllSchedules("cooled a little, inside its band");

        context.BoilerRelay.ToggleCount.ShouldBe(2, "a room 0.1 above its target is not short of it");
    }

    [TestMethod]
    public async Task TurningTheBoilerOff_LeavesTheValvesWhereTheyAre()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 18, bedroom2Target: 15);
        await context.Service.EvaluateAllSchedules("cold");
        context.LivingRoomThermostat.TargetTemperature.GetValueOrDefault().ShouldBeGreaterThan(context.LivingRoomThermostat.CurrentTemperature.GetValueOrDefault());
        int setsWhileOn = context.LivingRoomThermostat.SetCount;

        // Warm enough that, with the boiler on, its valve would be shut.
        context.AdvanceMinutes(30);
        context.LivingRoomTemperature.State = 18.5;
        await context.Service.EvaluateAllSchedules("warm, boiler off");
        await context.Service.EvaluateAllSchedules("next cycle");

        context.BoilerRelay.ToggleCount.ShouldBe(2);
        context.LivingRoomThermostat.SetCount.ShouldBe(setsWhileOn, "with the boiler off, shutting the valve would spend its battery for nothing");
    }

    [TestMethod]
    public async Task TurningTheBoilerOn_BringsAValveLeftOpenInAWarmRoomIntoLine()
    {
        // The living room is warm but its valve was left open when the boiler last went off.
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 10, bedroom2Target: 20);
        context.LivingRoomThermostat.SetTargetTemperature(20);
        context.Bedroom2Temperature.State = 25;
        await context.Service.EvaluateAllSchedules("nothing calling");
        context.BoilerRelay.ToggleCount.ShouldBe(0);
        context.LivingRoomThermostat.TargetTemperature.ShouldBe(20, "left alone while the boiler is off");

        context.Bedroom2Temperature.State = 15;
        await context.Service.EvaluateAllSchedules("bedroom 2 calls for heat");

        context.BoilerRelay.ToggleCount.ShouldBe(1);
        context.LivingRoomThermostat.TargetTemperature.GetValueOrDefault().ShouldBeLessThan(context.LivingRoomThermostat.CurrentTemperature.GetValueOrDefault(),
            "with hot water flowing, the warm room's valve is shut in the same pass");
        context.Bedroom2Thermostat.TargetTemperature.GetValueOrDefault().ShouldBeGreaterThan(context.Bedroom2Thermostat.CurrentTemperature.GetValueOrDefault());
    }

    // Den radiator 1, 2026-11-15: shut at 18 °C (its 23.3 °C reading - 5) the evening before, it had cooled to a reading
    // of 17.3 °C by the time the den called for heat. "Setpoint at or above the reading" counted it open, so it was
    // never sent open, and the TRV, 0.7 °C under its setpoint, sat idle for 5 hours (HOME-ASSISTANT.md gotcha 39).

    [TestMethod]
    public async Task AValveWhoseShutSetpointTheRoomHasCooledPast_IsStillSentOpen()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 20, bedroom2Target: 20);
        context.LivingRoomThermostat.CurrentTemperature = 17.3;
        context.LivingRoomThermostat.SetTargetTemperature(18);

        await context.Service.EvaluateAllSchedules("the room calls for heat");

        context.LivingRoomThermostat.TargetTemperature.ShouldBe(17.3 + HeatingControlService.ValveCommandOffset,
            "a setpoint barely above the reading does not make a TRV heat, so the valve is sent open");
    }

    [TestMethod]
    public async Task AValveClearlyOpen_IsNotSentOpenAgain()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 20, bedroom2Target: 20);
        context.LivingRoomThermostat.CurrentTemperature = 17;
        context.LivingRoomThermostat.SetTargetTemperature(17 + HeatingControlService.ValveOpenMargin);
        context.LivingRoomThermostat.SetCount = 0;

        await context.Service.EvaluateAllSchedules("the room calls for heat");

        context.LivingRoomThermostat.SetCount.ShouldBe(0, "a setpoint the margin above the reading is open already, and each command costs TRV battery");
    }

    [TestMethod]
    public async Task AValveWhoseSetpointEqualsItsReading_IsSentShut()
    {
        // Warm rooms, with bedroom 2 calling so that the boiler is on and valves move.
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 10, bedroom2Target: 20);
        context.LivingRoomThermostat.CurrentTemperature = 16;
        context.LivingRoomThermostat.SetTargetTemperature(16);

        await context.Service.EvaluateAllSchedules("bedroom 2 calls for heat");

        context.LivingRoomThermostat.TargetTemperature.ShouldBe(16 - HeatingControlService.ValveCommandOffset,
            "a TRV at its setpoint sometimes heats, so a valve meant to be shut is sent shut");
    }

    [TestMethod]
    public async Task AValveWithNoReadingOfItsOwn_IsSentNothing()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 20, bedroom2Target: 20);
        context.LivingRoomThermostat.CurrentTemperature = null;
        context.LivingRoomThermostat.SetCount = 0;

        await context.Service.EvaluateAllSchedules("the room calls for heat");

        context.LivingRoomThermostat.SetCount.ShouldBe(0, "with no reading there is nothing to set it relative to (it used to be sent 5 °C)");
    }

    // A room someone is in starts the boiler whatever the total deficit, like a boost (owner, 2026-10-19: the den's
    // TV was on and its 21 °C "in use" track active, but 1 °C short on its own never started the boiler).

    [TestMethod]
    public async Task AnOccupiedRoom_StartsTheBoilerUnderTheThreshold()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 15, bedroom2Target: 15);
        context.GiveLivingRoomAnInUseTrack(16);
        context.Presence.SetRoomValue("Living room", true);

        await context.Service.EvaluateAllSchedules("TV on");

        context.BoilerRelay.ToggleCount.ShouldBe(1, "one degree short is under 3, but someone is in the room");
        context.Logger.CountMessagesContaining("in use: Living room").ShouldBe(1);
        context.ValvesAreShut().ShouldBeFalse();
    }

    [TestMethod]
    public async Task TheSameRoomEmpty_WaitsForTheThreshold()
    {
        // Nobody in: the "not in use" track applies, the room is at its target and nothing calls.
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 15, bedroom2Target: 15);
        context.GiveLivingRoomAnInUseTrack(16);
        context.Presence.SetRoomValue("Living room", false);

        await context.Service.EvaluateAllSchedules("TV off");

        context.BoilerRelay.ToggleCount.ShouldBe(0);
    }

    [TestMethod]
    public async Task AnEmptyRoomShort_OfItsOrdinaryTarget_StillWaitsForTheThreshold()
    {
        // 1 degree short on an ordinary track (no presence condition): no one is known to be there.
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 16, bedroom2Target: 15);

        await context.Service.EvaluateAllSchedules("schedule");

        context.BoilerRelay.ToggleCount.ShouldBe(0);
    }

    [TestMethod]
    public async Task AnOccupiedRoomAlmostAtTarget_DoesNotStartTheBoiler()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 15, bedroom2Target: 15);
        context.GiveLivingRoomAnInUseTrack(15.1);
        context.Presence.SetRoomValue("Living room", true);

        await context.Service.EvaluateAllSchedules("TV on, room nearly warm");

        context.BoilerRelay.ToggleCount.ShouldBe(0, "0.1 degrees short is inside the band where its valve would not open");
    }

    [TestMethod]
    [DataRow(45, 1, DisplayName = "45 minutes' pre-heat: the 12:30 track has started for this valve")]
    [DataRow(15, 0, DisplayName = "15 minutes' pre-heat: not yet")]
    public async Task AValvesPreHeat_CallsForTheBoilerEarly(int preHeatMinutes, int presses)
    {
        // At 12:00 the living room is 15 °C on a 15 °C track, with 21 °C from 12:30: 6 degrees short once its
        // valve starts pre-heating.
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 15, bedroom2Target: 15);
        context.Rooms[0].ScheduleTracks =
        [
            new HeatingScheduleTrack { Id = 1, TargetTime = new TimeOnly(0, 0), Temperature = 15 },
            new HeatingScheduleTrack { Id = 2, TargetTime = new TimeOnly(12, 30), Temperature = 21 }
        ];
        context.DeviceSettings.Settings.Heating!.DeviceRules = new()
        {
            [context.LivingRoomThermostat.EntityId] = new DeviceRulesDto { PreHeatMinutes = preHeatMinutes }
        };

        await context.Service.EvaluateAllSchedules("unit test");

        context.BoilerRelay.ToggleCount.ShouldBe(presses);
    }

    // A room about to stop needing heat does not start the boiler (owner, 2026-11-03). Bedroom 3 ran it for 61 seconds
    // the night before: 0.3 °C short of 19 °C at 22:58:59, with its target falling to 18 °C at 23:00.

    [TestMethod]
    public async Task TheNightOfThe61SecondRun_StartsOnlyWhenTheRoomReallyNeedsIt()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 15, bedroom2Target: 15);
        context.Rooms[0].ScheduleTracks =
        [
            new HeatingScheduleTrack { Id = 1, TargetTime = new TimeOnly(0, 0), Temperature = 17, Conditions = ConditionType.RoomNotInUse },
            new HeatingScheduleTrack { Id = 2, TargetTime = new TimeOnly(19, 0), Temperature = 19, Conditions = ConditionType.RoomInUse },
            new HeatingScheduleTrack { Id = 3, TargetTime = new TimeOnly(23, 0), Temperature = 18, Conditions = ConditionType.RoomInUse }
        ];
        context.Presence.SetRoomValue("Living room", true);
        context.LivingRoomTemperature.State = 18.7;

        context.SetClock(22, 59);
        await context.Service.EvaluateAllSchedules("bedroom 3 temperature changed");
        context.BoilerRelay.ToggleCount.ShouldBe(0, "18.7 °C is already past the 18 °C that starts at 23:00");

        context.SetClock(23, 0);
        await context.Service.EvaluateAllSchedules("stick lights switched");
        context.BoilerRelay.ToggleCount.ShouldBe(0);

        context.AdvanceMinutes(114);
        context.LivingRoomTemperature.State = 17.7;
        await context.Service.EvaluateAllSchedules("bedroom 3 temperature changed");
        context.BoilerRelay.ToggleCount.ShouldBe(1, "at 00:54 the room is 0.3 °C short of the 18 °C that carries over from 23:00");
    }

    [TestMethod]
    [DataRow(3, 0, DisplayName = "Target drops in 3 minutes: held back")]
    [DataRow(5, 0, DisplayName = "Target drops in exactly 5 minutes: held back")]
    [DataRow(6, 1, DisplayName = "Target drops in 6 minutes: starts")]
    public async Task ATargetAboutToDrop_HoldsBackTheStart_OnlyWithinTheLookAhead(int minutesAway, int starts)
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 15, bedroom2Target: 15);
        context.SetClock(12, 0);
        context.GiveLivingRoomAnInUseTargetThatChanges(16, new TimeOnly(12, minutesAway), 14);
        context.Presence.SetRoomValue("Living room", true);

        await context.Service.EvaluateAllSchedules("unit test");

        context.BoilerRelay.ToggleCount.ShouldBe(starts);
    }

    [TestMethod]
    public async Task ATargetDroppingButStillAboveTheRoom_StillStartsTheBoiler()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 15, bedroom2Target: 15);
        context.SetClock(12, 0);
        context.GiveLivingRoomAnInUseTargetThatChanges(17, new TimeOnly(12, 3), 16);
        context.Presence.SetRoomValue("Living room", true);

        await context.Service.EvaluateAllSchedules("unit test");

        context.BoilerRelay.ToggleCount.ShouldBe(1, "the room at 15 °C is still short of 16 °C after the drop");
    }

    [TestMethod]
    public async Task ATargetAboutToDropAcrossMidnight_HoldsBackTheStart()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 15, bedroom2Target: 15);
        context.SetClock(23, 58);
        context.Rooms[0].ScheduleTracks =
        [
            new HeatingScheduleTrack { Id = 1, TargetTime = new TimeOnly(0, 2), Temperature = 14, Conditions = ConditionType.RoomInUse },
            new HeatingScheduleTrack { Id = 2, TargetTime = new TimeOnly(19, 0), Temperature = 16, Conditions = ConditionType.RoomInUse }
        ];
        context.Presence.SetRoomValue("Living room", true);

        await context.Service.EvaluateAllSchedules("unit test");

        context.BoilerRelay.ToggleCount.ShouldBe(0);
    }

    [TestMethod]
    [DataRow(20, 1, DisplayName = "Another room 5 °C short: starts for that room")]
    [DataRow(16, 0, DisplayName = "Another room 1 °C short: the room about to drop adds nothing to the total")]
    public async Task ARoomAboutToDrop_AddsNothingToTheTotal(double bedroom2Target, int starts)
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 15, bedroom2Target: bedroom2Target);
        context.SetClock(12, 0);
        context.Rooms[0].ScheduleTracks =
        [
            new HeatingScheduleTrack { Id = 1, TargetTime = new TimeOnly(0, 0), Temperature = 20 },
            new HeatingScheduleTrack { Id = 2, TargetTime = new TimeOnly(12, 3), Temperature = 14 }
        ];

        await context.Service.EvaluateAllSchedules("unit test");

        context.BoilerRelay.ToggleCount.ShouldBe(starts);
    }

    [TestMethod]
    public async Task ABoilerAlreadyOn_CarriesOnUntilTheTargetReallyDrops()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 15, bedroom2Target: 15);
        context.SetClock(12, 0);
        context.GiveLivingRoomAnInUseTargetThatChanges(16, new TimeOnly(12, 10), 14);
        context.Presence.SetRoomValue("Living room", true);
        await context.Service.EvaluateAllSchedules("started well before the drop");
        context.BoilerRelay.IsOn().ShouldBeTrue();

        context.SetClock(12, 7);
        await context.Service.EvaluateAllSchedules("inside the look-ahead");
        context.BoilerRelay.IsOn().ShouldBeTrue("the look-ahead only holds back a start");

        context.SetClock(12, 10);
        await context.Service.EvaluateAllSchedules("the target has dropped");
        context.BoilerRelay.IsOn().ShouldBeFalse();
    }

    [TestMethod]
    public async Task HoldingBackAStart_IsLoggedOncePerSpell()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 15, bedroom2Target: 15);
        context.SetClock(12, 0);
        context.GiveLivingRoomAnInUseTargetThatChanges(16, new TimeOnly(12, 3), 14);
        context.Presence.SetRoomValue("Living room", true);

        await context.Service.EvaluateAllSchedules("first pass");
        await context.Service.EvaluateAllSchedules("second pass");

        context.Logger.CountMessagesContaining("Room Living room is not counted towards starting the boiler: its schedule is about to change to 14°C").ShouldBe(1);
    }

    [TestMethod]
    public async Task ABoost_IsNotHeldBackByAScheduleDropItReplaces()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 15, bedroom2Target: 15);
        context.SetClock(12, 0);
        context.GiveLivingRoomAnInUseTargetThatChanges(16, new TimeOnly(12, 3), 14);
        context.BoostLivingRoom(20);

        await context.Service.EvaluateAllSchedules("boost");

        context.BoilerRelay.ToggleCount.ShouldBe(1, "the boost runs for an hour, whatever the schedule does in the next few minutes");
    }

    [TestMethod]
    [DataRow(3, 14, 0, DisplayName = "Boost ends in 3 minutes, schedule then satisfied: held back")]
    [DataRow(5, 14, 0, DisplayName = "Boost ends in exactly 5 minutes, schedule then satisfied: held back")]
    [DataRow(6, 14, 1, DisplayName = "Boost ends in 6 minutes: starts")]
    [DataRow(3, 18, 1, DisplayName = "Boost ends in 3 minutes, schedule still wants heat: starts")]
    public async Task ABoostAboutToEnd_StartsTheBoilerOnlyIfTheRoomWillStillWantHeat(int boostMinutesLeft, double scheduleAfterwards, int starts)
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: scheduleAfterwards, bedroom2Target: 15);
        context.SetClock(12, 0);
        context.BoostLivingRoom(20, boostMinutesLeft);

        await context.Service.EvaluateAllSchedules("boost");

        context.BoilerRelay.ToggleCount.ShouldBe(starts);
    }

    // The UI shows what the app has the boiler doing, in relay mode (owner, 2026-10-19).

    [TestMethod]
    public async Task TheBoilersBelief_IsUploadedWithTheRoomStates()
    {
        BoilerTestContext context = BoilerTestContext.Create(BoilerControlPath.Relay);

        await context.Service.EvaluateAllSchedules("cold");

        BoilerStateDto boiler = context.LastUploadedBoiler()!;
        boiler.AppControlsBoiler.ShouldBeTrue();
        boiler.BelievedOn.ShouldBeTrue();
        boiler.Since.ShouldNotBeNull();
    }

    [TestMethod]
    public async Task TheValveExercise_ShowsTheBoilerOnStraightAway()
    {
        // Evaluations wait for the exercise, so without its own upload the UI would show the boiler off throughout.
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 10, bedroom2Target: 10);
        await context.Service.EvaluateAllSchedules("warm, boiler off");
        context.LastUploadedBoiler()!.BelievedOn.ShouldBeFalse();

        await context.Service.StartValveExerciseAsync("unit test");

        context.LastUploadedBoiler()!.BelievedOn.ShouldBeTrue();
    }

    [TestMethod]
    public async Task OnTheBoilerThermostat_TheAppDoesNotClaimTheBoiler()
    {
        BoilerTestContext context = BoilerTestContext.Create(BoilerControlPath.BoilerThermostat);

        await context.Service.EvaluateAllSchedules("cold");

        BoilerStateDto boiler = context.LastUploadedBoiler()!;
        boiler.AppControlsBoiler.ShouldBeFalse();
        boiler.BelievedOn.ShouldBeFalse();
        boiler.Since.ShouldBeNull();
    }

    // The monthly valve exercise (owner, 2026-10-19, after a TRV seized from not moving for months).

    [TestMethod]
    public async Task Exercise_FlipsEveryValve_RunsTheBoiler_ThenPutsItAllBack()
    {
        // Warm rooms, so nothing needs heat; the living room's valve happens to be open and bedroom 2's shut.
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 10, bedroom2Target: 10);
        context.LivingRoomThermostat.SetTargetTemperature(20);

        (await context.Service.StartValveExerciseAsync("unit test")).ShouldBeTrue();

        context.BoilerRelay.ToggleCount.ShouldBe(1, "the boiler is run for the exercise");
        context.LivingRoomThermostat.TargetTemperature.ShouldBe(10, "the open valve is shut");
        context.Bedroom2Thermostat.TargetTemperature.ShouldBe(20, "the shut valve is opened");

        await context.Service.RestoreValvesAfterExerciseAsync();
        context.LivingRoomThermostat.TargetTemperature.ShouldBe(20, "put back to its exact setpoint");
        context.Bedroom2Thermostat.TargetTemperature.ShouldBe(10);

        context.AdvanceMinutes((int)HeatingControlService.ValveExerciseBoilerFor.TotalMinutes);
        await context.Service.EndValveExerciseAsync();
        context.BoilerRelay.ToggleCount.ShouldBe(2, "nothing needs heat, so the boiler goes off again");
        context.Logger.CountMessagesContaining("Boiler turned OFF after the valve exercise").ShouldBe(1);
    }

    [TestMethod]
    public async Task Exercise_IsSkippedWhenTheBoilerIsAlreadyOn()
    {
        // The heating is evidently working, so that month's exercise is skipped.

        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 20, bedroom2Target: 20, relayOn: true);

        (await context.Service.StartValveExerciseAsync("unit test")).ShouldBeFalse();

        context.BoilerRelay.ToggleCount.ShouldBe(0);
        context.LivingRoomThermostat.SetCount.ShouldBe(0, "no valve is moved either");
        context.Logger.CountMessagesContaining("Valve exercise skipped").ShouldBe(1);
    }

    [TestMethod]
    public async Task DuringTheExercise_NormalEvaluationsWait()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 10, bedroom2Target: 10);
        await context.Service.StartValveExerciseAsync("unit test");
        int sets = context.LivingRoomThermostat.SetCount + context.Bedroom2Thermostat.SetCount;

        // Warm rooms with the boiler on would normally shut the opened valves and turn the boiler off.
        await context.Service.EvaluateAllSchedules("temperature changed mid-exercise");

        (context.LivingRoomThermostat.SetCount + context.Bedroom2Thermostat.SetCount).ShouldBe(sets);
        context.BoilerRelay.ToggleCount.ShouldBe(1);
    }

    [TestMethod]
    public async Task Exercise_LeavesTheBoilerOnWhenTheRoomsNeedIt()
    {
        // Cold rooms that had not yet been evaluated: once the exercise ends they want the boiler anyway.
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 20, bedroom2Target: 20);
        await context.Service.StartValveExerciseAsync("unit test");
        await context.Service.RestoreValvesAfterExerciseAsync();

        await context.Service.EndValveExerciseAsync();

        context.BoilerRelay.ToggleCount.ShouldBe(1, "no off-then-on again: it stays on");
        context.Logger.CountMessagesContaining("Boiler left ON after the valve exercise").ShouldBe(1);
        context.ValvesAreOpen().ShouldBeTrue("and normal control opens the cold rooms' valves");
    }

    [TestMethod]
    public async Task OnTheBoilerThermostat_OnlyTheValvesAreExercised()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.BoilerThermostat, livingRoomTarget: 10, bedroom2Target: 10);

        (await context.Service.StartValveExerciseAsync("unit test")).ShouldBeTrue();

        context.BoilerRelay.ToggleCount.ShouldBe(0, "the app cannot drive the boiler in that mode");
        context.ValvesAreOpen().ShouldBeTrue();

        await context.Service.RestoreValvesAfterExerciseAsync();
        await context.Service.EndValveExerciseAsync();
        context.ValvesAreShut().ShouldBeTrue();
        context.BoilerRelay.ToggleCount.ShouldBe(0);
    }

    // A boost starts the boiler whatever the total deficit (owner, 2026-10-19).

    [TestMethod]
    public async Task ABoost_StartsTheBoilerUnderTheThreshold()
    {
        // Both rooms are at their scheduled 15 degrees; the living room is boosted to 16.
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 15, bedroom2Target: 15);
        context.BoostLivingRoom(16);

        await context.Service.EvaluateAllSchedules("boost started");

        context.BoilerRelay.ToggleCount.ShouldBe(1, "one degree short is far under 3, but a boost overrides the threshold");
        context.Logger.CountMessagesContaining("boost running in Living room").ShouldBe(1);
        context.LivingRoomThermostat.TargetTemperature.GetValueOrDefault().ShouldBeGreaterThan(context.LivingRoomThermostat.CurrentTemperature.GetValueOrDefault());
    }

    // A boost with a "ready by" time follows the schedule until the radiator must start to be there on time.

    private static InMemoryWarmUpRateStore StoreWhereTheLivingRoomWarmsAt(double degreesPerHour)
    {
        string entityId = BoilerTestContext.Create(BoilerControlPath.Relay).LivingRoomThermostat.EntityId;
        return new InMemoryWarmUpRateStore().With(entityId, degreesPerHour);
    }

    [TestMethod]
    public async Task AReadyByBoost_StartsTheRadiatorWhenItsWarmUpRateSaysTheRoomNeedsToBeThere()
    {
        // 15 °C to 19 °C is 4 degrees, 2 °C an hour: two hours. Due in four, so it must start in two.
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(
            BoilerControlPath.Relay, livingRoomTarget: 15, bedroom2Target: 15, warmUpStore: StoreWhereTheLivingRoomWarmsAt(2));
        context.BoostLivingRoomReadyBy(19, readyInMinutes: 240);

        await context.Service.EvaluateAllSchedules("boost set");
        context.BoilerRelay.ToggleCount.ShouldBe(0, "the boost is four hours away: the schedule applies until then");
        context.LivingRoomValveIsOpen().ShouldBeFalse();

        context.AdvanceMinutes(119);
        await context.Service.EvaluateAllSchedules("one minute too early");
        context.BoilerRelay.ToggleCount.ShouldBe(0);
        context.LivingRoomValveIsOpen().ShouldBeFalse();

        context.AdvanceMinutes(1);
        await context.Service.EvaluateAllSchedules("two hours before");
        context.BoilerRelay.ToggleCount.ShouldBe(1, "a pre-heating radiator starts the boiler like a boost, whatever the total deficit");
        context.LivingRoomValveIsOpen().ShouldBeTrue();
        context.LivingRoomThermostat.TargetTemperature.GetValueOrDefault().ShouldBeGreaterThan(18);
    }

    [TestMethod]
    public async Task AReadyByBoost_AMeasuredRateGoesByHowFarTheRoomHasToRise()
    {
        // At 2 °C an hour a one degree rise needs 30 minutes, not two hours.
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(
            BoilerControlPath.Relay, livingRoomTarget: 15, bedroom2Target: 15, warmUpStore: StoreWhereTheLivingRoomWarmsAt(2));
        context.BoostLivingRoomReadyBy(16, readyInMinutes: 60);

        context.AdvanceMinutes(29);
        await context.Service.EvaluateAllSchedules("31 minutes before");
        context.LivingRoomValveIsOpen().ShouldBeFalse();

        context.AdvanceMinutes(1);
        await context.Service.EvaluateAllSchedules("30 minutes before");
        context.LivingRoomValveIsOpen().ShouldBeTrue();
    }

    [TestMethod]
    public async Task AReadyByBoost_WithNoMeasuredRate_StartsTheDefaultThirtyMinutesAhead()
    {
        // No warm-ups measured yet: a radiator starts its default 30 minutes ahead.
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 15, bedroom2Target: 15);
        context.BoostLivingRoomReadyBy(19, readyInMinutes: 120);

        context.AdvanceMinutes(89);
        await context.Service.EvaluateAllSchedules("31 minutes before");
        context.LivingRoomValveIsOpen().ShouldBeFalse();

        context.AdvanceMinutes(1);
        await context.Service.EvaluateAllSchedules("30 minutes before");
        context.LivingRoomValveIsOpen().ShouldBeTrue();
    }

    [TestMethod]
    public async Task AReadyByBoost_OnceStarted_CarriesOnAsTheRoomWarmsAndTheEstimateShrinks()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(
            BoilerControlPath.Relay, livingRoomTarget: 15, bedroom2Target: 15, warmUpStore: StoreWhereTheLivingRoomWarmsAt(2));
        context.BoostLivingRoomReadyBy(19, readyInMinutes: 120);

        await context.Service.EvaluateAllSchedules("starts now");
        context.LivingRoomValveIsOpen().ShouldBeTrue();

        // The room warms to 18 with 45 minutes to go: one more degree is 30 minutes, which would not have started it.
        context.AdvanceMinutes(75);
        context.LivingRoomTemperature.State = 18;
        context.SetRadiatorValveReadings(18);
        await context.Service.EvaluateAllSchedules("part-way");

        context.LivingRoomValveIsOpen().ShouldBeTrue("it carries on until the boost holds");
    }

    [TestMethod]
    public async Task AReadyByBoost_HoldsItsTemperatureFromTheReadyByTimeUntilItEnds()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(
            BoilerControlPath.Relay, livingRoomTarget: 15, bedroom2Target: 15, warmUpStore: StoreWhereTheLivingRoomWarmsAt(2));
        context.BoostLivingRoomReadyBy(19, readyInMinutes: 120, holdMinutes: 60);

        await context.Service.EvaluateAllSchedules("pre-heat starts");
        context.LivingRoomValveIsOpen().ShouldBeTrue();

        context.AdvanceMinutes(120);
        context.LivingRoomTemperature.State = 19;
        context.SetRadiatorValveReadings(19);
        await context.Service.EvaluateAllSchedules("ready by time, room at 19");
        context.LivingRoomThermostat.TargetTemperature.GetValueOrDefault().ShouldBeGreaterThanOrEqualTo(19, "the boost now holds 19 °C, and the valve is open at it");

        context.LivingRoomTemperature.State = 18.5;
        context.SetRadiatorValveReadings(18.5);
        await context.Service.EvaluateAllSchedules("room cooled during the hold");
        context.LivingRoomValveIsOpen().ShouldBeTrue("it is held at 19 °C until the boost ends");

        context.AdvanceMinutes(61);
        await context.Service.EvaluateAllSchedules("boost over");
        // The room is at 18.5 °C against the schedule's 15 °C: nothing calls for heat, so the boiler goes off. (A valve is
        // left where it is while the boiler is off, see _valvesWaitForBoiler.)
        context.BoilerRelay.IsOn().ShouldBeFalse("the schedule's 15 °C applies again");
    }

    [TestMethod]
    public async Task AReadyByBoost_NeverPreCoolsTheRoom()
    {
        // The boost is cooler than the schedule's 18 °C, so nothing starts early; the schedule still applies until ready-by.
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(
            BoilerControlPath.Relay, livingRoomTarget: 18, bedroom2Target: 15, warmUpStore: StoreWhereTheLivingRoomWarmsAt(2));
        context.BoostLivingRoomReadyBy(16, readyInMinutes: 60);

        await context.Service.EvaluateAllSchedules("boost set");

        context.Logger.CountMessagesContaining("due by").ShouldBe(0);
        context.LivingRoomThermostat.TargetTemperature.GetValueOrDefault().ShouldBeGreaterThan(15, "the schedule's 18 °C is what the valve is working to");
    }

    [TestMethod]
    public async Task ABoostTheRoomHasAlmostReached_DoesNotStartTheBoiler()
    {
        // 0.1 degrees short: inside the 0.2 degree band in which the valve would not open either.
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 15, bedroom2Target: 15);
        context.BoostLivingRoom(15.1);

        await context.Service.EvaluateAllSchedules("boost started");

        context.BoilerRelay.ToggleCount.ShouldBe(0);
    }

    [TestMethod]
    public async Task ABoostInARoomWhoseValveItsRulesHoldOff_DoesNotStartTheBoiler()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 15, bedroom2Target: 15);
        context.BoostLivingRoom(20);
        context.DeviceSettings.Settings.Heating!.DeviceRules = new()
        {
            [context.LivingRoomThermostat.EntityId] = new DeviceRulesDto { Presence = new PresenceRuleDto { Sources = ["den"] } }
        };

        await context.Service.EvaluateAllSchedules("boost started, nobody in the den");

        context.BoilerRelay.ToggleCount.ShouldBe(0, "a boost does not bypass device rules, and a valve that may not open takes no heat");
    }

    [TestMethod]
    public async Task ABoostedRoomReachingItsTarget_TurnsTheBoilerOff()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 15, bedroom2Target: 15);
        context.BoostLivingRoom(16);
        await context.Service.EvaluateAllSchedules("boost started");
        context.BoilerRelay.ToggleCount.ShouldBe(1);

        context.AdvanceMinutes(30);
        context.LivingRoomTemperature.State = 16;
        await context.Service.EvaluateAllSchedules("boost target reached");
        context.BoilerRelay.ToggleCount.ShouldBe(1, "still calling until 0.2 above the boost's target");

        context.LivingRoomTemperature.State = 16.2;
        await context.Service.EvaluateAllSchedules("top of the boost's band");

        context.BoilerRelay.ToggleCount.ShouldBe(2, "no room is calling, so the boiler goes off as usual");
    }

    // The upstairs bathroom's towel rail has no valve: it is hot whenever the boiler runs, so the only way to heat the
    // bathroom is to run the boiler, and it calls for it like a valve room (owner, 2026-10-20).

    [TestMethod]
    public async Task TheBathroomsShortfall_CountsTowardsTheThreshold()
    {
        // Living room 2 degrees short, bathroom 1: only the two together reach 3.
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 17, bedroom2Target: 15, bathroomTarget: 16);

        await context.Service.EvaluateAllSchedules("rooms short");

        context.BoilerRelay.ToggleCount.ShouldBe(1);
        context.Logger.CountMessagesContaining("Upstairs bathroom (1.0°C)").ShouldBe(1);
    }

    [TestMethod]
    public async Task TheBathroomAlone_StartsTheBoilerAtTheThreshold()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 10, bedroom2Target: 10, bathroomTarget: 18);

        await context.Service.EvaluateAllSchedules("bathroom cold");

        context.BoilerRelay.ToggleCount.ShouldBe(1);
        context.ValvesAreShut().ShouldBeTrue("the warm rooms' valves stay shut: only the bathroom wants the heat, and with the relay no valve has to be opened to check the boiler came on");
    }

    [TestMethod]
    public async Task ABathroomBoost_StartsTheBoilerUnderTheThreshold()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 10, bedroom2Target: 10, bathroomTarget: 15);
        context.BoostBathroom(17);

        await context.Service.EvaluateAllSchedules("bathroom boosted");

        context.BoilerRelay.ToggleCount.ShouldBe(1);
        context.Logger.CountMessagesContaining("boost running in Upstairs bathroom").ShouldBe(1);
        context.LastUploadedBathroom().TargetTemperature.ShouldBe(17);
    }

    [TestMethod]
    public async Task TheBathroomReachingTheTopOfItsBand_TurnsTheBoilerOff()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 10, bedroom2Target: 10, bathroomTarget: 18);
        await context.Service.EvaluateAllSchedules("bathroom cold");
        context.BoilerRelay.ToggleCount.ShouldBe(1);

        context.AdvanceMinutes(30);
        context.BathroomTemperature.State = 17.5;
        await context.Service.EvaluateAllSchedules("warming");
        context.BoilerRelay.ToggleCount.ShouldBe(1, "still calling until it reaches its target");

        context.AdvanceMinutes(10);
        context.BathroomTemperature.State = 18;
        await context.Service.EvaluateAllSchedules("at target");
        context.BoilerRelay.ToggleCount.ShouldBe(1, "calls until 0.2 above its target, like a valve");

        context.BathroomTemperature.State = 18.2;
        await context.Service.EvaluateAllSchedules("at the top of its band");
        context.BoilerRelay.ToggleCount.ShouldBe(2);
    }

    [TestMethod]
    public async Task TheTowelRail_IsShownHeatingWhileTheBoilerIsOn()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 20, bedroom2Target: 20, bathroomTarget: 10);

        await context.Service.EvaluateAllSchedules("the other rooms are cold");

        context.BoilerRelay.ToggleCount.ShouldBe(1);
        RoomState bathroom = context.LastUploadedBathroom();
        bathroom.HeatingActive.ShouldBeTrue("the rail has no valve, so it is hot whenever the boiler runs, wanted or not");
        bathroom.Devices.Single(device => device.Role == RoomDeviceRoles.TowelRail).State.ShouldBe("on");
    }

    [TestMethod]
    public async Task OnTheBoilerThermostat_TheBathroomIsNotClaimedToBeHeating()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.BoilerThermostat, livingRoomTarget: 10, bedroom2Target: 10, bathroomTarget: 18);

        await context.Service.EvaluateAllSchedules("bathroom cold");

        context.BoilerRelay.ToggleCount.ShouldBe(0);
        RoomState bathroom = context.LastUploadedBathroom();
        bathroom.TargetTemperature.ShouldBe(18);
        bathroom.HeatingActive.ShouldBeFalse("nothing can tell whether the boiler thermostat is running the boiler");
        bathroom.Devices.Single(device => device.Role == RoomDeviceRoles.TowelRail).State.ShouldBeNull();
    }

    [TestMethod]
    public async Task FlippingTheModeToRelay_StartsControllingTheBoiler()
    {
        BoilerTestContext context = BoilerTestContext.Create(BoilerControlPath.BoilerThermostat);

        await context.Service.EvaluateAllSchedules("while on the boiler thermostat");
        context.BoilerRelay.ToggleCount.ShouldBe(0);

        context.DeviceSettings.SetBoilerControlPath(BoilerControlPath.Relay);
        await context.Service.EvaluateAllSchedules("after the switch at the boiler was flipped");

        context.BoilerRelay.ToggleCount.ShouldBe(1);
        context.Logger.CountMessagesContaining(EnabledLogFragment).ShouldBe(1);
    }

    [TestMethod]
    public async Task UnsetSettings_LeaveTheBoilerAlone()
    {
        // Out of the box - no device settings saved at all - the app must not touch the boiler.
        BoilerTestContext context = BoilerTestContext.Create(boilerControlPath: null);

        await context.Service.EvaluateAllSchedules("unit test");

        context.BoilerRelay.ToggleCount.ShouldBe(0);
        context.Logger.CountMessagesContaining(DisabledLogFragment).ShouldBe(1);
    }

    [TestMethod]
    public async Task UnreadableSettings_LeaveTheBoilerAlone()
    {
        BoilerTestContext context = BoilerTestContext.Create(BoilerControlPath.Relay);
        context.DeviceSettings.ThrowOnGet = true;

        await context.Service.EvaluateAllSchedules("unit test");

        context.BoilerRelay.ToggleCount.ShouldBe(0, "a failure to read the mode must not be read as permission to press");
    }

    // After a restart (every over-the-air update is one) the app carries on from what the relay is doing. Until
    // 2026-10-31 it needed a belief saved on disk for that.

    [TestMethod]
    public async Task ARestart_CarriesOnFromTheRelay()
    {
        // A new copy of the app starts with the relay on and every room warm.
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 10, bedroom2Target: 10, relayOn: true);

        await context.Service.EvaluateAllSchedules("app startup");

        context.Logger.CountMessagesContaining("through its relay, which is on").ShouldBe(1);
        context.BoilerRelay.TurnOffCount.ShouldBe(1, "nothing needs heat, so it is switched off");
        context.BoilerRelay.IsOff().ShouldBeTrue();
        context.Logger.CountMessagesContaining("Boiler turned OFF").ShouldBe(1);
    }

    [TestMethod]
    public async Task LeavingRelayMode_SwitchesTheRelayOffOnce_ThenLeavesItAlone()
    {
        BoilerTestContext context = BoilerTestContext.Create(BoilerControlPath.Relay);
        await context.Service.EvaluateAllSchedules("cold");
        context.BoilerRelay.IsOn().ShouldBeTrue();

        context.DeviceSettings.SetBoilerControlPath(BoilerControlPath.BoilerThermostat);
        await context.Service.EvaluateAllSchedules("boiler thermostat chosen");
        context.BoilerRelay.IsOff().ShouldBeTrue("it must not keep the boiler running while the house is on its thermostat");
        context.LastUploadedBoiler()!.AppControlsBoiler.ShouldBeFalse();

        await context.BoilerRelay.SetStateFromOutsideTheApp(true);
        context.AdvanceMinutes(5);
        await context.Service.EvaluateAllSchedules("relay switched by hand");
        context.BoilerRelay.IsOn().ShouldBeTrue("on the boiler thermostat the app leaves the relay alone");
    }

    [TestMethod]
    public async Task AnUnavailableRelay_IsWarnedAboutOnce_AndSwitchedWhenItComesBack()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 20, bedroom2Target: 20);
        await context.BoilerRelay.SetStateFromOutsideTheApp(null);

        await context.Service.EvaluateAllSchedules("cold, relay unavailable");
        await context.Service.EvaluateAllSchedules("still unavailable");

        context.BoilerRelay.ToggleCount.ShouldBe(0, "nothing is sent to an unreachable device");
        context.Logger.CountMessagesContaining("The boiler relay is unavailable").ShouldBe(1, "warned once per outage, not every check");

        await context.BoilerRelay.SetStateFromOutsideTheApp(false);
        await context.Service.EvaluateAllSchedules("relay back");

        context.BoilerRelay.IsOn().ShouldBeTrue();
        context.Logger.CountMessagesContaining("The boiler relay is available again").ShouldBe(1);
    }

    // The website's status page needs to know whether the relay can be switched (2026-12-02).

    [TestMethod]
    public async Task TheRelaysAvailability_IsUploadedWithTheBoiler_AndAChangeIsUploadedOnItsOwn()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 10, bedroom2Target: 10);
        await context.Service.EvaluateAllSchedules("relay reads off");
        context.LastUploadedBoiler()!.RelayAvailable.ShouldBe(true);

        await context.BoilerRelay.SetStateFromOutsideTheApp(null);
        await context.Service.EvaluateAllSchedules("relay unavailable");

        context.LastUploadedBoiler()!.RelayAvailable.ShouldBe(false, "an unavailable relay is a change worth uploading even when nothing else moved");
    }

    [TestMethod]
    public async Task OnTheBoilerThermostat_TheRelaysAvailabilityIsNotReported()
    {
        BoilerTestContext context = BoilerTestContext.Create(BoilerControlPath.BoilerThermostat);

        await context.Service.EvaluateAllSchedules("cold");

        context.LastUploadedBoiler()!.RelayAvailable.ShouldBeNull();
    }

    // How fast a radiator warms its room (owner, 2026-10-20): measured while its valve is open and the boiler is on.

    [TestMethod]
    public async Task AValveOpenWithTheBoilerOn_IsTimedFromWhenItOpenedToWhenItsRoomReachedTarget()
    {
        // The living room is 15 °C against 18: 3 degrees short, enough to start the boiler. It then rises 1 °C every
        // 30 minutes and reaches 18 after 90 minutes: 2 °C an hour.
        InMemoryWarmUpRateStore store = new();
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 18, bedroom2Target: 15, warmUpStore: store);

        for (int minutes = 0; minutes <= 90; minutes += 15)
        {
            context.LivingRoomTemperature.State = 15 + 2.0 * minutes / 60;
            await context.Service.EvaluateAllSchedules("room warming");
            context.AdvanceMinutes(15);
        }

        context.BoilerRelay.ToggleCount.ShouldBe(1, "on for the warm-up, and still on at the target: the run ends 0.2 above it");
        context.LivingRoomTemperature.State = 18.2;
        await context.Service.EvaluateAllSchedules("top of the band");
        context.BoilerRelay.ToggleCount.ShouldBe(2, "off once the room is at the top of its band");
        store.Saved.ShouldContainKey(context.LivingRoomThermostat.EntityId);
        store.Saved[context.LivingRoomThermostat.EntityId].ShouldHaveSingleItem().DegreesPerHour.ShouldBe(2, 0.001);
        store.Saved.ShouldNotContainKey(context.Bedroom2Thermostat.EntityId, "that room was never short of its target");
    }

    [TestMethod]
    public async Task WithTheBoilerOnTheBoilerThermostat_NoWarmUpIsTimed()
    {
        // In boiler-thermostat mode nothing says when the boiler runs, so no valve counts as warming its room.
        InMemoryWarmUpRateStore store = new();
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.BoilerThermostat, livingRoomTarget: 18, bedroom2Target: 15, warmUpStore: store);

        for (int minutes = 0; minutes <= 90; minutes += 15)
        {
            context.LivingRoomTemperature.State = 15 + 2.0 * minutes / 60;
            await context.Service.EvaluateAllSchedules("room warming");
            context.AdvanceMinutes(15);
        }

        store.Saved.ShouldBeEmpty();
    }

    // The thermometers' frost icon means "below target" (owner, 2026-12-03): each SNZB-02D's comfort temperature min
    // is set to its zone's target less the hysteresis, the highest of the zones that share a thermometer.

    [TestMethod]
    public void AFrostThreshold_IsTheHighestTargetOfTheZonesReadingTheThermometer_LessTheHysteresis()
    {
        Dictionary<string, double> thresholds = HeatingControlService.FrostThresholds(
        [
            ("sensor.diningroom_temperature", 17),   // the dining room radiator
            ("sensor.diningroom_temperature", 19.5), // Ruth's desk heater, same thermometer
            ("sensor.bedroom_2_climate_temperature", 18.05),
        ]);

        thresholds["sensor.diningroom_temperature"].ShouldBe(19.3);
        thresholds["sensor.bedroom_2_climate_temperature"].ShouldBe(17.9, "rounded to the 0.1 °C the setting takes");
    }

    [TestMethod]
    public void EveryRoomThermometerWithAScreen_HasAFrostSetting_AndIsWatchedForReports()
    {
        HeatingControlService.ThermometerFrostSettings.Count.ShouldBe(9, "the nine SNZB-02D room thermometers; the bathroom's SNZB-02P has no screen");
        foreach ((string thermometer, HeatingControlService.FrostSetting setting) in HeatingControlService.ThermometerFrostSettings)
        {
            setting.SettingEntityId.ShouldStartWith("number.");
            setting.SettingEntityId.ShouldContain("comfort_temperature_min");
            setting.ReportEntityIds.ShouldContain(thermometer, "its own reading changing shows it has just reported");
            setting.ReportEntityIds.ShouldContain(id => id.EndsWith("_humidity"), "so does its humidity, which changes more often");
        }
    }

    [TestMethod]
    public async Task AFrostSetting_IsSentWhenItsThermometerReports_NotFromThePass()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 19, bedroom2Target: 18);
        context.UseFrostSettings();

        await context.Service.EvaluateAllSchedules("first pass");
        context.FrostWrites().ShouldBeEmpty("a sleeping thermometer only hears a write in the moment after it reports");

        await context.Service.OnThermometerReportedAsync(context.Bedroom2Temperature.EntityId);
        context.FrostWrites().ShouldBe([("number.bedroom_2_frost", 17.8)]);

        context.AdvanceSeconds(5);
        await context.Service.OnThermometerReportedAsync(context.Bedroom2Temperature.EntityId);
        context.FrostWrites().Count.ShouldBe(1, "its humidity arriving a moment later does not send it twice");

        context.AdvanceSeconds(60);
        await context.Service.OnThermometerReportedAsync(context.Bedroom2Temperature.EntityId);
        context.FrostWrites().Count.ShouldBe(2, "the next report is the retry while Home Assistant does not show the value");

        context.SetNumberState("number.bedroom_2_frost", "17.8");
        context.AdvanceSeconds(60);
        await context.Service.OnThermometerReportedAsync(context.Bedroom2Temperature.EntityId);
        context.FrostWrites().Count.ShouldBe(2, "once it shows the value nothing more is sent");
    }

    [TestMethod]
    public async Task AFrostSettingNotTakenFor30Minutes_IsSentFromAPass_OnePerPass()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 19, bedroom2Target: 18);
        context.UseFrostSettings();
        await context.Service.EvaluateAllSchedules("first pass");

        context.AdvanceMinutes(29);
        await context.Service.EvaluateAllSchedules("still waiting for a report");
        context.FrostWrites().ShouldBeEmpty();

        context.AdvanceMinutes(1);
        await context.Service.EvaluateAllSchedules("30 minutes on");
        context.FrostWrites().ShouldBe([("number.bedroom_2_frost", 17.8)], "one per pass, so they do not all go out together");

        await context.Service.EvaluateAllSchedules("next pass");
        context.FrostWrites().ShouldBe([("number.bedroom_2_frost", 17.8), ("number.living_room_frost", 18.8)]);

        await context.Service.EvaluateAllSchedules("and the next");
        context.FrostWrites().Count.ShouldBe(2, "each waits another 30 minutes from when it was sent");
    }

    [TestMethod]
    public async Task ABoost_MovesTheFrostThreshold_AndASettingAlreadyRightIsLeftAlone()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 19, bedroom2Target: 18);
        context.UseFrostSettings();
        context.SetNumberState("number.living_room_frost", "18.8");
        context.SetNumberState("number.bedroom_2_frost", "17.8");
        await context.Service.EvaluateAllSchedules("before the boost");
        await context.Service.OnThermometerReportedAsync(context.LivingRoomTemperature.EntityId);
        await context.Service.OnThermometerReportedAsync(context.Bedroom2Temperature.EntityId);
        context.FrostWrites().ShouldBeEmpty("both already show their thresholds");

        context.BoostLivingRoom(21);
        await context.Service.EvaluateAllSchedules("boosted");
        await context.Service.OnThermometerReportedAsync(context.LivingRoomTemperature.EntityId);

        context.FrostWrites().ShouldBe([("number.living_room_frost", 20.8)]);
    }

    [TestMethod]
    public async Task AFailingFrostSetting_NeverStopsTheHeating()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 20, bedroom2Target: 20);
        context.UseFrostSettings();
        context.Ha.GetState("number.living_room_frost").Returns(_ => throw new InvalidOperationException("Home Assistant went away"));

        await context.Service.EvaluateAllSchedules("cold");

        context.BoilerRelay.IsOn().ShouldBeTrue();
        context.Logger.CountMessagesContaining("Could not update the thermometers' frost icon thresholds").ShouldBe(1);
    }

    [TestMethod]
    public async Task AFrostSettingThatCannotBeSent_IsLogged_AndNothingThrows()
    {
        BoilerTestContext context = BoilerTestContext.CreateWithTargets(BoilerControlPath.Relay, livingRoomTarget: 20, bedroom2Target: 20);
        context.UseFrostSettings();
        context.Ha.When(ha => ha.CallService("number", Arg.Any<string>(), Arg.Any<ServiceTarget?>(), Arg.Any<object?>()))
            .Do(_ => throw new InvalidOperationException("Home Assistant went away"));
        await context.Service.EvaluateAllSchedules("cold");

        await context.Service.OnThermometerReportedAsync(context.LivingRoomTemperature.EntityId);

        context.Logger.CountMessagesContaining("Could not send number.living_room_frost its frost icon threshold").ShouldBe(1);
    }

    private sealed class BoilerTestContext
    {
        /// <summary>Gives the two test thermometers frost settings of their own (the real ones are keyed by real entity IDs).</summary>
        public void UseFrostSettings()
        {
            Service.FrostSettings = new Dictionary<string, HeatingControlService.FrostSetting>
            {
                [LivingRoomTemperature.EntityId] = new("number.living_room_frost", [LivingRoomTemperature.EntityId]),
                [Bedroom2Temperature.EntityId] = new("number.bedroom_2_frost", [Bedroom2Temperature.EntityId]),
            };
        }

        public void SetNumberState(string entityId, string state)
        {
            Ha.GetState(entityId).Returns(new NetDaemon.HassModel.Entities.EntityState { EntityId = entityId, State = state });
        }

        /// <summary>Every frost setting written, in order.</summary>
        public List<(string EntityId, double Value)> FrostWrites() => [.. Ha.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(NetDaemon.HassModel.IHaContext.CallService) && (string)call.GetArguments()[0]! == "number")
            .Select(call => (
                ((ServiceTarget)call.GetArguments()[2]!).EntityIds!.Single(),
                (double)call.GetArguments()[3]!.GetType().GetProperty("value")!.GetValue(call.GetArguments()[3])!))];

        public required HeatingControlService Service { get; init; }
        public required FakeTimeProvider TimeProvider { get; init; }
        public required FakeCustomSwitchEntity BoilerRelay { get; init; }
        public required FakeCustomClimateControlEntity LivingRoomThermostat { get; init; }
        public required FakeCustomClimateControlEntity Bedroom2Thermostat { get; init; }
        public required FakeCustomNumericSensorEntity LivingRoomTemperature { get; init; }
        public required FakeCustomNumericSensorEntity Bedroom2Temperature { get; init; }
        public required FakeCustomNumericSensorEntity BathroomTemperature { get; init; }
        public required FakeDeviceSettingsPersistenceService DeviceSettings { get; init; }
        public required RecordingLogger<HeatingControlService> Logger { get; init; }
        public required List<RoomSchedule> Rooms { get; init; }
        public required MockPresenceService Presence { get; init; }
        public required IRoomStatePersistenceService StatePersistence { get; init; }
        public required IScheduler Scheduler { get; init; }
        // Only the app's direct calls; entities are fakes and do not go through it.
        public required NetDaemon.HassModel.IHaContext Ha { get; init; }
        // When each thermometer last reported; every one is reporting until a test says otherwise.
        public required FakeThermometerReports Thermometers { get; init; }

        /// <summary>Delays of everything the service has scheduled so far, in order.</summary>
        public List<TimeSpan> ScheduledDelays() => [.. Scheduler.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IScheduler.Schedule))
            .SelectMany(call => call.GetArguments().OfType<TimeSpan>())];

        /// <summary>The boiler state sent with the most recent room-state upload.</summary>
        public BoilerStateDto? LastUploadedBoiler() => StatePersistence.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IRoomStatePersistenceService.SetStatesAsync))
            .Select(call => (BoilerStateDto?)call.GetArguments()[1])
            .LastOrDefault();

        /// <summary>The batteries sent with the most recent room-state upload.</summary>
        public List<BatteryDeviceDto>? LastUploadedBatteries() => StatePersistence.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IRoomStatePersistenceService.SetStatesAsync))
            .Select(call => (List<BatteryDeviceDto>?)call.GetArguments()[2])
            .LastOrDefault();

        public int UploadCount() => StatePersistence.ReceivedCalls()
            .Count(call => call.GetMethodInfo().Name == nameof(IRoomStatePersistenceService.SetStatesAsync));

        /// <summary>
        /// Gives the living room the den's real pattern: 15 °C while nobody is in it, and an "in use" track at
        /// <paramref name="inUseTemperature"/> that is only selected while presence says someone is there.
        /// </summary>
        public void GiveLivingRoomAnInUseTrack(double inUseTemperature)
        {
            Rooms[0].ScheduleTracks =
            [
                new HeatingScheduleTrack { Id = 1, TargetTime = new TimeOnly(0, 0), Temperature = 15, Conditions = ConditionType.RoomNotInUse },
                new HeatingScheduleTrack { Id = 2, TargetTime = new TimeOnly(0, 1), Temperature = inUseTemperature, Conditions = ConditionType.RoomInUse }
            ];
        }

        /// <summary>
        /// Builds a house whose living room and bedroom 2 are both radiator-valve rooms, both at
        /// 15 degrees. When they call for heat they are 5 degrees short each, well past the
        /// 3-degree deficit that turns the boiler on; otherwise they are above target.
        /// </summary>
        public static BoilerTestContext Create(BoilerControlPath? boilerControlPath, bool roomsCallForHeat = true)
        {
            double scheduledTemperature = roomsCallForHeat ? 20 : 10;
            return CreateWithTargets(boilerControlPath, scheduledTemperature, scheduledTemperature);
        }

        /// <param name="relayOn">The boiler relay reads on before the app starts, as after a restart with the boiler on.</param>
        public static BoilerTestContext CreateWithTargets(
            BoilerControlPath? boilerControlPath,
            double livingRoomTarget,
            double bedroom2Target,
            bool relayOn = false,
            IBatteryOverview? batteries = null,
            InMemoryWarmUpRateStore? warmUpStore = null,
            double? bathroomTarget = null)
        {
            ServiceCollection services = new();
            if (warmUpStore != null)
            {
                services.AddSingleton<IWarmUpRateStore>(warmUpStore);
                services.AddSingleton<IWarmUpRates, WarmUpRates>();
            }

            if (batteries != null)
            {
                services.AddSingleton(batteries);
            }

            RecordingLogger<HeatingControlService> logger = new();
            FakeDeviceSettingsPersistenceService deviceSettings = new();

            if (boilerControlPath.HasValue)
            {
                deviceSettings.SetBoilerControlPath(boilerControlPath.Value);
            }

            services.AddSingleton<HistoryService, MockHistoryService>();
            IScheduler scheduler = Substitute.For<IScheduler>();
            services.AddSingleton(scheduler);
            services.AddSingleton(Substitute.For<IHomeBattery>());
            services.AddSingleton(Substitute.For<IElectricityMeter>());
            services.AddSingleton<IPresenceService, MockPresenceService>();
            services.AddSingleton<ILogger<HeatingControlService>>(logger);
            services.AddSingleton(Substitute.For<ILogger<HistoryService>>());
            services.AddSingleton(Substitute.For<NetDaemon.HassModel.IHaContext>());
            services.AddSingleton<FakeNamedEntities>();
            services.AddSingleton<INamedEntities>(provider => provider.GetRequiredService<FakeNamedEntities>());
            services.AddSingleton<HomeAssistantConfiguration>();
            services.AddSingleton<FakeTimeProvider>();
            services.AddSingleton<TimeProvider>(provider => provider.GetRequiredService<FakeTimeProvider>());
            services.AddSingleton(Substitute.For<ILogger<ISchedulePersistenceService>>());
            services.AddSingleton(Substitute.For<ISchedulePersistenceService>());
            services.AddSingleton(Substitute.For<IRoomStatePersistenceService>());
            services.AddSingleton<IDeviceSettingsPersistenceService>(deviceSettings);
            services.AddSingleton(provider => new FakeThermometerReports(provider.GetRequiredService<FakeTimeProvider>()));
            services.AddSingleton<IThermometerReports>(provider => provider.GetRequiredService<FakeThermometerReports>());

            ServiceProvider provider = services.BuildServiceProvider();

            FakeTimeProvider timeProvider = provider.GetRequiredService<FakeTimeProvider>();
            timeProvider.SetSpecificDateTime(new DateTimeOffset(new DateTime(2025, 11, 24, 12, 00, 00)));

            double roomTemperature = 15;
            FakeNamedEntities namedEntities = provider.GetRequiredService<FakeNamedEntities>();
            if (relayOn)
            {
                // Nothing is subscribed yet, so this sets the state without anything reacting to it.
                _ = ((FakeCustomSwitchEntity)namedEntities.BoilerRelay).SetStateFromOutsideTheApp(true);
            }

            ((FakeCustomNumericSensorEntity)namedEntities.LivingRoomClimateTemperature).State = roomTemperature;
            ((FakeCustomNumericSensorEntity)namedEntities.Bedroom2Temperature).State = roomTemperature;

            FakeCustomClimateControlEntity livingRoomThermostat = (FakeCustomClimateControlEntity)namedEntities.LivingRoomRadiatorThermostat;
            FakeCustomClimateControlEntity bedroom2Thermostat = (FakeCustomClimateControlEntity)namedEntities.Bedroom2RadiatorThermostat;

            foreach (FakeCustomClimateControlEntity thermostat in new[] { livingRoomThermostat, bedroom2Thermostat })
            {
                thermostat.CurrentTemperature = roomTemperature;
                thermostat.SetTargetTemperature(roomTemperature - 5);
            }

            List<RoomSchedule> rooms = [
                BuildRoom(1, "Living room", livingRoomTarget),
                BuildRoom(2, "Bedroom 2", bedroom2Target)
            ];

            // The upstairs bathroom, heated only by a towel rail with no valve, at the same 15 degrees.
            ((FakeCustomNumericSensorEntity)namedEntities.UpstairsBathroomTemperature).State = roomTemperature;
            if (bathroomTarget.HasValue)
            {
                rooms.Add(BuildRoom(3, "Upstairs bathroom", bathroomTarget.Value));
            }
            ISchedulePersistenceService schedulePersistence = provider.GetRequiredService<ISchedulePersistenceService>();
            schedulePersistence.GetSchedulesAsync().Returns(Task.FromResult(new RoomSchedules { Rooms = rooms }));
            livingRoomThermostat.SetCount = 0;
            bedroom2Thermostat.SetCount = 0;

            return new BoilerTestContext
            {
                Service = ActivatorUtilities.CreateInstance<HeatingControlService>(provider),
                TimeProvider = timeProvider,
                BoilerRelay = (FakeCustomSwitchEntity)namedEntities.BoilerRelay,
                LivingRoomThermostat = livingRoomThermostat,
                Bedroom2Thermostat = bedroom2Thermostat,
                LivingRoomTemperature = (FakeCustomNumericSensorEntity)namedEntities.LivingRoomClimateTemperature,
                Bedroom2Temperature = (FakeCustomNumericSensorEntity)namedEntities.Bedroom2Temperature,
                BathroomTemperature = (FakeCustomNumericSensorEntity)namedEntities.UpstairsBathroomTemperature,
                DeviceSettings = deviceSettings,
                Logger = logger,
                Rooms = rooms,
                Presence = (MockPresenceService)provider.GetRequiredService<IPresenceService>(),
                StatePersistence = provider.GetRequiredService<IRoomStatePersistenceService>(),
                Scheduler = scheduler,
                Ha = provider.GetRequiredService<NetDaemon.HassModel.IHaContext>(),
                Thermometers = provider.GetRequiredService<FakeThermometerReports>()
            };
        }

        /// <summary>A valve is open when its setpoint is at or above its own reading (as the app sets it).</summary>
        public bool ValvesAreOpen() => IsOpen(LivingRoomThermostat) && IsOpen(Bedroom2Thermostat);

        public bool ValvesAreShut() => !IsOpen(LivingRoomThermostat) && !IsOpen(Bedroom2Thermostat);

        private static bool IsOpen(FakeCustomClimateControlEntity valve) =>
            valve.TargetTemperature.GetValueOrDefault() >= valve.CurrentTemperature.GetValueOrDefault();

        public void BoostLivingRoom(double temperature, int minutes = 60)
        {
            DateTimeOffset now = TimeProvider.GetUtcNow();
            Rooms[0].Boost = new Boost { StartTime = now, EndTime = now.AddMinutes(minutes), Temperature = temperature };
        }

        /// <summary>A boost to be at <paramref name="temperature"/> in <paramref name="readyInMinutes"/> minutes, held for an hour after.</summary>
        public void BoostLivingRoomReadyBy(double temperature, int readyInMinutes, int holdMinutes = 60)
        {
            DateTimeOffset now = TimeProvider.GetUtcNow();
            DateTimeOffset readyBy = now.AddMinutes(readyInMinutes);
            Rooms[0].Boost = new Boost { StartTime = now, EndTime = readyBy.AddMinutes(holdMinutes), Temperature = temperature, ReadyBy = readyBy };
        }

        /// <summary>Whether the living room's valve is asking for more than the room's temperature now.</summary>
        public bool LivingRoomValveIsOpen() => IsOpen(LivingRoomThermostat);

        /// <summary>Sets the time of day, on the same date.</summary>
        public void SetClock(int hour, int minute)
        {
            DateTimeOffset now = TimeProvider.GetUtcNow();
            TimeProvider.SetSpecificDateTime(new DateTimeOffset(now.Year, now.Month, now.Day, hour, minute, 0, TimeSpan.Zero));
        }

        /// <summary>An "in use" target for the living room that changes at <paramref name="changesAt"/>.</summary>
        public void GiveLivingRoomAnInUseTargetThatChanges(double temperature, TimeOnly changesAt, double changesTo)
        {
            Rooms[0].ScheduleTracks =
            [
                new HeatingScheduleTrack { Id = 1, TargetTime = new TimeOnly(0, 0), Temperature = temperature, Conditions = ConditionType.RoomInUse },
                new HeatingScheduleTrack { Id = 2, TargetTime = changesAt, Temperature = changesTo, Conditions = ConditionType.RoomInUse }
            ];
        }

        public void BoostBathroom(double temperature)
        {
            DateTimeOffset now = TimeProvider.GetUtcNow();
            Rooms.Single(room => room.Id == 3).Boost = new Boost { StartTime = now, EndTime = now.AddHours(1), Temperature = temperature };
        }

        /// <summary>The upstairs bathroom's state from the most recent room-state upload.</summary>
        public RoomState LastUploadedBathroom() => StatePersistence.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IRoomStatePersistenceService.SetStatesAsync))
            .Select(call => (Dictionary<int, RoomState>)call.GetArguments()[0]!)
            .Last()[3];

        public void AdvanceMinutes(int minutes)
        {
            TimeProvider.SetSpecificDateTime(TimeProvider.GetUtcNow().AddMinutes(minutes));
        }

        public void AdvanceSeconds(int seconds)
        {
            TimeProvider.SetSpecificDateTime(TimeProvider.GetUtcNow().AddSeconds(seconds));
        }

        public void SetRadiatorValveReadings(double temperature)
        {
            LivingRoomThermostat.CurrentTemperature = temperature;
            Bedroom2Thermostat.CurrentTemperature = temperature;
        }

        private static RoomSchedule BuildRoom(int id, string name, double temperature)
        {
            return new RoomSchedule
            {
                Id = id,
                Name = name,
                ScheduleTracks = [
                    new HeatingScheduleTrack
                    {
                        TargetTime = new TimeOnly(00, 00),
                        Temperature = temperature
                    }
                ]
            };
        }
    }
}

/// <summary>
/// Captures formatted log messages so tests can assert that a message is logged once per
/// transition rather than on every evaluation cycle.
/// </summary>
internal class RecordingLogger<T> : ILogger<T>
{
    private readonly List<(LogLevel Level, string Message)> _entries = [];

    public IReadOnlyList<string> Messages => [.. _entries.Select(entry => entry.Message)];

    public int CountMessagesContaining(string fragment)
    {
        return _entries.Count(entry => entry.Message.Contains(fragment, StringComparison.Ordinal));
    }

    /// <summary>Only messages logged at <paramref name="atLeast"/> or above: what the add-on log shows starts at Information.</summary>
    public int CountMessagesContaining(string fragment, LogLevel atLeast)
    {
        return _entries.Count(entry => entry.Level >= atLeast && entry.Message.Contains(fragment, StringComparison.Ordinal));
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        _entries.Add((logLevel, formatter(state, exception)));
    }
}
