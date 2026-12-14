using HomeAssistant.Devices.Batteries;
using HomeAssistant.Devices.CarChargers;
using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared;
using HomeAssistant.Shared.Energy;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace HomeAssistant.Tests;

/// <summary>
/// 2026-12-14, the owner's house, GMT. The Hypervolt (Super Eco, plugged in since 13:43) lost its cloud link at 13:47. The Auto plan force-exported
/// at 16:17:30 from 85%: the grid meter read 3687 W going out, then by 16:20 the house load had gone from about 450 W to 7460 W and the export
/// had fallen to 545 W; the car took about 7 kWh from the battery (85% to 39% by 18:00). <see cref="CarSurplusMode"/> did not fire because a quiet
/// charger read null, and null meant "no car". Two fixes, both tested here with fakes: a quiet charger's last known plug state and mode are used,
/// and an export that never reaches the grid is stopped. Nothing here writes to Home Assistant, the inverter or the charger.
/// </summary>
[TestClass]
public sealed class ExportDiversionTests
{
    private static DateTimeOffset At(int hour, int minute, int second = 0) => new(2026, 12, 14, hour, minute, second, TimeSpan.Zero);

    /// <summary>The house on its own, imported, nothing exported: 450 W as just before 16:17:30.</summary>
    private static readonly LivePowerReading Quiet = new(0, 0, 450, 0);

    /// <summary>The export working: 3687 W reaches the grid, the battery gives 4137 W, the house takes 450 W.</summary>
    private static readonly LivePowerReading Exporting = new(0, -4137, 0, 3687);

    /// <summary>At 16:20: the export down to 545 W, the house load 7460 W (the car), the battery giving 8005 W.</summary>
    private static readonly LivePowerReading Diverted = new(0, -8005, 0, 545);

    private static async Task<bool> WaitFor(Func<bool> condition)
    {
        for (int i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(20);
        }

        return condition();
    }

    private static string? PostedReason(CarLoopControlTests.Rig rig, Func<string, bool> which)
    {
        lock (rig.Posted)
        {
            return rig.Posted.Select(d => d.Reason).LastOrDefault(which);
        }
    }

    /// <summary>The incident up to the moment of the export: the house at 450 W in self-use, then the plan exports at 16:17:30.</summary>
    private static async Task<CarLoopControlTests.Rig> ExportBeginsAsync(Action<CarLoopControlTests.Rig>? setup = null)
    {
        CarLoopControlTests.Rig rig = new(At(16, 15), realPlans: false) { Soc = 85 };
        setup?.Invoke(rig);
        rig.PlanSays(AutoAction.SelfUse);
        rig.Live = Quiet;
        await rig.PassAtAsync(At(16, 15));
        await rig.PassAtAsync(At(16, 17));

        rig.PlanSays(AutoAction.Export);
        (await rig.PassAtAsync(At(16, 17, 30))).ShouldBe(BatteryState.ForceDischarging);

        // The pass the write guard asks for just after the send is the first that reads the inverter in force discharge: the export is "in force" from here.
        rig.Live = Exporting;
        await rig.PassAtAsync(At(16, 17, 35));
        return rig;
    }

    // ===================================================================================================================
    // Fix 2: the guard on its own
    // ===================================================================================================================

    [TestMethod]
    public void TheIncidentsNumbers_TripOnceTheExportHasBeenInForceAMinute_AndBothReadingsHoldForFifteenSeconds()
    {
        ExportDiversionGuard guard = new();
        guard.Observe(At(16, 17), false, 3680, Quiet).Tripped.ShouldBeFalse();

        guard.Observe(At(16, 17, 30), true, 3680, Exporting).Tripped.ShouldBeFalse();
        guard.Observe(At(16, 18), true, 3680, Diverted).Tripped.ShouldBeFalse("30 s in: the inverter and the car are still settling");

        // 60 s in force: the first look at it.
        ExportDiversionVerdict first = guard.Observe(At(16, 18, 30), true, 3680, Diverted);
        first.Tripped.ShouldBeFalse("one reading is not enough");
        first.CheckAgainIn.ShouldBe(TimeSpan.FromSeconds(16));

        guard.Observe(At(16, 18, 40), true, 3680, Diverted).Tripped.ShouldBeFalse();
        ExportDiversionVerdict tripped = guard.Observe(At(16, 18, 46), true, 3680, Diverted);
        tripped.Tripped.ShouldBeTrue();
        tripped.Blocked.ShouldBeTrue();
        tripped.BlockedUntil.ShouldBe(At(16, 18, 46).AddMinutes(60));
        tripped.ExportW.ShouldBe(545);
        tripped.LoadW.ShouldBe(7460);
        tripped.BaselineW.ShouldBe(450);
        tripped.SentW.ShouldBe(3680);

        // Once per run of exporting: the export carrying on (a VPP event) does not trip again.
        guard.Observe(At(16, 20), true, 3680, Diverted).Tripped.ShouldBeFalse();
    }

