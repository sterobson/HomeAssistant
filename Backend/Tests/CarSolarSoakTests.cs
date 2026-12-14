using HomeAssistant.Devices.Batteries;
using HomeAssistant.Devices.CarChargers;
using HomeAssistant.Services;
using HomeAssistant.Services.Energy;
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

/// <summary>
/// Charging the car from solar that would be wasted (owner, 2026-12-14: "we are allowed to force charge the car if the prediction is for us to
/// waste solar"). Everything here uses fakes: nothing writes to Home Assistant, the inverter or the charger.
/// </summary>
[TestClass]
public sealed class CarSolarSoakTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    private static DateTimeOffset At(int minutes, int seconds = 0) => T0.AddMinutes(minutes).AddSeconds(seconds);

    /// <summary>One half-hour slot of a projection, starting <see cref="StartMin"/> minutes after noon.</summary>
    private sealed record S(int StartMin, double Clipped = 0, double Export = 0, double Solar = 3, double Load = 0.2, double Import = 35.6,
        double ExportPence = 12, AutoAction Action = AutoAction.SelfUse, bool Vpp = false, double Hours = 0.5);

    private static AutoProjection Projection(DateTimeOffset madeAt, params S[] slots) => new(
        slots.Select(s => new AutoSlot(T0.AddMinutes(s.StartMin), s.Hours, s.Import, s.ExportPence, s.Solar, s.Load, s.Vpp, false, new SlotRule.Free())).ToList(),
        new AutoPlan(slots.Select(s => new PlannedSlot(T0.AddMinutes(s.StartMin), s.Hours, s.Action, 10, 10, s.Solar, s.Load, 0, s.Export, s.Clipped, 0, "plan")).ToList(), 0),
        madeAt);

    /// <summary>Slots at these minutes after noon, each wasting 1 kWh by clipping.</summary>
    private static AutoProjection Clipping(DateTimeOffset madeAt, params int[] startMinutes) =>
        Projection(madeAt, startMinutes.Select(m => new S(m, Clipped: 1.0)).ToArray());

    private static AutoProjection Nothing(DateTimeOffset madeAt) => Projection(madeAt, new S(0), new S(30), new S(60));

    // ===================================================================================================================
    // Finding the waste in the plan
    // ===================================================================================================================

    [TestMethod]
    public void ClippedSolarInTheSlotNow_IsWasted_AndTheWindowEndsWhereTheRunStops()
    {
        WastedSolar? waste = CarSolarSoakRules.FindWaste(Projection(T0, new S(0, Clipped: 0.7), new S(30, Clipped: 0.7), new S(60), new S(90, Clipped: 2)), At(5));

        waste.ShouldNotBeNull();
        waste.Kwh.ShouldBe(1.4, 0.001);
        waste.ClippedKwh.ShouldBe(1.4, 0.001);
        waste.SoldKwh.ShouldBe(0);
        waste.WindowStart.ShouldBe(At(0));
        waste.WindowEnd.ShouldBe(At(60), "the run stops at the gap, so the later slot is not part of it");
        waste.Describe().ShouldBe("1.4 kWh of solar that would otherwise be lost");
    }

    [TestMethod]
    public void UnderTheThreshold_NothingIsWasted()
    {
        CarSolarSoakRules.FindWaste(Projection(T0, new S(0, Clipped: 0.4)), At(5)).ShouldBeNull();
        CarSolarSoakRules.FindWaste(Projection(T0, new S(0, Clipped: 0.5)), At(5)).ShouldNotBeNull();
    }

    [TestMethod]
    public void ASlotThatStartsWithinTheLead_Counts_AndOneFurtherOffDoesNot()
    {
        CarSolarSoakRules.FindWaste(Projection(T0, new S(0), new S(30, Clipped: 1)), At(16)).ShouldNotBeNull("the slot starts in 14 minutes");
        CarSolarSoakRules.FindWaste(Projection(T0, new S(0), new S(30, Clipped: 1)), At(14)).ShouldBeNull("the slot starts in 16 minutes");
    }

    [TestMethod]
    public void ASlotThatHasEnded_IsIgnored()
    {
        CarSolarSoakRules.FindWaste(Projection(T0, new S(0, Clipped: 3), new S(30)), At(35)).ShouldBeNull();
    }

    [TestMethod]
    public void OnFlux_SolarSoldBelowTheCheapestLaterImport_IsWasted_AndTheWordsSayWhy()
    {
        // 10.6p off-peak export against a 15.5p night import ahead.
        AutoProjection flux = Projection(T0,
            new S(0, Export: 1.2, Solar: 2.0, Load: 0.3, Import: 25.6, ExportPence: 10.6),
            new S(600, Import: 15.5, ExportPence: 10.6));

        WastedSolar? waste = CarSolarSoakRules.FindWaste(flux, At(1));

        waste.ShouldNotBeNull();
        waste.SoldKwh.ShouldBe(1.2, 0.001);
        waste.Describe().ShouldBe("1.2 kWh of solar that would be sold at 10.6p, less than charging the car later at 15.5p");
    }

    [TestMethod]
    public void OnIntelligentGo_AnExportAt12pAgainst7p6_IsNotWasted()
    {
        AutoProjection go = Projection(T0,
            new S(0, Export: 1.2, Solar: 2.0, Load: 0.3, Import: 35.6, ExportPence: 12),
            new S(600, Import: 7.6, ExportPence: 12));

        CarSolarSoakRules.FindWaste(go, At(1)).ShouldBeNull("selling at 12p beats the 7.6p it would cost later");
    }

    [TestMethod]
    public void OnIntelligentGo_LotsOfClippedSolarCounts_EvenThoughTheCarAlsoTakesTheExport()
    {
        // The car takes the 1.2 kWh that would be exported at 12p as well as the 2.0 kWh clipped: 3.2 x 7.6p - 1.2 x 12p = 9.9p, 3.1p a kWh.
        AutoProjection go = Projection(T0, new S(0, Clipped: 2.0, Export: 1.2, Solar: 5.0, Load: 0.3, Import: 35.6, ExportPence: 12), new S(600, Import: 7.6));

        WastedSolar? waste = CarSolarSoakRules.FindWaste(go, At(1));

        waste.ShouldNotBeNull();
        waste.SoldKwh.ShouldBe(0);
        waste.ClippedKwh.ShouldBe(2.0, 0.001);
    }

    [TestMethod]
    public void OnIntelligentGo_ALittleClippedSolar_IsNotWorthTheExportTheCarWouldAlsoTake()
    {
        // 0.9 x 7.6p ... the car also takes 1.2 kWh of export worth 12p: 2.1 x 7.6p - 1.2 x 12p = 1.6p, 0.74p a kWh, under the 1p margin.
        AutoProjection go = Projection(T0, new S(0, Clipped: 0.9, Export: 1.2, Solar: 5.0, Load: 0.3, Import: 35.6, ExportPence: 12), new S(600, Import: 7.6));

        CarSolarSoakRules.FindWaste(go, At(1)).ShouldBeNull();

        // With nothing exported alongside, the same clipping is worth taking.
        CarSolarSoakRules.FindWaste(Projection(T0, new S(0, Clipped: 0.9, Solar: 5.0, Load: 0.3, Import: 35.6), new S(600, Import: 7.6)), At(1)).ShouldNotBeNull();
    }

    [TestMethod]
    public void AFirstSlotThatIsPartOfAHalfHour_StillJoinsTheSlotThatFollowsIt()
    {
        // The plan's first slot starts when the plan was made and runs to the next half hour: 20 minutes here, its end a tick off the next start.
        WastedSolar? waste = CarSolarSoakRules.FindWaste(Projection(T0, new S(10, Hours: 1 / 3.0, Clipped: 1), new S(30, Clipped: 1), new S(60)), At(11));

        waste.ShouldNotBeNull();
        waste.WindowEnd.ShouldBe(At(60), "the second slot joins although the first one's end is not exactly its start");
    }

    [TestMethod]
    public void ASaleWithinAPennyOfTheLaterImport_IsNotWasted()
    {
        // 14.6p out against 15.5p in is 0.9p: not worth a switch.
        CarSolarSoakRules.FindWaste(Projection(T0, new S(0, Export: 1.2, Solar: 2.0, Load: 0.3, ExportPence: 14.6), new S(600, Import: 15.5)), At(1)).ShouldBeNull();
        CarSolarSoakRules.FindWaste(Projection(T0, new S(0, Export: 1.2, Solar: 2.0, Load: 0.3, ExportPence: 14.4), new S(600, Import: 15.5)), At(1)).ShouldNotBeNull();
    }

    [TestMethod]
    public void TheCheapestImportIsLookedForOnlyADayAhead()
    {
        // The 12p import at 10:00 is within a day and the 5p one at 13:00 the next day is not: selling at 10.6p is cheap against 12p.
        AutoProjection far = Projection(T0, new S(0, Export: 1.2, Solar: 2.0, Load: 0.3, Import: 25.6, ExportPence: 10.6), new S(600, Import: 12), new S(25 * 60, Import: 5));

        CarSolarSoakRules.FindWaste(far, At(1)).ShouldNotBeNull("the 5p import is more than 24 hours away, so it is not what charging later would cost");

        // And a 5p one inside the day does count.
        AutoProjection near = Projection(T0, new S(0, Export: 1.2, Solar: 2.0, Load: 0.3, Import: 25.6, ExportPence: 10.6), new S(600, Import: 12), new S(23 * 60, Import: 5));
        CarSolarSoakRules.FindWaste(near, At(1)).ShouldBeNull();
    }

    [TestMethod]
    public void AForcedExport_AndAVppEvent_AreBatteryEnergy_NotWastedSolar()
    {
        AutoProjection cheap = Projection(T0, new S(0, Export: 3.0, Solar: 4.0, Load: 0.3, Import: 25.6, ExportPence: 10.6, Action: AutoAction.Export), new S(600, Import: 15.5));
        CarSolarSoakRules.FindWaste(cheap, At(1)).ShouldBeNull();

        AutoProjection vpp = Projection(T0, new S(0, Export: 3.0, Solar: 4.0, Load: 0.3, Import: 25.6, ExportPence: 10.6, Vpp: true), new S(600, Import: 15.5));
        CarSolarSoakRules.FindWaste(vpp, At(1)).ShouldBeNull();
    }

    [TestMethod]
    public void ExportsAreCountedOnlyUpToTheSolarSurplus()
    {
        // 2 kWh "exported" in a slot with only 0.6 kWh of solar over the house's use: the rest came from the battery.
        AutoProjection p = Projection(T0, new S(0, Export: 2.0, Solar: 0.8, Load: 0.2, Import: 25.6, ExportPence: 10.6), new S(600, Import: 15.5));

        CarSolarSoakRules.FindWaste(p, At(1))!.SoldKwh.ShouldBe(0.6, 0.001);
    }

    [TestMethod]
    public void ATooOldOrMissingProjection_SaysNothing()
    {
        CarSolarSoakRules.FindWaste(null, At(1)).ShouldBeNull();
        CarSolarSoakRules.FindWaste(Clipping(T0.AddMinutes(-61), 0), At(1)).ShouldBeNull();
        CarSolarSoakRules.FindWaste(Clipping(T0.AddMinutes(-59), 0), At(1)).ShouldNotBeNull();
    }

    // ===================================================================================================================
    // The decision
    // ===================================================================================================================

    private static WastedSolar SomeWaste => new(1.4, 1.4, 0, At(0), At(60), null, null);

    private static SolarSoakFacts Facts(int minutes = 5, bool enabled = true, bool hasSwitch = true, bool? switchOn = false, bool? plugged = true,
        string? mode = "Super Eco", bool dispatch = false, bool vpp = false, bool exporting = false, WastedSolar? waste = null, bool noWaste = false,
        TimeSpan? sinceEnded = null) =>
        new(At(minutes), enabled, hasSwitch, switchOn, plugged, mode, dispatch, vpp, exporting, noWaste ? null : waste ?? SomeWaste, sinceEnded ?? TimeSpan.MaxValue);

    private static SolarSoakRecord Record(int startedMinutes = 0, int windowEndMinutes = 60, bool seenOn = true) => new()
    {
        StartedAt = At(startedMinutes),
        WindowEnd = At(windowEndMinutes),
        EntityId = "switch.fake_charging",
        LastWasteAt = At(startedMinutes),
        LastCommandAt = At(startedMinutes),
        SeenOn = seenOn,
        OnAttempts = 1,
    };

    [TestMethod]
    public void WhenEverythingHolds_TheChargerIsSwitchedOn_AndTheWordsSayHow()
    {
        SolarSoakStep step = CarSolarSoak.Decide(Facts(), null);

        step.Kind.ShouldBe(SolarSoakKind.SwitchOn);
        step.Reason.ShouldBe("Car charger switched on to take 1.4 kWh of solar that would otherwise be lost");
    }

    [TestMethod]
    public void InEco_NothingIsDone_BecauseEcoTopsUpFromTheGrid_AndItIsLoggedOnce()
    {
        // Owner: "surplus only, never import". The vendor describes Eco as solar with a grid top-up to keep its minimum rate, and Super Eco as
        // surplus only (the vendor's description, not verified on this unit), so only Super Eco is used.
        SolarSoakStep step = CarSolarSoak.Decide(Facts(mode: "Eco"), null);

        step.Kind.ShouldBe(SolarSoakKind.Nothing);
        step.LogOnce.ShouldBeTrue();
        step.Reason.ShouldContain("Eco tops up from the grid");
        CarSolarSoak.Decide(Facts(mode: "super_eco"), null).Kind.ShouldBe(SolarSoakKind.SwitchOn);
        CarSolarSoak.Decide(Facts(mode: "Super-Eco"), null).Kind.ShouldBe(SolarSoakKind.SwitchOn);
    }

    [TestMethod]
    public void AChargerMovedFromSuperEcoToEcoMidSoak_ReleasesTheRecord_AndSendsNothing()
    {
        CarSolarSoak.Decide(Facts(5, switchOn: true, mode: "Eco"), Record()).Kind.ShouldBe(SolarSoakKind.Release);
    }

    [TestMethod]
    public void TheCheapSaleWording_NamesBothPrices()
    {
        WastedSolar sold = new(1.4, 0, 1.4, At(0), At(60), 10.6, 15.5);

        CarSolarSoak.Decide(Facts(waste: sold), null).Reason
            .ShouldBe("Car charger switched on to take 1.4 kWh of solar that would be sold at 10.6p, less than charging the car later at 15.5p");
    }

    [TestMethod]
    public void NothingIsStarted_WhenAnyOneConditionFails()
    {
        CarSolarSoak.Decide(Facts(enabled: false), null).Kind.ShouldBe(SolarSoakKind.Nothing);
        CarSolarSoak.Decide(Facts(hasSwitch: false), null).Kind.ShouldBe(SolarSoakKind.Nothing);
        CarSolarSoak.Decide(Facts(noWaste: true), null).Kind.ShouldBe(SolarSoakKind.Nothing);
        CarSolarSoak.Decide(Facts(plugged: false), null).Kind.ShouldBe(SolarSoakKind.Nothing);
        CarSolarSoak.Decide(Facts(plugged: null), null).Kind.ShouldBe(SolarSoakKind.Nothing);
        CarSolarSoak.Decide(Facts(switchOn: true), null).Kind.ShouldBe(SolarSoakKind.Nothing);
        CarSolarSoak.Decide(Facts(switchOn: null), null).Kind.ShouldBe(SolarSoakKind.Nothing);
        CarSolarSoak.Decide(Facts(mode: null), null).Kind.ShouldBe(SolarSoakKind.Nothing);
        CarSolarSoak.Decide(Facts(mode: ""), null).Kind.ShouldBe(SolarSoakKind.Nothing);
        CarSolarSoak.Decide(Facts(dispatch: true), null).Kind.ShouldBe(SolarSoakKind.Nothing);
        CarSolarSoak.Decide(Facts(vpp: true), null).Kind.ShouldBe(SolarSoakKind.Nothing);
        CarSolarSoak.Decide(Facts(exporting: true), null).Kind.ShouldBe(SolarSoakKind.Nothing);
    }

    [TestMethod]
    public void InBoost_NothingIsDone_TheModeIsNeverChanged_AndItIsLoggedOnce()
    {
        SolarSoakStep step = CarSolarSoak.Decide(Facts(mode: "Boost"), null);

        step.Kind.ShouldBe(SolarSoakKind.Nothing);
        step.LogOnce.ShouldBeTrue();
        step.Reason.ShouldContain("Boost");
    }

    [TestMethod]
    public void AfterASoakEnds_AnotherWaitsTenMinutes()
    {
        CarSolarSoak.Decide(Facts(sinceEnded: TimeSpan.FromMinutes(9)), null).Kind.ShouldBe(SolarSoakKind.Nothing);
        CarSolarSoak.Decide(Facts(sinceEnded: TimeSpan.FromMinutes(10)), null).Kind.ShouldBe(SolarSoakKind.SwitchOn);
    }

    [TestMethod]
    public void WhileTheWasteShows_TheChargerStaysOn_AndTheWindowIsExtended()
    {
        SolarSoakRecord record = Record();
        SolarSoakFacts facts = Facts(30, switchOn: true, waste: new WastedSolar(1, 1, 0, At(30), At(90), null, null));
        CarSolarSoak.Observe(facts, record);

        CarSolarSoak.Decide(facts, record).Kind.ShouldBe(SolarSoakKind.Nothing);
        record.WindowEnd.ShouldBe(At(90));
        record.LastWasteAt.ShouldBe(At(30));
    }

    [TestMethod]
    public void WhenThePlanStopsShowingWaste_TheChargerStaysOnForTheHold_AndTheMinimumTime_ThenGoesOff()
    {
        SolarSoakRecord record = Record(startedMinutes: 0);

        // 5 minutes in, no waste: under both the hold and the minimum.
        CarSolarSoak.Decide(Facts(5, switchOn: true, noWaste: true), record).Kind.ShouldBe(SolarSoakKind.Nothing);
        // 9 minutes: still inside.
        CarSolarSoak.Decide(Facts(9, switchOn: true, noWaste: true), record).Kind.ShouldBe(SolarSoakKind.Nothing);
        // 10 minutes: both are over.
        SolarSoakStep off = CarSolarSoak.Decide(Facts(10, switchOn: true, noWaste: true), record);
        off.Kind.ShouldBe(SolarSoakKind.SwitchOff);
        off.Reason.ShouldContain("no longer shows wasted solar");
    }

    [TestMethod]
    public void AWobbleInTheForecast_DoesNotSwitchIt_BecauseTheHoldRestartsWithEachSightOfWaste()
    {
        SolarSoakRecord record = Record(startedMinutes: 0);
        CarSolarSoakFactsObserve(Facts(20, switchOn: true), record);

        // Waste seen at 20 minutes, gone at 25: the hold counts from 20.
        CarSolarSoak.Decide(Facts(25, switchOn: true, noWaste: true), record).Kind.ShouldBe(SolarSoakKind.Nothing);
        CarSolarSoak.Decide(Facts(30, switchOn: true, noWaste: true), record).Kind.ShouldBe(SolarSoakKind.SwitchOff);
    }

    private static void CarSolarSoakFactsObserve(SolarSoakFacts facts, SolarSoakRecord record) => CarSolarSoak.Observe(facts, record);

    [TestMethod]
    [DataRow("setting")]
    [DataRow("vpp")]
    [DataRow("exporting")]
    public void EachThingThatStopsHolding_SwitchesAnOwnedChargerOff(string what)
    {
        SolarSoakFacts facts = what switch
        {
            "setting" => Facts(5, switchOn: true, enabled: false),
            "vpp" => Facts(5, switchOn: true, vpp: true),
            _ => Facts(5, switchOn: true, exporting: true),
        };

        CarSolarSoak.Decide(facts, Record()).Kind.ShouldBe(SolarSoakKind.SwitchOff);
    }

    [TestMethod]
    public void AModeThatNoLongerFollowsSurplus_ReleasesTheRecord_AndSendsNothing()
    {
        // Someone (or Octopus) put the charger in Boost mid-soak: switching it off would stop a charge that is not ours to stop.
        SolarSoakStep step = CarSolarSoak.Decide(Facts(5, switchOn: true, mode: "Boost"), Record());

        step.Kind.ShouldBe(SolarSoakKind.Release);
    }

    [TestMethod]
    public void WhenTheCarIsUnplugged_ThereIsNothingToDo_AndNothingIsSent()
    {
        SolarSoakStep step = CarSolarSoak.Decide(Facts(5, switchOn: true, plugged: false), Record());

        step.Kind.ShouldBe(SolarSoakKind.Release);
    }

    [TestMethod]
    public void WhenADispatchCoversNow_TheChargerIsLeftOn_EvenThoughOctopusHasPutItInBoost()
    {
        // Octopus puts the charger in Boost for a dispatch: that must not read as "the mode no longer follows surplus".
        SolarSoakStep step = CarSolarSoak.Decide(Facts(5, switchOn: true, mode: "Boost", dispatch: true), Record());

        step.Kind.ShouldBe(SolarSoakKind.Release);
        step.Reason.ShouldContain("dispatch");
    }

    [TestMethod]
    public void AChargerThatIsNotReporting_KeepsTheRecord_AndSendsNothing_UntilItIsLongPast()
    {
        SolarSoakRecord record = Record(windowEndMinutes: 60);

        CarSolarSoak.Decide(Facts(5, switchOn: null, mode: null, plugged: null, noWaste: true), record).Kind.ShouldBe(SolarSoakKind.Nothing);
        CarSolarSoak.Decide(Facts(80, switchOn: null, mode: null, plugged: null, noWaste: true), record).Kind.ShouldBe(SolarSoakKind.Nothing);
        CarSolarSoak.Decide(Facts(91, switchOn: null, mode: null, plugged: null, noWaste: true), record).Kind.ShouldBe(SolarSoakKind.Release);
    }

    [TestMethod]
    public void SomeoneSwitchingItOff_DuringTheWindow_LeavesItOffForTheRestOfTheWindow()
    {
        SolarSoakRecord record = Record(seenOn: true);

        SolarSoakStep off = CarSolarSoak.Decide(Facts(20, switchOn: false), record);
        off.Kind.ShouldBe(SolarSoakKind.LeaveOff);

        record.LeftOff = true;
        CarSolarSoak.Decide(Facts(30, switchOn: false), record).Kind.ShouldBe(SolarSoakKind.Nothing);
        CarSolarSoak.Decide(Facts(45, switchOn: false), record).Kind.ShouldBe(SolarSoakKind.Nothing);
        CarSolarSoak.Decide(Facts(60, switchOn: false), record).Kind.ShouldBe(SolarSoakKind.Release);
    }

    [TestMethod]
    public void ACommandThatNeverLanded_IsSentOnceMore_ThenGivenUp()
    {
        SolarSoakRecord record = Record(seenOn: false);

        // Inside the settle time: wait.
        CarSolarSoak.Decide(Facts(0, switchOn: false), record).Kind.ShouldBe(SolarSoakKind.Nothing);
        // After it, never read on: one more try.
        CarSolarSoak.Decide(Facts(1, switchOn: false), record).Kind.ShouldBe(SolarSoakKind.SwitchOn);
        record.OnAttempts = CarSolarSoak.MaxOnAttempts;
        CarSolarSoak.Decide(Facts(2, switchOn: false), record).Kind.ShouldBe(SolarSoakKind.Failed);
    }

    [TestMethod]
    public void AnOffCommand_IsConfirmedByTheReadBack_NotByTheStatusCode()
    {
        SolarSoakRecord record = Record();
        record.Ending = true;
        record.OffAttempts = 1;
        record.LastCommandAt = At(10);

        CarSolarSoak.Decide(Facts(10, switchOn: true), record).Kind.ShouldBe(SolarSoakKind.Nothing);
        CarSolarSoak.Decide(Facts(11, switchOn: true), record).Kind.ShouldBe(SolarSoakKind.SwitchOff);
        CarSolarSoak.Decide(Facts(11, switchOn: false), record).Kind.ShouldBe(SolarSoakKind.Release);
        record.OffAttempts = CarSolarSoak.MaxOffAttempts;
        CarSolarSoak.Decide(Facts(12, switchOn: true), record).Kind.ShouldBe(SolarSoakKind.Failed);
    }

    // ===================================================================================================================
    // The service: the record, the commands, the read-back
    // ===================================================================================================================

    private sealed class Rig : IDisposable
    {
        public FakeCarCharger Control { get; } = new() { IsSwitchOn = false };
        public ICarCharger Car { get; } = Substitute.For<ICarCharger>();
        public FakeTimeProvider Time { get; } = new();
        public DeviceSettingsDto Settings { get; } = new() { CarCharger = new CarChargerSettingsDto() };
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"car-solar-soak-{Guid.NewGuid():N}.json");
        public bool? Plugged { get; set; } = true;
        public string? Mode { get; set; } = "Super Eco";
        public CarChargerSolarSoak Sut { get; private set; }

        public Rig()
        {
            Car.IsPluggedIn.Returns(_ => Plugged);
            Car.ChargeMode.Returns(_ => Mode);
            Time.SetSpecificDateTime(T0);
            Sut = Build();
        }

        public CarChargerSolarSoak Build()
        {
            IDeviceSettingsPersistenceService settings = Substitute.For<IDeviceSettingsPersistenceService>();
            settings.GetSettingsAsync().Returns(_ => Task.FromResult(Settings));
            Sut = new CarChargerSolarSoak(Control, Car, settings, Time, Substitute.For<ILogger<CarChargerSolarSoak>>(), Path);
            return Sut;
        }

        public async Task<SolarSoakOutcome> PassAsync(DateTimeOffset at, AutoProjection? projection, bool exporting = false, bool vpp = false)
        {
            Time.SetSpecificDateTime(at);
            SolarSoakOutcome outcome = await Sut.EvaluateAsync(projection, exporting, vpp);
            await outcome.Command;
            return outcome;
        }

        public void Dispose()
        {
            if (File.Exists(Path))
            {
                File.Delete(Path);
            }
        }
    }

    [TestMethod]
    public async Task ItSwitchesTheChargerOn_KeepsARecord_AndSwitchesItOffWhenTheWasteHasGone()
    {
        using Rig rig = new();

        SolarSoakOutcome start = await rig.PassAsync(At(0), Clipping(At(0), 0, 30));
        start.Step.Kind.ShouldBe(SolarSoakKind.SwitchOn);
        start.Note.ShouldNotBeNull();
        start.Note.ShouldContain("the battery follows its plan");
        rig.Control.Commands.ShouldBe([true]);
        rig.Control.IsSwitchOn.ShouldBe(true);
        rig.Sut.Record.ShouldNotBeNull();
        rig.Sut.Record.WindowEnd.ShouldBe(At(60));
        File.Exists(rig.Path).ShouldBeTrue();

        // Soaking: nothing more is sent.
        (await rig.PassAsync(At(1), Clipping(At(1), 0, 30))).Step.Kind.ShouldBe(SolarSoakKind.Nothing);
        rig.Control.Commands.ShouldBe([true]);

        // The sun goes in: held for the minimum, then off.
        (await rig.PassAsync(At(5), Nothing(At(5)))).Step.Kind.ShouldBe(SolarSoakKind.Nothing);
        SolarSoakOutcome off = await rig.PassAsync(At(11), Nothing(At(11)));
        off.Step.Kind.ShouldBe(SolarSoakKind.SwitchOff);
        off.Note.ShouldNotBeNull("switching it off is a row on the decision strip");
        rig.Control.Commands.ShouldBe([true, false]);

        // Read back off: the record is forgotten, the file with it.
        (await rig.PassAsync(At(11, 40), Nothing(At(11, 40)))).Step.Kind.ShouldBe(SolarSoakKind.Release);
        rig.Sut.Record.ShouldBeNull();
        File.Exists(rig.Path).ShouldBeFalse();
    }

    [TestMethod]
    public async Task AfterARestart_TheOnItMadeIsNotForgotten_AndItIsSwitchedOffWhenTheWasteHasGone()
    {
        using Rig rig = new();
        await rig.PassAsync(At(0), Clipping(At(0), 0, 30));
        rig.Control.Commands.ShouldBe([true]);

        // The app restarts: a new service reads the record.
        CarChargerSolarSoak restarted = rig.Build();
        restarted.Record.ShouldNotBeNull();

        SolarSoakOutcome outcome = await rig.PassAsync(At(20), Nothing(At(20)));
        outcome.Step.Kind.ShouldBe(SolarSoakKind.SwitchOff);
        rig.Control.Commands.ShouldBe([true, false]);
    }

    [TestMethod]
    public async Task ACharger_ItDidNotSwitchOn_IsNeverSwitchedOff()
    {
        using Rig rig = new();
        rig.Control.IsSwitchOn = true;

        // Someone's own charge is running when the plan shows waste, and later when it does not.
        (await rig.PassAsync(At(0), Clipping(At(0), 0, 30))).Step.Kind.ShouldBe(SolarSoakKind.Nothing);
        (await rig.PassAsync(At(20), Nothing(At(20)))).Step.Kind.ShouldBe(SolarSoakKind.Nothing);
        (await rig.PassAsync(At(40), Nothing(At(40)))).Step.Kind.ShouldBe(SolarSoakKind.Nothing);

        rig.Control.Commands.ShouldBeEmpty();
        rig.Sut.Record.ShouldBeNull();
        File.Exists(rig.Path).ShouldBeFalse();
    }

    [TestMethod]
    public async Task ADispatchStartingMidSoak_LeavesTheChargerOn_AndForgetsTheRecord()
    {
        using Rig rig = new();
        await rig.PassAsync(At(0), Clipping(At(0), 0, 30));

        // Octopus starts a dispatch and puts the charger in Boost.
        rig.Control.Dispatches.Add((At(20), At(80)));
        rig.Mode = "Boost";
        SolarSoakOutcome outcome = await rig.PassAsync(At(25), Nothing(At(25)));

        outcome.Step.Kind.ShouldBe(SolarSoakKind.Release);
        rig.Control.Commands.ShouldBe([true], "no off is sent into a dispatch");
        rig.Control.IsSwitchOn.ShouldBe(true);
        rig.Sut.Record.ShouldBeNull();
    }

    [TestMethod]
    [DataRow("Boost")]
    [DataRow("Eco")]
    public async Task InBoostOrEco_NoCommandIsSent_AndTheModeIsLeftAlone(string mode)
    {
        using Rig rig = new();
        rig.Mode = mode;

        SolarSoakOutcome outcome = await rig.PassAsync(At(0), Clipping(At(0), 0, 30));

        outcome.Step.Kind.ShouldBe(SolarSoakKind.Nothing);
        outcome.Step.LogOnce.ShouldBeTrue();
        rig.Control.Commands.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task AStaleCharger_GetsNoCommand_AtTheStart_AndNoneWhileARecordIsHeld()
    {
        using Rig rig = new();
        rig.Control.IsSwitchOn = null;
        rig.Plugged = null;
        rig.Mode = null;

        (await rig.PassAsync(At(0), Clipping(At(0), 0, 30))).Step.Kind.ShouldBe(SolarSoakKind.Nothing);
        rig.Control.Commands.ShouldBeEmpty();

        // Now a record is held, and the charger goes quiet.
        rig.Control.IsSwitchOn = false;
        rig.Plugged = true;
        rig.Mode = "Super Eco";
        await rig.PassAsync(At(1), Clipping(At(1), 0, 30));
        rig.Control.Commands.ShouldBe([true]);
        rig.Control.IsSwitchOn = null;
        rig.Plugged = null;
        rig.Mode = null;

        SolarSoakOutcome quiet = await rig.PassAsync(At(30), Nothing(At(30)));

        quiet.Step.Kind.ShouldBe(SolarSoakKind.Nothing);
        quiet.HoldsCharger.ShouldBeTrue();
        rig.Control.Commands.ShouldBe([true], "nothing is sent blind to a charger that cannot be heard");
        rig.Sut.Record.ShouldNotBeNull();
    }

    [TestMethod]
    public async Task AVppEvent_StopsASoak_AheadOfTheEvent_AndNoneStartsAroundOne()
    {
        using Rig rig = new();

        (await rig.PassAsync(At(0), Clipping(At(0), 0, 30), vpp: true)).Step.Kind.ShouldBe(SolarSoakKind.Nothing);
        rig.Control.Commands.ShouldBeEmpty();

        await rig.PassAsync(At(1), Clipping(At(1), 0, 30));
        rig.Control.Commands.ShouldBe([true]);

        // An event comes within ten minutes: off, whatever the plan still shows, so the VPP pause never sees a charger the soak owns.
        SolarSoakOutcome outcome = await rig.PassAsync(At(5), Clipping(At(5), 0, 30), vpp: true);
        outcome.Step.Kind.ShouldBe(SolarSoakKind.SwitchOff);
        rig.Control.Commands.ShouldBe([true, false]);
    }

    [TestMethod]
    public async Task AForcedExport_StopsASoak_AndStopsOneStarting()
    {
        using Rig rig = new();

        (await rig.PassAsync(At(0), Clipping(At(0), 0, 30), exporting: true)).Step.Kind.ShouldBe(SolarSoakKind.Nothing);
        rig.Control.Commands.ShouldBeEmpty();

        await rig.PassAsync(At(1), Clipping(At(1), 0, 30));
        (await rig.PassAsync(At(2), Clipping(At(2), 0, 30), exporting: true)).Step.Kind.ShouldBe(SolarSoakKind.SwitchOff);
    }

    [TestMethod]
    public async Task SomeoneSwitchingItOffDuringTheWindow_IsLeftAlone_UntilTheWindowEnds()
    {
        using Rig rig = new();
        await rig.PassAsync(At(0), Clipping(At(0), 0, 30));
        await rig.PassAsync(At(1), Clipping(At(1), 0, 30));
        rig.Control.Commands.ShouldBe([true]);

        // A person switches it off in the Hypervolt app.
        rig.Control.IsSwitchOn = false;
        SolarSoakOutcome left = await rig.PassAsync(At(3), Clipping(At(3), 0, 30));
        left.Step.Kind.ShouldBe(SolarSoakKind.LeaveOff);
        left.Note.ShouldNotBeNull("the decision strip gets a row for it");
        left.HoldsCharger.ShouldBeFalse("a charger left off is not ours: the VPP pause may look at it, and the battery is held for a car that charges");
        (await rig.PassAsync(At(10), Clipping(At(10), 0, 30))).Step.Kind.ShouldBe(SolarSoakKind.Nothing);
        (await rig.PassAsync(At(40), Clipping(At(40), 0, 30))).Step.Kind.ShouldBe(SolarSoakKind.Nothing);
        rig.Control.Commands.ShouldBe([true], "it is not switched on again within the window");

        // The window was to 13:00: after it the record is forgotten.
        (await rig.PassAsync(At(61), Nothing(At(61)))).Step.Kind.ShouldBe(SolarSoakKind.Release);
        rig.Sut.Record.ShouldBeNull();
    }

    [TestMethod]
    public async Task AChargerPutInBoostMidSoak_IsLeftAsItIs_TheRecordIsForgotten_AndTheBatteryIsHeldAgain()
    {
        using Rig rig = new();
        await rig.PassAsync(At(0), Clipping(At(0), 0, 30));
        rig.Control.Commands.ShouldBe([true]);
        rig.Sut.SuppressesCarHold("Super Eco").ShouldBeTrue();

        rig.Mode = "Boost";
        SolarSoakOutcome outcome = await rig.PassAsync(At(5), Clipping(At(5), 0, 30));

        outcome.Step.Kind.ShouldBe(SolarSoakKind.Release);
        rig.Control.Commands.ShouldBe([true], "no off is sent: the charge is not ours to stop");
        rig.Sut.Record.ShouldBeNull();
        rig.Sut.SuppressesCarHold("Boost").ShouldBeFalse();
    }

    [TestMethod]
    public async Task WhenHomeAssistantRefusesTheFirstCommand_NothingIsRecorded_AndItIsNotRetriedAtOnce()
    {
        using Rig rig = new();
        rig.Control.Accept = false;

        await rig.PassAsync(At(0), Clipping(At(0), 0, 30));
        rig.Sut.Record.ShouldBeNull();
        rig.Control.Commands.ShouldBe([true]);

        await rig.PassAsync(At(1), Clipping(At(1), 0, 30));
        rig.Control.Commands.Count.ShouldBe(1, "backed off for two minutes");

        rig.Control.Accept = true;
        await rig.PassAsync(At(3), Clipping(At(3), 0, 30));
        rig.Control.Commands.Count.ShouldBe(2);
    }

    [TestMethod]
    public async Task TheSettingOff_StartsNothing_AndEndsASoakInProgress()
    {
        using Rig rig = new();
        rig.Settings.CarCharger!.ChargeFromWastedSolar = false;
        (await rig.PassAsync(At(0), Clipping(At(0), 0, 30))).Step.Kind.ShouldBe(SolarSoakKind.Nothing);
        rig.Control.Commands.ShouldBeEmpty();

        rig.Settings.CarCharger.ChargeFromWastedSolar = null;
        await rig.PassAsync(At(1), Clipping(At(1), 0, 30));
        rig.Control.Commands.ShouldBe([true], "null means on");

        rig.Settings.CarCharger.ChargeFromWastedSolar = false;
        (await rig.PassAsync(At(2), Clipping(At(2), 0, 30))).Step.Kind.ShouldBe(SolarSoakKind.SwitchOff);
    }

    [TestMethod]
    public async Task AHouseWithoutAChargerSwitch_DoesNothing()
    {
        using Rig rig = new();
        rig.Control.SwitchEntityId = null;

        (await rig.PassAsync(At(0), Clipping(At(0), 0, 30))).Step.Kind.ShouldBe(SolarSoakKind.Nothing);
        rig.Control.Commands.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task TheBatteryIsNotHeldForTheCar_WhileItSoaks_AndForNinetySecondsAfter_ButOnlyInASurplusMode()
    {
        using Rig rig = new();
        rig.Sut.SuppressesCarHold("Super Eco").ShouldBeFalse("nothing has been switched on");

        await rig.PassAsync(At(0), Clipping(At(0), 0, 30));
        rig.Sut.SuppressesCarHold("Super Eco").ShouldBeTrue();
        rig.Sut.SuppressesCarHold("Eco").ShouldBeFalse("Eco tops up from the grid, so the battery is held for it as ever");
        rig.Sut.SuppressesCarHold("Boost").ShouldBeFalse("a charge that is not surplus-only holds the battery as ever");
        rig.Sut.SuppressesCarHold(null).ShouldBeFalse();

        await rig.PassAsync(At(1), Clipping(At(1), 0, 30));
        await rig.PassAsync(At(11), Nothing(At(11)));
        rig.Control.Commands.ShouldBe([true, false]);
        await rig.PassAsync(At(11, 40), Nothing(At(11, 40)));
        rig.Sut.Record.ShouldBeNull();

        // The car's current takes a while to reach zero and the damper holds "charging" for 30 s more.
        rig.Time.SetSpecificDateTime(At(12, 0));
        rig.Sut.SuppressesCarHold("Super Eco").ShouldBeTrue();
        rig.Time.SetSpecificDateTime(At(13, 0));
        rig.Sut.SuppressesCarHold("Super Eco").ShouldBeFalse();
    }

    [TestMethod]
    public async Task ASoakSomeoneElseSwitchedOff_NoLongerSuppressesTheHoldAfterTheGrace()
    {
        using Rig rig = new();
        await rig.PassAsync(At(0), Clipping(At(0), 0, 30));
        await rig.PassAsync(At(1), Clipping(At(1), 0, 30));
        rig.Control.IsSwitchOn = false;
        await rig.PassAsync(At(3), Clipping(At(3), 0, 30));

        rig.Time.SetSpecificDateTime(At(3, 30));
        rig.Sut.SuppressesCarHold("Super Eco").ShouldBeTrue("the current is still falling");
        rig.Time.SetSpecificDateTime(At(6));
        rig.Sut.SuppressesCarHold("Super Eco").ShouldBeFalse("a car charging after someone else switched it back on is held for as ever");
    }
}

/// <summary>
/// The soak through the real battery controller: while the car takes wasted solar in a surplus mode the battery follows its plan instead of being
/// held for the car, and the plan is never told a car is charging. The Hypervolt's own current is simulated; nothing is sent anywhere.
/// </summary>
[TestClass]
public sealed class CarSolarSoakControlTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    private static AutoProjection Clipping(DateTimeOffset madeAt) => new(
        [new AutoSlot(Noon, 0.5, 35.6, 12, 3, 0.2, false, false, new SlotRule.Free()), new AutoSlot(Noon.AddMinutes(30), 0.5, 35.6, 12, 3, 0.2, false, false, new SlotRule.Free())],
        new AutoPlan(
        [
            new PlannedSlot(Noon, 0.5, AutoAction.SelfUse, 20, 20, 3, 0.2, 0, 1, 1.0, 0, "plan"),
            new PlannedSlot(Noon.AddMinutes(30), 0.5, AutoAction.SelfUse, 20, 20, 3, 0.2, 0, 1, 1.0, 0, "plan"),
        ], 0),
        madeAt);

    private sealed class Setup
    {
        public FakeCarCharger Control { get; } = new() { IsSwitchOn = false };
        public CarLoopControlTests.Rig Rig { get; }
        public CarChargerSolarSoak Soak { get; private set; } = null!;

        public Setup(bool withSoak = true)
        {
            IDeviceSettingsPersistenceService settings = Substitute.For<IDeviceSettingsPersistenceService>();
            settings.GetSettingsAsync().Returns(_ => Task.FromResult(new DeviceSettingsDto { CarCharger = new CarChargerSettingsDto() }));
            Rig = new CarLoopControlTests.Rig(Noon, realPlans: false, carSoak: withSoak
                ? (car, time) => Soak = new CarChargerSolarSoak(Control, car, settings, time, Substitute.For<ILogger<CarChargerSolarSoak>>(), null)
                : null);
            Rig.Plans.LatestProjection.Returns(Clipping(Noon));
            Rig.PlanSays(AutoAction.SelfUse);
            Rig.CarIs(true, "Super Eco");
        }
    }

    [TestMethod]
    public async Task WithoutTheSoak_ACarDrawingCurrentInSuperEco_StillStopsTheBattery()
    {
        Setup s = new(withSoak: false);
        s.Rig.CarAmps = 20;

        await s.Rig.PassAtAsync(Noon);
        await s.Rig.PassAtAsync(Noon.AddSeconds(12));

        s.Rig.Current.ShouldBe(BatteryState.Stopped);
    }

    [TestMethod]
    public async Task WhileTheCarSoaksWastedSolar_TheBatteryIsNotHeld_AndThePlanIsNeverToldACarIsCharging()
    {
        Setup s = new();

        // The plan shows 2 kWh to be clipped: the charger is switched on.
        await s.Rig.PassAtAsync(Noon);
        s.Control.Commands.ShouldBe([true]);
        s.Soak.Record.ShouldNotBeNull();

        // The car starts drawing 20 A, and goes on drawing it.
        s.Rig.CarAmps = 20;
        await s.Rig.PassAtAsync(Noon.AddSeconds(40));
        await s.Rig.PassAtAsync(Noon.AddSeconds(45));
        await s.Rig.PassAtAsync(Noon.AddSeconds(55));
        await s.Rig.PassAtAsync(Noon.AddMinutes(2));

        s.Rig.Sent.ShouldBeEmpty("the battery keeps its planned self-use: no Stopped for the car");
        s.Rig.Current.ShouldBe(BatteryState.NormalTOU);
        await s.Rig.Plans.DidNotReceive().GetPlanAsync(Arg.Is<AutoPlanRequest>(r => r.CarChargingNow), Arg.Any<bool>());
        s.Control.Commands.ShouldBe([true], "one command, however many passes");
    }

    [TestMethod]
    public async Task WhenADispatchStartsAndOctopusPutsTheChargerInBoost_TheBatteryIsHeldAgain_AndTheChargerIsLeftOn()
    {
        Setup s = new();
        await s.Rig.PassAtAsync(Noon);
        s.Rig.CarAmps = 20;
        await s.Rig.PassAtAsync(Noon.AddSeconds(40));
        await s.Rig.PassAtAsync(Noon.AddSeconds(55));
        s.Rig.Sent.ShouldBeEmpty();

        // Octopus starts a dispatch: Boost charges whatever the surplus, so the battery must not feed the car.
        s.Control.Dispatches.Add((Noon.AddMinutes(1), Noon.AddHours(2)));
        s.Rig.CarIs(true, "Boost");
        await s.Rig.PassAtAsync(Noon.AddSeconds(90));

        s.Rig.Current.ShouldBe(BatteryState.Stopped);
        s.Control.Commands.ShouldBe([true], "the charger is not switched off into a dispatch");
        s.Soak.Record.ShouldBeNull();
    }

    [TestMethod]
    public async Task ACarInSurplusMode_ChargingOnItsOwn_IsStillHeldFor()
    {
        // Nothing here is the app's: no wasted solar in the plan, so no record, and the car charging (a person's own charge) holds the battery as before.
        Setup s = new();
        s.Rig.Plans.LatestProjection.Returns(new AutoProjection([], new AutoPlan([], 0), Noon));
        s.Rig.CarAmps = 20;

        await s.Rig.PassAtAsync(Noon);
        await s.Rig.PassAtAsync(Noon.AddSeconds(12));

        s.Rig.Current.ShouldBe(BatteryState.Stopped);
        s.Control.Commands.ShouldBeEmpty();
    }

    private static async Task<bool> WaitFor(Func<bool> condition)
    {
        for (int i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(20);
        }

        return condition();
    }

    private static bool PostedContaining(CarLoopControlTests.Rig rig, string text)
    {
        lock (rig.Posted)
        {
            return rig.Posted.Any(d => d.Reason.Contains(text, StringComparison.Ordinal));
        }
    }

    [TestMethod]
    public async Task SwitchingTheChargerOnAndOff_GetsARowOnTheDecisionStrip_EvenWhenTheBatteryDoesNotChange()
    {
        Setup s = new();

        // The battery stays in self-use throughout, so only the soak gives the strip something to say.
        await s.Rig.PassAtAsync(Noon);
        (await WaitFor(() => PostedContaining(s.Rig, "the car charger is taking"))).ShouldBeTrue("the start is recorded");
        s.Rig.Sent.ShouldBeEmpty();

        VppEvent evt = new(Noon.AddMinutes(8), Noon.AddMinutes(68), VppEventDirection.Export, false);
        s.Rig.Vpp.EventsBetween(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>()).Returns([evt]);
        await s.Rig.PassAtAsync(Noon.AddMinutes(1));

        (await WaitFor(() => PostedContaining(s.Rig, "Switching the car charger off"))).ShouldBeTrue("the end is recorded, with its reason");
    }

    [TestMethod]
    public async Task AVppEventComingUp_SwitchesTheChargerOff_BeforeTheEventPausesIt()
    {
        Setup s = new();
        await s.Rig.PassAtAsync(Noon);
        s.Control.Commands.ShouldBe([true]);

        VppEvent evt = new(Noon.AddMinutes(8), Noon.AddMinutes(68), VppEventDirection.Export, false);
        s.Rig.Vpp.EventsBetween(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>()).Returns([evt]);
        await s.Rig.PassAtAsync(Noon.AddMinutes(1));

        s.Control.Commands.ShouldBe([true, false]);
    }
}
