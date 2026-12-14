using HomeAssistant.Devices.Batteries;
using HomeAssistant.Services;
using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Octoplus;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared.Energy;
using Microsoft.Extensions.Logging;
using NetDaemon.HassModel;
using NetDaemon.HassModel.Entities;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Tests;

/// <summary>
/// Home Assistant's side of the SolaX remote control, as far as the app can see it: the values are only held until the trigger is
/// pressed, and the sensors then say what the inverter is doing. Nothing here reaches a real house.
/// </summary>
internal sealed class FakeRemoteControl
{
    public const string Mode = "select.solax_inverter_remotecontrol_power_control_mode_1";
    public const string SetType = "select.solax_inverter_remotecontrol_set_type_mode_1_9";
    public const string Active = "number.solax_inverter_remotecontrol_active_power_mode_1";
    public const string Reactive = "number.solax_inverter_remotecontrol_reactive_power_mode_1";
    public const string Duration = "number.solax_inverter_remotecontrol_duration_mode_1_8";
    public const string Autorepeat = "number.solax_inverter_remotecontrol_autorepeat_duration_mode_1_9";
    public const string Timeout = "number.solax_inverter_remotecontrol_timeout_mode_1_9";
    public const string Trigger = "button.solax_inverter_remotecontrol_trigger_mode_1_7";
    public const string PowerControl = "sensor.solax_inverter_modbus_power_control";
    public const string Remaining = "sensor.solax_inverter_remotecontrol_autorepeat_remaining";
    public const string GridMeter = "sensor.solax_inverter_measured_power";
    public const string GridControl = "Enabled Grid Control";

    private readonly Dictionary<string, EntityState> _states = [];

    public IHaContext Ha { get; } = Substitute.For<IHaContext, IConfirmedServiceCaller>();
    public List<(string Entity, string Service, string? Value)> Calls { get; } = [];

    /// <summary>Whether a press changes what the inverter does.</summary>
    public bool Takes { get; set; } = true;

    /// <summary>Home Assistant answers calls to this entity with an error.</summary>
    public string? Refuses { get; set; }

    public FakeRemoteControl()
    {
        Set(Mode, "Disabled", new { options = new[] { "Disabled", "Enabled Power Control", GridControl } });
        Set(SetType, "Set");
        Set(Active, "0");
        // What this house's number held when it was read: it would be sent with the command unless cleared.
        Set(Reactive, "-1200");
        Set(Duration, "20");
        Set(Autorepeat, "0");
        Set(Timeout, "0");
        Set(Trigger, "unknown");
        Set(PowerControl, "Disabled");
        Set(Remaining, "0");
        Set(GridMeter, "0");
        Set(SolaxInverter.LockStateEntityId, "Unlocked - Advanced");

        Ha.GetState(Arg.Any<string>()).Returns(call => _states.GetValueOrDefault(call.Arg<string>()));
        ((IConfirmedServiceCaller)Ha).CallServiceConfirmedAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ServiceTarget?>(), Arg.Any<object?>())
            .Returns(call => Task.FromResult(Apply((string)call[1], ((ServiceTarget?)call[2])!.EntityIds!.Single(), call[3])));
    }

    public string State(string entityId) => _states[entityId].State!;

    public void Set(string entityId, string state, object? attributes = null) =>
        _states[entityId] = new EntityState
        {
            EntityId = entityId,
            State = state,
            AttributesJson = attributes == null
                ? _states.GetValueOrDefault(entityId)?.AttributesJson
                : JsonSerializer.SerializeToElement(attributes),
        };

    public void Remove(string entityId) => _states.Remove(entityId);

    /// <summary>As an earlier run, or somebody else, would leave it.</summary>
    public void LeaveOn()
    {
        Set(Mode, GridControl);
        Set(Active, "-3430");
        Set(Autorepeat, "120");
        Set(PowerControl, "Enabled Power Control");
        Set(Remaining, "90");
    }

    private bool Apply(string service, string entityId, object? data)
    {
        string? value = data == null
            ? null
            : JsonSerializer.SerializeToElement(data).EnumerateObject().First().Value.ToString();
        Calls.Add((entityId, service, value));
        if (entityId == Refuses)
        {
            return false;
        }

        if (service != "press")
        {
            Set(entityId, value!);
        }
        else if (Takes)
        {
            bool on = State(Mode) != "Disabled" && int.Parse(State(Autorepeat), CultureInfo.InvariantCulture) > 0;
            Set(PowerControl, on ? "Enabled Power Control" : "Disabled");
            Set(Remaining, on ? State(Autorepeat) : "0");
            Set(GridMeter, on ? (-int.Parse(State(Active), CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture) : "0");
        }

        return true;
    }

    public SolaxRemoteExport Export(TimeProvider time, CancellationToken shutdown = default)
    {
        IGracefulShutdownService service = Substitute.For<IGracefulShutdownService>();
        service.ShutdownToken.Returns(shutdown);
        return new SolaxRemoteExport(Ha, time, service, Substitute.For<ILogger<SolaxRemoteExport>>());
    }
}