    [TestMethod]
    public void TheTwoThresholds_AreBothNeeded_AndStrict()
    {
        // Half of 3680 W is 1840 W: 1800 W is under it, and 2500 W of load is 2050 W over the 450 W before: both met, so this one trips.
        TripsAfterAMinute(1800, 2500).ShouldBeTrue();
        TripsAfterAMinute(1840, 7000).ShouldBeFalse("exactly half is not under half");
        TripsAfterAMinute(500, 2449).ShouldBeFalse("a load 1999 W over what it was is not 2 kW over");
        TripsAfterAMinute(3687, 7460).ShouldBeFalse("a big load with the export still reaching the grid is a house using the battery well, not a diversion");
    }

    private static bool TripsAfterAMinute(double exportW, double loadW)
    {
        ExportDiversionGuard guard = new();
        guard.Observe(At(16, 17), false, 3680, Quiet);
        guard.Observe(At(16, 17, 30), true, 3680, Exporting);
        // Battery discharge chosen so the balance gives this load and export (no solar, no import).
        LivePowerReading live = new(0, -(loadW + exportW), 0, exportW);
        guard.Observe(At(16, 18, 30), true, 3680, live);
        return guard.Observe(At(16, 18, 50), true, 3680, live).Tripped;
    }

    [TestMethod]
    public void UnknownReadings_NeverTripAnExport()
    {
        // No live power at all.
        ExportDiversionGuard none = new();
        none.Observe(At(16, 17), false, 3680, Quiet);
        none.Observe(At(16, 17, 30), true, 3680, null);
        none.Observe(At(16, 19), true, 3680, null).Tripped.ShouldBeFalse();
        none.Observe(At(16, 19, 30), true, 3680, null).Tripped.ShouldBeFalse();

        // A reading with a part missing (no export sensor): the load cannot be worked out either.
        ExportDiversionGuard partial = new();
        partial.Observe(At(16, 17), false, 3680, Quiet);
        partial.Observe(At(16, 17, 30), true, 3680, Exporting);
        LivePowerReading noExport = new(0, -8005, 0, null);
        partial.Observe(At(16, 19), true, 3680, noExport).Tripped.ShouldBeFalse();
        partial.Observe(At(16, 19, 30), true, 3680, noExport).Tripped.ShouldBeFalse();

        // No known limit to compare with.
        ExportDiversionGuard noLimit = new();
        noLimit.Observe(At(16, 17), false, null, Quiet);
        noLimit.Observe(At(16, 17, 30), true, null, Exporting);
        noLimit.Observe(At(16, 19), true, null, Diverted).Tripped.ShouldBeFalse();
        noLimit.Observe(At(16, 19, 30), true, 0, Diverted).Tripped.ShouldBeFalse();

        // No known house load from before the export began (the app has just started).
        ExportDiversionGuard noBaseline = new();
        noBaseline.Observe(At(16, 17, 30), true, 3680, Diverted);
        noBaseline.Observe(At(16, 19), true, 3680, Diverted).Tripped.ShouldBeFalse();
        noBaseline.Observe(At(16, 19, 30), true, 3680, Diverted).Tripped.ShouldBeFalse();
    }

    [TestMethod]
    public void ABaselineOlderThanFifteenMinutes_IsUnknown()
    {
        ExportDiversionGuard guard = new();
        guard.Observe(At(16, 0), false, 3680, Quiet);
        guard.Observe(At(16, 17, 30), true, 3680, Exporting);
        guard.Observe(At(16, 19), true, 3680, Diverted).Tripped.ShouldBeFalse();
        guard.Observe(At(16, 19, 30), true, 3680, Diverted).Tripped.ShouldBeFalse();
    }

    [TestMethod]
    public void TheHoldOffDoublesWithinTwelveHours_AndStartsAgainAfterThem()
    {
        ExportDiversionGuard guard = new();
        TimeSpan Trip(DateTimeOffset start)
        {
            guard.Observe(start.AddMinutes(-1), false, 3680, Quiet);
            guard.Observe(start, true, 3680, Exporting);
            guard.Observe(start.AddSeconds(61), true, 3680, Diverted);
            ExportDiversionVerdict v = guard.Observe(start.AddSeconds(77), true, 3680, Diverted);
            v.Tripped.ShouldBeTrue();
            guard.Observe(start.AddSeconds(80), false, 3680, Quiet);
            return v.BlockedUntil!.Value - start.AddSeconds(77);
        }

        Trip(At(8, 0)).ShouldBe(TimeSpan.FromMinutes(60));
        Trip(At(10, 0)).ShouldBe(TimeSpan.FromMinutes(120));
        Trip(At(14, 0)).ShouldBe(TimeSpan.FromMinutes(240));
        Trip(At(19, 0)).ShouldBe(TimeSpan.FromMinutes(240), "capped");
        Trip(At(19, 0).AddHours(13)).ShouldBe(TimeSpan.FromMinutes(60), "more than 12 hours since the last: a new start");
    }

    [TestMethod]
    public void WhileBlocked_APassIsAskedForWhenTheHoldOffEnds()
    {
        ExportDiversionGuard guard = new();
        guard.Observe(At(16, 17), false, 3680, Quiet);
        guard.Observe(At(16, 17, 30), true, 3680, Exporting);
        guard.Observe(At(16, 18, 31), true, 3680, Diverted);
        ExportDiversionVerdict tripped = guard.Observe(At(16, 18, 47), true, 3680, Diverted);
        tripped.Tripped.ShouldBeTrue();

        ExportDiversionVerdict later = guard.Observe(At(16, 30), false, 3680, Quiet);
        later.Blocked.ShouldBeTrue();
        later.CheckAgainIn.ShouldBe(At(16, 18, 47).AddMinutes(60) - At(16, 30) + TimeSpan.FromSeconds(1));
        guard.IsBlocked(At(17, 18, 46)).ShouldBeTrue();
        guard.IsBlocked(At(17, 18, 47)).ShouldBeFalse();
        guard.Observe(At(17, 19), false, 3680, Quiet).Blocked.ShouldBeFalse();
    }

    // ===================================================================================================================
    // Fix 2: replayed through the controller with the incident's numbers
    // ===================================================================================================================

    [TestMethod]
    public async Task TheIncident_TheExportIsStoppedMinutesIn_AutoExportsAreHeldAnHour_AndTheDecisionSaysWhy()
    {
        // The charger is the one the old guard could not see: plugged in and in Super Eco, but read as null (quiet) and nothing else known.
        CarLoopControlTests.Rig rig = await ExportBeginsAsync();
        rig.Sent.ShouldBe([BatteryState.ForceDischarging]);

        // The car has started: 16:18:30 is 55 s into the export, too early to judge.
        rig.Live = Diverted;
        (await rig.PassAtAsync(At(16, 18, 30))).ShouldBe(BatteryState.ForceDischarging);

        // 60 s in force: the first look, which is not yet a trip, and 10 s later still not.
        (await rig.PassAtAsync(At(16, 18, 36))).ShouldBe(BatteryState.ForceDischarging);
        (await rig.PassAtAsync(At(16, 18, 46))).ShouldBe(BatteryState.ForceDischarging);

        // Over 15 s later still the same: stopped, in self-use, 80 seconds after it began.
        (await rig.PassAtAsync(At(16, 18, 52))).ShouldBe(BatteryState.NormalTOU);
        rig.Sent.ShouldBe([BatteryState.ForceDischarging, BatteryState.NormalTOU]);

        (await WaitFor(() => PostedReason(rig, r => r.Contains("the export went into the house")) != null)).ShouldBeTrue();
        string reason = PostedReason(rig, r => r.Contains("the export went into the house"))!;
        reason.ShouldContain("7.46 kW load");
        reason.ShouldContain("something follows surplus");
        reason.ShouldContain("held off until 17:18");
        reason.ShouldContain("0.55 kW of the 3.68 kW sent");

        // The plan is told no export counts, so it re-plans and does not count on one.
        await rig.Plans.Received().GetPlanAsync(Arg.Is<AutoPlanRequest>(r => r.CarAbsorbsExport), Arg.Any<bool>());

        // The plan keeps saying export, as the 16:57 one did: through the hour the battery stays in self-use.
        rig.Live = new LivePowerReading(0, -7460, 0, 0);
        foreach (DateTimeOffset at in new[] { At(16, 40), At(16, 57), At(17, 10), At(17, 18) })
        {
            (await rig.PassAtAsync(at)).ShouldBe(BatteryState.NormalTOU, $"held off at {at:HH:mm}");
        }

        // After the hour the car has finished, the house is quiet again and the plan may export: it does.
        rig.Live = Quiet;
        await rig.PassAtAsync(At(17, 18, 30));
        (await rig.PassAtAsync(At(17, 19))).ShouldBe(BatteryState.ForceDischarging);
        await rig.Plans.Received().GetPlanAsync(Arg.Is<AutoPlanRequest>(r => !r.CarAbsorbsExport), Arg.Any<bool>());
    }