[TestClass]
public sealed class SolaxRemoteExportTests
{
    internal static readonly DateTimeOffset Five = PowerDownFixtures.Utc(12, 8, 17);

    private sealed class Rig
    {
        public FakeRemoteControl Fake { get; } = new();
        public PowerDownFixtures.LondonTime Time { get; } = new() { Now = Five };
        public SolaxRemoteExport Sut { get; }

        public Rig(CancellationToken shutdown = default) => Sut = Fake.Export(Time, shutdown);

        public Task At(int seconds, int? watts)
        {
            Time.Now = Five.AddSeconds(seconds);
            return Sut.UpdateAsync(watts);
        }

        public int Presses => Fake.Calls.Count(c => c.Service == "press");
    }

    [TestMethod]
    public async Task Starting_SetsEveryValueThatIsSent_AndPressesTheTriggerLast()
    {
        Rig rig = new();

        await rig.At(0, 3430);

        rig.Fake.State(FakeRemoteControl.Mode).ShouldBe(FakeRemoteControl.GridControl);
        rig.Fake.State(FakeRemoteControl.SetType).ShouldBe("Set");
        rig.Fake.State(FakeRemoteControl.Active).ShouldBe("-3430", "negative is export in grid control");
        rig.Fake.State(FakeRemoteControl.Reactive).ShouldBe("0");
        rig.Fake.State(FakeRemoteControl.Duration).ShouldBe("30");
        rig.Fake.State(FakeRemoteControl.Autorepeat).ShouldBe("120");
        rig.Fake.Calls[^1].ShouldBe((FakeRemoteControl.Trigger, "press", (string?)null));
        rig.Presses.ShouldBe(1);
        rig.Sut.NeedsAttention.ShouldBeTrue();
        rig.Fake.Calls.ShouldNotContain(c => c.Entity.Contains("export_control") || c.Entity.Contains("config_max_export")
            || c.Entity.Contains("mode_8_9") || c.Entity.Contains("manual_mode"));
    }

    [TestMethod]
    public async Task WhileWanted_TheTriggerIsPressedAgain_NoSoonerThan25Seconds()
    {
        Rig rig = new();

        await rig.At(0, 3430);
        await rig.At(10, 3430);
        await rig.At(24, 3430);
        rig.Presses.ShouldBe(1);

        await rig.At(30, 3430);
        await rig.At(60, 3430);
        rig.Presses.ShouldBe(3);
        rig.Fake.Calls.Count(c => c.Entity == FakeRemoteControl.Active).ShouldBe(1, "a value already held is not set again");
    }

    [TestMethod]
    public async Task AValueHomeAssistantRefuses_MeansNoPress_AndThreeTimesGivesUpForHalfAnHour()
    {
        Rig rig = new();
        rig.Fake.Refuses = FakeRemoteControl.Active;

        await rig.At(0, 3430);
        await rig.At(30, 3430);
        rig.Presses.ShouldBe(0);
        rig.Sut.CanExport(rig.Time.Now).ShouldBeTrue();

        await rig.At(60, 3430);
        rig.Sut.CanExport(rig.Time.Now).ShouldBeFalse();
        rig.Fake.State(FakeRemoteControl.Mode).ShouldBe("Disabled");
        rig.Sut.CanExport(rig.Time.Now.AddMinutes(30)).ShouldBeTrue();
    }