    [TestMethod]
    public async Task AGoodExport_IsLeftAlone_ThroughAnOvenAndAKettle()
    {
        CarLoopControlTests.Rig rig = await ExportBeginsAsync();
        rig.Live = new LivePowerReading(0, -(3000 + 3687), 0, 3687);

        foreach (DateTimeOffset at in new[] { At(16, 18, 30), At(16, 19), At(16, 25), At(16, 40) })
        {
            (await rig.PassAtAsync(at)).ShouldBe(BatteryState.ForceDischarging);
        }

        rig.Sent.ShouldBe([BatteryState.ForceDischarging]);
    }

    [TestMethod]
    public async Task WithTheReadingsGone_TheExportIsNeverStopped()
    {
        CarLoopControlTests.Rig rig = await ExportBeginsAsync();
        rig.Live = null;

        foreach (DateTimeOffset at in new[] { At(16, 18, 30), At(16, 19), At(16, 25), At(17, 0) })
        {
            (await rig.PassAtAsync(at)).ShouldBe(BatteryState.ForceDischarging);
        }

        rig.Sent.ShouldBe([BatteryState.ForceDischarging]);
    }

    [TestMethod]
    public async Task AVppExportEvent_KeepsExporting_AndTheRecordAndTheLogSayWhatWasSeen()
    {
        CarLoopControlTests.Rig rig = new(At(16, 0), realPlans: false) { Soc = 85 };
        VppEvent evt = new(At(16, 0), At(17, 0), VppEventDirection.Export, false);
        rig.Vpp.NextEvent(Arg.Any<DateTimeOffset>()).Returns(evt);
        rig.Vpp.EventsBetween(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>()).Returns([evt]);
        rig.PlanSays(AutoAction.Export);

        // The house is quiet and the export begins with the event.
        rig.Live = Quiet;
        await rig.PassAtAsync(At(15, 59));
        (await rig.PassAtAsync(At(16, 0, 5))).ShouldBe(BatteryState.ForceDischarging);
        rig.Live = Exporting;
        await rig.PassAtAsync(At(16, 0, 10));
        rig.Live = Diverted;
        await rig.PassAtAsync(At(16, 1, 15));
        await rig.PassAtAsync(At(16, 1, 25));
        (await rig.PassAtAsync(At(16, 1, 35))).ShouldBe(BatteryState.ForceDischarging, "an event pays about £1 a kWh and keeps exporting");

        (await WaitFor(() => PostedReason(rig, r => r.Contains("carries on because of a VPP export event")) != null)).ShouldBeTrue();
        PostedReason(rig, r => r.Contains("carries on because of a VPP export event"))!.ShouldContain("something follows surplus");
        rig.Sent.ShouldBe([BatteryState.ForceDischarging]);
    }

    [TestMethod]
    public async Task AnOwnersDischargeBoost_AndAManualExportZone_KeepExporting()
    {
        // The owner's discharge boost.
        CarLoopControlTests.Rig boosted = new(At(16, 0), realPlans: false) { Soc = 85 };
        boosted.Held.Battery!.UsageBoosts =
        [
            new UsageBoostDto { Id = "d", Kind = "discharge", Start = At(16, 0).ToString("O"), End = At(18, 0).ToString("O"), Created = At(15, 0).ToString("O") },
        ];
        boosted.PlanSays(AutoAction.SelfUse);
        boosted.Live = Quiet;
        await boosted.PassAtAsync(At(15, 59));
        (await boosted.PassAtAsync(At(16, 0, 5))).ShouldBe(BatteryState.ForceDischarging);
        boosted.Live = Exporting;
        await boosted.PassAtAsync(At(16, 0, 10));
        boosted.Live = Diverted;
        await boosted.PassAtAsync(At(16, 1, 15));
        await boosted.PassAtAsync(At(16, 1, 25));
        (await boosted.PassAtAsync(At(16, 1, 35))).ShouldBe(BatteryState.ForceDischarging);
        (await WaitFor(() => PostedReason(boosted, r => r.Contains("carries on because of a battery boost to discharge")) != null)).ShouldBeTrue();

        // A manual export zone.
        CarLoopControlTests.Rig zoned = new(At(16, 0), realPlans: false) { Soc = 85 };
        zoned.Sut.SetCurrentRules(new BatteryZoneRules
        {
            Rules =
            [
                new BatteryZoneRule
                {
                    Id = "export",
                    StartTime = new TimeDefinition { Type = TimeDefinitionType.FixedTime, FixedTimeMinutes = 0 },
                    EndTime = new TimeDefinition { Type = TimeDefinitionType.FixedTime, FixedTimeMinutes = 1440 },
                    Action = BatteryZoneAction.Export,
                    TargetPercent = 20,
                },
            ],
        });
        // At the zone's target the battery is not exporting, which is what gives the house's load from before the export.
        zoned.Soc = 20;
        zoned.Live = Quiet;
        (await zoned.PassAtAsync(At(15, 59))).ShouldBe(BatteryState.NormalTOU);
        zoned.Soc = 85;
        (await zoned.PassAtAsync(At(16, 0, 5))).ShouldBe(BatteryState.ForceDischarging);
        zoned.Live = Exporting;
        await zoned.PassAtAsync(At(16, 0, 10));
        zoned.Live = Diverted;
        await zoned.PassAtAsync(At(16, 1, 15));
        await zoned.PassAtAsync(At(16, 1, 25));
        (await zoned.PassAtAsync(At(16, 1, 35))).ShouldBe(BatteryState.ForceDischarging);
        (await WaitFor(() => PostedReason(zoned, r => r.Contains("carries on because of a battery rule to export")) != null)).ShouldBeTrue();
    }

    [TestMethod]
    public async Task ATrimmedPowerDownExport_ThatGoesIntoTheHouse_IsStopped_AndTheRemoteControlWithIt()
    {
        // 17:00 on 8 December has had a Power Down the day before, so the export is held at the limit less 250 W (3430 W) by remote control.
        DateTimeOffset five = TrimmedExportControlTests.Five;
        (CarLoopControlTests.Rig rig, FakeRemoteControl fake) = TrimmedExportControlTests.Make(five);
        rig.PlanSays(AutoAction.SelfUse);
        rig.Live = Quiet;
        await rig.PassAtAsync(five.AddMinutes(-1));

        rig.PlanSays(AutoAction.Export);
        await rig.PassAtAsync(five);
        fake.State(FakeRemoteControl.Mode).ShouldBe(FakeRemoteControl.GridControl);
        rig.Sent.ShouldBeEmpty("the inverter stays in self-use underneath");

        LivePowerReading trimmed = new(0, -(450 + 3430), 0, 3430);
        rig.Live = trimmed;
        await rig.PassAtAsync(five.AddSeconds(10));
        rig.Live = new LivePowerReading(0, -(7460 + 545), 0, 545);
        await rig.PassAtAsync(five.AddSeconds(40));
        await rig.PassAtAsync(five.AddSeconds(75));
        await rig.PassAtAsync(five.AddSeconds(85));
        fake.State(FakeRemoteControl.Mode).ShouldBe(FakeRemoteControl.GridControl, "not yet 15 s over the line");

        await rig.PassAtAsync(five.AddSeconds(95));
        await rig.PassAtAsync(five.AddSeconds(130));
        fake.State(FakeRemoteControl.Mode).ShouldBe("Disabled");
        rig.Sent.ShouldBeEmpty("self-use all along: nothing was ever force-discharging, and the stop must not start one");
        (await WaitFor(() => PostedReason(rig, r => r.Contains("the export went into the house")) != null)).ShouldBeTrue();
    }