    [TestMethod]
    public async Task Stopping_DisablesAndPresses_AndIsOnlyDoneOnceReadBack()
    {
        Rig rig = new();
        await rig.At(0, 3430);

        await rig.At(30, null);

        rig.Fake.State(FakeRemoteControl.Mode).ShouldBe("Disabled");
        rig.Fake.State(FakeRemoteControl.Autorepeat).ShouldBe("0");
        rig.Fake.Calls[^1].Service.ShouldBe("press");
        rig.Fake.State(FakeRemoteControl.PowerControl).ShouldBe("Disabled");
        rig.Sut.NeedsAttention.ShouldBeTrue("not yet read back");

        await rig.At(46, null);
        rig.Sut.NeedsAttention.ShouldBeFalse();
        rig.Presses.ShouldBe(2);
    }

    [TestMethod]
    public async Task AStopThatDoesNotTake_IsSentAgain()
    {
        Rig rig = new();
        await rig.At(0, 3430);
        rig.Fake.Takes = false;

        await rig.At(30, null);
        await rig.At(60, null);
        rig.Presses.ShouldBe(2);
        await rig.At(76, null);
        rig.Presses.ShouldBe(3);
        rig.Sut.NeedsAttention.ShouldBeTrue();

        rig.Fake.Takes = true;
        await rig.At(122, null);
        await rig.At(140, null);
        rig.Sut.NeedsAttention.ShouldBeFalse();
    }

    [TestMethod]
    public async Task AtStartup_RemoteControlLeftOn_IsSwitchedOff()
    {
        Rig rig = new();
        rig.Fake.LeaveOn();

        await rig.At(0, null);

        rig.Fake.State(FakeRemoteControl.Mode).ShouldBe("Disabled");
        rig.Fake.State(FakeRemoteControl.PowerControl).ShouldBe("Disabled");
        rig.Presses.ShouldBe(1);
    }

    [TestMethod]
    public async Task AtStartup_AStopThatNeverTakes_IsTriedThreeTimesAndThenLeft()
    {
        Rig rig = new();
        rig.Fake.LeaveOn();
        rig.Fake.Takes = false;

        foreach (int seconds in new[] { 0, 46, 92, 138, 600, 3600 })
        {
            await rig.At(seconds, null);
        }

        rig.Presses.ShouldBe(3);
        rig.Sut.NeedsAttention.ShouldBeFalse();
    }

    [TestMethod]
    public async Task AtStartup_WithItOff_NothingIsSent_AndALaterUseBySomeoneElseIsLeftAlone()
    {
        Rig rig = new();

        await rig.At(0, null);
        rig.Fake.LeaveOn();
        await rig.At(60, null);

        rig.Fake.Calls.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task AtStartup_WhileTheEntitiesAreUnreadable_TheCheckWaitsForThem()
    {
        Rig rig = new();
        rig.Fake.LeaveOn();
        rig.Fake.Set(FakeRemoteControl.PowerControl, "unavailable");
        await rig.At(0, null);
        rig.Fake.Calls.ShouldBeEmpty();

        rig.Fake.Set(FakeRemoteControl.PowerControl, "Enabled Power Control");
        await rig.At(30, null);

        rig.Fake.State(FakeRemoteControl.Mode).ShouldBe("Disabled");
    }

    [TestMethod]
    public async Task AnExportThatDoesNotTake_IsStopped_AndNotTriedAgainForHalfAnHour()
    {
        Rig rig = new();
        rig.Fake.Takes = false;

        await rig.At(0, 3430);
        await rig.At(30, 3430);
        await rig.At(46, 3430);
        rig.Sut.CanExport(rig.Time.Now).ShouldBeTrue("one bad look is not enough");

        await rig.At(62, 3430);

        rig.Sut.CanExport(rig.Time.Now).ShouldBeFalse();
        rig.Fake.State(FakeRemoteControl.Mode).ShouldBe("Disabled");
        rig.Sut.CanExport(rig.Time.Now.AddMinutes(30)).ShouldBeTrue();
    }

    [TestMethod]
    public async Task AnExportTheGridMeterShows_Carries_On()
    {
        Rig rig = new();

        foreach (int seconds in new[] { 0, 30, 60, 90, 120, 150 })
        {
            await rig.At(seconds, 3430);
        }

        rig.Sut.CanExport(rig.Time.Now).ShouldBeTrue();
        rig.Fake.State(FakeRemoteControl.Mode).ShouldBe(FakeRemoteControl.GridControl);
    }

    [TestMethod]
    [DataRow(FakeRemoteControl.Mode)]
    [DataRow(FakeRemoteControl.Active)]
    [DataRow(FakeRemoteControl.Duration)]
    [DataRow(FakeRemoteControl.Trigger)]
    [DataRow(FakeRemoteControl.PowerControl)]
    public async Task AHouseMissingAnEntity_IsNeverSentAnything(string missing)
    {
        Rig rig = new();
        rig.Fake.Remove(missing);

        await rig.At(0, 3430);

        rig.Sut.Available.ShouldBeFalse();
        rig.Fake.Calls.ShouldNotContain(c => c.Value == FakeRemoteControl.GridControl || c.Entity == FakeRemoteControl.Active);
    }

    [TestMethod]
    public async Task ALockedInverter_OrOneWithoutGridControl_IsNotUsed()
    {
        Rig locked = new();
        locked.Fake.Set(SolaxInverter.LockStateEntityId, "Locked");
        await locked.At(0, 3430);
        locked.Sut.Available.ShouldBeFalse();
        locked.Fake.Calls.ShouldBeEmpty();

        Rig without = new();
        without.Fake.Set(FakeRemoteControl.Mode, "Disabled", new { options = new[] { "Disabled" } });
        await without.At(0, 3430);
        without.Sut.Available.ShouldBeFalse();
        without.Fake.Calls.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task TheAppShuttingDown_StopsItsExport_AndStartsNoMore()
    {
        using CancellationTokenSource shutdown = new();
        Rig rig = new(shutdown.Token);
        await rig.At(0, 3430);

        shutdown.Cancel();
        rig.Fake.State(FakeRemoteControl.Mode).ShouldBe("Disabled");
        int presses = rig.Presses;

        await rig.At(5, 3430);
        rig.Fake.State(FakeRemoteControl.Mode).ShouldBe("Disabled");
        rig.Presses.ShouldBe(presses);
    }
}

/// <summary>The controller with the trim switched on: which exports use the remote control, and which do not.</summary>
[TestClass]
public sealed class TrimmedExportControlTests
{
    // 8 December: yesterday had a Power Down at 17:00-18:00, so those half hours are trimmed today.
    internal static readonly DateTimeOffset Five = PowerDownFixtures.Utc(12, 8, 17);

    internal static (CarLoopControlTests.Rig Rig, FakeRemoteControl Fake) Make(DateTimeOffset now, FakeRemoteControl? fake = null,
        IReadOnlyList<VppEvent>? events = null, bool trimOn = true, params PowerDownSession[] more)
    {
        fake ??= new FakeRemoteControl();
        FakeRemoteControl remote = fake;

        IVppEventSource vpp = Substitute.For<IVppEventSource>();
        vpp.EventsBetween(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>())
            .Returns(call => (events ?? []).Where(e => e.End > call.ArgAt<DateTimeOffset>(0) && e.Start < call.ArgAt<DateTimeOffset>(1)).ToList());

        IRemoteExport available = Substitute.For<IRemoteExport>();
        available.Available.Returns(true);

        PowerDownExport powerDown = new(
            new PowerDownFixtures.FakeSessions([PowerDownFixtures.Session(Five.AddDays(-1)), .. more]), vpp,
            new FakeDeviceSettingsPersistenceService { Settings = trimOn ? PowerDownFixtures.TrimOn() : new() }, available,
            new PowerDownFixtures.LondonTime { Now = now }, Substitute.For<ILogger<PowerDownExport>>());

        CarLoopControlTests.Rig rig = new(now, realPlans: false, powerDown, remoteExport: time => remote.Export(time)) { Soc = 80 };
        if (events != null)
        {
            rig.Vpp.NextEvent(Arg.Any<DateTimeOffset>()).Returns(events[0]);
            rig.Vpp.EventsBetween(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>()).Returns(events);
        }

        return (rig, fake);
    }

    private static async Task<BatteryDecisionDto> DecisionAsync(CarLoopControlTests.Rig rig, Func<BatteryDecisionDto, bool> which)
    {
        for (int i = 0; i < 100; i++)
        {
            lock (rig.Posted)
            {
                if (rig.Posted.LastOrDefault(which) is { } found)
                {
                    return found;
                }
            }

            await Task.Delay(20);
        }

        lock (rig.Posted)
        {
            throw new AssertFailedException("No such decision. Posted: " + string.Join(" | ", rig.Posted.Select(d => d.State + ": " + d.Reason)));
        }
    }

    [TestMethod]
    public async Task ATrimmedExport_IsRemoteControlAtTheLimitLess250W_OverSelfUse()
    {
        (CarLoopControlTests.Rig rig, FakeRemoteControl fake) = Make(Five);
        rig.PlanSays(AutoAction.Export);

        await rig.PassAtAsync(Five);
        await rig.PassAtAsync(Five.AddSeconds(30));

        fake.State(FakeRemoteControl.Mode).ShouldBe(FakeRemoteControl.GridControl);
        fake.State(FakeRemoteControl.Active).ShouldBe("-3430");
        fake.Calls.Count(c => c.Service == "press").ShouldBe(2);
        rig.Sent.ShouldBeEmpty("the inverter stays in self-use underneath: no force discharge");
        BatteryDecisionDto decision = await DecisionAsync(rig, d => d.Reason.StartsWith("Exporting at", StringComparison.Ordinal));
        decision.Reason.ShouldBe("Exporting at 3.43 kW (the limit less 250 W)");
        decision.State.ShouldBe("ForceDischarging");
    }

    private static int HalfMinuteWakes(CarLoopControlTests.Rig rig) => rig.Scheduler.ReceivedCalls()
        .Count(c => c.GetMethodInfo().Name == "Schedule" && c.GetArguments().OfType<TimeSpan>().Any(t => t == TimeSpan.FromSeconds(30)));

    [TestMethod]
    public async Task APassIsDueIn30Seconds_WhileTrimming_AndUntilTheStopIsSeen()
    {
        // The periodic pass is 10 minutes and the export lapses after 2, so these wakes are what keep it going.
        (CarLoopControlTests.Rig rig, _) = Make(Five);
        rig.PlanSays(AutoAction.Export);
        await rig.PassAtAsync(Five);
        HalfMinuteWakes(rig).ShouldBe(1);

        rig.Scheduler.ClearReceivedCalls();
        await rig.PassAtAsync(Five.AddSeconds(30));
        HalfMinuteWakes(rig).ShouldBe(1);

        rig.PlanSays(AutoAction.SelfUse);
        rig.Scheduler.ClearReceivedCalls();
        await rig.PassAtAsync(Five.AddSeconds(60));
        HalfMinuteWakes(rig).ShouldBe(1, "the stop has not been read back yet");

        await rig.PassAtAsync(Five.AddSeconds(90));
        rig.Scheduler.ClearReceivedCalls();
        await rig.PassAtAsync(Five.AddSeconds(120));
        HalfMinuteWakes(rig).ShouldBe(0);
    }

    [TestMethod]
    public async Task WithTheTrimOff_TheRemoteControlIsNeverTouched_EvenIfItIsOn()
    {
        FakeRemoteControl inUse = new();
        inUse.LeaveOn();
        (CarLoopControlTests.Rig rig, FakeRemoteControl fake) = Make(Five, inUse, trimOn: false);
        rig.PlanSays(AutoAction.Export);
        (await rig.PassAtAsync(Five)).ShouldBe(BatteryState.ForceDischarging);

        rig.PlanSays(AutoAction.SelfUse);
        await rig.PassAtAsync(Five.AddSeconds(30));

        fake.Calls.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task AnExportAtAnyOtherTime_IsTheInvertersOwnForceDischarge()
    {
        DateTimeOffset two = PowerDownFixtures.Utc(12, 8, 14);
        (CarLoopControlTests.Rig rig, FakeRemoteControl fake) = Make(two);
        rig.PlanSays(AutoAction.Export);

        (await rig.PassAtAsync(two)).ShouldBe(BatteryState.ForceDischarging);

        fake.Calls.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task AnExportInAJoinedSession_IsTheInvertersOwnForceDischarge()
    {
        (CarLoopControlTests.Rig rig, FakeRemoteControl fake) = Make(Five, more: [PowerDownFixtures.Session(Five, joined: true, id: "2")]);
        rig.PlanSays(AutoAction.Export);

        (await rig.PassAtAsync(Five)).ShouldBe(BatteryState.ForceDischarging);

        fake.Calls.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task AVppEvent_NeverUsesRemoteControl()
    {
        VppEvent evt = new(Five, Five.AddHours(1), VppEventDirection.Export, false);
        (CarLoopControlTests.Rig rig, FakeRemoteControl fake) = Make(Five, events: [evt]);
        rig.PlanSays(AutoAction.Export);

        (await rig.PassAtAsync(Five)).ShouldBe(BatteryState.ForceDischarging);
        (await rig.PassAtAsync(Five.AddMinutes(1))).ShouldBe(BatteryState.ForceDischarging);

        fake.Calls.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task AVppEventStarting_EndsATrimmedExport_BeforeTheEventDischarges()
    {
        VppEvent evt = new(Five.AddMinutes(30), Five.AddMinutes(90), VppEventDirection.Export, false);
        (CarLoopControlTests.Rig rig, FakeRemoteControl fake) = Make(Five, events: [evt]);
        rig.PlanSays(AutoAction.Export);
        await rig.PassAtAsync(Five);
        fake.State(FakeRemoteControl.Mode).ShouldBe(FakeRemoteControl.GridControl);

        (await rig.PassAtAsync(Five.AddMinutes(30))).ShouldBe(BatteryState.ForceDischarging);

        fake.State(FakeRemoteControl.Mode).ShouldBe("Disabled");
        fake.State(FakeRemoteControl.PowerControl).ShouldBe("Disabled");
    }

    [TestMethod]
    public async Task ThePlanNoLongerExporting_DisablesRemoteControl()
    {
        (CarLoopControlTests.Rig rig, FakeRemoteControl fake) = Make(Five);
        rig.PlanSays(AutoAction.Export);
        await rig.PassAtAsync(Five);

        rig.PlanSays(AutoAction.SelfUse);
        await rig.PassAtAsync(Five.AddSeconds(30));

        fake.State(FakeRemoteControl.Mode).ShouldBe("Disabled");
        fake.State(FakeRemoteControl.PowerControl).ShouldBe("Disabled");
        rig.Sent.ShouldBeEmpty();
        await DecisionAsync(rig, d => d.State == "NormalTOU");
    }

    [TestMethod]
    public async Task TheTrimmedTimeEnding_DisablesRemoteControl_AndExportsAtTheFullLimit()
    {
        DateTimeOffset beforeSix = Five.AddMinutes(59);
        (CarLoopControlTests.Rig rig, FakeRemoteControl fake) = Make(beforeSix);
        rig.PlanSays(AutoAction.Export);
        await rig.PassAtAsync(beforeSix);
        fake.State(FakeRemoteControl.Mode).ShouldBe(FakeRemoteControl.GridControl);

        (await rig.PassAtAsync(Five.AddHours(1).AddSeconds(1))).ShouldBe(BatteryState.ForceDischarging);

        fake.State(FakeRemoteControl.Mode).ShouldBe("Disabled");
    }

    [TestMethod]
    public async Task ATrimmedTimeBeginningDuringAnExport_GoesToSelfUseFirst_ThenRemoteControl()
    {
        DateTimeOffset beforeFive = Five.AddSeconds(-60);
        (CarLoopControlTests.Rig rig, FakeRemoteControl fake) = Make(beforeFive);
        rig.PlanSays(AutoAction.Export);
        (await rig.PassAtAsync(beforeFive)).ShouldBe(BatteryState.ForceDischarging);

        (await rig.PassAtAsync(Five)).ShouldBe(BatteryState.NormalTOU);
        fake.Calls.ShouldBeEmpty("nothing is exported by remote control until the inverter reads self-use");

        await rig.PassAtAsync(Five.AddSeconds(30));
        fake.State(FakeRemoteControl.Mode).ShouldBe(FakeRemoteControl.GridControl);
    }

    [TestMethod]
    public async Task RemoteControlLeftOnByAnEarlierRun_IsDisabledAtStartup()
    {
        FakeRemoteControl left = new();
        left.LeaveOn();
        (CarLoopControlTests.Rig rig, FakeRemoteControl fake) = Make(Five, left);
        rig.PlanSays(AutoAction.SelfUse);

        await rig.PassAtAsync(Five);

        fake.State(FakeRemoteControl.Mode).ShouldBe("Disabled");
        fake.State(FakeRemoteControl.PowerControl).ShouldBe("Disabled");
    }

    [TestMethod]
    public async Task AtTheDischargeFloor_TheRemoteControlStops()
    {
        (CarLoopControlTests.Rig rig, FakeRemoteControl fake) = Make(Five);
        rig.PlanSays(AutoAction.Export);
        await rig.PassAtAsync(Five);

        rig.Soc = 20;
        await rig.PassAtAsync(Five.AddSeconds(30));

        fake.State(FakeRemoteControl.Mode).ShouldBe("Disabled");
    }

    [TestMethod]
    public async Task AnExportZone_KeepsItsTrimmedExportInsideTheHysteresis_AndStopsAtItsTarget()
    {
        (CarLoopControlTests.Rig rig, FakeRemoteControl fake) = Make(Five);
        rig.Sut.SetCurrentRules(new BatteryZoneRules
        {
            Rules =
            [
                new BatteryZoneRule
                {
                    Id = "evening",
                    StartTime = new TimeDefinition { Type = TimeDefinitionType.FixedTime, FixedTimeMinutes = 16 * 60 },
                    EndTime = new TimeDefinition { Type = TimeDefinitionType.FixedTime, FixedTimeMinutes = 20 * 60 },
                    Action = BatteryZoneAction.Export,
                    TargetPercent = 50,
                },
            ],
        });
        await rig.PassAtAsync(Five);
        fake.State(FakeRemoteControl.Mode).ShouldBe(FakeRemoteControl.GridControl);

        // 1% above the target: too close to start, but an export under way carries on, though the mode reads self-use.
        rig.Soc = 51;
        await rig.PassAtAsync(Five.AddSeconds(30));
        fake.State(FakeRemoteControl.Mode).ShouldBe(FakeRemoteControl.GridControl);

        rig.Soc = 50;
        await rig.PassAtAsync(Five.AddSeconds(60));
        fake.State(FakeRemoteControl.Mode).ShouldBe("Disabled");
        rig.Sent.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task AnExportByRemoteControlThatDoesNotTake_FallsBackToForceDischarge()
    {
        FakeRemoteControl dead = new() { Takes = false };
        (CarLoopControlTests.Rig rig, _) = Make(Five, dead);
        rig.PlanSays(AutoAction.Export);

        foreach (int seconds in new[] { 0, 30, 46, 62 })
        {
            await rig.PassAtAsync(Five.AddSeconds(seconds));
        }

        rig.Current.ShouldBe(BatteryState.ForceDischarging);
        dead.State(FakeRemoteControl.Mode).ShouldBe("Disabled");
    }
}