    // ===================================================================================================================
    // Fix 1: a quiet charger's last known plug state and mode
    // ===================================================================================================================

    /// <summary>The charger as at 16:17 on 2026-12-14: silent since 13:47, so its live reads are null, while Home Assistant still holds plugged in and Super Eco.</summary>
    private static void QuietCharger(CarLoopControlTests.Rig rig, bool? lastPlugged = true, string? lastMode = "Super Eco")
    {
        rig.CarLastReported = At(13, 47);
        rig.Car.IsPluggedIn.Returns((bool?)null);
        rig.Car.ChargeMode.Returns((string?)null);
        rig.Car.LastKnownIsPluggedIn.Returns(lastPlugged);
        rig.Car.LastKnownChargeMode.Returns(lastMode);
    }

    [TestMethod]
    public async Task AQuietCharger_WhoseLastKnownStateIsPluggedInSuperEco_StopsTheExport_AndTheReasonSaysWhoseWordItIs()
    {
        CarLoopControlTests.Rig rig = new(At(16, 17, 30), realPlans: false) { Soc = 85, Current = BatteryState.ForceDischarging };
        QuietCharger(rig);
        rig.PlanSays(AutoAction.Export);

        (await rig.PassAtAsync(At(16, 17, 30))).ShouldBe(BatteryState.NormalTOU);
        await rig.Plans.Received().GetPlanAsync(Arg.Is<AutoPlanRequest>(r => r.CarAbsorbsExport), Arg.Any<bool>());
        (await WaitFor(() => PostedReason(rig, r => r.Contains("its charger follows surplus")) != null)).ShouldBeTrue();
        string reason = PostedReason(rig, r => r.Contains("its charger follows surplus"))!;
        reason.ShouldContain("has not reported since 13:47");
        reason.ShouldContain("last known plug state and mode");
    }

    [TestMethod]
    public async Task AQuietCharger_WhoseLastKnownStateIsUnplugged_OrBoost_OrUnknown_ExportsAsBefore()
    {
        foreach ((bool? plugged, string? mode) in new (bool?, string?)[] { (false, "Super Eco"), (true, "Boost"), (null, "Super Eco"), (true, null), (null, null) })
        {
            CarLoopControlTests.Rig rig = new(At(16, 17, 30), realPlans: false) { Soc = 85 };
            QuietCharger(rig, plugged, mode);
            rig.PlanSays(AutoAction.Export);

            (await rig.PassAtAsync(At(16, 17, 30))).ShouldBe(BatteryState.ForceDischarging, $"last known {plugged}/{mode}");
        }
    }

    [TestMethod]
    public async Task AReportingCharger_IsReadLive_NotFromTheLastKnown()
    {
        // Unplugged now, whatever the last known value says (it is the same thing while the charger reports; the live read wins).
        CarLoopControlTests.Rig rig = new(At(16, 17, 30), realPlans: false) { Soc = 85 };
        rig.CarIs(false, "Super Eco");
        rig.Car.LastKnownIsPluggedIn.Returns(true);
        rig.Car.LastKnownChargeMode.Returns("Super Eco");
        rig.PlanSays(AutoAction.Export);

        (await rig.PassAtAsync(At(16, 17, 30))).ShouldBe(BatteryState.ForceDischarging);
    }

    [TestMethod]
    public async Task AQuietCharger_WithBothTheIncidentsFixes_NeverExportsIntoTheCarInTheFirstPlace()
    {
        // The same afternoon with fix 1 in: nothing is exported at 16:17:30, so nothing has to be stopped at 16:19.
        CarLoopControlTests.Rig rig = new(At(16, 15), realPlans: false) { Soc = 85 };
        QuietCharger(rig);
        rig.PlanSays(AutoAction.Export);
        rig.Live = Quiet;

        foreach (DateTimeOffset at in new[] { At(16, 15), At(16, 17, 30), At(16, 19), At(16, 57), At(17, 18) })
        {
            (await rig.PassAtAsync(at)).ShouldBe(BatteryState.NormalTOU);
        }

        rig.Sent.ShouldBeEmpty();
    }
}
